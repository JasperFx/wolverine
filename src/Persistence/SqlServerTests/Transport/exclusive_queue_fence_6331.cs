using System.Collections.Concurrent;
using System.Data;
using Bobcat;
using IntegrationTests;
using JasperFx.Core;
using Microsoft.Data.SqlClient;
using Microsoft.Extensions.DependencyInjection;
using Microsoft.Extensions.Diagnostics.HealthChecks;
using Microsoft.Extensions.Hosting;
using Shouldly;
using Weasel.SqlServer;
using Wolverine;
using Wolverine.ComplianceTests.ExclusiveListeners;
using Wolverine.Runtime;
using Wolverine.SqlServer;
using Wolverine.SqlServer.Transport;
using Wolverine.Tracking;
using Wolverine.Transports;

namespace SqlServerTests.Transport;

/// <summary>
/// GH-6331. An exclusive listener on a SQL Server queue, with
/// <see cref="DurabilitySettings.FenceExclusiveDatabaseQueueListeners"/> on, only polls while it holds the queue's
/// session-owned application lock, and it polls through the session that holds it.
/// </summary>
[Collection("sqlserver")]
public class exclusive_queue_fence_6331 : IAsyncLifetime
{
    private const string Schema = "fence6331";
    private const string QueueSchema = "fence6331_queues";
    private const string QueueName = "fenced6331";

    private readonly List<IHost> _hosts = new();

    public async ValueTask InitializeAsync()
    {
        SqlFencedStepHandler.Reset();

        await using var conn = new SqlConnection(Servers.SqlServerConnectionString);
        await conn.OpenAsync();
        await conn.DropSchemaAsync(QueueSchema);
        await conn.DropSchemaAsync(Schema);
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
        SqlFencedStepHandler.Reset();
    }

