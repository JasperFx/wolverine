using System.Collections.Concurrent;
using Bobcat;
using IntegrationTests;
using JasperFx.Core;
using Microsoft.Data.SqlClient;
using Microsoft.Extensions.Hosting;
using Shouldly;
using Weasel.SqlServer;
using Wolverine;
using Wolverine.Runtime;
using Wolverine.SqlServer;
using Wolverine.SqlServer.Transport;
using Wolverine.Tracking;
using Wolverine.Transports;
using Wolverine.Util;

namespace SqlServerTests.Transport;

/// <summary>
/// GH-7108. While a global partition slot catches up, its messages go through the slot's queue, so its listener reads
/// again soon after a read that found nothing too, not only after one that took messages. The state is held still: the
/// slot starts with a message in its inbox to recover, and only a recovery pass that finds nothing lets it catch up. The
/// next pass is a polling interval away, and so was the listener's next read: a minute here, far longer than the test
/// waits.
/// </summary>
[Collection("sqlserver")]
public class catching_up_slot_reads_again_after_an_empty_read_7108 : IAsyncLifetime
{
    private const string Schema = "catchup7108";
    private const string SlotName = "catchup7108slot1";

    private IHost? _host;

    public async ValueTask InitializeAsync()
    {
        SqlSlotReadHandler.Handled.Clear();

        await using var conn = new SqlConnection(Servers.SqlServerConnectionString);
        await conn.OpenAsync();
        await conn.DropSchemaAsync($"{Schema}_queues");
        await conn.DropSchemaAsync(Schema);
    }

    public async ValueTask DisposeAsync()
    {
        if (_host != null)
        {
            await _host.StopAsync();
            _host.Dispose();
        }

        SqlSlotReadHandler.Handled.Clear();
    }

    private async Task startHostAsync(bool fenced, bool holdTheCatchUp = true)
    {
        _host = await Host.CreateDefaultBuilder()
            .UseWolverine(opts =>
            {
                opts.Durability.Mode = DurabilityMode.Solo;
                opts.Durability.FenceExclusiveDatabaseQueueListeners = fenced;

                // The listener's polling interval, and the time between two inbox recovery passes
                opts.Durability.ScheduledJobPollingTime = 1.Minutes();

                // GH-7126. While a slot catches up, the pass after one that recovered follows soon. Held at a minute here
                // too, so the leftover message keeps the slot behind for as long as the test needs
                if (holdTheCatchUp) opts.Durability.CatchUpRecoveryRepeat = 1.Minutes();

                opts.UseSqlServerPersistenceAndTransport(Servers.SqlServerConnectionString, Schema,
                        transportSchema: $"{Schema}_queues")
                    .AutoProvision();

                opts.Discovery.DisableConventionalDiscovery().IncludeType(typeof(SqlSlotReadHandler));

                opts.MessagePartitioning.ByMessage<SqlSlotRead>(x => x.GroupId.ToString());
                opts.MessagePartitioning.GlobalPartitioned(topology =>
                {
                    topology.UseShardedSqlServerQueues("catchup7108slot", 1);
                    topology.Message<SqlSlotRead>();
                });
            }).StartAsync();
    }

    private SqlServerQueue theSlot =>
        _host!.GetRuntime().Options.Transports.OfType<SqlServerTransport>().Single().Queues[SlotName];

    private SqlServerQueueListener theListener =>
        ((ListeningAgent)_host!.GetRuntime().Endpoints.FindListeningAgent(theSlot.Uri)!).Listener
        .ShouldBeOfType<SqlServerQueueListener>();

    // What the slot's last owner handed back: a message in the slot's inbox that any node may recover. Written by a host
    // that has no listener for the slot, so nothing but the real host can recover it. Returns the slot as that host sees it
    private static async Task<SqlServerQueue> leaveOneToRecoverAsync(Guid groupId, int number)
    {
        using var host = await Host.CreateDefaultBuilder()
            .UseWolverine(opts =>
            {
                opts.Durability.Mode = DurabilityMode.Solo;

                // Its durability agent leaves the message alone too
                opts.Durability.ScheduledJobFirstExecution = 1.Minutes();

                opts.UseSqlServerPersistenceAndTransport(Servers.SqlServerConnectionString, Schema,
                        transportSchema: $"{Schema}_queues")
                    .AutoProvision();

                opts.Discovery.DisableConventionalDiscovery();
            }).StartAsync();

        var runtime = host.GetRuntime();
        var slot = runtime.Options.Transports.OfType<SqlServerTransport>().Single().Queues[SlotName];
        var serializer = runtime.Options.DefaultSerializer!;
        var envelope = new Envelope(new SqlSlotRead(groupId, number))
        {
            Id = Guid.NewGuid(),
            GroupId = groupId.ToString(),
            Destination = slot.Uri,
            Status = EnvelopeStatus.Incoming,
            OwnerId = TransportConstants.AnyNode,
            ContentType = serializer.ContentType,
            MessageType = typeof(SqlSlotRead).ToMessageTypeName(),
            SentAt = DateTimeOffset.UtcNow
        };
        envelope.Data = serializer.Write(envelope);
        await runtime.Storage.Inbox.StoreIncomingAsync(envelope);

        await host.StopAsync();
        return slot;
    }

