using Bobcat;
using Bobcat.Engine;
using Bobcat.Runtime;
using Bobcat.Xunit;
using IntegrationTests;
using JasperFx.Core;
using JasperFx.Resources;
using Microsoft.Extensions.DependencyInjection;
using Microsoft.Extensions.Hosting;
using Raven.Client.Documents;
using Wolverine;
using Wolverine.Actors;
using Wolverine.Attributes;
using Wolverine.Bobcat;
using Wolverine.Persistence.Sagas;
using Wolverine.RabbitMQ;
using Wolverine.RavenDb;
using Wolverine.RavenDb.Internals;
using Wolverine.Tracking;

namespace RavenDbTests.Actors;

public record InstallThermostat([property: SagaIdentity] string ThermostatId);

public record RecordTemperature([property: SagaIdentity] string ThermostatId, double Degrees);

public class ThermostatWentQuiet;

/// <summary>
///     GH-6952. One thermostat, kept as a RavenDB document. RavenDB document ids are strings, so it is known by a string
///     id. It keeps every temperature it was sent, and goes quiet after 15 minutes without one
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

/// <summary>
///     GH-6952. An application whose message store, actor registry, reminders and actor state are all in one RavenDB
///     database. RavenDB has no queues of its own, so the slots are RabbitMQ queues
/// </summary>
public class RavenDbActorHost : IAsyncLifetime
{
    public IHost Host { get; private set; } = null!;
    public IDocumentStore Store { get; private set; } = null!;

    /// <summary>How many times RavenDB was asked for a document by its id, by id</summary>
    public LightweightCache<string, int> DocumentReads { get; } = new(_ => 0);

