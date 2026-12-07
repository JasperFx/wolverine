using System.Collections.Concurrent;
using System.Runtime.CompilerServices;
using IntegrationTests;
using JasperFx.Core;
using JasperFx.Resources;
using Microsoft.Extensions.Hosting;
using Npgsql;
using Shouldly;
using Wolverine;
using Wolverine.Actors;
using Wolverine.Attributes;
using Wolverine.ErrorHandling;
using Wolverine.Postgresql;
using Wolverine.RDBMS;
using Wolverine.Runtime;
using Wolverine.Tracking;
using Xunit;

namespace PostgresqlTests.Actors;

// GH-6255. Actors on a global partitioned topology of PostgreSQL queues: the slot owned by whichever node listens to
// it, a mailbox per actor on the slot's companion local queue, the copy kept in memory between messages, eviction
// after any failure and the version check as the fence against a stale copy
[Collection("actors")]
public class actor_slots_and_mailboxes_6255 : IAsyncLifetime
{
    internal const string Schema = "actors_6255";

    private IHost _host = null!;

    public async ValueTask InitializeAsync()
    {
        CounterActor.Reset();

        _host = await Host.CreateDefaultBuilder()
            .UseWolverine(opts =>
            {
                opts.Durability.Mode = DurabilityMode.Solo;
                opts.Discovery.DisableConventionalDiscovery().IncludeType<CounterActor>();

                opts.PersistMessagesWithPostgresql(Servers.PostgresConnectionString, Schema)
                    .EnableMessageTransport(x => x.TransportSchemaName($"{Schema}_queues").AutoProvision().AutoPurgeOnStartup());
                opts.AddSagaType<CounterActor>();

                opts.OnException<CounterBoomException>().RetryOnce();

                opts.UseActors(actors =>
                {
                    // One slot, so every actor in these tests shares it
                    actors.GlobalPartitioned(t => ActorSlots.Use(opts, t, Schema, "counters", 1));
                    actors.MaxConcurrentActorsPerSlot = 10;
                });
            }).StartAsync();

        await _host.ResetResourceState();
    }

    public async ValueTask DisposeAsync()
    {
        CounterActor.Release();
        await _host.StopAsync();
        _host.Dispose();
    }

    private WolverineRuntime theRuntime => _host.GetRuntime();

    private ActorSlot theSlot => theRuntime.Actors!.AllSlots().Single();

    private Task<ITrackedSession> sendAsync(object message)
    {
        return _host.TrackActivity().IncludeExternalTransports().Timeout(30.Seconds())
            .SendMessageAndWaitAsync(message);
    }

    [Fact]
    public async Task an_actor_message_is_stamped_with_the_actor_id_and_placed_by_it()
    {
        var id = Guid.NewGuid();
        var session = await sendAsync(new StartCounter(id));

        var envelope = session.Sent.SingleEnvelope<StartCounter>();
        envelope.ActorId.ShouldBe($"actor://counter/{id}");
        envelope.GroupId.ShouldBe($"actor://counter/{id}");
    }

    [Fact]
    public async Task the_actor_is_kept_in_memory_between_messages()
    {
        var id = Guid.NewGuid();
        await sendAsync(new StartCounter(id));

        for (var i = 1; i <= 5; i++)
        {
            await sendAsync(new Increment(id, i));
        }

        // Every message after the first ran against the very same object, so none of them loaded it from storage
        CounterActor.InstancesHandling[id].Distinct().Count().ShouldBe(1);
        CounterActor.Counts[id].ShouldBe(5);

        theSlot.TryFind($"actor://counter/{id}", out var activation).ShouldBeTrue();
        activation.IsLoaded.ShouldBeTrue();

        // And the state was saved on every message
        (await readCountAsync(id)).ShouldBe(5);
    }

    [Fact]
    public async Task an_actors_messages_are_processed_strictly_in_order()
    {
        var id = Guid.NewGuid();
        await sendAsync(new StartCounter(id));

        await _host.TrackActivity().IncludeExternalTransports().Timeout(60.Seconds()).ExecuteAndWaitAsync((Func<IMessageContext, Task>)(async c =>
        {
            for (var i = 1; i <= 40; i++)
            {
                await c.SendAsync(new Increment(id, i));
            }
        }));

        CounterActor.Seen[id].ShouldBe(Enumerable.Range(1, 40).ToList());
    }

