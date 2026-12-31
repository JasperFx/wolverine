using System.Collections.Concurrent;
using IntegrationTests;
using JasperFx.Core;
using Microsoft.Extensions.Hosting;
using Npgsql;
using Shouldly;
using Wolverine;
using Wolverine.Persistence.Durability;
using Wolverine.Postgresql;
using Wolverine.Postgresql.Transport;
using Wolverine.Runtime;
using Wolverine.Runtime.Agents;
using Wolverine.Tracking;
using Wolverine.Util;

namespace PostgresqlTests.Transport;

/// <summary>
/// GH-7132. When a global partition slot moves, the old owner hands the slot's inbox rows back to any node, and the new
/// owner recovers them before anything newer of their group. A hand-back can be late: one that fails is retried in the
/// background, and one held by a handler still running on the old node waits for it. Until then the rows are still owned
/// by the old node, so the new owner's recovery finds nothing and it caught up at once, and newer messages of the group
/// ran first.
/// <para>
/// One host stands in for both nodes: the rows the old owner has not handed back yet are seeded as owned by a made-up
/// node, registered as a live node in the node table, and the test hands them back with
/// <see cref="IMessageInbox.ReleaseIncomingAsync" /> when it chooses, exactly the statement the old owner's drain runs.
/// The slot's listener is stopped and started again around the seeding, so the node takes the slot with those rows
/// still owned elsewhere.
/// </para>
/// </summary>
[Collection("Postgresql")]
public class Bug_7132_late_hand_back_runs_after_newer_messages : IAsyncLifetime
{
    private const string Schema = "handback7132";
    private const string SlotName = "handback7132slot1";

    // Short, so the test of the bound takes seconds. The made-up nodes write a heartbeat far ahead of this
    private static readonly TimeSpan theStaleNodeTimeout = 10.Seconds();

    private IHost _host = null!;
    private IWolverineRuntime _runtime = null!;

    public async ValueTask InitializeAsync()
    {
        HandBackStepHandler.Started.Clear();

        await using (var conn = new NpgsqlConnection(Servers.PostgresConnectionString))
        {
            await conn.OpenAsync();
            var drop = conn.CreateCommand();
            drop.CommandText = $"drop schema if exists {Schema}_queues cascade; drop schema if exists {Schema} cascade;";
            await drop.ExecuteNonQueryAsync();
        }

        _host = await Host.CreateDefaultBuilder()
            .UseWolverine(opts =>
            {
                opts.Durability.Mode = DurabilityMode.Solo;
                opts.Durability.ScheduledJobFirstExecution = 100.Milliseconds();
                opts.Durability.ScheduledJobPollingTime = 250.Milliseconds();
                opts.Durability.StaleNodeTimeout = theStaleNodeTimeout;

                opts.UsePostgresqlPersistenceAndTransport(Servers.PostgresConnectionString, Schema,
                        transportSchema: $"{Schema}_queues")
                    .AutoProvision();

                opts.Discovery.DisableConventionalDiscovery().IncludeType(typeof(HandBackStepHandler));

                opts.MessagePartitioning.ByMessage<HandBackStep>(x => x.GroupId.ToString());
                opts.MessagePartitioning.GlobalPartitioned(topology =>
                {
                    // One slot, so every group goes through it
                    topology.UseShardedPostgresqlQueues("handback7132slot", 1);
                    topology.Message<HandBackStep>();
                });
            }).StartAsync();

        _runtime = _host.GetRuntime();
    }

    public async ValueTask DisposeAsync()
    {
        await _host.StopAsync();
        _host.Dispose();
        HandBackStepHandler.Started.Clear();
    }

    private PostgresqlQueue theSlot =>
        _runtime.Options.Transports.GetOrCreate<PostgresqlTransport>().Queues[SlotName];

    private static int[] startOrder(Guid groupId) =>
        HandBackStepHandler.Started.Where(x => x.GroupId == groupId).Select(x => x.Number).ToArray();

    /// <summary>
    /// The new owner takes the shortcut to the companion local queue for a message it sends while the old owner still
    /// holds an earlier message of the same group
    /// </summary>
    [Fact]
    public async Task a_message_sent_after_the_move_waits_for_the_late_hand_back()
    {
        var slot = theSlot;
        var groupId = Guid.NewGuid();

        var oldOwner = await registerOtherNodeAsync(DateTimeOffset.UtcNow.AddHours(1));
        await takeTheSlotWhileTheOldOwnerHoldsAsync(slot, oldOwner, new HandBackStep(groupId, 1));

        await _host.MessageBus().PublishAsync(new HandBackStep(groupId, 2));

        // Long enough for the message to run if nothing holds it: the shortcut runs it at once
        await waitForAsync(() => startOrder(groupId).Contains(2), 3.Seconds());

        // The old owner hands back, late
        await _runtime.Storage.Inbox.ReleaseIncomingAsync(oldOwner, slot.Uri);

        await waitForAsync(() => startOrder(groupId).Length >= 2, 60.Seconds());
        startOrder(groupId).ShouldBe([1, 2]);
    }

