using System.Collections.Concurrent;
using Bobcat;
using IntegrationTests;
using JasperFx.Core;
using Microsoft.Extensions.DependencyInjection;
using Microsoft.Extensions.Hosting;
using Npgsql;
using Shouldly;
using Wolverine;
using Wolverine.Postgresql;
using Wolverine.Postgresql.Transport;
using Wolverine.Runtime;
using Wolverine.Tracking;
using Wolverine.Transports;

namespace PostgresqlTests.Transport;

/// <summary>
/// GH-7021, reported by @erikshafer. A node that stops cleanly turned its heartbeat off before it drained its endpoints,
/// so a handler that ran longer than <see cref="DurabilitySettings.StaleNodeTimeout" /> made the node look dead while it
/// was still finishing that handler. The leader ejected it, gave its slot away and released its messages, and the other
/// node ran the same message next to the first run.
///
/// <para>Two nodes in a Balanced cluster over global partitioning, as reported: the first is the leader, a message of a
/// group whose slot the second one owns runs for far longer than the stale node timeout, and the second node is stopped
/// while it runs. The message must run exactly once.</para>
/// </summary>
[Collection("Postgresql")]
public class Bug_7021_a_stopping_node_is_not_ejected_while_it_drains : IAsyncLifetime
{
    private const string Schema = "drain7021";
    private const string BaseName = "drain7021slot";
    private const int SlotCount = 2;

    private readonly List<IHost> _hosts = new();

    public async ValueTask InitializeAsync()
    {
        DrainingWorkHandler.Reset();

        // Nothing runs yet: dropping both schemas leaves no node rows, inbox rows or queue backlog from an earlier run
        await using var conn = new NpgsqlConnection(Servers.PostgresConnectionString);
        await conn.OpenAsync();
        var drop = conn.CreateCommand();
        drop.CommandText = $"drop schema if exists {Schema}_queues cascade; drop schema if exists {Schema} cascade;";
        await drop.ExecuteNonQueryAsync();
        await conn.CloseAsync();
    }

    public async ValueTask DisposeAsync()
    {
        foreach (var host in _hosts.ToArray())
        {
            try
            {
                await host.StopAsync();
            }
            catch (Exception)
            {
                // Best effort
            }

            host.Dispose();
        }

        _hosts.Clear();
        DrainingWorkHandler.Reset();
    }

    private async Task<IHost> startNodeAsync()
    {
        var host = await Host.CreateDefaultBuilder()
            .ConfigureServices(services => services.Configure<HostOptions>(o => o.ShutdownTimeout = 1.Minutes()))
            .UseWolverine(opts =>
            {
                opts.Durability.Mode = DurabilityMode.Balanced;

                opts.Durability.CheckAssignmentPeriod = 1.Seconds();
                opts.Durability.HealthCheckPollingTime = 1.Seconds();
                opts.Durability.FirstHealthCheckExecution = 1.Seconds();
                opts.Durability.NodeReassignmentPollingTime = 1.Seconds();
                opts.Durability.OrphanedMessageSweepPollingTime = 1.Seconds();
                opts.Durability.ScheduledJobFirstExecution = 100.Milliseconds();
                opts.Durability.ScheduledJobPollingTime = 250.Milliseconds();

                // Far shorter than the handler below, which still finishes well within the default DrainTimeout of 30s
                opts.Durability.StaleNodeTimeout = 3.Seconds();

                opts.UsePostgresqlPersistenceAndTransport(Servers.PostgresConnectionString, Schema,
                        transportSchema: $"{Schema}_queues")
                    .AutoProvision();

                opts.Discovery.DisableConventionalDiscovery().IncludeType(typeof(DrainingWorkHandler));

                opts.MessagePartitioning.ByMessage<DrainingWork>(x => x.GroupId.ToString());
                opts.MessagePartitioning.GlobalPartitioned(topology =>
                {
                    topology.UseShardedPostgresqlQueues(BaseName, SlotCount);
                    topology.Message<DrainingWork>();
                });
            }).StartAsync();

        _hosts.Add(host);
        return host;
    }

    private static int nodeNumber(IHost host) => host.GetRuntime().DurabilitySettings.AssignedNodeNumber;

    private static Uri[] slotsOwnedBy(IHost host)
    {
        var transport = host.GetRuntime().Options.Transports.GetOrCreate<PostgresqlTransport>();
        return Enumerable.Range(1, SlotCount)
            .Select(i => transport.Queues[$"{BaseName}{i}"].Uri)
            .Where(uri => host.GetRuntime().Endpoints.FindListeningAgent(uri) is { Status: ListeningStatus.Accepting })
            .ToArray();
    }