    private async Task<IHost> startHostAsync(string name, DurabilityMode mode, bool listens,
        SingleNodeInboxRecoveryLog? recoveryLog = null)
    {
        var host = await Host.CreateDefaultBuilder()
            .ConfigureLogging(logging => recoveryLog?.AddTo(logging))
            .UseWolverine(opts =>
            {
                opts.Durability.Mode = mode;
                opts.Durability.FenceExclusiveDatabaseQueueListeners = true;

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

                opts.UseSqlServerPersistenceAndTransport(Servers.SqlServerConnectionString, Schema,
                        transportSchema: QueueSchema)
                    .AutoProvision();

                opts.Services.AddSingleton(new SqlFencedNode(name));

                opts.PublishMessage<SqlFencedStep>().ToSqlServerQueue(QueueName);

                if (listens)
                {
                    opts.Discovery.DisableConventionalDiscovery().IncludeType(typeof(SqlFencedStepHandler));
                    opts.ListenToSqlServerQueue(QueueName)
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

    private static SqlServerQueue queueOf(IHost host)
    {
        return host.GetRuntime().Options.Transports.OfType<SqlServerTransport>().Single().Queues[QueueName];
    }

    private static ListeningAgent? listeningAgentOf(IHost host)
    {
        return host.GetRuntime().Endpoints.FindListeningAgent(queueOf(host).Uri) as ListeningAgent;
    }

    private static SqlServerQueueListener? listenerOf(IHost host)
    {
        return listeningAgentOf(host)?.Listener as SqlServerQueueListener;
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
            await bus.PublishAsync(new SqlFencedStep(i));
        }
    }

    private static async Task<TaskCompletionSource> freezeNextPollAsync(SqlServerQueueListener listener)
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

    private static async Task<bool> tryTakeLockAsync(SqlConnection connection, string resource, int timeoutMilliseconds)
    {
        await using var cmd = connection.CreateCommand();
        cmd.CommandText = "sp_getapplock";
        cmd.CommandType = CommandType.StoredProcedure;
        cmd.Parameters.AddWithValue("@Resource", resource);
        cmd.Parameters.AddWithValue("@LockMode", "Exclusive");
        cmd.Parameters.AddWithValue("@LockOwner", "Session");
        cmd.Parameters.AddWithValue("@LockTimeout", timeoutMilliseconds);
        var result = cmd.Parameters.Add("@Result", SqlDbType.Int);
        result.Direction = ParameterDirection.ReturnValue;
        await cmd.ExecuteNonQueryAsync();
        return (int)result.Value >= 0;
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

        // Not pooled: closing a pooled connection keeps its session, and the session keeps the application lock
        var unpooled = new SqlConnectionStringBuilder(Servers.SqlServerConnectionString) { Pooling = false };
        await using var operatorConnection = new SqlConnection(unpooled.ConnectionString);
        await operatorConnection.OpenAsync(TestContext.Current.CancellationToken);

        await using (var kill = operatorConnection.CreateCommand())
        {
            kill.CommandText = $"KILL {fence.Connection!.ServerProcessId}";
            await kill.ExecuteNonQueryAsync(TestContext.Current.CancellationToken);
        }

        // Take the lock in the killed session's place, waiting out its cleanup
        (await tryTakeLockAsync(operatorConnection, fence.Resource, 10000)).ShouldBeTrue();

        // The frozen poll goes on, through a session that no longer exists
        resume.SetResult();

        await waitForAsync(() => fenceOf(host) == ListenerFenceStatus.Lost, 10.Seconds(),
            () => $"the listener did not notice it lost its lock, it is {fenceOf(host)}");

        var health = listeningAgentOf(host)!.FenceHealth(QueueName);
        health.ShouldNotBeNull().Status.ShouldBe(HealthStatus.Unhealthy);

        // Another session holds the lock, so nothing is polled, however long the listener waits
        await sendStepsAsync(host, 1, 5);
        (await SpecAssert.ContinuallyAsync(() => SqlFencedStepHandler.Handled.IsEmpty && fenceOf(host) == ListenerFenceStatus.Lost,
                1500.Milliseconds(), cancellation: TestContext.Current.CancellationToken))
            .ShouldBeTrue("nothing is handled, and the fence stays Lost, for 1500.Milliseconds()");
        (await queueOf(host).CountAsync()).ShouldBe(5);

        // Let go of the lock: the listener takes it back and works through the backlog, in order
        await operatorConnection.CloseAsync();

        await waitForAsync(() => SqlFencedStepHandler.Handled.Count == 5, 15.Seconds(),
            () => $"handled {SqlFencedStepHandler.Handled.Count} of 5, fence is {fenceOf(host)}");

        fenceOf(host).ShouldBe(ListenerFenceStatus.Held);
        SqlFencedStepHandler.Handled.Select(x => x.Sequence).ShouldBe(new[] { 1, 2, 3, 4, 5 });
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
        var ownerName = owner.Services.GetRequiredService<SqlFencedNode>().Name;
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

        // GH-6945: only PostgreSQL names the holder. SQL Server would need VIEW SERVER STATE to say who holds an applock
        // Checked once the owner resumes, so a failure does not leave it frozen. The spare starts out Waiting before its
        // first attempt at the lock, so this reads the health once that attempt has failed
        for (var i = 0; i < 100 && spareHealth?.Description?.Contains("another session holds") != true; i++)
        {
            await Task.Delay(100.Milliseconds(), TestContext.Current.CancellationToken);
            spareHealth = listeningAgentOf(spare)!.FenceHealth(QueueName);
        }

        var describedWhileHung = spareHealth?.Description;
        var holderInTheHealthData = spareHealth?.Data["holder"];

        // Work arrives while the owner is hung. Without the fence the new owner would take it now.
        await sendStepsAsync(leader, 1, 10);
        (await SpecAssert.ContinuallyAsync(() => SqlFencedStepHandler.Handled.IsEmpty && fenceOf(spare) == ListenerFenceStatus.Waiting,
                2.Seconds(), cancellation: TestContext.Current.CancellationToken))
            .ShouldBeTrue("nothing is handled, and the new owner's fence stays Waiting, for 2.Seconds()");

        // The hung node resumes, still holding the lock, and is the only one that polls
        resume.SetResult();

        describedWhileHung.ShouldNotBeNull().ShouldContain("holder unknown");
        holderInTheHealthData.ShouldBe(ListenerFenceStatusExtensions.UnknownHolder);

        await waitForAsync(() => SqlFencedStepHandler.Handled.Count >= 10, 20.Seconds(),
            () => $"handled {SqlFencedStepHandler.Handled.Count} of 10");

        // A moment longer for any second reader to show itself
        (await SpecAssert.ContinuallyAsync("SqlFencedStepHandler.Handled.Count", () => SqlFencedStepHandler.Handled.Count, 10,
                1.Seconds(), cancellation: TestContext.Current.CancellationToken))
            .ShouldBeTrue($"owner {ownerName}; handled: {string.Join(", ", SqlFencedStepHandler.Handled.Select(x => $"{x.Node}#{x.Sequence}"))}");
        SqlFencedStepHandler.Handled.ShouldAllBe(x => x.Node == ownerName);
        SqlFencedStepHandler.Handled.Select(x => x.Sequence).ShouldBe(Enumerable.Range(1, 10));
        fenceOf(spare).ShouldBe(ListenerFenceStatus.Waiting);

        // Once the stale node lets go, the node the leader chose takes over, and nothing runs twice
        _hosts.Remove(owner);
        await owner.StopAsync(TestContext.Current.CancellationToken);
        owner.Dispose();

        await waitForAsync(() => fenceOf(spare) == ListenerFenceStatus.Held, 20.Seconds(),
            () => $"the new owner never got the lock, it is {fenceOf(spare)}");

        await sendStepsAsync(leader, 11, 5);
        await waitForAsync(() => SqlFencedStepHandler.Handled.Count >= 15, 20.Seconds(),
            () => $"handled {SqlFencedStepHandler.Handled.Count} of 15");

        (await SpecAssert.ContinuallyAsync("SqlFencedStepHandler.Handled.Count", () => SqlFencedStepHandler.Handled.Count, 15,
                1.Seconds(), cancellation: TestContext.Current.CancellationToken))
            .ShouldBeTrue("SqlFencedStepHandler.Handled.Count stays 15 for 1.Seconds()");
        SqlFencedStepHandler.Handled.Select(x => x.Sequence).ShouldBe(Enumerable.Range(1, 15));
        SqlFencedStepHandler.Handled.Skip(10).ShouldAllBe(x => x.Node != ownerName);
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
        var ownerName = owner.Services.GetRequiredService<SqlFencedNode>().Name;
        await waitForAsync(() => fenceOf(owner) == ListenerFenceStatus.Held, 10.Seconds(),
            () => $"the owner does not hold the lock, it is {fenceOf(owner)}");

        // Hang the owner, as above, until the leader has handed the listener to the spare
        var resume = await freezeNextPollAsync(listenerOf(owner)!);
        owner.GetRuntime().Agents.DisableHealthChecks();
        await waitForAsync(() => isAccepting(spare) && fenceOf(spare) == ListenerFenceStatus.Waiting, 30.Seconds(),
            () => $"the listener was not reassigned: spare accepting={isAccepting(spare)}, spare fence={fenceOf(spare)}");

        // Every step waits before it is handled, so whatever the owner pops stays in flight there
        SqlFencedStepHandler.Gate = new TaskCompletionSource(TaskCreationOptions.RunContinuationsAsynchronously);
        await sendStepsAsync(leader, 1, 10);

        resume.SetResult();
        await SqlFencedStepHandler.Entered.Task.WaitAsync(20.Seconds(), TestContext.Current.CancellationToken);

        // The sweep hands the owner's rows back, and the owner's recovery goes over them while all ten are still in
        // flight there. It used to queue each one a second time (Recovered); now it leaves them to the copies it has
        // (Skipped)
        await waitForAsync(() => recoveryLog.Recovered + recoveryLog.Skipped >= 10, 30.Seconds(),
            () => $"the owner's inbox recovery never went over its swept rows: recovered {recoveryLog.Recovered}, skipped {recoveryLog.Skipped}");

        SqlFencedStepHandler.Gate.SetResult();

        await waitForAsync(() => SqlFencedStepHandler.Handled.Count >= 10, 20.Seconds(),
            () => $"handled {SqlFencedStepHandler.Handled.Count} of 10");

        // Long enough for a second copy queued behind the first ten to run, and for another sweep and recovery
        await waitForAsync(() => listeningAgentOf(owner)!.QueueCount == 0, 20.Seconds(),
            () => "the owner never worked through its queue");

        (await SpecAssert.ContinuallyAsync("SqlFencedStepHandler.Handled.Count", () => SqlFencedStepHandler.Handled.Count, 10,
                2.Seconds(), cancellation: TestContext.Current.CancellationToken))
            .ShouldBeTrue($"owner {ownerName}; recovered {recoveryLog.Recovered}, skipped {recoveryLog.Skipped}; handled: {string.Join(", ", SqlFencedStepHandler.Handled.Select(x => $"{x.Node}#{x.Sequence}"))}");
        SqlFencedStepHandler.Handled.ShouldAllBe(x => x.Node == ownerName);
        SqlFencedStepHandler.Handled.Select(x => x.Sequence).ShouldBe(Enumerable.Range(1, 10));
        recoveryLog.Recovered.ShouldBe(0);
    }
}

public record SqlFencedStep(int Sequence);

public record SqlFencedNode(string Name);

public static class SqlFencedStepHandler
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

    public static async Task Handle(SqlFencedStep step, SqlFencedNode node)
    {
        if (Gate is { } gate)
        {
            Entered.TrySetResult();
            await gate.Task;
        }

        Handled.Enqueue((node.Name, step.Sequence));
    }
}
