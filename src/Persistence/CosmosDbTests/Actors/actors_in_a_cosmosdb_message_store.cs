using System.Net;
using Bobcat;
using Bobcat.Engine;
using Bobcat.Runtime;
using Bobcat.Xunit;
using JasperFx.Core;
using JasperFx.Resources;
using Microsoft.Azure.Cosmos;
using Microsoft.Extensions.DependencyInjection;
using Microsoft.Extensions.Hosting;
using Wolverine;
using Wolverine.Actors;
using Wolverine.Attributes;
using Wolverine.Bobcat;
using Wolverine.CosmosDb;
using Wolverine.CosmosDb.Internals;
using Wolverine.Persistence.Sagas;
using Wolverine.RabbitMQ;
using Wolverine.Tracking;

namespace CosmosDbTests.Actors;

public record InstallThermostat([property: SagaIdentity] string ThermostatId);

public record RecordTemperature([property: SagaIdentity] string ThermostatId, double Degrees);

public class ThermostatWentQuiet;

/// <summary>
///     GH-6951. One thermostat, kept as a CosmosDB document. CosmosDB document ids are strings, so it is known by a
///     string id. It keeps every temperature it was sent, and goes quiet after 15 minutes without one
/// </summary>
[WolverineIgnore]
[Actor("thermostat")]
public class Thermostat : Actor
{
    public string Id { get; set; } = null!;
    public List<double> Readings { get; set; } = [];
    public bool Quiet { get; set; }

    public static Thermostat Start(InstallThermostat command) => new() { Id = command.ThermostatId };

    public void Handle(RecordTemperature reading, TimeProvider time)
    {
        Readings.Add(reading.Degrees);
        Quiet = false;
        ScheduleReminder("went-quiet", new ThermostatWentQuiet(), time.GetUtcNow().AddMinutes(15));
    }

    public void Handle(ThermostatWentQuiet quiet) => Quiet = true;
}

/// <summary>Counts the reads of one document by its id, as the CosmosDB client sends them</summary>
public class DocumentReadCounter : RequestHandler
{
    public LightweightCache<string, int> Reads { get; } = new(_ => 0);

    public override Task<ResponseMessage> SendAsync(RequestMessage request, CancellationToken cancellationToken)
    {
        var path = request.RequestUri.OriginalString;
        var marker = path.IndexOf("/docs/", StringComparison.Ordinal);
        if (request.Method == HttpMethod.Get && marker >= 0)
        {
            Reads[Uri.UnescapeDataString(path[(marker + 6)..].TrimEnd('/'))]++;
        }

        return base.SendAsync(request, cancellationToken);
    }
}

/// <summary>
///     GH-6951. An application whose message store, actor registry, reminders and actor state are all in the CosmosDB
///     emulator's Wolverine container. CosmosDB has no queues, so the slots are RabbitMQ queues
/// </summary>
public class CosmosDbActorHost : IAsyncLifetime
{
    public IHost Host { get; private set; } = null!;
    public CosmosClient Client { get; private set; } = null!;
    public Container Container { get; private set; } = null!;
    public DocumentReadCounter Counter { get; } = new();

    public async ValueTask InitializeAsync()
    {
        // The "cosmosdb" collection's AppFixture has started the emulator and made the container by now
        Client = AppFixture.BuildClient(Counter);
        Container = Client.GetContainer(AppFixture.DatabaseName, DocumentTypes.ContainerName);

        Host = await Microsoft.Extensions.Hosting.Host.CreateDefaultBuilder()
            .UseWolverine(opts =>
            {
                opts.Durability.Mode = DurabilityMode.Solo;
                opts.Discovery.DisableConventionalDiscovery().IncludeType<Thermostat>();
                opts.Services.ShareClock();

                opts.UseCosmosDbPersistence(AppFixture.DatabaseName);
                opts.Services.AddSingleton(Client);

                opts.UseRabbitMq().AutoProvision().AutoPurgeOnStartup();
                opts.UseActors(actors =>
                {
                    actors.GlobalPartitioned(t => t.UseShardedRabbitQueues($"actors-cosmos-{Guid.NewGuid():N}"[..30], 2));

                    // Only a specification's own "time passes" step delivers a reminder
                    actors.ReminderPollingTime = 1.Hours();
                });
            }).StartAsync();

        await Host.ResetResourceState();
    }

