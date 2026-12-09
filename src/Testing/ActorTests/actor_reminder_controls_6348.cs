using System.Collections.Concurrent;
using IntegrationTests;
using JasperFx.Core;
using JasperFx.Resources;
using Microsoft.Extensions.DependencyInjection;
using Microsoft.Extensions.Hosting;
using Shouldly;
using Wolverine;
using Wolverine.Actors;
using Wolverine.Attributes;
using Wolverine.RDBMS;
using Wolverine.Runtime;
using Wolverine.Tracking;

using ActorTests.Backends;

namespace ActorTests;

// GH-6348. Cancel, reschedule or fire one of an actor's reminders from outside the actor, through the actor's own
// mailbox, so the slot's in-memory reminders and the reminder table stay in step
public abstract class actor_reminder_controls_6348<TBackend> : IAsyncLifetime where TBackend : IActorBackend, new()
{
    protected static readonly TBackend Backend = new();

    private static readonly string Schema = Backend.SchemaFor("actors_6348");

    private IHost _host = null!;

    public async ValueTask InitializeAsync()
    {
        NightlyActor.Reset();

        _host = await Host.CreateDefaultBuilder()
            .UseWolverine(opts =>
            {
                opts.Durability.Mode = DurabilityMode.Solo;
                opts.Discovery.DisableConventionalDiscovery().IncludeType<NightlyActor>();

                Backend.PersistMessages(opts, Schema);
                opts.AddSagaType<NightlyActor>();

                opts.UseActors(actors =>
                {
                    actors.GlobalPartitioned(t => Backend.UseSlots(opts, t, Schema, "nightly", 2));
                    actors.ReminderPollingTime = 100.Milliseconds();
                });
            }).StartAsync();

        await _host.ResetResourceState();
    }

    public async ValueTask DisposeAsync()
    {
        await _host.StopAsync();
        _host.Dispose();
    }

    private IActorRegistry theRegistry => _host.Services.GetRequiredService<IActorRegistry>();

    private async Task<Uri> startAsync()
    {
        var id = Guid.NewGuid();
        await _host.TrackActivity().IncludeExternalTransports().Timeout(30.Seconds())
            .SendMessageAndWaitAsync(new StartNightly(id));
        return new Uri($"actor://nightly/{id}");
    }

    private async Task<ActorReminder?> reminderAsync(Uri actor, string name) =>
        (await theRegistry.RemindersAsync(actor, TestContext.Current.CancellationToken)).SingleOrDefault(x => x.Name == name);

    private static Guid idOf(Uri actor) => Guid.Parse(actor.Segments.Last());

    [Fact]
    public async Task fire_now_delivers_a_reminder_that_is_hours_away_and_keeps_its_schedule()
    {
        var actor = await startAsync();
        var before = (await reminderAsync(actor, "sync"))!;
        before.NextDue.ShouldBeGreaterThan(DateTimeOffset.UtcNow.AddHours(5));

        (await theRegistry.FireReminderNowAsync(actor, "sync", TestContext.Current.CancellationToken)).Outcome
            .ShouldBe(ActorControlOutcome.Accepted);

        await Poll.UntilAsync(() => NightlyActor.Syncs.GetValueOrDefault(idOf(actor)) == 1);

        // Still recurring: due again an interval from now
        await Poll.UntilAsync(async () => (await reminderAsync(actor, "sync"))?.NextDue > DateTimeOffset.UtcNow.AddHours(5));
        (await reminderAsync(actor, "sync"))!.Interval.ShouldBe(6.Hours());
    }

    [Fact]
    public async Task reschedule_moves_a_reminder()
    {
        var actor = await startAsync();
        var nextDue = DateTimeOffset.UtcNow.AddDays(3);

        (await theRegistry.RescheduleReminderAsync(actor, "sync", nextDue, TestContext.Current.CancellationToken))
            .Outcome.ShouldBe(ActorControlOutcome.Accepted);

        await Poll.UntilAsync(async () =>
            Math.Abs(((await reminderAsync(actor, "sync"))!.NextDue - nextDue).TotalSeconds) < 1);

        // And soon enough, it fires
        (await theRegistry.RescheduleReminderAsync(actor, "sync", DateTimeOffset.UtcNow.AddMilliseconds(200),
            TestContext.Current.CancellationToken)).Outcome.ShouldBe(ActorControlOutcome.Accepted);
        await Poll.UntilAsync(() => NightlyActor.Syncs.GetValueOrDefault(idOf(actor)) == 1);
    }

    [Fact]
    public async Task cancel_removes_one_reminder_and_leaves_the_others()
    {
        var actor = await startAsync();
        (await reminderAsync(actor, "report")).ShouldNotBeNull();

        // A declared [ActorReminder] can be turned off for one actor
        (await theRegistry.CancelReminderAsync(actor, "sync", TestContext.Current.CancellationToken)).Outcome
            .ShouldBe(ActorControlOutcome.Accepted);

        await Poll.UntilAsync(async () => await reminderAsync(actor, "sync") == null);
        (await reminderAsync(actor, "report")).ShouldNotBeNull();

        // Gone from the slot's memory too, so fire-now has nothing to fire
        (await theRegistry.FireReminderNowAsync(actor, "sync", TestContext.Current.CancellationToken)).Outcome
            .ShouldBe(ActorControlOutcome.NotFound);
    }

    [Fact]
    public async Task a_reminder_control_refuses_what_is_not_there()
    {
        (await theRegistry.CancelReminderAsync(new Uri($"actor://nightly/{Guid.NewGuid()}"), "sync",
            TestContext.Current.CancellationToken)).Outcome.ShouldBe(ActorControlOutcome.NotFound);

        var actor = await startAsync();
        (await theRegistry.CancelReminderAsync(actor, "nothing", TestContext.Current.CancellationToken)).Outcome
            .ShouldBe(ActorControlOutcome.NotFound);
    }
}

// Ignored by conventional discovery so the other hosts in this assembly, which do not use actors, start
[WolverineIgnore]
[Actor("nightly")]
[ActorReminder("sync", typeof(NightlySync), IntervalSeconds = 6 * 60 * 60)]
public class NightlyActor : Actor
{
    public static readonly ConcurrentDictionary<Guid, int> Syncs = new();

    public static void Reset() => Syncs.Clear();

    public Guid Id { get; set; }

    public static NightlyActor Start(StartNightly command)
    {
        var actor = new NightlyActor { Id = command.Id };
        actor.ScheduleReminder("report", new NightlyReport(), DateTimeOffset.UtcNow.AddDays(1));
        return actor;
    }

    public void Handle(NightlySync sync) => Syncs.AddOrUpdate(Id, 1, (_, n) => n + 1);

    public void Handle(NightlyReport report)
    {
    }
}

public record StartNightly(Guid Id);

public class NightlySync;

public class NightlyReport;

// The backends this specification runs on
public class actor_reminder_controls_6348_on_postgresql : actor_reminder_controls_6348<PostgresqlActors>;

public class actor_reminder_controls_6348_on_sqlserver : actor_reminder_controls_6348<SqlServerActors>;
