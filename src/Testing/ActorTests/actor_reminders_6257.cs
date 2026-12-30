using System.Collections.Concurrent;
using Bobcat;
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

// GH-6257. Durable actor reminders: declared on the actor type or scheduled by the actor, fired from memory into the
// actor's mailbox on the node that owns its slot, advanced in the same transaction as the actor's state
public abstract class actor_reminders_6257<TBackend> : IAsyncLifetime where TBackend : IActorBackend, new()
{
    protected static readonly TBackend Backend = new();

    private static readonly string Schema = Backend.SchemaFor("actors_6257");

    private IHost _host = null!;

    public async ValueTask InitializeAsync()
    {
        AlarmActor.Reset();
        AlarmActor.ReadDue = readDueAsync;

        _host = await Host.CreateDefaultBuilder()
            .UseWolverine(opts =>
            {
                opts.Durability.Mode = DurabilityMode.Solo;
                opts.Discovery.DisableConventionalDiscovery().IncludeType<AlarmActor>();

                Backend.PersistMessages(opts, Schema);
                opts.AddSagaType<AlarmActor>();

                opts.UseActors(actors =>
                {
                    actors.GlobalPartitioned(t => Backend.UseSlots(opts, t, Schema, "alarms", 2));
                    actors.ReminderPollingTime = 100.Milliseconds();
                    actors.ReminderRetryDelay = 200.Milliseconds();
                });
            }).StartAsync();

        await _host.ResetResourceState();
    }

    public async ValueTask DisposeAsync()
    {
        await _host.StopAsync();
        _host.Dispose();
    }

    private WolverineRuntime theRuntime => _host.GetRuntime();

    private IActorRegistry theRegistry => _host.Services.GetRequiredService<IActorRegistry>();

    private Task sendAsync(object message) => _host.TrackActivity().IncludeExternalTransports().Timeout(30.Seconds())
        .SendMessageAndWaitAsync(message);

    private static string newId() => "alarm-" + Guid.NewGuid().ToString("N");

    private Task<IReadOnlyList<ActorReminder>> remindersOf(string id) =>
        theRegistry.RemindersAsync(new Uri($"actor://alarm/{id}"), TestContext.Current.CancellationToken);

    private ActorSlot slotOf(string id)
    {
        var identity = $"actor://alarm/{id}";
        theRuntime.ActorRuntime()!.TryResolve(identity, out var type, out _, out var tenant).ShouldBeTrue();
        return theRuntime.ActorRuntime()!.SlotFor(type, identity, tenant);
    }

    [Fact]
    public async Task a_recurring_reminder_declared_on_the_actor_fires_on_its_node()
    {
        var id = newId();
        await sendAsync(new StartAlarm(id));

        (await remindersOf(id)).Single().Name.ShouldBe("heartbeat");

        await Poll.UntilAsync(() => AlarmActor.Heartbeats.GetValueOrDefault(id) >= 2, 20.Seconds());

        // Advanced in the database along with the actor. GH-6415: the handler counts before its transaction commits, so
        // wait for the second beat to be stored rather than reading it once
        await Poll.UntilAsync(async () => await readBeatsAsync(id) >= 2, 20.Seconds());
        var reminder = (await remindersOf(id)).Single();
        reminder.NextDue.ShouldBeGreaterThan(DateTimeOffset.UtcNow.AddSeconds(-1));
    }

    [Fact]
    public async Task the_reminder_keeps_firing_after_its_slot_moves()
    {
        var id = newId();
        await sendAsync(new StartAlarm(id));
        await Poll.UntilAsync(() => AlarmActor.Heartbeats.GetValueOrDefault(id) >= 1, 20.Seconds());

        var slot = slotOf(id);
        await theRuntime.Endpoints.StopListenerAsync(slot.External, CancellationToken.None);
        slot.Reminders.Count.ShouldBe(0);

        var before = AlarmActor.Heartbeats[id];
        await theRuntime.Endpoints.StartListenerAsync(slot.External, CancellationToken.None);

        await Poll.UntilAsync(() => AlarmActor.Heartbeats[id] >= before + 2, 20.Seconds());
    }