    [Fact]
    public async Task a_message_sent_while_the_slot_catches_up_does_not_wait_a_polling_interval()
    {
        var groupId = Guid.NewGuid();
        await leaveOneToRecoverAsync(groupId, 1);

        await startHostAsync(fenced: false);
        var bus = _host!.MessageBus();
        await handledAsync(groupId, 1);

        // The listener reads the empty queue between two of these, and has to come back for the next one
        for (var number = 2; number <= 5; number++)
        {
            await Task.Delay(300.Milliseconds(), TestContext.Current.CancellationToken);
            theSlot.GlobalPartitionCatchUp!.IsCaughtUp.ShouldBeFalse();

            await bus.PublishAsync(new SqlSlotRead(groupId, number));
            await handledAsync(groupId, number);
        }

        // Every one of them went through the queue: the slot is still catching up
        theSlot.GlobalPartitionCatchUp!.IsCaughtUp.ShouldBeFalse();
        SqlSlotReadHandler.Handled.Where(x => x.GroupId == groupId).Select(x => x.Number).ShouldBe([1, 2, 3, 4, 5]);
    }

    [Fact]
    public async Task a_slot_that_recovered_a_handed_back_message_catches_up_without_waiting_a_polling_interval_7126()
    {
        var groupId = Guid.NewGuid();
        await leaveOneToRecoverAsync(groupId, 1);

        await startHostAsync(fenced: false, holdTheCatchUp: false);
        await handledAsync(groupId, 1);

        // GH-7126. The pass that recovered the message is followed by one that finds nothing, soon rather than a minute
        // later, so the slot catches up and the next message takes the shortcut
        await waitForAsync(() => theSlot.GlobalPartitionCatchUp!.IsCaughtUp,
            () => "The slot did not catch up within 10 seconds of recovering the message handed back to it", 10.Seconds());

        await _host!.MessageBus().PublishAsync(new SqlSlotRead(groupId, 2));
        await handledAsync(groupId, 2);
    }

    [Fact]
    public async Task a_slot_whose_lock_another_node_holds_is_still_tried_once_per_polling_interval()
    {
        var slot = await leaveOneToRecoverAsync(Guid.NewGuid(), 1);

        // The old owner, still holding the slot's lock. Not pooled, so closing it ends the session and the lock
        var unpooled = new SqlConnectionStringBuilder(Servers.SqlServerConnectionString) { Pooling = false };
        await using (var oldOwner = new SqlConnection(unpooled.ConnectionString))
        {
            await oldOwner.OpenAsync(TestContext.Current.CancellationToken);
            await using var take = oldOwner.CreateCommand();
            take.CommandText =
                "declare @result int; exec @result = sp_getapplock @Resource = @name, @LockMode = 'Exclusive', @LockOwner = 'Session', @LockTimeout = 0; select @result";
            take.Parameters.AddWithValue("@name", SqlServerQueueFence.ResourceFor(slot));
            ((int)(await take.ExecuteScalarAsync(TestContext.Current.CancellationToken))!).ShouldBeGreaterThanOrEqualTo(0);

            await startHostAsync(fenced: true);
            await waitForAsync(() => theListener.FenceDescription != theFenceBeforeItsFirstTry,
                () => $"The listener never tried to take the slot's lock: {theListener.FenceDescription}", 20.Seconds());
            theSlot.GlobalPartitionCatchUp!.IsCaughtUp.ShouldBeFalse();
        }

        // The lock is free now. Nobody tries for it until the polling interval is over
        (await SpecAssert.ContinuallyAsync(() => theListener.FenceStatus == ListenerFenceStatus.Waiting, 3.Seconds(),
                cancellation: TestContext.Current.CancellationToken))
            .ShouldBeTrue("the listener does not try for the lock again for 3 seconds");
    }

    // DatabaseQueueFence.Description until its first attempt has failed
    private const string theFenceBeforeItsFirstTry = "has not acquired its database lock yet";

    private static Task handledAsync(Guid groupId, int number) =>
        waitForAsync(() => SqlSlotReadHandler.Handled.Contains((groupId, number)),
            () => $"Message {number} was not handled within 20 seconds. Handled: " +
                  string.Join(", ", SqlSlotReadHandler.Handled.Where(x => x.GroupId == groupId).Select(x => x.Number)),
            20.Seconds());

    private static async Task waitForAsync(Func<bool> condition, Func<string> diagnostic, TimeSpan timeout)
    {
        var deadline = DateTimeOffset.UtcNow.Add(timeout);
        while (DateTimeOffset.UtcNow < deadline)
        {
            if (condition()) return;
            await Task.Delay(50.Milliseconds(), TestContext.Current.CancellationToken);
        }

        throw new TimeoutException(diagnostic());
    }
}

public record SqlSlotRead(Guid GroupId, int Number);

public static class SqlSlotReadHandler
{
    public static readonly ConcurrentQueue<(Guid GroupId, int Number)> Handled = new();

    public static void Handle(SqlSlotRead message) => Handled.Enqueue((message.GroupId, message.Number));
}
