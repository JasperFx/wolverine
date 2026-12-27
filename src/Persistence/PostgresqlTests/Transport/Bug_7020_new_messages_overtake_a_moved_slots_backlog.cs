using System.Collections.Concurrent;
using IntegrationTests;
using JasperFx.Core;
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
/// GH-7020, reported by @erikshafer. When a global partition slot moves to the node that sends a group's messages, that
/// node starts taking the local shortcut (<c>GlobalPartitionedRoute</c> hands a message straight to the companion local
/// queue once this node's slot listener is accepting) while the messages it sent before it owned the slot still wait in
/// the slot's shard queue. The new messages run first.
///
/// <para>Deterministic, with no race to win: both nodes hold the slot's shard queue still
/// (<see cref="PostgresqlQueue.MaximumMessagesToReceive" /> = 0, the same hold GH-4862's test uses) while the sender puts
/// the first half of a group into it. The owner then stops cleanly, the sender takes the slot over, sends the second half,
/// and only then lets its listener read the backlog.</para>
/// </summary>
[Collection("Postgresql")]
public class Bug_7020_new_messages_overtake_a_moved_slots_backlog : IAsyncLifetime
{
    private const string Schema = "overtake7020";
    private const string BaseName = "overtake7020slot";
    private const int SlotCount = 2;

    private readonly List<IHost> _hosts = new();

    public async ValueTask InitializeAsync()
    {
        OvertakenStepHandler.Reset();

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
        OvertakenStepHandler.Reset();
    }

    private async Task<IHost> startNodeAsync()
    {
        var host = await Host.CreateDefaultBuilder()
            .UseWolverine(opts =>
            {
                opts.Durability.Mode = DurabilityMode.Balanced;

                opts.Durability.CheckAssignmentPeriod = 1.Seconds();
                opts.Durability.HealthCheckPollingTime = 1.Seconds();
                opts.Durability.FirstHealthCheckExecution = 1.Seconds();
                opts.Durability.NodeReassignmentPollingTime = 1.Seconds();
                opts.Durability.StaleNodeTimeout = 10.Seconds();
                opts.Durability.OrphanedMessageSweepPollingTime = 1.Seconds();
                opts.Durability.ScheduledJobFirstExecution = 100.Milliseconds();
                opts.Durability.ScheduledJobPollingTime = 250.Milliseconds();

                opts.UsePostgresqlPersistenceAndTransport(Servers.PostgresConnectionString, Schema,
                        transportSchema: $"{Schema}_queues")
                    .AutoProvision();

                opts.Discovery.DisableConventionalDiscovery().IncludeType(typeof(OvertakenStepHandler));

                opts.MessagePartitioning.ByMessage<OvertakenStep>(x => x.GroupId.ToString());
                opts.MessagePartitioning.GlobalPartitioned(topology =>
                {
                    topology.UseShardedPostgresqlQueues(BaseName, SlotCount);
                    topology.Message<OvertakenStep>();
                });
            }).StartAsync();

        _hosts.Add(host);
        return host;
    }

    private static PostgresqlQueue slotOf(IHost host, Uri slot)
    {
        var transport = host.GetRuntime().Options.Transports.GetOrCreate<PostgresqlTransport>();
        return Enumerable.Range(1, SlotCount).Select(i => transport.Queues[$"{BaseName}{i}"]).Single(x => x.Uri == slot);
    }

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
            if (bus.PreviewSubscriptions(new OvertakenStep(candidate, 0)).Single().Destination == slot) return candidate;
        }

        throw new TimeoutException($"Could not find a group id routing through the shard queue {slot}");
    }

    [Fact(Skip = "GH-7020 awaiting design: the local shortcut has to wait until the moved slot's backlog has been read, which needs a catch-up phase (drain-before-shortcut) in the slot hand-over")]
    public async Task the_new_owner_handles_the_waiting_backlog_before_what_it_sends_next()
    {
        var owner = await startNodeAsync();
        await waitForAsync(() => slotsOwnedBy(owner).Length == SlotCount,
            () => $"The first node never owned every slot: owns {slotsOwnedBy(owner).Length}", 60.Seconds());

        var sender = await startNodeAsync();
        await waitForAsync(() => slotsOwnedBy(sender).Length == 1 && slotsOwnedBy(owner).Length == 1,
            () => $"The nodes never shared the slots: {slotsOwnedBy(owner).Length} and {slotsOwnedBy(sender).Length}",
            90.Seconds());

        var slot = slotsOwnedBy(owner).Single();
        var groupId = groupIdThroughTheShardQueue(sender, slot);

        // Neither node reads the slot's shard queue for now, whichever owns it
        slotOf(owner, slot).MaximumMessagesToReceive = 0;
        var heldOnTheSender = slotOf(sender, slot);
        heldOnTheSender.MaximumMessagesToReceive = 0;

        const int half = 10;
        var bus = sender.MessageBus();
        for (var number = 1; number <= half; number++)
        {
            await bus.PublishAsync(new OvertakenStep(groupId, number));
        }

        await waitForAsync(async () => await heldOnTheSender.CountAsync() == half,
            async () => $"Expected {half} messages waiting in the shard queue, found {await heldOnTheSender.CountAsync()}",
            30.Seconds());

        // A clean stop of the node that owns the slot. The sender takes it over
        await owner.StopAsync(TestContext.Current.CancellationToken);
        owner.Dispose();
        _hosts.Remove(owner);

        await waitForAsync(() => slotsOwnedBy(sender).Contains(slot),
            () => $"The sender never took the slot over: owns [{slotsOwnedBy(sender).Select(x => x.ToString()).Join(", ")}]",
            90.Seconds());

        for (var number = half + 1; number <= half * 2; number++)
        {
            await bus.PublishAsync(new OvertakenStep(groupId, number));
        }

        // Now the new owner may read what waited for it
        heldOnTheSender.MaximumMessagesToReceive = 20;

        var expected = Enumerable.Range(1, half * 2).ToArray();
        await waitForAsync(() => OvertakenStepHandler.Started.Count(x => x.GroupId == groupId) >= expected.Length,
            () => $"Not every message was handled: [{string.Join(", ", startOrder(groupId))}]", 60.Seconds());

        startOrder(groupId).ShouldBe(expected,
            "a group's messages have to run in the order they were sent, also when its slot moved to the sender");
    }

    private static int[] startOrder(Guid groupId) =>
        OvertakenStepHandler.Started.Where(x => x.GroupId == groupId).Select(x => x.Number).ToArray();

    private static Task waitForAsync(Func<bool> condition, Func<string> diagnostic, TimeSpan timeout)
        => waitForAsync(() => Task.FromResult(condition()), () => Task.FromResult(diagnostic()), timeout);

    private static async Task waitForAsync(Func<Task<bool>> condition, Func<Task<string>> diagnostic, TimeSpan timeout)
    {
        var deadline = DateTimeOffset.UtcNow.Add(timeout);
        while (DateTimeOffset.UtcNow < deadline)
        {
            if (await condition()) return;
            await Task.Delay(200.Milliseconds());
        }

        throw new TimeoutException(await diagnostic());
    }
}

public record OvertakenStep(Guid GroupId, int Number);

public static class OvertakenStepHandler
{
    public static readonly ConcurrentQueue<(Guid GroupId, int Number)> Started = new();

    public static void Reset() => Started.Clear();

    public static void Handle(OvertakenStep step) => Started.Enqueue((step.GroupId, step.Number));
}