    public async ValueTask InitializeAsync()
    {
        Store = new DatabaseFixture().StartRavenStore();
        Store.GetRequestExecutor().OnBeforeRequest += (_, e) =>
        {
            if (e.Request.Method != HttpMethod.Get || !e.Url.Contains("/docs?")) return;

            var query = new Uri(e.Url).Query.TrimStart('?').Split('&', StringSplitOptions.RemoveEmptyEntries);
            foreach (var part in query.Where(x => x.StartsWith("id=")))
            {
                DocumentReads[Uri.UnescapeDataString(part[3..])]++;
            }
        };

        Host = await Microsoft.Extensions.Hosting.Host.CreateDefaultBuilder()
            .UseWolverine(opts =>
            {
                opts.Durability.Mode = DurabilityMode.Solo;
                opts.Discovery.DisableConventionalDiscovery().IncludeType<Thermostat>();
                opts.Services.ShareClock();

                opts.UseRavenDbPersistence();
                opts.Services.AddSingleton(Store);

                opts.UseRabbitMq().AutoProvision().AutoPurgeOnStartup();
                opts.UseActors(actors =>
                {
                    actors.GlobalPartitioned(t => t.UseShardedRabbitQueues($"actors-ravendb-{Guid.NewGuid():N}"[..30], 2));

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
    }
}

// GH-6952. Actors stored in RavenDB, with the registry and reminders in the same RavenDB database. The registry itself
// is held to the same contract as every other message store's by MessageStoreCompliance (the actors_ facts)
[BobcatFeature("Actors in a RavenDB message store")]
[Collection("raven")]
public class actors_in_a_ravendb_message_store(RavenDbActorHost app)
    : WolverineSpec(app.Host), IClassFixture<RavenDbActorHost>
{
    private readonly string theThermostat = $"T-{Guid.NewGuid():N}"[..12];

    private IActorRegistry theRegistry => app.Host.Services.GetRequiredService<IActorRegistry>();

    private Uri uriOf(string id) => ActorIdentity.UriFor("thermostat", id);

    [BobcatSpec(Rule = "An actor type stored in RavenDB is accepted when the application starts")]
    public async Task an_application_with_a_ravendb_actor_starts()
    {
        await GivenReceived(new InstallThermostat(theThermostat));

        await WhenReceived(new RecordTemperature(theThermostat, 20.5));

        await ThenReadings(theThermostat, "20.5");
        await ThenHeldInMemory(theThermostat);
    }

    [BobcatSpec(Rule = "An actor served from memory saves against the document version it was last saved at, without loading it again")]
    public async Task the_copy_in_memory_saves_without_being_loaded_again()
    {
        await GivenReceived(new InstallThermostat(theThermostat));
        await GivenReceived(new RecordTemperature(theThermostat, 20.5));
        await GivenHeldInMemory(theThermostat);

        await WhenReceived(new RecordTemperature(theThermostat, 21.0));

        ThenNotLoadedAgain(theThermostat);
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

    [BobcatSpec(Rule = "The registry in a RavenDB message store does everything the registry does elsewhere")]
    public async Task an_actor_is_registered_after_its_first_message_and_can_be_found()
    {
        await WhenReceived(new InstallThermostat(theThermostat));

        await ThenRegisteredAs(theThermostat, ActorStatus.Active);
        await ThenFoundByAQueryFor(ActorStatus.Active, theThermostat);
    }

    [BobcatSpec(Rule = "A reminder change commits with the actor's state when both are kept in the same RavenDB database")]
    public async Task a_reminder_change_and_the_state_commit_together_in_one_database()
    {
        GivenTheClockReads("09:00");
        await GivenReceived(new InstallThermostat(theThermostat));

        await WhenReceived(new RecordTemperature(theThermostat, 20.5));

        await ThenReadings(theThermostat, "20.5");
        await ThenReminderDueIn(theThermostat, "went-quiet", "15 minutes");
    }

    [BobcatSpec(Rule = "Reminders in a RavenDB message store fire in the actor's own mailbox, on the application's clock")]
    public async Task a_one_time_reminder_fires_once_and_is_gone()
    {
        GivenTheClockReads("09:00");
        await GivenReceived(new InstallThermostat(theThermostat));
        await GivenReceived(new RecordTemperature(theThermostat, 20.5));

        await WhenElapsed("15 minutes");

        await ThenQuiet(theThermostat);
        await ThenNoReminders(theThermostat);
    }

    [BobcatSpec(Rule = "A reminder that another node has already fired is not handled a second time")]
    public async Task a_reminder_that_another_node_fired_is_not_handled_again()
    {
        GivenTheClockReads("09:00");
        await GivenReceived(new InstallThermostat(theThermostat));
        await GivenReceived(new RecordTemperature(theThermostat, 20.5));
        await GivenAnotherNodeFired(theThermostat, "went-quiet");

        await WhenElapsed("15 minutes");

        await ThenNotQuiet(theThermostat);
        await ThenNoReminders(theThermostat);
    }

    // Not built: they need two nodes, two databases, or say how the slot reads, which the registry contract does not
    [BobcatSpec(Pending = true, Rule = "The registry in a RavenDB message store does everything the registry does elsewhere")]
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

    [BobcatSpec(Pending = true, Rule = "A reminder change is written right after the commit when the message store and the actor's state are in different databases")]
    public void a_reminder_change_is_written_after_the_commit_across_two_databases()
    {
        // Given the message store is kept in one RavenDB database and the thermostats in another
        // When a thermostat handles a reading that schedules a "went quiet" check 15 minutes later
        // Then the reading is saved first, and the reminder right after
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

    // This node still holds the reminder it read before
    [Given("another node that owns the slot too has fired the {name} reminder of the thermostat {id}")]
    public Task GivenAnotherNodeFired(string id, string name) =>
        app.Host.GetRuntime().Storage.Actors.ApplyReminderChangesAsync(
            [ActorReminderChange.Delete(uriOf(id).ToString(), name)], CancellationToken.None);

    [Then("the thermostat {id} is not marked quiet")]
    public async Task ThenNotQuiet(string id)
    {
        await SpecAssert.EventuallyAsync("reminders on their way",
            () => app.Host.GetRuntime().ActorRuntime()!.HasRemindersInFlight(), false);

        using var session = app.Store.OpenAsyncSession();
        var thermostat = await session.LoadAsync<Thermostat>(id);
        SpecAssert.Check("quiet", thermostat.Quiet, false);
    }

    [Given("the thermostat {id} is held in memory")]
    public async Task GivenHeldInMemory(string id)
    {
        await ThenHeldInMemory(id);
        app.DocumentReads[id] = 0;
    }

    [Given("two copies of the thermostat {id}, each loaded from RavenDB with the change vector it was saved at")]
    public async Task<(Thermostat, Thermostat)> GivenTwoCopies(string id)
    {
        var provider = new RavenDbPersistenceFrameProvider();
        var runtime = app.Host.GetRuntime();
        var first = (Thermostat)(await provider.LoadActorAsync(runtime, typeof(Thermostat), id, null, default))!;
        var second = (Thermostat)(await provider.LoadActorAsync(runtime, typeof(Thermostat), id, null, default))!;
        return (first, second);
    }

    [Given("something outside the thermostat {id}'s mailbox saves a reading of {degrees} to it")]
    public async Task GivenSavedOutsideTheMailbox(string id, double degrees)
    {
        using var session = app.Store.OpenAsyncSession();
        var thermostat = await session.LoadAsync<Thermostat>(id);
        thermostat.Readings.Add(degrees);
        await session.SaveChangesAsync();
        app.DocumentReads[id] = 0;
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
        using var session = app.Store.OpenAsyncSession();
        session.Advanced.UseOptimisticConcurrency = true;
        copy.Readings.Add(degrees);
        await session.StoreAsync(copy, RavenDbActorMemory.ChangeVectorFor(copy), copy.Id);
        await RavenDbActorMemory.SaveChangesAsync(session, null, copy, default);
    }

    [Then("the second save is refused as a concurrency failure")]
    public void ThenTheSecondSaveIsRefused(Exception? refused) =>
        SpecAssert.Check("refused with", refused?.GetType().Name ?? "nothing", nameof(SagaConcurrencyException));

    [Then("the thermostat {id} has saved the readings {readings}, in that order")]
    public async Task ThenReadings(string id, string readings)
    {
        using var session = app.Store.OpenAsyncSession();
        var thermostat = await session.LoadAsync<Thermostat>(id);
        SpecAssert.Check("readings", thermostat == null ? "no thermostat" : string.Join(", ", thermostat.Readings), readings);
    }

    [Then("the thermostat {id} has gone quiet")]
    public async Task ThenQuiet(string id)
    {
        // The reminder's message is on its way to the thermostat's mailbox
        await SpecAssert.EventuallyAsync("quiet", async () =>
        {
            using var session = app.Store.OpenAsyncSession();
            var thermostat = await session.LoadAsync<Thermostat>(id);
            return thermostat?.Quiet ?? false;
        }, true, timeout: Timeout);
    }

    [Then("the thermostat {id} is held in memory")]
    public async Task ThenHeldInMemory(string id)
    {
        var snapshot = await theRegistry.FindAsync(uriOf(id));
        SpecAssert.Check("held in memory", snapshot?.LoadedOnThisNode ?? false, true);
    }

    [Then("the reading ran against the copy in memory: RavenDB was not asked for the thermostat {id}")]
    public void ThenNotLoadedAgain(string id) => SpecAssert.Check("reads of the thermostat", app.DocumentReads[id], 0);

    [Then("the refused copy was thrown away, and the retry read the thermostat {id} from RavenDB once")]
    public void ThenReadOnceByTheRetry(string id) => SpecAssert.Check("reads of the thermostat", app.DocumentReads[id], 1);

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
        var reminder = (await theRegistry.RemindersAsync(uriOf(id))).FirstOrDefault(x => x.Name == name);
        SpecAssert.Fact(reminder != null, $"the thermostat has a reminder named '{name}'");
        if (reminder != null) SpecAssert.Check("due", reminder.NextDue, Clock.GetUtcNow().Add(SpecTime.Parse(due)));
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