    public async ValueTask DisposeAsync()
    {
        BobcatClock.Reset();
        await Host.StopAsync();
        Host.Dispose();
        await deleteThermostatsAsync();
        Client.Dispose();
    }

    // Actors are sagas, so a thermostat's document carries lastModified and no docType, like any saga document. The
    // store's reset clears the registry but not actor state, and a thermostat left in the "cosmosdb" collection's
    // shared container would be read by another class's idle saga queries as a saga of its own type
    private async Task deleteThermostatsAsync()
    {
        var query = new QueryDefinition(
            "SELECT c.id, c.partitionKey FROM c WHERE IS_DEFINED(c.readings) AND IS_DEFINED(c.lastModified)");

        using var iterator = Container.GetItemQueryIterator<ThermostatDocumentKey>(query);
        while (iterator.HasMoreResults)
        {
            foreach (var key in await iterator.ReadNextAsync())
            {
                var partition = key.PartitionKey is null ? PartitionKey.None : new PartitionKey(key.PartitionKey);
                try
                {
                    await Container.DeleteItemAsync<object>(key.Id, partition);
                }
                catch (CosmosException e) when (e.StatusCode == HttpStatusCode.NotFound)
                {
                    // Already gone
                }
            }
        }
    }

    private record ThermostatDocumentKey(
        [property: Newtonsoft.Json.JsonProperty("id")] string Id,
        [property: Newtonsoft.Json.JsonProperty("partitionKey")] string? PartitionKey);
}