    // A group id the given host sends through the shard queue of the slot, because another node owns it
    private static Guid groupIdThroughTheShardQueue(IHost host, Uri slot)
    {
        var bus = host.MessageBus();
        for (var i = 0; i < 1000; i++)
        {
            var candidate = Guid.NewGuid();
            if (bus.PreviewSubscriptions(new DrainingWork(candidate, 0)).Single().Destination == slot) return candidate;
        }

        throw new TimeoutException($"Could not find a group id routing through the shard queue {slot}");
    }

    [Fact]
    public async Task a_message_still_running_on_a_node_that_stops_cleanly_runs_only_once()
    {
        // The first node is the leader. A leader that stops is not ejected, so the node that stops is the second one
        var leader = await startNodeAsync();
        await waitForAsync(() => leader.GetRuntime().IsLeader() && slotsOwnedBy(leader).Length == SlotCount,
            () => $"The first node never led and owned every slot: owns {slotsOwnedBy(leader).Length}", 60.Seconds());

        var stopping = await startNodeAsync();
        await waitForAsync(() => slotsOwnedBy(stopping).Length == 1 && slotsOwnedBy(leader).Length == 1,
            () => $"The nodes never shared the slots: leader owns {slotsOwnedBy(leader).Length}, the other {slotsOwnedBy(stopping).Length}",
            90.Seconds());

        var slot = slotsOwnedBy(stopping).Single();
        var groupId = groupIdThroughTheShardQueue(leader, slot);
        var stoppingNode = nodeNumber(stopping);

        // Twelve seconds of work: four times the stale node timeout, well inside the default DrainTimeout
        DrainingWorkHandler.Duration = 12.Seconds();
        await leader.MessageBus().PublishAsync(new DrainingWork(groupId, 1));

        await waitForAsync(() => DrainingWorkHandler.Starts.Any(x => x.GroupId == groupId && x.Node == stoppingNode),
            () => $"The message never started on node {stoppingNode}: {describe(groupId)}", 60.Seconds());

        var stoppedAt = DateTimeOffset.UtcNow;
        await stopping.StopAsync(TestContext.Current.CancellationToken);
        stopping.Dispose();
        _hosts.Remove(stopping);

        // The handler finished during the drain. Give a second run, had there been one, time to show up
        await waitForAsync(() => DrainingWorkHandler.Ends.Any(x => x.GroupId == groupId),
            () => $"The message never finished: {describe(groupId)}", 60.Seconds());
        (await SpecAssert.ContinuallyAsync(() => DrainingWorkHandler.Starts.Count(x => x.GroupId == groupId) == 1, 5.Seconds(),
                cancellation: TestContext.Current.CancellationToken))
            .ShouldBeTrue($"The message ran on more than one node while node {stoppingNode} drained (stopped at {stoppedAt:O}): {describe(groupId)}");

        var starts = DrainingWorkHandler.Starts.Where(x => x.GroupId == groupId).ToArray();
        starts.Single().Node.ShouldBe(stoppingNode);
    }

    private static string describe(Guid groupId)
    {
        return DrainingWorkHandler.Starts.Where(x => x.GroupId == groupId).Select(x => $"started on node {x.Node} at {x.At:O}")
            .Concat(DrainingWorkHandler.Ends.Where(x => x.GroupId == groupId).Select(x => $"ended on node {x.Node} at {x.At:O}"))
            .Join(", ");
    }

    private static async Task waitForAsync(Func<bool> condition, Func<string> diagnostic, TimeSpan timeout)
    {
        var deadline = DateTimeOffset.UtcNow.Add(timeout);
        while (DateTimeOffset.UtcNow < deadline)
        {
            if (condition()) return;
            await Task.Delay(200.Milliseconds());
        }

        throw new TimeoutException(diagnostic());
    }
}

public record DrainingWork(Guid GroupId, int Number);

public static class DrainingWorkHandler
{
    public static readonly ConcurrentQueue<(Guid GroupId, int Node, DateTimeOffset At)> Starts = new();
    public static readonly ConcurrentQueue<(Guid GroupId, int Node, DateTimeOffset At)> Ends = new();

    public static TimeSpan Duration = TimeSpan.Zero;

    public static void Reset()
    {
        Starts.Clear();
        Ends.Clear();
        Duration = TimeSpan.Zero;
    }

    public static async Task Handle(DrainingWork work, IWolverineRuntime runtime)
    {
        var node = runtime.DurabilitySettings.AssignedNodeNumber;
        Starts.Enqueue((work.GroupId, node, DateTimeOffset.UtcNow));

        // Not the shutdown token: a clean stop lets a running handler finish
        await Task.Delay(Duration);

        Ends.Enqueue((work.GroupId, node, DateTimeOffset.UtcNow));
    }
}
