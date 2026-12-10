using System.Collections.Concurrent;
using JasperFx.Core;
using JasperFx.Resources;
using Microsoft.Extensions.DependencyInjection;
using Microsoft.Extensions.Hosting;
using Microsoft.Extensions.Time.Testing;
using Shouldly;
using Wolverine;
using Wolverine.Actors;
using Wolverine.Attributes;
using Wolverine.RDBMS;
using Wolverine.Tracking;

using ActorTests.Backends;

namespace ActorTests;

// GH-6410. Actor reminders come due on the application's clock (the registered TimeProvider), as scheduled messages do
// since GH-6174: a reminder is timed from that clock, judged by it, retried by it, and a tracked session walks an actor
// through its reminders with PlayScheduledMessagesAsync(advanceBy:). The test clock is frozen at a date in the real past,
// so anything still judged on the real clock is long overdue the moment it is written
public abstract class actor_reminders_follow_the_application_clock_6410<TBackend> : IAsyncLifetime
    where TBackend : IActorBackend, new()
{
    protected static readonly TBackend Backend = new();

    private static readonly string Schema = Backend.SchemaFor("actors_6410");

    private static readonly DateTimeOffset Start = new(2025, 1, 15, 12, 0, 0, TimeSpan.Zero);

    private readonly FakeTimeProvider _clock = new(Start);
    private IHost? _host;

    public ValueTask InitializeAsync()
    {
        ClockedActor.Reset();
        return ValueTask.CompletedTask;
    }

    public async ValueTask DisposeAsync()
    {
        if (_host == null) return;
        await _host.StopAsync();
        _host.Dispose();
    }

    // How often the slots look for due reminders is real time. A long poll leaves the tracked session as the only
    // thing that delivers a reminder
    private async Task startAsync(TimeSpan polling)
    {
        // Every test's clock starts at the same instant, so an earlier test's actors and reminders would come due in
        // this one: a slot loads its reminders as soon as it starts, before any reset could clear them
        await Backend.DropSchemasAsync(Schema, $"{Schema}_queues");

        _host = await Host.CreateDefaultBuilder()
            .UseWolverine(opts =>
            {
                opts.Durability.Mode = DurabilityMode.Solo;
                opts.Discovery.DisableConventionalDiscovery().IncludeType<ClockedActor>();
                opts.Services.AddSingleton<TimeProvider>(_clock);

                Backend.PersistMessages(opts, Schema);
                opts.AddSagaType<ClockedActor>();

                opts.UseActors(actors =>
                {
                    actors.GlobalPartitioned(t => Backend.UseSlots(opts, t, Schema, "clocked", 2));
                    actors.ReminderPollingTime = polling;
                    actors.ReminderRetryDelay = 10.Minutes();
                });
            }).StartAsync();

        await _host.ResetResourceState();
    }

    private IActorRegistry theRegistry => _host!.Services.GetRequiredService<IActorRegistry>();

    private Task<ITrackedSession> sendAsync(object message) => _host!.TrackActivity().IncludeExternalTransports()
        .Timeout(30.Seconds()).SendMessageAndWaitAsync(message);

    private static string newId() => "clocked-" + Guid.NewGuid().ToString("N");

    private static Uri uriOf(string id) => new($"actor://clocked/{id}");

    private async Task<ActorReminder?> reminderAsync(string id, string name) =>
        (await theRegistry.RemindersAsync(uriOf(id), TestContext.Current.CancellationToken))
        .SingleOrDefault(x => x.Name == name);

    // Many polls of the slots, so a reminder judged on the wrong clock would have fired
    private static Task severalPollsAsync() => Task.Delay(500.Milliseconds(), TestContext.Current.CancellationToken);

    [Fact]
    public async Task a_declared_recurring_reminder_fires_when_the_clock_passes_its_interval_and_not_before()
    {
        await startAsync(50.Milliseconds());
        var id = newId();
        await sendAsync(new StartClocked(id));

        // Due one interval after the actor started, on the application's clock
        (await reminderAsync(id, "tick"))!.NextDue.ShouldBe(Start.AddMinutes(5), 1.Milliseconds());

        _clock.Advance(5.Minutes() - 1.Seconds());
        await severalPollsAsync();
        ClockedActor.Ticks.GetValueOrDefault(id).ShouldBe(0);

        // The slot's next poll notices the clock moved past it
        _clock.Advance(1.Seconds());
        await Poll.UntilAsync(() => ClockedActor.Ticks.GetValueOrDefault(id) == 1, 10.Seconds());

        // And its next occurrence is one interval later on the same clock
        await Poll.UntilAsync(async () =>
            (await reminderAsync(id, "tick"))!.NextDue == Start.AddMinutes(10), 10.Seconds());

        await severalPollsAsync();
        ClockedActor.Ticks[id].ShouldBe(1);
    }

    [Fact]
    public async Task a_reminder_a_handler_schedules_fires_when_the_clock_passes_it()
    {
        await startAsync(50.Milliseconds());
        var id = newId();
        await sendAsync(new StartClocked(id));
        await sendAsync(new SetDeadline(id, 3.Minutes()));

        (await reminderAsync(id, "deadline"))!.NextDue.ShouldBe(Start.AddMinutes(3), 1.Milliseconds());

        await severalPollsAsync();
        ClockedActor.Deadlines.GetValueOrDefault(id).ShouldBe(0);

        _clock.Advance(3.Minutes());
        await Poll.UntilAsync(() => ClockedActor.Deadlines.GetValueOrDefault(id) == 1, 10.Seconds());

        // A one-time reminder, gone once it ran
        await Poll.UntilAsync(async () => await reminderAsync(id, "deadline") == null, 10.Seconds());
    }

    [Fact]
    public async Task a_tracked_session_walks_an_actor_through_its_reminders_and_past_a_deadline()
    {
        // The slots never poll during the test: only the session delivers reminders
        await startAsync(1.Hours());
        var id = newId();
        await sendAsync(new StartClocked(id));
        var session = await sendAsync(new SetDeadline(id, 20.Minutes()));

        session = await session.PlayScheduledMessagesAsync(advanceBy: 19.Minutes());

        // The heartbeat at 5, 10 and 15 minutes, and no deadline yet
        session.Executed.MessagesOf<ClockTick>().Count().ShouldBe(3);
        session.Executed.MessagesOf<DeadlineReached>().ShouldBeEmpty();
        ClockedActor.Ticks[id].ShouldBe(3);
        ClockedActor.Deadlines.GetValueOrDefault(id).ShouldBe(0);
        _clock.GetUtcNow().ShouldBe(Start.AddMinutes(19));

        session = await session.PlayScheduledMessagesAsync(advanceBy: 1.Minutes());

        session.Executed.MessagesOf<DeadlineReached>().Count().ShouldBe(1);
        session.Executed.MessagesOf<ClockTick>().Count().ShouldBe(1);
        ClockedActor.Deadlines[id].ShouldBe(1);

        // The deadline ran at the instant it was due
        ClockedActor.DeadlineSeenAt[id].ShouldBe(Start.AddMinutes(20));
    }

    [Fact]
    public async Task a_failed_reminder_is_retried_after_the_retry_delay_on_the_application_clock()
    {
        await startAsync(50.Milliseconds());
        var id = newId();
        await sendAsync(new StartClocked(id));

        ClockedActor.FailFirst[id] = true;
        await sendAsync(new SetDeadline(id, 1.Minutes()));

        _clock.Advance(1.Minutes());
        await Poll.UntilAsync(() => ClockedActor.Attempts.GetValueOrDefault(id) == 1, 10.Seconds());

        // The retry is ten minutes away on the application's clock
        await severalPollsAsync();
        ClockedActor.Attempts[id].ShouldBe(1);
        ClockedActor.Deadlines.GetValueOrDefault(id).ShouldBe(0);

        _clock.Advance(10.Minutes() - 1.Seconds());
        await severalPollsAsync();
        ClockedActor.Attempts[id].ShouldBe(1);

        _clock.Advance(1.Seconds());
        await Poll.UntilAsync(() => ClockedActor.Deadlines.GetValueOrDefault(id) == 1, 10.Seconds());
        ClockedActor.Attempts[id].ShouldBe(2);
    }

    [Fact]
    public async Task firing_a_reminder_now_means_now_on_the_application_clock()
    {
        await startAsync(50.Milliseconds());
        var id = newId();
        await sendAsync(new StartClocked(id));
        await sendAsync(new SetDeadline(id, 1.Hours()));

        // An hour away on the application's clock
        await severalPollsAsync();
        ClockedActor.Deadlines.GetValueOrDefault(id).ShouldBe(0);

        // "Now" is the application's now, which is long gone on the real clock: a reminder moved to the real now would
        // never come due under this clock
        (await theRegistry.FireReminderNowAsync(uriOf(id), "deadline", TestContext.Current.CancellationToken)).Outcome
            .ShouldBe(ActorControlOutcome.Accepted);

        await Poll.UntilAsync(() => ClockedActor.Deadlines.GetValueOrDefault(id) == 1, 10.Seconds());
        ClockedActor.DeadlineSeenAt[id].ShouldBe(Start);
    }
}