    [Fact]
    public async Task a_slow_actor_does_not_hold_up_another_actor_in_the_same_slot()
    {
        var slow = Guid.NewGuid();
        var fast = Guid.NewGuid();
        await sendAsync(new StartCounter(slow));
        await sendAsync(new StartCounter(fast));

        CounterActor.Hold();

        // The slow actor's handler blocks until it is released
        await _host.MessageBus().SendAsync(new SlowIncrement(slow));
        await CounterActor.Holding.Task.WaitAsync(30.Seconds(), TestContext.Current.CancellationToken);

        // Same slot, different actor: runs right away
        await sendAsync(new Increment(fast, 1));
        CounterActor.Counts[fast].ShouldBe(1);
        CounterActor.Counts.TryGetValue(slow, out var slowCount).ShouldBeTrue();
        slowCount.ShouldBe(0);

        CounterActor.Release();
        await Poll.UntilAsync(() => CounterActor.Counts[slow] == 1);
    }

    [Fact]
    public async Task an_explicit_group_id_that_disagrees_is_refused()
    {
        var id = Guid.NewGuid();
        await Should.ThrowAsync<InvalidActorException>(async () =>
            await _host.MessageBus().SendAsync(new Increment(id, 1), new DeliveryOptions { GroupId = "something-else" }));
    }

    [Fact]
    public async Task a_matching_explicit_group_id_is_fine()
    {
        var id = Guid.NewGuid();
        await sendAsync(new StartCounter(id));
        await _host.TrackActivity().IncludeExternalTransports().Timeout(30.Seconds())
            .ExecuteAndWaitAsync(c => c.SendAsync(new Increment(id, 1), new DeliveryOptions { GroupId = $"actor://counter/{id}" }).AsTask());

        CounterActor.Counts[id].ShouldBe(1);
    }

    [Fact]
    public async Task a_failed_message_evicts_the_actor_and_the_retry_sees_the_stored_state()
    {
        var id = Guid.NewGuid();
        await sendAsync(new StartCounter(id));
        await sendAsync(new Increment(id, 1));
        var before = CounterActor.InstancesHandling[id].Last();

        // Changes the copy in memory by 100, then throws the first time. RetryOnce runs it again
        await sendAsync(new ExplodeOnce(id));

        // The retry did not see the +100 the failed attempt left on the old copy: it loaded the actor from storage
        CounterActor.Counts[id].ShouldBe(2);
        (await readCountAsync(id)).ShouldBe(2);
        CounterActor.InstancesHandling[id].Last().ShouldNotBe(before);
    }

    [Fact]
    public async Task a_stale_copy_is_fenced_by_the_version_check_and_reloaded()
    {
        var id = Guid.NewGuid();
        await sendAsync(new StartCounter(id));
        await sendAsync(new Increment(id, 1));

        // A writer outside the actor's mailbox: InvokeAsync runs inline, loads the actor from storage and saves it,
        // which leaves the copy in the slot's memory one version behind
        await _host.MessageBus().InvokeAsync(new Increment(id, 2), TestContext.Current.CancellationToken);
        (await readCountAsync(id)).ShouldBe(2);

        // The stale copy fails the version check, is evicted, and the one immediate retry loads the stored actor
        await sendAsync(new Increment(id, 3));

        (await readCountAsync(id)).ShouldBe(3);
        CounterActor.Counts[id].ShouldBe(3);
    }

    [Fact]
    public async Task stopping_the_slot_drops_its_actors_and_the_next_owner_loads_them_again()
    {
        var id = Guid.NewGuid();
        await sendAsync(new StartCounter(id));
        await sendAsync(new Increment(id, 1));
        var before = CounterActor.InstancesHandling[id].Last();

        // What an exclusive listener agent does when the slot moves to another node: stop and drain the slot's listener
        await theRuntime.Endpoints.StopListenerAsync(theSlot.External, CancellationToken.None);
        theSlot.IsOwned.ShouldBeFalse();
        theSlot.Activations.ShouldBeEmpty();

        await theRuntime.Endpoints.StartListenerAsync(theSlot.External, CancellationToken.None);
        theSlot.IsOwned.ShouldBeTrue();
        await sendAsync(new Increment(id, 2));

        CounterActor.Counts[id].ShouldBe(2);
        CounterActor.InstancesHandling[id].Last().ShouldNotBe(before);
    }

    [Fact]
    public async Task a_message_an_actor_sends_itself_never_leaves_the_node_that_owns_its_slot()
    {
        var id = Guid.NewGuid();
        await sendAsync(new StartCounter(id));

        // 25 steps, each sent by the actor to itself. Through the slot's PostgreSQL queue every step would wait for the
        // queue's next poll (#6268). Global partitioning's local shortcut hands each one to the slot's companion queue
        var stopwatch = System.Diagnostics.Stopwatch.StartNew();
        var session = await _host.TrackActivity().IncludeExternalTransports().Timeout(20.Seconds())
            .SendMessageAndWaitAsync(new CountTo(id, 25));
        stopwatch.Stop();

        CounterActor.Counts[id].ShouldBe(25);
        stopwatch.Elapsed.ShouldBeLessThan(10.Seconds());

        var steps = session.Sent.Envelopes().Where(x => x.Message is CountTo).ToArray();
        steps.Length.ShouldBe(25);
        foreach (var step in steps)
        {
            step.ActorId.ShouldBe($"actor://counter/{id}");
        }

        // Every step the actor sent itself went straight to the companion queue, none to the slot's PostgreSQL queue
        steps.Skip(1).ShouldAllBe(x => x.Destination == theSlot.Companion.Uri);
    }