    /// <summary>
    /// The same for a message that was waiting in the slot's queue when the node took the slot: it was sent after the
    /// message the old owner had already taken off the queue
    /// </summary>
    [Fact]
    public async Task a_message_waiting_in_the_slots_queue_waits_for_the_late_hand_back()
    {
        var slot = theSlot;
        var groupId = Guid.NewGuid();

        var oldOwner = await registerOtherNodeAsync(DateTimeOffset.UtcNow.AddHours(1));
        await _runtime.Endpoints.StopListenerAsync(slot, CancellationToken.None);

        // The old owner had taken the first message off the queue, and still holds it
        await seedRowOwnedByAsync(oldOwner, slot.Uri, new HandBackStep(groupId, 1), DateTimeOffset.UtcNow.AddSeconds(-1));

        // Sent after it, while no node listened to the slot
        await _host.MessageBus().PublishAsync(new HandBackStep(groupId, 2));
        await waitForAsync(async () => await slot.CountAsync() == 1, 30.Seconds());

        await _runtime.Endpoints.StartListenerAsync(slot, CancellationToken.None);

        // Long enough for the listener to read and run it if nothing holds it
        await waitForAsync(() => startOrder(groupId).Contains(2), 3.Seconds());

        await _runtime.Storage.Inbox.ReleaseIncomingAsync(oldOwner, slot.Uri);

        await waitForAsync(() => startOrder(groupId).Length >= 2, 60.Seconds());
        startOrder(groupId).ShouldBe([1, 2]);
    }

    /// <summary>
    /// The wait is bounded: an old owner that never hands back holds the slot until it would count as gone, the
    /// StaleNodeTimeout, and then the slot goes on without its messages
    /// </summary>
    [Fact]
    public async Task an_old_owner_that_never_hands_back_holds_the_slot_up_to_the_stale_node_timeout()
    {
        var slot = theSlot;
        var groupId = Guid.NewGuid();

        var oldOwner = await registerOtherNodeAsync(DateTimeOffset.UtcNow.AddHours(1));
        await takeTheSlotWhileTheOldOwnerHoldsAsync(slot, oldOwner, new HandBackStep(groupId, 1));
        var taken = DateTimeOffset.UtcNow;

        slot.GlobalPartitionCatchUp!.WaitsForTheOldOwner.ShouldBeTrue();
        await _host.MessageBus().PublishAsync(new HandBackStep(groupId, 2));

        (await waitForAsync(() => startOrder(groupId).Contains(2), theStaleNodeTimeout.Add(30.Seconds())))
            .ShouldBeTrue("The slot was held for good by an old owner that never handed back");

        DateTimeOffset.UtcNow.Subtract(taken).ShouldBeGreaterThan(theStaleNodeTimeout.Subtract(1.Seconds()));
        startOrder(groupId).ShouldBe([2]);
        slot.GlobalPartitionCatchUp.WaitsForTheOldOwner.ShouldBeFalse();
    }

    /// <summary>
    /// An owner whose heartbeat is older than the StaleNodeTimeout counts as gone: its messages come back through the
    /// orphan sweep as when a node dies, and the slot does not wait for it
    /// </summary>
    [Fact]
    public async Task an_owner_that_counts_as_gone_holds_nothing()
    {
        var slot = theSlot;
        var groupId = Guid.NewGuid();

        var goneOwner = await registerOtherNodeAsync(DateTimeOffset.UtcNow.AddHours(-1));
        await takeTheSlotWhileTheOldOwnerHoldsAsync(slot, goneOwner, new HandBackStep(groupId, 1));

        (await waitForAsync(() => slot.GlobalPartitionCatchUp!.IsCaughtUp, 10.Seconds()))
            .ShouldBeTrue("The slot waited for a node that counts as gone");

        await _host.MessageBus().PublishAsync(new HandBackStep(groupId, 2));
        (await waitForAsync(() => startOrder(groupId).Contains(2), 10.Seconds())).ShouldBeTrue();
    }

