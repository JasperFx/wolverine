using System.Collections.Concurrent;
using Bobcat;
using IntegrationTests;
using JasperFx.Core;
using Microsoft.Extensions.DependencyInjection;
using Microsoft.Extensions.Diagnostics.HealthChecks;
using Microsoft.Extensions.Hosting;
using Npgsql;
using Shouldly;
using Wolverine;
using Wolverine.ComplianceTests.ExclusiveListeners;
using Wolverine.Postgresql;
using Wolverine.Postgresql.Transport;
using Wolverine.Runtime;
using Wolverine.Tracking;
using Wolverine.Transports;

namespace PostgresqlTests.Transport;

/// <summary>
/// GH-6331. An exclusive listener on a PostgreSQL queue, with
/// <see cref="DurabilitySettings.FenceExclusiveDatabaseQueueListeners"/> on, only polls while it holds the queue's
/// advisory lock, and it polls through the session that holds it.
/// </summary>
[Collection("Postgresql")]
public class exclusive_queue_fence_6331 : IAsyncLifetime
{
    private const string Schema = "fence6331";
    private const string QueueName = "fenced6331";

    private readonly List<IHost> _hosts = new();

    public async ValueTask InitializeAsync()
    {
        FencedStepHandler.Reset();

        // Nothing is running yet, so dropping both schemas is the cheapest way to an empty cluster: no node rows
        // from an earlier run, no queue backlog
        await using var conn = new NpgsqlConnection(Servers.PostgresConnectionString);
        await conn.OpenAsync();
        await using var drop = conn.CreateCommand();
        drop.CommandText = $"drop schema if exists {Schema}_queues cascade; drop schema if exists {Schema} cascade;";
        await drop.ExecuteNonQueryAsync();
    }

    public async ValueTask DisposeAsync()
    {
        foreach (var host in _hosts)
        {
            host.GetRuntime().Agents.DisableHealthChecks();
        }

        foreach (var host in _hosts.ToArray())
        {
            try
            {
                await host.StopAsync();
            }
            catch (Exception)
            {
                // A host left hung by a test is torn down the hard way
            }

            host.Dispose();
        }

        _hosts.Clear();
        FencedStepHandler.Reset();
    }

    private async Task<IHost> startHostAsync(string name, DurabilityMode mode, bool listens, bool fence = true,
        SingleNodeInboxRecoveryLog? recoveryLog = null)
    {
        var host = await Host.CreateDefaultBuilder()
            .ConfigureLogging(logging => recoveryLog?.AddTo(logging))
            .UseWolverine(opts =>
            {
                opts.Durability.Mode = mode;
                opts.Durability.FenceExclusiveDatabaseQueueListeners = fence;

                // Tight so the cluster reacts within seconds rather than the production defaults of 10-30s
                opts.Durability.CheckAssignmentPeriod = 1.Seconds();
                opts.Durability.HealthCheckPollingTime = 1.Seconds();
                opts.Durability.FirstHealthCheckExecution = 1.Seconds();
                opts.Durability.NodeReassignmentPollingTime = 1.Seconds();
                opts.Durability.StaleNodeTimeout = 3.Seconds();
                opts.Durability.ScheduledJobFirstExecution = 100.Milliseconds();
                opts.Durability.ScheduledJobPollingTime = 250.Milliseconds();

                // GH-6805. The hung owner never heartbeats again in these tests, so to the cluster it stays a dead
                // node while it resumes and works through what it pops. Every few seconds the orphan sweep released
                // the inbox rows it had just popped, and its own inbox recovery claimed them and queued each message
                // a second time: every step handled twice by the owner, under load. That is the general
                // "a node declared dead keeps working" case, not the queue fence, so the sweep stays out of the way
                // here. The GH-6805 test, which watches inbox recovery, runs it as usual (faster than the default even)
                // and checks that the owner leaves what it still has in flight alone.
                opts.Durability.OrphanedMessageSweepPollingTime = recoveryLog == null ? 1.Hours() : 1.Seconds();

                opts.UsePostgresqlPersistenceAndTransport(Servers.PostgresConnectionString, Schema,
                        transportSchema: $"{Schema}_queues")
                    .AutoProvision();

                opts.Services.AddSingleton(new FencedNode(name));

                opts.PublishMessage<FencedStep>().ToPostgresqlQueue(QueueName);

                if (listens)
                {
                    opts.Discovery.DisableConventionalDiscovery().IncludeType(typeof(FencedStepHandler));
                    opts.ListenToPostgresqlQueue(QueueName)
                        .PollingInterval(100.Milliseconds())
                        .ListenWithStrictOrdering()
                        .UseDurableInbox();
                }
                else
                {
                    opts.Discovery.DisableConventionalDiscovery();
                }
            }).StartAsync();

        _hosts.Add(host);
        return host;
    }