    [Fact]
    public async Task scheduling_under_the_same_name_replaces_the_reminder()
    {
        var id = newId();
        await sendAsync(new StartAlarm(id));

        await sendAsync(new SetAlarm(id, "wake", 60_000));
        await sendAsync(new SetAlarm(id, "wake", 300));

        var wakes = (await remindersOf(id)).Where(x => x.Name == "wake").ToArray();
        wakes.Length.ShouldBe(1);
        wakes[0].NextDue.ShouldBeLessThan(DateTimeOffset.UtcNow.AddSeconds(10));

        // A one-time reminder fires once and is gone
        await Poll.UntilAsync(() => AlarmActor.Rings.GetValueOrDefault(id + "/wake") == 1, 20.Seconds());
        await Poll.UntilAsync(async () => (await remindersOf(id)).All(x => x.Name != "wake"));

        (await SpecAssert.ContinuallyAsync("AlarmActor.Rings[id + \"/wake\"]", () => AlarmActor.Rings[id + "/wake"], 1, 500.Milliseconds(), cancellation: TestContext.Current.CancellationToken)).ShouldBeTrue("AlarmActor.Rings[id + \"/wake\"] stays 1 for 500.Milliseconds()");
    }

    [Fact]
    public async Task a_cancelled_reminder_is_gone_and_never_fires()
    {
        var id = newId();
        await sendAsync(new StartAlarm(id));

        await sendAsync(new SetAlarm(id, "snooze", 6000));
        (await remindersOf(id)).ShouldContain(x => x.Name == "snooze");

        await sendAsync(new CancelAlarm(id, "snooze"));
        var cancelledAt = DateTimeOffset.UtcNow;
        (await remindersOf(id)).ShouldNotContain(x => x.Name == "snooze");
        slotOf(id).Reminders.Find($"actor://alarm/{id}", "snooze").ShouldBeNull();

        await Task.Delay(7000, TestContext.Current.CancellationToken);

        // Nothing rang after the cancellation (on a slow box the reminder can come due before the cancel arrives, and
        // that ring is legitimate)
        if (AlarmActor.RingTimes.TryGetValue(id + "/snooze", out var rang))
        {
            rang.ShouldBeLessThan(cancelledAt);
        }
    }

    [Fact]
    public async Task a_failed_reminder_does_not_advance_and_is_delivered_again()
    {
        var id = newId();
        await sendAsync(new StartAlarm(id));

        AlarmActor.FailFirst[id + "/flaky"] = true;
        await sendAsync(new SetAlarm(id, "flaky", 200));
        var scheduled = (await remindersOf(id)).Single(x => x.Name == "flaky").NextDue;

        await Poll.UntilAsync(() => AlarmActor.Rings.GetValueOrDefault(id + "/flaky") == 1, 20.Seconds());

        // The first delivery threw; when the second ran, the stored reminder was still the one the first saw
        AlarmActor.Attempts[id + "/flaky"].ShouldBe(2);
        AlarmActor.SeenDue[id + "/flaky"].ShouldBe(scheduled, TimeSpan.FromMilliseconds(1));

        // The successful one removed the one-time reminder along with saving the actor
        await Poll.UntilAsync(async () => (await remindersOf(id)).All(x => x.Name != "flaky"));
    }

    [Fact]
    public async Task occurrences_missed_while_down_fire_once_on_load()
    {
        var id = newId();
        await sendAsync(new StartAlarm(id));
        await Poll.UntilAsync(() => AlarmActor.Heartbeats.GetValueOrDefault(id) >= 1, 20.Seconds());

        var slot = slotOf(id);
        await theRuntime.Endpoints.StopListenerAsync(slot.External, CancellationToken.None);

        // Ten minutes of heartbeats missed
        (await Backend.ExecuteAsync($"update {Schema}.wolverine_actor_reminders set next_due = @due where uri = @uri",
            ("due", DateTimeOffset.UtcNow.AddMinutes(-10)), ("uri", $"actor://alarm/{id}"))).ShouldBe(1);

        var before = AlarmActor.Heartbeats[id];
        AlarmActor.HoldHeartbeatsAt[id] = before + 1;
        await theRuntime.Endpoints.StartListenerAsync(slot.External, CancellationToken.None);

        await Poll.UntilAsync(() => AlarmActor.Heartbeats[id] == before + 1, 20.Seconds());
        // Once, not six hundred times, and the next one is after now
        (await SpecAssert.ContinuallyAsync("AlarmActor.Heartbeats[id]", () => AlarmActor.Heartbeats[id], before + 1, 300.Milliseconds(), cancellation: TestContext.Current.CancellationToken)).ShouldBeTrue("AlarmActor.Heartbeats[id] stays before + 1 for 300.Milliseconds()");
        (await remindersOf(id)).Single().NextDue.ShouldBeGreaterThan(DateTimeOffset.UtcNow.AddSeconds(-1));
    }

    [Fact]
    public async Task completing_the_actor_deletes_its_reminders()
    {
        var id = newId();
        await sendAsync(new StartAlarm(id));
        await sendAsync(new SetAlarm(id, "later", 60_000));
        (await remindersOf(id)).Count.ShouldBe(2);

        await sendAsync(new FinishAlarm(id));

        (await remindersOf(id)).ShouldBeEmpty();
        slotOf(id).Reminders.For($"actor://alarm/{id}").ShouldBeEmpty();
    }