    /// <summary>
    /// The usual start: the old owner handed everything back before this node took the slot, so it catches up at once
    /// and takes the shortcut from its first message
    /// </summary>
    [Fact]
    public async Task a_slot_whose_old_owner_handed_back_in_time_is_not_held()
    {
        var slot = theSlot;
        var groupId = Guid.NewGuid();

        var oldOwner = await registerOtherNodeAsync(DateTimeOffset.UtcNow.AddHours(1));
        (await waitForAsync(() => slot.GlobalPartitionCatchUp?.IsCaughtUp == true, 30.Seconds())).ShouldBeTrue();

        await _runtime.Endpoints.StopListenerAsync(slot, CancellationToken.None);
        await seedRowOwnedByAsync(oldOwner, slot.Uri, new HandBackStep(groupId, 1), DateTimeOffset.UtcNow.AddSeconds(-1));
        await _runtime.Storage.Inbox.ReleaseIncomingAsync(oldOwner, slot.Uri);
        await _runtime.Endpoints.StartListenerAsync(slot, CancellationToken.None);

        slot.GlobalPartitionCatchUp!.WaitsForTheOldOwner.ShouldBeFalse();

        await _host.MessageBus().PublishAsync(new HandBackStep(groupId, 2));
        (await waitForAsync(() => startOrder(groupId).Length >= 2, 30.Seconds())).ShouldBeTrue();
        startOrder(groupId).ShouldBe([1, 2]);
    }

    // The node gives the slot up and takes it again, with the old owner still holding a row of the slot
    private async Task takeTheSlotWhileTheOldOwnerHoldsAsync(PostgresqlQueue slot, int oldOwner, HandBackStep held)
    {
        (await waitForAsync(() => slot.GlobalPartitionCatchUp?.IsCaughtUp == true, 30.Seconds()))
            .ShouldBeTrue("The slot never caught up at startup");

        await _runtime.Endpoints.StopListenerAsync(slot, CancellationToken.None);
        await seedRowOwnedByAsync(oldOwner, slot.Uri, held, DateTimeOffset.UtcNow.AddSeconds(-1));
        await _runtime.Endpoints.StartListenerAsync(slot, CancellationToken.None);
    }

    // A node of the cluster other than this one, live until its heartbeat is older than the StaleNodeTimeout
    private async Task<int> registerOtherNodeAsync(DateTimeOffset heartbeat)
    {
        // A Solo node is number 1 without a row of its own, and the node table numbers from 1
        while (true)
        {
            var node = new WolverineNode { NodeId = Guid.NewGuid(), Description = "the old owner" };
            var number = await _runtime.Storage.Nodes.PersistAsync(node, CancellationToken.None);
            if (number == _runtime.DurabilitySettings.AssignedNodeNumber) continue;

            await _runtime.Storage.Nodes.OverwriteHealthCheckTimeAsync(node.NodeId, heartbeat);
            return number;
        }
    }

    // An inbox row the way the slot's listener writes it when it takes a message off the slot's queue
    private async Task seedRowOwnedByAsync(int owner, Uri receivedAt, HandBackStep message, DateTimeOffset sentAt)
    {
        var serializer = _runtime.Options.DefaultSerializer!;
        var envelope = new Envelope(message)
        {
            Id = Guid.NewGuid(),
            Destination = receivedAt,
            Status = EnvelopeStatus.Incoming,
            OwnerId = owner,
            ContentType = serializer.ContentType,
            MessageType = message.GetType().ToMessageTypeName(),
            GroupId = message.GroupId.ToString(),
            SentAt = sentAt
        };

        envelope.Data = serializer.Write(envelope);
        await _runtime.Storage.Inbox.StoreIncomingAsync(envelope);
    }

    private static Task<bool> waitForAsync(Func<bool> condition, TimeSpan timeout)
        => waitForAsync(() => Task.FromResult(condition()), timeout);

    // True once the condition holds, false when the time is up
    private static async Task<bool> waitForAsync(Func<Task<bool>> condition, TimeSpan timeout)
    {
        var deadline = DateTimeOffset.UtcNow.Add(timeout);
        while (DateTimeOffset.UtcNow < deadline)
        {
            if (await condition()) return true;
            await Task.Delay(100.Milliseconds());
        }

        return await condition();
    }
}

public record HandBackStep(Guid GroupId, int Number);

public static class HandBackStepHandler
{
    public static readonly ConcurrentQueue<(Guid GroupId, int Number)> Started = new();

    public static void Handle(HandBackStep step)
    {
        Started.Enqueue((step.GroupId, step.Number));
    }
}