    private static Uri queueUri(IHost host)
    {
        return host.GetRuntime().Options.Transports.GetOrCreate<PostgresqlTransport>().Queues[QueueName].Uri;
    }

    private static ListeningAgent? listeningAgentOf(IHost host)
    {
        return host.GetRuntime().Endpoints.FindListeningAgent(queueUri(host)) as ListeningAgent;
    }

    private static PostgresqlQueueListener? listenerOf(IHost host)
    {
        return listeningAgentOf(host)?.Listener as PostgresqlQueueListener;
    }

    private static ListenerFenceStatus fenceOf(IHost host)
    {
        return listenerOf(host)?.FenceStatus ?? ListenerFenceStatus.NotFenced;
    }

    private static bool isAccepting(IHost host)
    {
        return listeningAgentOf(host) is { Status: ListeningStatus.Accepting };
    }

    private static async Task waitForAsync(Func<bool> condition, TimeSpan timeout, Func<string> describe)
    {
        var deadline = DateTimeOffset.UtcNow.Add(timeout);
        while (DateTimeOffset.UtcNow < deadline)
        {
            if (condition()) return;
            await Task.Delay(100.Milliseconds());
        }

        condition().ShouldBeTrue(describe());
    }

    private static async Task sendStepsAsync(IHost sender, int from, int count)
    {
        var bus = sender.MessageBus();
        for (var i = from; i < from + count; i++)
        {
            await bus.PublishAsync(new FencedStep(i));
        }
    }

    /// <summary>
    /// Freeze the next poll of a listener inside its fence: it holds the lock and its connection, and does
    /// nothing. Returns once the listener is frozen; completing the returned source lets the poll go on.
    /// </summary>
    private static async Task<TaskCompletionSource> freezeNextPollAsync(PostgresqlQueueListener listener)
    {
        var frozen = new TaskCompletionSource(TaskCreationOptions.RunContinuationsAsynchronously);
        var resume = new TaskCompletionSource(TaskCreationOptions.RunContinuationsAsynchronously);

        listener.BeforePollForTesting = async _ =>
        {
            listener.BeforePollForTesting = null;
            frozen.TrySetResult();

            // Deliberately not the poll's token: a hung node does not notice being told to stop
            await resume.Task;
        };

        await frozen.Task.WaitAsync(10.Seconds());
        return resume;
    }

    [Fact]
    public async Task fencing_is_off_by_default()
    {
        var host = await startHostAsync("solo", DurabilityMode.Solo, listens: true, fence: false);
        await waitForAsync(() => isAccepting(host), 10.Seconds(), () => "the listener never started");

        listenerOf(host).ShouldNotBeNull().Fence.ShouldBeNull();
        fenceOf(host).ShouldBe(ListenerFenceStatus.NotFenced);
    }

