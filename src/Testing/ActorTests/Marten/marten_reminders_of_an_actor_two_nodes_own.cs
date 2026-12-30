using ActorTests.Backends;
using IntegrationTests;
using JasperFx;
using JasperFx.Core;
using JasperFx.Resources;
using Marten;
using Microsoft.Extensions.DependencyInjection;
using Microsoft.Extensions.Hosting;
using Shouldly;
using Wolverine;
using Wolverine.Actors;
using Wolverine.Attributes;
using Wolverine.Marten;
using Wolverine.Postgresql;
using Wolverine.Runtime;
using Wolverine.Tracking;

namespace ActorTests.Marten;

// The Marten half of the specifications in reminders_of_an_actor_two_nodes_own.cs, for a document actor and for an
// event-sourced one. The other node is played by what it writes to the database
public class marten_reminders_of_an_actor_two_nodes_own : IAsyncLifetime
{
    private static readonly PostgresqlActors Backend = new();
    private const string Schema = "marten_actors_two_owners";

    private readonly Guid theId = Guid.NewGuid();
    private IHost _host = null!;

    public async ValueTask InitializeAsync()
    {
        _host = await Host.CreateDefaultBuilder()
            .UseWolverine(opts =>
            {
                opts.Durability.Mode = DurabilityMode.Solo;
                opts.Discovery.DisableConventionalDiscovery().IncludeType<ParkingMeter>().IncludeType<TollBooth>();

                opts.Services.AddMarten(m =>
                {
                    m.DisableNpgsqlLogging = true;
                    m.Connection(Servers.PostgresConnectionString);
                    m.DatabaseSchemaName = Schema;
                }).IntegrateWithWolverine(x => x.TransportSchemaName = $"{Schema}_queues");

                opts.UseActors(actors =>
                {
                    actors.GlobalPartitioned(t => Backend.UseSlots(opts, t, Schema, "meters", 1));

                    // Only a test delivers a reminder
                    actors.ReminderPollingTime = 1.Hours();
                });

                opts.Services.AddSingleton<TimeProvider>(new LinuxClock());
                opts.Services.AddResourceSetupOnStartup();
            }).StartAsync();

        await _host.ResetResourceState();
    }

    public async ValueTask DisposeAsync()
    {
        await _host.StopAsync();
        _host.Dispose();
    }

    private ActorRuntime theActors => _host.GetRuntime().ActorRuntime()!;

    private IDocumentStore theDocuments => _host.Services.GetRequiredService<IDocumentStore>();

    private Task sendAsync(object message) => _host.TrackActivity().IncludeExternalTransports().Timeout(30.Seconds())
        .DoNotAssertOnExceptionsDetected().SendMessageAndWaitAsync(message);

    private ActorSlotReminders remindersInMemory(string uri)
    {
        theActors.TryResolve(uri, out var type, out _, out var tenant).ShouldBeTrue();
        return theActors.SlotFor(type, uri, tenant).Reminders;
    }

    // .NET reads the time in steps of 100 nanoseconds on Linux and of a microsecond on macOS, and PostgreSQL keeps
    // microseconds. So on Linux a reminder read back from the database is due a little before the same one in memory, and
    // this clock makes that so on every machine
    private sealed class LinuxClock : TimeProvider
    {
        public override DateTimeOffset GetUtcNow()
        {
            var now = base.GetUtcNow();
            return now.AddTicks(7 - now.Ticks % TimeSpan.TicksPerMicrosecond);
        }
    }

    // Everything due by this time, as read from the database, is delivered to its actor, and handled
    private async Task fireRemindersDueByAsync(DateTimeOffset time)
    {
        // The one in memory is due up to a microsecond later
        var now = time + 1.Milliseconds();
        theActors.AllSlots().Select(x => x.Ownership).OfType<ActorSlotOwnership>().Sum(x => x.FireDueReminders(now))
            .ShouldBeGreaterThan(0);
        await Poll.UntilAsync(() => Task.FromResult(!theActors.HasRemindersInFlight()), 30.Seconds());
    }