    private static async Task<int> readCountAsync(Guid id)
    {
        await using var conn = new NpgsqlConnection(Servers.PostgresConnectionString);
        await conn.OpenAsync();
        await using var cmd = conn.CreateCommand();
        cmd.CommandText = $"select body ->> 'Count' from {Schema}.counteractor_saga where id = @id";
        cmd.Parameters.AddWithValue("id", id);
        var raw = await cmd.ExecuteScalarAsync();
        return int.Parse((string)raw!);
    }
}

// Ignored by conventional discovery so the other hosts in this assembly, which do not use actors, start
[WolverineIgnore]
[Actor("counter")]
public class CounterActor : Actor
{
    public static readonly ConcurrentDictionary<Guid, int> Counts = new();
    public static readonly ConcurrentDictionary<Guid, List<int>> Seen = new();
    public static readonly ConcurrentDictionary<Guid, List<int>> InstancesHandling = new();
    public static readonly ConcurrentDictionary<Guid, bool> Exploded = new();
    public static readonly ConcurrentDictionary<Guid, int> SlowRuns = new();

    private static TaskCompletionSource _gate = completed();
    public static TaskCompletionSource Holding = new();

    private static TaskCompletionSource completed()
    {
        var source = new TaskCompletionSource(TaskCreationOptions.RunContinuationsAsynchronously);
        source.SetResult();
        return source;
    }

    public static void Reset()
    {
        Counts.Clear();
        Seen.Clear();
        InstancesHandling.Clear();
        Exploded.Clear();
        SlowRuns.Clear();
        _gate = completed();
    }

    public static void Hold()
    {
        _gate = new TaskCompletionSource(TaskCreationOptions.RunContinuationsAsynchronously);
        Holding = new TaskCompletionSource(TaskCreationOptions.RunContinuationsAsynchronously);
    }

    public static void Release() => _gate.TrySetResult();

    public Guid Id { get; set; }
    public int Count { get; set; }

    public static CounterActor Start(StartCounter command)
    {
        Counts[command.Id] = 0;
        return new CounterActor { Id = command.Id };
    }

    private void record(int? number = null)
    {
        Counts[Id] = Count;
        InstancesHandling.GetOrAdd(Id, _ => new List<int>()).Add(RuntimeHelpers.GetHashCode(this));
        if (number.HasValue) Seen.GetOrAdd(Id, _ => new List<int>()).Add(number.Value);
    }

    public void Handle(Increment command)
    {
        Count++;
        record(command.Number);
    }

    public async Task Handle(SlowIncrement command)
    {
        Holding.TrySetResult();
        await _gate.Task;
        SlowRuns.AddOrUpdate(Id, 1, (_, n) => n + 1);
        Count++;
        record();
    }

    public CountTo? Handle(CountTo command)
    {
        Count++;
        record();
        return Count < command.Target ? command : null;
    }

    public void Handle(ExplodeOnce command)
    {
        Count += 100;
        if (Exploded.TryAdd(Id, true)) throw new CounterBoomException();

        Count -= 100;
        Count++;
        record();
    }
}

public record StartCounter(Guid Id);

public record Increment(Guid Id, int Number);

public record SlowIncrement(Guid Id);

public record ExplodeOnce(Guid Id);

public record CountTo(Guid Id, int Target);

public class CounterBoomException : Exception;

internal static class Poll
{
    public static async Task UntilAsync(Func<bool> condition, TimeSpan? timeout = null)
    {
        var deadline = DateTimeOffset.UtcNow.Add(timeout ?? 30.Seconds());
        while (!condition())
        {
            if (DateTimeOffset.UtcNow > deadline) throw new TimeoutException("The condition was never met");
            await Task.Delay(50);
        }
    }

    public static async Task UntilAsync(Func<Task<bool>> condition, TimeSpan? timeout = null)
    {
        var deadline = DateTimeOffset.UtcNow.Add(timeout ?? 30.Seconds());
        while (!await condition())
        {
            if (DateTimeOffset.UtcNow > deadline) throw new TimeoutException("The condition was never met");
            await Task.Delay(100);
        }
    }
}