// Ignored by conventional discovery so the other hosts in this assembly, which do not use actors, start
[WolverineIgnore]
[Actor("clocked")]
[ActorReminder("tick", typeof(ClockTick), IntervalSeconds = 300)]
public class ClockedActor : Actor
{
    public static readonly ConcurrentDictionary<string, int> Ticks = new();
    public static readonly ConcurrentDictionary<string, int> Deadlines = new();
    public static readonly ConcurrentDictionary<string, DateTimeOffset> DeadlineSeenAt = new();
    public static readonly ConcurrentDictionary<string, int> Attempts = new();
    public static readonly ConcurrentDictionary<string, bool> FailFirst = new();

    public static void Reset()
    {
        Ticks.Clear();
        Deadlines.Clear();
        DeadlineSeenAt.Clear();
        Attempts.Clear();
        FailFirst.Clear();
    }

    public string Id { get; set; } = null!;

    public static ClockedActor Start(StartClocked command) => new() { Id = command.Id };

    public void Handle(ClockTick tick)
    {
        Ticks.AddOrUpdate(Id, 1, (_, n) => n + 1);
    }

    // The application times its deadline from its own clock
    public void Handle(SetDeadline command, TimeProvider clock)
    {
        ScheduleReminder("deadline", new DeadlineReached(), clock.GetUtcNow().Add(command.After));
    }

    public void Handle(DeadlineReached reached, TimeProvider clock)
    {
        var attempt = Attempts.AddOrUpdate(Id, 1, (_, n) => n + 1);
        if (FailFirst.ContainsKey(Id) && attempt == 1) throw new InvalidOperationException("The first delivery fails");

        DeadlineSeenAt[Id] = clock.GetUtcNow();
        Deadlines.AddOrUpdate(Id, 1, (_, n) => n + 1);
    }
}

public record StartClocked(string Id);

public record SetDeadline(string Id, TimeSpan After);

// No actor id member: a reminder's message is for the actor whose reminder it is
public class ClockTick;

public class DeadlineReached;

// The backends this specification runs on. The reminders are delivered from the slot's memory, so the slot transport
// makes no difference to the clock
public class actor_reminders_follow_the_application_clock_6410_on_postgresql
    : actor_reminders_follow_the_application_clock_6410<PostgresqlActors>;

public class actor_reminders_follow_the_application_clock_6410_on_sqlserver
    : actor_reminders_follow_the_application_clock_6410<SqlServerActors>;