    private async Task<ActorReminder> storedReminderAsync(string uri, string name) =>
        (await theActors.Store.RemindersForAsync(uri, TestContext.Current.CancellationToken)).Single(x => x.Name == name);

    [Fact]
    public async Task a_document_actor_does_not_handle_an_occurrence_the_other_node_handled()
    {
        var uri = $"actor://parking-meter/{theId}";
        await sendAsync(new InstallMeter(theId));
        var tick = await storedReminderAsync(uri, "tick");

        await theActors.Store.ApplyReminderChangesAsync([ActorReminderChange.Replace(tick.AfterFiring(tick.NextDue)!)],
            TestContext.Current.CancellationToken);

        await fireRemindersDueByAsync(tick.NextDue);

        (await meterAsync())!.Ticks.ShouldBe(0);
        remindersInMemory(uri).Find(uri, "tick")!.NextDue.ShouldBe(tick.NextDue + 1.Hours(), 1.Milliseconds());

        // The occurrence after it is this node's to handle
        await fireRemindersDueByAsync(tick.NextDue + 1.Hours());
        (await meterAsync())!.Ticks.ShouldBe(1);
    }

    [Fact]
    public async Task a_document_actor_is_completed_on_a_reminder_only_once()
    {
        var uri = $"actor://parking-meter/{theId}";
        await sendAsync(new InstallMeter(theId));
        var expires = await storedReminderAsync(uri, "expires");

        // The other node handled it, and its handler scheduled it again
        await theActors.Store.ApplyReminderChangesAsync(
            [ActorReminderChange.Replace(expires with { NextDue = expires.NextDue.AddDays(1) })],
            TestContext.Current.CancellationToken);

        await fireRemindersDueByAsync(expires.NextDue);

        // This node tried the occurrence and was refused, so it knows the other node's by now
        remindersInMemory(uri).Find(uri, "expires")!.NextDue.ShouldBe(expires.NextDue.AddDays(1), 1.Milliseconds());

        (await meterAsync()).ShouldNotBeNull();
        (await storedReminderAsync(uri, "expires")).NextDue.ShouldBe(expires.NextDue.AddDays(1), 1.Milliseconds());
    }

    [Fact]
    public async Task a_document_actor_completes_on_a_reminder_that_is_still_its_own()
    {
        var uri = $"actor://parking-meter/{theId}";
        await sendAsync(new InstallMeter(theId));
        var expires = await storedReminderAsync(uri, "expires");

        await fireRemindersDueByAsync(expires.NextDue);

        (await meterAsync()).ShouldBeNull();
        (await theActors.Store.RemindersForAsync(uri, TestContext.Current.CancellationToken)).ShouldBeEmpty();
    }

    [Fact]
    public async Task a_version_conflict_brings_in_a_reminder_the_other_node_scheduled()
    {
        var uri = $"actor://parking-meter/{theId}";
        await sendAsync(new InstallMeter(theId));
        var tick = await storedReminderAsync(uri, "tick");

        await using (var session = theDocuments.LightweightSession())
        {
            var meter = (await session.LoadAsync<ParkingMeter>(theId, TestContext.Current.CancellationToken))!;
            session.UpdateRevision(meter, meter.Version + 1);
            await session.SaveChangesAsync(TestContext.Current.CancellationToken);
        }

        await theActors.Store.ApplyReminderChangesAsync([ActorReminderChange.Replace(tick with { Name = "extra" })],
            TestContext.Current.CancellationToken);
        remindersInMemory(uri).Find(uri, "extra").ShouldBeNull();

        await sendAsync(new InsertCoin(theId));

        await Poll.UntilAsync(() => Task.FromResult(remindersInMemory(uri).Find(uri, "extra") != null), 30.Seconds());
        (await meterAsync())!.Coins.ShouldBe(1);
    }

