using System.Collections.Concurrent;
using IntegrationTests;
using JasperFx.Core;
using JasperFx.Resources;
using Microsoft.Extensions.DependencyInjection;
using Microsoft.Extensions.Hosting;
using Npgsql;
using Shouldly;
using Wolverine;
using Wolverine.Actors;
using Wolverine.Attributes;
using Wolverine.Postgresql;
using Wolverine.RDBMS;
using Wolverine.Runtime;
using Wolverine.Tracking;
using Xunit;

namespace PostgresqlTests.Actors;

// GH-6257. Durable actor reminders: declared on the actor type or scheduled by the actor, fired from memory into the
// actor's mailbox on the node that owns its slot, advanced in the same transaction as the actor's state
[Collection("actors")]
public class actor_reminders_6257 : IAsyncLifetime
{
    private const string Schema = "actors_6257";

    private IHost _host = null!;

    public async ValueTask InitializeAsync()
    {
        AlarmActor.Reset();

        _host = await Host.CreateDefaultBuilder()
            .UseWolverine(opts =>
            {
                opts.Durability.Mode = DurabilityMode.Solo;
                opts.Discovery.DisableConventionalDiscovery().IncludeType<AlarmActor>();

                opts.PersistMessagesWithPostgresql(Servers.PostgresConnectionString, Schema)
                    .EnableMessageTransport(x => x.TransportSchemaName($"{Schema}_queues").AutoProvision().AutoPurgeOnStartup());
                opts.AddSagaType<AlarmActor>();

                opts.UseActors(actors =>
                {
                    actors.GlobalPartitioned(t => ActorSlots.Use(opts, t, Schema, "alarms", 2));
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
        theRuntime.Actors!.TryResolve(identity, out var type, out _, out var tenant).ShouldBeTrue();
        return theRuntime.Actors.SlotFor(type, identity, tenant);
    }

    [Fact]
    public async Task a_recurring_reminder_declared_on_the_actor_fires_on_its_node()
    {
        var id = newId();
        await sendAsync(new StartAlarm(id));

        (await remindersOf(id)).Single().Name.ShouldBe("heartbeat");

        await Poll.UntilAsync(() => AlarmActor.Heartbeats.GetValueOrDefault(id) >= 2, 20.Seconds());

        // Advanced in the database along with the actor
        var reminder = (await remindersOf(id)).Single();
        reminder.NextDue.ShouldBeGreaterThan(DateTimeOffset.UtcNow.AddSeconds(-1));
        (await readBeatsAsync(id)).ShouldBeGreaterThanOrEqualTo(2);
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

        await Task.Delay(500, TestContext.Current.CancellationToken);
        AlarmActor.Rings[id + "/wake"].ShouldBe(1);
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
        await using (var conn = new NpgsqlConnection(Servers.PostgresConnectionString))
        {
            await conn.OpenAsync(TestContext.Current.CancellationToken);
            await using var cmd = conn.CreateCommand();
            cmd.CommandText =
                $"update {Schema}.wolverine_actor_reminders set next_due = now() - interval '10 minutes' where uri = @uri";
            cmd.Parameters.AddWithValue("uri", $"actor://alarm/{id}");
            (await cmd.ExecuteNonQueryAsync(TestContext.Current.CancellationToken)).ShouldBe(1);
        }

        var before = AlarmActor.Heartbeats[id];
        AlarmActor.HoldHeartbeatsAt[id] = before + 1;
        await theRuntime.Endpoints.StartListenerAsync(slot.External, CancellationToken.None);

        await Poll.UntilAsync(() => AlarmActor.Heartbeats[id] == before + 1, 20.Seconds());
        await Task.Delay(300, TestContext.Current.CancellationToken);

        // Once, not six hundred times, and the next one is after now
        AlarmActor.Heartbeats[id].ShouldBe(before + 1);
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
        await using var conn = new NpgsqlConnection(Servers.PostgresConnectionString);
        await conn.OpenAsync();
        await using var cmd = conn.CreateCommand();
        cmd.CommandText = $"select body ->> 'Beats' from {Schema}.alarmactor_saga where id = @id";
        cmd.Parameters.AddWithValue("id", id);
        return int.Parse((string)(await cmd.ExecuteScalarAsync())!);
    }

    internal static async Task<DateTimeOffset?> readDueAsync(string id, string name)
    {
        await using var conn = new NpgsqlConnection(Servers.PostgresConnectionString);
        await conn.OpenAsync();
        await using var cmd = conn.CreateCommand();
        cmd.CommandText = $"select next_due from {Schema}.wolverine_actor_reminders where uri = @uri and name = @name";
        cmd.Parameters.AddWithValue("uri", $"actor://alarm/{id}");
        cmd.Parameters.AddWithValue("name", name);
        return await cmd.ExecuteScalarAsync() as DateTime? is { } raw
            ? new DateTimeOffset(DateTime.SpecifyKind(raw, DateTimeKind.Utc))
            : null;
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
            SeenDue[key] = (await actor_reminders_6257.readDueAsync(Id, ring.Name))!.Value;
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