// GH-6951. Actors stored in CosmosDB, with the registry and reminders in the same container. The registry itself is held
// to the same contract as every other message store's by MessageStoreCompliance (the actors_ facts)
[BobcatFeature("Actors in a CosmosDB message store")]
[Collection("cosmosdb")]
public class actors_in_a_cosmosdb_message_store(AppFixture fixture, CosmosDbActorHost app)
    : WolverineSpec(app.Host), IClassFixture<CosmosDbActorHost>
{
    private readonly AppFixture _fixture = fixture;
    private readonly string theThermostat = $"T-{Guid.NewGuid():N}"[..12];

    private IActorRegistry theRegistry => app.Host.Services.GetRequiredService<IActorRegistry>();

    private Uri uriOf(string id) => ActorIdentity.UriFor("thermostat", id);

    [BobcatSpec(Rule = "An actor type stored in CosmosDB is accepted when the application starts")]
    public async Task an_application_with_a_cosmosdb_actor_starts()
    {
        await GivenReceived(new InstallThermostat(theThermostat));

        await WhenReceived(new RecordTemperature(theThermostat, 20.5));

        await ThenReadings(theThermostat, "20.5");
        await ThenHeldInMemory(theThermostat);
    }

    [BobcatSpec(Rule = "An actor served from memory saves against the ETag it was last saved at, without reading it again")]
    public async Task the_copy_in_memory_saves_without_being_read_again()
    {
        await GivenReceived(new InstallThermostat(theThermostat));
        await GivenReceived(new RecordTemperature(theThermostat, 20.5));
        await GivenHeldInMemory(theThermostat);

        await WhenReceived(new RecordTemperature(theThermostat, 21.0));

        ThenNotReadAgain(theThermostat);
        await ThenReadings(theThermostat, "20.5, 21");
    }

    [BobcatSpec(Rule = "A save from a stale copy of an actor is refused as a concurrency failure")]
    public async Task two_copies_of_one_actor_never_both_save()
    {
        await GivenReceived(new InstallThermostat(theThermostat));
        await GivenReceived(new RecordTemperature(theThermostat, 20.5));
        var (first, second) = await GivenTwoCopies(theThermostat);

        var refused = await WhenBothCopiesSave(first, 21.0, second, 21.5);

        ThenTheSecondSaveIsRefused(refused);
        await ThenReadings(theThermostat, "20.5, 21");
    }

    [BobcatSpec(Rule = "A save from a stale copy of an actor is refused as a concurrency failure")]
    public async Task a_stale_copy_in_memory_is_thrown_away_and_its_message_retried()
    {
        await GivenReceived(new InstallThermostat(theThermostat));
        await GivenReceived(new RecordTemperature(theThermostat, 20.5));
        await GivenSavedOutsideTheMailbox(theThermostat, 21.0);

        await WhenReceived(new RecordTemperature(theThermostat, 21.5));

        ThenReadOnceByTheRetry(theThermostat);
        await ThenReadings(theThermostat, "20.5, 21, 21.5");
        await ThenHeldInMemory(theThermostat);
    }

    [BobcatSpec(Rule = "An actor is created only if it does not exist yet")]
    public async Task a_second_create_of_the_same_actor_is_refused()
    {
        await GivenReceived(new InstallThermostat(theThermostat));

        var refused = await WhenCreatedAgain(theThermostat);

        ThenTheSecondSaveIsRefused(refused);
        await ThenReadings(theThermostat, "");
    }

    [BobcatSpec(Rule = "The registry in a CosmosDB message store does everything the registry does elsewhere")]
    public async Task an_actor_is_registered_after_its_first_message_and_can_be_found()
    {
        await WhenReceived(new InstallThermostat(theThermostat));

        await ThenRegisteredAs(theThermostat, ActorStatus.Active);
        await ThenFoundByAQueryFor(ActorStatus.Active, theThermostat);
    }

    [BobcatSpec(Rule = "A reminder change is written right after the actor's state is saved: CosmosDB keeps them in different partitions, which cannot share a transaction")]
    public async Task a_reminder_change_is_written_right_after_the_state()
    {
        GivenTheClockReads("09:00");
        await GivenReceived(new InstallThermostat(theThermostat));

        await WhenReceived(new RecordTemperature(theThermostat, 20.5));

        await ThenReadings(theThermostat, "20.5");
        await ThenReminderDueIn(theThermostat, "went-quiet", "15 minutes");
    }

    [BobcatSpec(Rule = "Reminders in a CosmosDB message store fire in the actor's own mailbox, on the application's clock")]
    public async Task a_one_time_reminder_fires_once_and_is_gone()
    {
        GivenTheClockReads("09:00");
        await GivenReceived(new InstallThermostat(theThermostat));
        await GivenReceived(new RecordTemperature(theThermostat, 20.5));

        await WhenElapsed("15 minutes");

        await ThenQuiet(theThermostat);
        await ThenNoReminders(theThermostat);
    }

    // Not built: it needs the application restarted between the two steps
    [BobcatSpec(Pending = true, Rule = "Reminders in a CosmosDB message store are durable and fire on the node that owns the actor")]
    public void a_reminder_survives_a_restart_and_fires_once()
    {
        // Given device A has a "went quiet" reminder due at 09:15
        // When the application restarts at 09:05, and the clock reaches 09:15
        // Then device A handles "went quiet" once
    }

    // Not built: they need two nodes
    [BobcatSpec(Pending = true, Rule = "The registry in a CosmosDB message store does everything the registry does elsewhere")]
    public void a_pause_is_kept_in_the_registry_and_survives_a_handover()
    {
        // Given device A is paused with the reason "INC-4211"
        // When device A's slot moves to another node
        // Then the registry still shows device A as Paused, with the reason "INC-4211"
        // And the new owner holds device A's messages
    }

    [BobcatSpec(Pending = true, Rule = "A declared actor is started once, however many nodes start at the same time")]
    public void two_nodes_racing_to_register_a_declared_actor_start_it_once()
    {
        // Given an application that declares a backfill of orders, which has never run
        // When two nodes start at the same moment
        // Then the backfill of orders is registered once, and started once
    }

    // ---- steps -----------------------------------------------------------------------------

    [Given("the application's clock reads {time}")]
    public void GivenTheClockReads(string time) => BobcatClock.Controllable().SetUtcNow(SpecTime.At(time));

    // The clock moves to each reminder as it comes due, and the reminder is delivered to its actor's mailbox
    [When("{time} passes")]
    public Task WhenElapsed(string time)
    {
        var clock = BobcatClock.Controllable();
        var actors = app.Host.GetRuntime().ActorRuntime()!;
        var end = clock.GetUtcNow() + SpecTime.Parse(time);

        for (var fired = 0; fired < 1_000; fired++)
        {
            if (actors.NextReminderDue() is not { } due || due > end) break;

            if (due > clock.GetUtcNow()) clock.SetUtcNow(due);
            // A skipped occurrence delivers nothing but moves its reminder on; only one still due here ends the window
            if (actors.FireDueReminders() == 0 && actors.NextReminderDue() is { } still && still <= clock.GetUtcNow()) break;
        }

        clock.SetUtcNow(end);
        return Task.CompletedTask;
    }

    [Given("the thermostat {id} is held in memory")]
    public async Task GivenHeldInMemory(string id)
    {
        await ThenHeldInMemory(id);
        app.Counter.Reads[id] = 0;
    }

    [Given("two copies of the thermostat {id}, each read from CosmosDB with the ETag it was saved at")]
    public async Task<(Thermostat, Thermostat)> GivenTwoCopies(string id)
    {
        var provider = new CosmosDbPersistenceFrameProvider();
        var runtime = app.Host.GetRuntime();
        var first = (Thermostat)(await provider.LoadActorAsync(runtime, typeof(Thermostat), id, null, default))!;
        var second = (Thermostat)(await provider.LoadActorAsync(runtime, typeof(Thermostat), id, null, default))!;
        return (first, second);
    }

    [Given("something outside the thermostat {id}'s mailbox saves a reading of {degrees} to it")]
    public async Task GivenSavedOutsideTheMailbox(string id, double degrees)
    {
        var thermostat = await readAsync(id);
        thermostat!.Readings.Add(degrees);
        await app.Container.UpsertItemAsync(thermostat, PartitionKey.None);
        app.Counter.Reads[id] = 0;
    }

    [When("a second thermostat {id} is created")]
    public async Task<Exception?> WhenCreatedAgain(string id)
    {
        try
        {
            await CosmosDbActorMemory.CreateAsync(app.Container, new Thermostat { Id = id, Readings = [99] }, false, id,
                default);
            return null;
        }
        catch (Exception e)
        {
            return e;
        }
    }

    [When("the first copy saves a reading of {firstDegrees}, and then the second copy saves a reading of {secondDegrees}")]
    public async Task<Exception?> WhenBothCopiesSave(Thermostat first, double firstDegrees, Thermostat second,
        double secondDegrees)
    {
        await saveCopyAsync(first, firstDegrees);

        try
        {
            await saveCopyAsync(second, secondDegrees);
            return null;
        }
        catch (Exception e)
        {
            return e;
        }
    }

    private async Task saveCopyAsync(Thermostat copy, double degrees)
    {
        copy.Readings.Add(degrees);
        await CosmosDbActorMemory.UpsertAsync(app.Container, copy, CosmosDbActorMemory.ETagFor(copy), false, copy.Id,
            default);
    }

    private async Task<Thermostat?> readAsync(string id)
    {
        try
        {
            return (await app.Container.ReadItemAsync<Thermostat>(id, PartitionKey.None)).Resource;
        }
        catch (CosmosException e) when (e.StatusCode == HttpStatusCode.NotFound)
        {
            return null;
        }
    }

    [Then("the second save is refused as a concurrency failure")]
    public void ThenTheSecondSaveIsRefused(Exception? refused) =>
        SpecAssert.Check("refused with", refused?.GetType().Name ?? "nothing", nameof(SagaConcurrencyException));

    [Then("the thermostat {id} has saved the readings {readings}, in that order")]
    public async Task ThenReadings(string id, string readings)
    {
        var thermostat = await readAsync(id);
        SpecAssert.Check("readings", thermostat == null ? "no thermostat" : string.Join(", ", thermostat.Readings), readings);
    }

    [Then("the thermostat {id} has gone quiet")]
    public async Task ThenQuiet(string id)
    {
        // The reminder's message is on its way to the thermostat's mailbox
        await SpecAssert.EventuallyAsync("quiet", async () => (await readAsync(id))?.Quiet ?? false, true,
            timeout: Timeout);
    }

    [Then("the thermostat {id} is held in memory")]
    public async Task ThenHeldInMemory(string id)
    {
        var snapshot = await theRegistry.FindAsync(uriOf(id));
        SpecAssert.Check("held in memory", snapshot?.LoadedOnThisNode ?? false, true);
    }

    [Then("the reading ran against the copy in memory: CosmosDB was not asked for the thermostat {id}")]
    public void ThenNotReadAgain(string id) => SpecAssert.Check("reads of the thermostat", app.Counter.Reads[id], 0);

    [Then("the refused copy was thrown away, and the retry read the thermostat {id} from CosmosDB once")]
    public void ThenReadOnceByTheRetry(string id) => SpecAssert.Check("reads of the thermostat", app.Counter.Reads[id], 1);

    [Then("the thermostat {id} is registered as {status}")]
    public async Task ThenRegisteredAs(string id, ActorStatus status)
    {
        var snapshot = await theRegistry.FindAsync(uriOf(id));
        SpecAssert.Check("status", snapshot?.Record.Status.ToString() ?? "not in the registry", status.ToString());
    }

    [Then("a query for {status} thermostats finds the thermostat {id}")]
    public async Task ThenFoundByAQueryFor(ActorStatus status, string id)
    {
        var page = await theRegistry.QueryAsync(new ActorQuery { Alias = "thermostat", Status = status, PageSize = 1000 });
        SpecAssert.Fact(page.Actors.Any(x => x.Id == id), $"the query finds {id}");
    }

    [Then("the thermostat {id} has a {name} reminder due in {due}")]
    public async Task ThenReminderDueIn(string id, string name, string due)
    {
        // Written right after the thermostat's own save
        await SpecAssert.EventuallyAsync("due", async () =>
        {
            var reminder = (await theRegistry.RemindersAsync(uriOf(id))).FirstOrDefault(x => x.Name == name);
            return reminder?.NextDue;
        }, Clock.GetUtcNow().Add(SpecTime.Parse(due)), timeout: Timeout);
    }

    [Then("the thermostat {id} has no reminders")]
    public async Task ThenNoReminders(string id)
    {
        await SpecAssert.EventuallyAsync("reminders",
            async () => (await theRegistry.RemindersAsync(uriOf(id))).Count, 0, timeout: Timeout);
    }
}

/// <summary>Times as the specifications write them: "09:00" on the date every specification's clock starts from, "15 minutes"</summary>
internal static class SpecTime
{
    public static DateTimeOffset At(string timeOfDay)
    {
        var time = TimeOnly.ParseExact(timeOfDay, "HH:mm");
        return new DateTimeOffset(2027, 3, 1, time.Hour, time.Minute, 0, TimeSpan.Zero);
    }

    public static TimeSpan Parse(string text)
    {
        var parts = text.Split(' ', StringSplitOptions.RemoveEmptyEntries);
        var amount = int.Parse(parts[0]);
        return parts[1].TrimEnd('s') switch
        {
            "minute" => TimeSpan.FromMinutes(amount),
            "hour" => TimeSpan.FromHours(amount),
            _ => throw new FormatException($"'{text}' is not a length of time such as '15 minutes'")
        };
    }
}