    [Fact]
    public async Task an_event_sourced_actor_does_not_handle_an_occurrence_the_other_node_handled()
    {
        var uri = $"actor://toll-booth/{theId}";
        await sendAsync(new OpenBooth(theId));
        var count = await storedReminderAsync(uri, "count");

        await theActors.Store.ApplyReminderChangesAsync([ActorReminderChange.Replace(count.AfterFiring(count.NextDue)!)],
            TestContext.Current.CancellationToken);

        await fireRemindersDueByAsync(count.NextDue);
        (await eventsAsync()).ShouldBe([typeof(BoothOpened)]);

        await fireRemindersDueByAsync(count.NextDue + 1.Hours());
        (await eventsAsync()).ShouldBe([typeof(BoothOpened), typeof(CarsCounted)]);
    }

    [Fact]
    public async Task an_event_sourced_actor_is_completed_on_a_reminder_only_once()
    {
        var uri = $"actor://toll-booth/{theId}";
        await sendAsync(new OpenBooth(theId));
        var close = await storedReminderAsync(uri, "close");

        await theActors.Store.ApplyReminderChangesAsync([ActorReminderChange.Delete(uri, "close")],
            TestContext.Current.CancellationToken);

        await fireRemindersDueByAsync(close.NextDue);

        (await eventsAsync()).ShouldNotContain(typeof(BoothClosed));
        remindersInMemory(uri).Find(uri, "close").ShouldBeNull();
    }

    private async Task<ParkingMeter?> meterAsync()
    {
        await using var session = theDocuments.QuerySession();
        return await session.LoadAsync<ParkingMeter>(theId, TestContext.Current.CancellationToken);
    }

    private async Task<Type[]> eventsAsync()
    {
        await using var session = theDocuments.QuerySession();
        return (await session.Events.FetchStreamAsync(theId, token: TestContext.Current.CancellationToken))
            .Select(x => x.EventType).ToArray();
    }
}

public record InstallMeter(Guid Id);

public record InsertCoin([property: Wolverine.Persistence.Sagas.SagaIdentity] Guid MeterId);

public class MeterTick;

public class MeterExpired;

// Ignored by conventional discovery so the other hosts in this assembly, which do not use actors, start
[WolverineIgnore]
[Actor("parking-meter")]
[ActorReminder("tick", typeof(MeterTick), IntervalSeconds = 3600)]
public class ParkingMeter : Actor, IRevisioned
{
    public Guid Id { get; set; }
    public int Ticks { get; set; }
    public int Coins { get; set; }

    public static ParkingMeter Start(InstallMeter command, DateTimeOffset now)
    {
        var meter = new ParkingMeter { Id = command.Id };
        meter.ScheduleReminder("expires", new MeterExpired(), now.AddHours(5));
        return meter;
    }

    public void Handle(MeterTick tick) => Ticks++;

    public void Handle(InsertCoin coin) => Coins++;

    public void Handle(MeterExpired expired) => MarkCompleted();
}

public record OpenBooth(Guid Id);

public class CountCars;

public class CloseBooth;

public record BoothOpened(Guid Id);

public record CarsCounted;

public record BoothClosed;

[WolverineIgnore]
[Actor("toll-booth")]
[ActorReminder("count", typeof(CountCars), IntervalSeconds = 3600)]
[ActorReminder("close", typeof(CloseBooth), IntervalSeconds = 18000)]
public class TollBooth : EventSourcedActor
{
    public Guid Id { get; set; }
    public int Counts { get; set; }

    public static BoothOpened Start(OpenBooth command) => new(command.Id);

    public CarsCounted Handle(CountCars count) => new();

    public BoothClosed Handle(CloseBooth close)
    {
        MarkCompleted();
        return new BoothClosed();
    }

    public void Apply(BoothOpened e) => Id = e.Id;

    public void Apply(CarsCounted e) => Counts++;

    public void Apply(BoothClosed e)
    {
    }
}