    private static async Task<int> readBeatsAsync(string id)
    {
        return (await Backend.ReadSagaMemberAsync(Schema, "alarmactor_saga", id, "Beats"))!.Value;
    }

    internal static async Task<DateTimeOffset?> readDueAsync(string id, string name)
    {
        var raw = await Backend.ScalarAsync(
            $"select next_due from {Schema}.wolverine_actor_reminders where uri = @uri and name = @name",
            ("uri", $"actor://alarm/{id}"), ("name", name));

        // timestamptz comes back from Npgsql as a UTC DateTime, datetimeoffset from SqlClient as a DateTimeOffset
        return raw switch
        {
            DateTimeOffset offset => offset,
            DateTime time => new DateTimeOffset(DateTime.SpecifyKind(time, DateTimeKind.Utc)),
            // SQLite keeps it as text (GH-7095)
            string text => DateTimeOffset.Parse(text, System.Globalization.CultureInfo.InvariantCulture,
                System.Globalization.DateTimeStyles.AssumeUniversal),
            _ => null
        };
    }
}

// Ignored by conventional discovery so the other hosts in this assembly, which do not use actors, start
[WolverineIgnore]
[Actor("alarm")]
[ActorReminder("heartbeat", typeof(Heartbeat), IntervalSeconds = 1)]
public class AlarmActor : Actor
{
    public static readonly ConcurrentDictionary<string, int> Heartbeats = new();
    public static readonly ConcurrentDictionary<string, int> HoldHeartbeatsAt = new();
    public static readonly ConcurrentDictionary<string, int> Rings = new();
    public static readonly ConcurrentDictionary<string, int> Attempts = new();
    public static readonly ConcurrentDictionary<string, bool> FailFirst = new();
    public static readonly ConcurrentDictionary<string, DateTimeOffset> SeenDue = new();
    public static readonly ConcurrentDictionary<string, DateTimeOffset> RingTimes = new();

    // Set by the specification: reads a reminder's next due time from whichever database the backend uses
    public static Func<string, string, Task<DateTimeOffset?>> ReadDue = (_, _) => Task.FromResult<DateTimeOffset?>(null);

    public static void Reset()
    {
        Heartbeats.Clear();
        HoldHeartbeatsAt.Clear();
        Rings.Clear();
        Attempts.Clear();
        FailFirst.Clear();
        SeenDue.Clear();
        RingTimes.Clear();
    }

    public string Id { get; set; } = null!;
    public int Beats { get; set; }

    public static AlarmActor Start(StartAlarm command) => new() { Id = command.Id };

    public void Handle(Heartbeat beat)
    {
        // Stop counting past the expected number, so a test can see a burst that should not happen
        if (HoldHeartbeatsAt.TryGetValue(Id, out var cap) && Heartbeats.GetValueOrDefault(Id) >= cap)
        {
            Heartbeats.AddOrUpdate(Id, 1, (_, n) => n + 1);
            return;
        }

        Beats++;
        Heartbeats.AddOrUpdate(Id, 1, (_, n) => n + 1);
    }

    public void Handle(SetAlarm command)
    {
        ScheduleReminder(command.Name, new Ring { Name = command.Name },
            DateTimeOffset.UtcNow.AddMilliseconds(command.DelayMilliseconds));
    }

    public void Handle(CancelAlarm command)
    {
        CancelReminder(command.Name);
    }

    public async Task Handle(Ring ring)
    {
        var key = Id + "/" + ring.Name;
        var attempt = Attempts.AddOrUpdate(key, 1, (_, n) => n + 1);

        if (FailFirst.ContainsKey(key))
        {
            if (attempt == 1) throw new InvalidOperationException("The first ring fails");
            SeenDue[key] = (await ReadDue(Id, ring.Name))!.Value;
        }

        Rings.AddOrUpdate(key, 1, (_, n) => n + 1);
        RingTimes[key] = DateTimeOffset.UtcNow;
    }

    public void Handle(FinishAlarm command)
    {
        MarkCompleted();
    }
}

public record StartAlarm(string Id);

public record SetAlarm(string Id, string Name, int DelayMilliseconds);

public record CancelAlarm(string Id, string Name);

public record FinishAlarm(string Id);

// No actor id member: a reminder's message is for the actor whose reminder it is
public class Heartbeat;

public class Ring
{
    public string Name { get; set; } = null!;
}

// The backends this specification runs on
public class actor_reminders_6257_on_postgresql : actor_reminders_6257<PostgresqlActors>;

public class actor_reminders_6257_on_sqlserver : actor_reminders_6257<SqlServerActors>;