    [Fact]
    public async Task killing_the_lock_connection_stops_the_listener_until_it_gets_the_lock_back()
    {
        var host = await startHostAsync("solo", DurabilityMode.Solo, listens: true);
        await waitForAsync(() => fenceOf(host) == ListenerFenceStatus.Held, 10.Seconds(),
            () => $"the listener never acquired its lock, it is {fenceOf(host)}");

        var listener = listenerOf(host)!;
        var fence = listener.Fence.ShouldNotBeNull();

        // Hold the listener inside a poll, so it has the lock's connection in hand and is about to pop through it
        var resume = await freezeNextPollAsync(listener);

        // Not pooled: closing a pooled connection keeps its session, and the session keeps the advisory lock
        var unpooled = new NpgsqlConnectionStringBuilder(Servers.PostgresConnectionString) { Pooling = false };
        await using var operatorConnection = new NpgsqlConnection(unpooled.ConnectionString);
        await operatorConnection.OpenAsync(TestContext.Current.CancellationToken);

        // Kill the session that holds the lock, and take the lock in its place before the listener can notice.
        // pg_terminate_backend with a timeout waits for the backend to exit, so its lock is gone by the time the
        // second statement asks for it.
        await using (var kill = operatorConnection.CreateCommand())
        {
            kill.CommandText = "select pg_terminate_backend(@pid, 5000)";
            kill.Parameters.AddWithValue("pid", fence.Connection!.ProcessID);
            (await kill.ExecuteScalarAsync(TestContext.Current.CancellationToken)).ShouldBe(true);
        }

        await using (var takeOver = operatorConnection.CreateCommand())
        {
            takeOver.CommandText = "select pg_try_advisory_lock(@key)";
            takeOver.Parameters.AddWithValue("key", fence.LockKey);
            (await takeOver.ExecuteScalarAsync(TestContext.Current.CancellationToken)).ShouldBe(true);
        }

        // The frozen poll goes on, through a session that no longer exists
        resume.SetResult();

        await waitForAsync(() => fenceOf(host) == ListenerFenceStatus.Lost, 10.Seconds(),
            () => $"the listener did not notice it lost its lock, it is {fenceOf(host)}");

        var health = listeningAgentOf(host)!.FenceHealth(QueueName);
        health.ShouldNotBeNull().Status.ShouldBe(HealthStatus.Unhealthy);

        // Another session holds the lock, so nothing is polled, however long the listener waits
        await sendStepsAsync(host, 1, 5);
        (await SpecAssert.ContinuallyAsync(() => FencedStepHandler.Handled.IsEmpty && fenceOf(host) == ListenerFenceStatus.Lost,
                1500.Milliseconds(), cancellation: TestContext.Current.CancellationToken))
            .ShouldBeTrue("nothing is handled, and the fence stays Lost, for 1500.Milliseconds()");
        (await host.GetRuntime().Options.Transports.GetOrCreate<PostgresqlTransport>().Queues[QueueName]
            .CountAsync()).ShouldBe(5);

        // Let go of the lock: the listener takes it back and works through the backlog, in order
        await operatorConnection.CloseAsync();

        await waitForAsync(() => FencedStepHandler.Handled.Count == 5, 15.Seconds(),
            () => $"handled {FencedStepHandler.Handled.Count} of 5, fence is {fenceOf(host)}");

        fenceOf(host).ShouldBe(ListenerFenceStatus.Held);
        FencedStepHandler.Handled.Select(x => x.Sequence).ShouldBe(new[] { 1, 2, 3, 4, 5 });
    }

    [Fact]
    public async Task a_hung_owner_that_resumes_after_the_listener_was_reassigned_is_the_only_one_polling()
    {
        // The leader never listens to the fenced queue, so hanging the owner cannot take leadership with it
        var leader = await startHostAsync("leader", DurabilityMode.Balanced, listens: false);
        await waitForAsync(() => leader.GetRuntime().IsLeader(), 15.Seconds(), () => "no leader");

        var first = await startHostAsync("first", DurabilityMode.Balanced, listens: true);
        await waitForAsync(() => isAccepting(first) && fenceOf(first) == ListenerFenceStatus.Held, 20.Seconds(),
            () => $"the first node never owned the listener, fence is {fenceOf(first)}");

        var second = await startHostAsync("second", DurabilityMode.Balanced, listens: true);

        // Whichever node the leader settles on is the owner. Give it a few assignment cycles to move if it will.
        await Task.Delay(3.Seconds(), TestContext.Current.CancellationToken);
        IHost[] listeners = [first, second];
        await waitForAsync(() => listeners.Count(isAccepting) == 1, 20.Seconds(),
            () => $"first accepting={isAccepting(first)}, second accepting={isAccepting(second)}");

        var owner = listeners.Single(isAccepting);
        var spare = listeners.Single(x => x != owner);
        var ownerName = owner.Services.GetRequiredService<FencedNode>().Name;
        await waitForAsync(() => fenceOf(owner) == ListenerFenceStatus.Held, 10.Seconds(),
            () => $"the owner does not hold the lock, it is {fenceOf(owner)}");

        // Hang the owner: its poll stops in the middle, holding the lock, and its heartbeat stops, so the leader
        // decides it is gone. The node and its connection are still alive, as in a long GC or a paused VM.
        var resume = await freezeNextPollAsync(listenerOf(owner)!);
        owner.GetRuntime().Agents.DisableHealthChecks();

        // The leader reassigns the listener. The new owner starts it, and cannot get the lock.
        await waitForAsync(() => isAccepting(spare) && fenceOf(spare) == ListenerFenceStatus.Waiting, 30.Seconds(),
            () => $"the listener was not reassigned: spare accepting={isAccepting(spare)}, spare fence={fenceOf(spare)}");

        var spareHealth = listeningAgentOf(spare)!.FenceHealth(QueueName);
        spareHealth.ShouldNotBeNull().Status.ShouldBe(HealthStatus.Degraded);

        // GH-6945: on PostgreSQL the waiting node's health names the node whose session holds the lock. Read now,
        // while the owner is hung, and checked once it resumes, so a failure does not leave the owner frozen
        var ownerNumber = owner.GetRuntime().Options.Durability.AssignedNodeNumber;

        // The spare starts out Waiting before its first attempt at the lock, so this reads the health once that
        // attempt has failed
        for (var i = 0; i < 100 && spareHealth?.Description?.Contains("another session holds") != true; i++)
        {
            await Task.Delay(100.Milliseconds(), TestContext.Current.CancellationToken);
            spareHealth = listeningAgentOf(spare)!.FenceHealth(QueueName);
        }

        var describedWhileHung = spareHealth?.Description;
        var holderInTheHealthData = spareHealth?.Data["holder"].ToString();
        var holderWhileHung = listenerOf(spare)!.FenceHolder;

        // Work arrives while the owner is hung. Without the fence the new owner would take it now.
        await sendStepsAsync(leader, 1, 10);
        (await SpecAssert.ContinuallyAsync(() => FencedStepHandler.Handled.IsEmpty && fenceOf(spare) == ListenerFenceStatus.Waiting,
                2.Seconds(), cancellation: TestContext.Current.CancellationToken))
            .ShouldBeTrue("nothing is handled, and the new owner's fence stays Waiting, for 2.Seconds()");

        // The hung node resumes, still holding the lock, and is the only one that polls
        resume.SetResult();

        describedWhileHung.ShouldNotBeNull().ShouldContain($"'wolverine node {ownerNumber}");
        holderInTheHealthData.ShouldNotBeNull().ShouldContain($"wolverine node {ownerNumber}");
        holderWhileHung.ShouldNotBeNull().ShouldContain($"wolverine node {ownerNumber}");

        await waitForAsync(() => FencedStepHandler.Handled.Count >= 10, 20.Seconds(),
            () => $"handled {FencedStepHandler.Handled.Count} of 10");

        // A moment longer for any second reader to show itself
        (await SpecAssert.ContinuallyAsync("FencedStepHandler.Handled.Count", () => FencedStepHandler.Handled.Count, 10,
                1.Seconds(), cancellation: TestContext.Current.CancellationToken))
            .ShouldBeTrue($"owner {ownerName}; handled: {string.Join(", ", FencedStepHandler.Handled.Select(x => $"{x.Node}#{x.Sequence}"))}");
        FencedStepHandler.Handled.ShouldAllBe(x => x.Node == ownerName);
        FencedStepHandler.Handled.Select(x => x.Sequence).ShouldBe(Enumerable.Range(1, 10));
        fenceOf(spare).ShouldBe(ListenerFenceStatus.Waiting);

        // Once the stale node lets go, the node the leader chose takes over, and nothing runs twice
        _hosts.Remove(owner);
        await owner.StopAsync(TestContext.Current.CancellationToken);
        owner.Dispose();

        await waitForAsync(() => fenceOf(spare) == ListenerFenceStatus.Held, 20.Seconds(),
            () => $"the new owner never got the lock, it is {fenceOf(spare)}");

        await sendStepsAsync(leader, 11, 5);
        await waitForAsync(() => FencedStepHandler.Handled.Count >= 15, 20.Seconds(),
            () => $"handled {FencedStepHandler.Handled.Count} of 15");

        (await SpecAssert.ContinuallyAsync("FencedStepHandler.Handled.Count", () => FencedStepHandler.Handled.Count, 15,
                1.Seconds(), cancellation: TestContext.Current.CancellationToken))
            .ShouldBeTrue("FencedStepHandler.Handled.Count stays 15 for 1.Seconds()");
        FencedStepHandler.Handled.Select(x => x.Sequence).ShouldBe(Enumerable.Range(1, 15));
        FencedStepHandler.Handled.Skip(10).ShouldAllBe(x => x.Node != ownerName);
    }

    [Fact]
    public async Task a_hung_owner_taken_for_dead_does_not_handle_what_it_still_has_in_flight_twice_6805()
    {
        // GH-6805. The orphan sweep runs as usual here, every second. The owner is declared dead while it keeps
        // working, so the sweep hands its popped inbox rows back to any node while they are still queued or running
        // on it, and its own inbox recovery claims them back.
        var recoveryLog = new SingleNodeInboxRecoveryLog();

        var leader = await startHostAsync("leader", DurabilityMode.Balanced, listens: false, recoveryLog: recoveryLog);
        await waitForAsync(() => leader.GetRuntime().IsLeader(), 15.Seconds(), () => "no leader");

        var first = await startHostAsync("first", DurabilityMode.Balanced, listens: true, recoveryLog: recoveryLog);
        await waitForAsync(() => isAccepting(first) && fenceOf(first) == ListenerFenceStatus.Held, 20.Seconds(),
            () => $"the first node never owned the listener, fence is {fenceOf(first)}");

        var second = await startHostAsync("second", DurabilityMode.Balanced, listens: true, recoveryLog: recoveryLog);

        await Task.Delay(3.Seconds(), TestContext.Current.CancellationToken);
        IHost[] listeners = [first, second];
        await waitForAsync(() => listeners.Count(isAccepting) == 1, 20.Seconds(),
            () => $"first accepting={isAccepting(first)}, second accepting={isAccepting(second)}");

        var owner = listeners.Single(isAccepting);
        var spare = listeners.Single(x => x != owner);
        var ownerName = owner.Services.GetRequiredService<FencedNode>().Name;
        await waitForAsync(() => fenceOf(owner) == ListenerFenceStatus.Held, 10.Seconds(),
            () => $"the owner does not hold the lock, it is {fenceOf(owner)}");

        // Hang the owner, as above, until the leader has handed the listener to the spare
        var resume = await freezeNextPollAsync(listenerOf(owner)!);
        owner.GetRuntime().Agents.DisableHealthChecks();
        await waitForAsync(() => isAccepting(spare) && fenceOf(spare) == ListenerFenceStatus.Waiting, 30.Seconds(),
            () => $"the listener was not reassigned: spare accepting={isAccepting(spare)}, spare fence={fenceOf(spare)}");

        // Every step waits before it is handled, so whatever the owner pops stays in flight there
        FencedStepHandler.Gate = new TaskCompletionSource(TaskCreationOptions.RunContinuationsAsynchronously);
        await sendStepsAsync(leader, 1, 10);

        resume.SetResult();
        await FencedStepHandler.Entered.Task.WaitAsync(20.Seconds(), TestContext.Current.CancellationToken);

        // The sweep hands the owner's rows back, and the owner's recovery goes over them while all ten are still in
        // flight there. It used to queue each one a second time (Recovered); now it leaves them to the copies it has
        // (Skipped)
        await waitForAsync(() => recoveryLog.Recovered + recoveryLog.Skipped >= 10, 30.Seconds(),
            () => $"the owner's inbox recovery never went over its swept rows: recovered {recoveryLog.Recovered}, skipped {recoveryLog.Skipped}");

        FencedStepHandler.Gate.SetResult();

        await waitForAsync(() => FencedStepHandler.Handled.Count >= 10, 20.Seconds(),
            () => $"handled {FencedStepHandler.Handled.Count} of 10");

        // Long enough for a second copy queued behind the first ten to run, and for another sweep and recovery
        await waitForAsync(() => listeningAgentOf(owner)!.QueueCount == 0, 20.Seconds(),
            () => "the owner never worked through its queue");

        (await SpecAssert.ContinuallyAsync("FencedStepHandler.Handled.Count", () => FencedStepHandler.Handled.Count, 10,
                2.Seconds(), cancellation: TestContext.Current.CancellationToken))
            .ShouldBeTrue($"owner {ownerName}; recovered {recoveryLog.Recovered}, skipped {recoveryLog.Skipped}; handled: {string.Join(", ", FencedStepHandler.Handled.Select(x => $"{x.Node}#{x.Sequence}"))}");
        FencedStepHandler.Handled.ShouldAllBe(x => x.Node == ownerName);
        FencedStepHandler.Handled.Select(x => x.Sequence).ShouldBe(Enumerable.Range(1, 10));
        recoveryLog.Recovered.ShouldBe(0);
    }
}

public record FencedStep(int Sequence);

public record FencedNode(string Name);

public static class FencedStepHandler
{
    public static readonly ConcurrentQueue<(string Node, int Sequence)> Handled = new();

    /// <summary>
    /// GH-6805. While set, every step waits for it before it is handled, so what a node has popped stays in flight
    /// </summary>
    public static TaskCompletionSource? Gate;

    /// <summary>
    /// Set once a step is waiting at <see cref="Gate" />
    /// </summary>
    public static TaskCompletionSource Entered = new(TaskCreationOptions.RunContinuationsAsynchronously);

    public static void Reset()
    {
        Handled.Clear();
        Gate?.TrySetResult();
        Gate = null;
        Entered = new TaskCompletionSource(TaskCreationOptions.RunContinuationsAsynchronously);
    }

    public static async Task Handle(FencedStep step, FencedNode node)
    {
        if (Gate is { } gate)
        {
            Entered.TrySetResult();
            await gate.Task;
        }

        Handled.Enqueue((node.Name, step.Sequence));
    }
}
