using System.Collections.Concurrent;
using Bobcat;
using IntegrationTests;
using JasperFx.Core;
using Microsoft.Extensions.Hosting;
using Shouldly;
using Wolverine;
using Wolverine.MySql;
using Wolverine.MySql.Transport;
using Wolverine.Runtime;
using Wolverine.Tracking;

namespace MySqlTests.Transport;

/// <summary>
/// GH-7046, the MySQL twin of GH-7020's test. The switch-over point: a node that starts listening to a global partition slot keeps sending that slot's
/// messages through the slot's queue, and turns the local shortcut on only once its listener has read everything that
/// was waiting there. Deterministic: the slot's queue is held still (<see cref="MySqlQueue.MaximumMessagesToReceive" />
/// = 0) while the node takes the slot back, so nothing can be read until the test lets it.
/// </summary>
[Collection("mysql")]
public class global_partition_catch_up_after_taking_a_mysql_slot_7046 : IAsyncLifetime
{
    private const string Schema = "mycatchup7046";
    private const string SlotName = "mycatchup7046slot1";

    private IHost _host = null!;

    public async ValueTask InitializeAsync()
    {
        MyCatchUpStepHandler.Started.Clear();

        _host = await Host.CreateDefaultBuilder()
            .UseWolverine(opts =>
            {
                opts.Durability.Mode = DurabilityMode.Solo;
                opts.Durability.ScheduledJobFirstExecution = 100.Milliseconds();
                opts.Durability.ScheduledJobPollingTime = 250.Milliseconds();

                opts.UseMySqlPersistenceAndTransport(Servers.MySqlConnectionString, Schema,
                        transportSchema: $"{Schema}_queues")
                    .AutoProvision()
                    .AutoPurgeOnStartup();

                opts.Discovery.DisableConventionalDiscovery().IncludeType(typeof(MyCatchUpStepHandler));

                opts.MessagePartitioning.ByMessage<MyCatchUpStep>(x => x.GroupId.ToString());
                opts.MessagePartitioning.GlobalPartitioned(topology =>
                {
                    // One slot, so every group goes through it
                    topology.UseShardedMySqlQueues("mycatchup7046slot", 1);
                    topology.Message<MyCatchUpStep>();
                });
            }).StartAsync();
    }

    public async ValueTask DisposeAsync()
    {
        await _host.StopAsync();
        _host.Dispose();
        MyCatchUpStepHandler.Started.Clear();
    }

    private MySqlQueue theSlot =>
        _host.GetRuntime().Options.Transports.OfType<MySqlTransport>().Single().Queues[SlotName];

    private static int[] startOrder(Guid groupId) =>
        MyCatchUpStepHandler.Started.Where(x => x.GroupId == groupId).Select(x => x.Number).ToArray();

    [Fact]
    public async Task the_shortcut_starts_only_once_the_backlog_has_been_read()
    {
        var runtime = _host.GetRuntime();
        var slot = theSlot;
        var bus = _host.MessageBus();
        var groupId = Guid.NewGuid();

        // Listening since the start, with nothing waiting: caught up, so the slot's messages take the shortcut
        await waitForAsync(() => slot.GlobalPartitionCatchUp?.IsCaughtUp == true,
            () => "The slot never caught up at startup", 30.Seconds());
        bus.PreviewSubscriptions(new MyCatchUpStep(groupId, 0)).Single().Destination.ShouldNotBe(slot.Uri);

        // The node gives the slot up. What it sends meanwhile goes through the slot's queue, which is held still
        slot.MaximumMessagesToReceive = 0;
        await runtime.Endpoints.StopListenerAsync(slot, CancellationToken.None);

        const int half = 5;
        for (var number = 1; number <= half; number++)
        {
            await bus.PublishAsync(new MyCatchUpStep(groupId, number));
        }

        await waitForAsync(async () => await slot.CountAsync() == half,
            async () => $"Expected {half} messages waiting in the slot's queue, found {await slot.CountAsync()}",
            30.Seconds());

        // The node takes the slot back. It listens, but has not caught up: nothing that waited has been read
        await runtime.Endpoints.StartListenerAsync(slot, CancellationToken.None);
        slot.GlobalPartitionCatchUp!.IsCaughtUp.ShouldBeFalse();

        for (var number = half + 1; number <= half * 2; number++)
        {
            await bus.PublishAsync(new MyCatchUpStep(groupId, number));
        }

        // So the second half went through the queue too, behind the first, and not straight to the companion queue
        await waitForAsync(async () => await slot.CountAsync() == half * 2,
            async () => $"Expected {half * 2} messages waiting in the slot's queue, found {await slot.CountAsync()}",
            30.Seconds());

        // Held for a while longer: an empty read of nothing (MaximumMessagesToReceive = 0) is not a read of the queue
        (await SpecAssert.ContinuallyAsync(() => !slot.GlobalPartitionCatchUp!.IsCaughtUp && startOrder(groupId).Length == 0,
                2.Seconds(), cancellation: TestContext.Current.CancellationToken))
            .ShouldBeTrue("the slot stays behind, with nothing handled, for 2.Seconds()");

        // The switch-over: the listener reads everything that was waiting, the next read finds the queue empty, and the
        // node turns the shortcut on
        slot.MaximumMessagesToReceive = 20;
        await waitForAsync(() => slot.GlobalPartitionCatchUp.IsCaughtUp,
            () => $"The slot never caught up after its backlog was read. Handled: [{string.Join(", ", startOrder(groupId))}]",
            60.Seconds());

        bus.PreviewSubscriptions(new MyCatchUpStep(groupId, 0)).Single().Destination.ShouldNotBe(slot.Uri);

        for (var number = half * 2 + 1; number <= half * 3; number++)
        {
            await bus.PublishAsync(new MyCatchUpStep(groupId, number));
        }

        var expected = Enumerable.Range(1, half * 3).ToArray();
        await waitForAsync(() => startOrder(groupId).Length >= expected.Length,
            () => $"Not every message was handled: [{string.Join(", ", startOrder(groupId))}]", 60.Seconds());

        startOrder(groupId).ShouldBe(expected);
        (await slot.CountAsync()).ShouldBe(0);
    }

    private static Task waitForAsync(Func<bool> condition, Func<string> diagnostic, TimeSpan timeout)
        => waitForAsync(() => Task.FromResult(condition()), () => Task.FromResult(diagnostic()), timeout);

    private static async Task waitForAsync(Func<Task<bool>> condition, Func<Task<string>> diagnostic, TimeSpan timeout)
    {
        var deadline = DateTimeOffset.UtcNow.Add(timeout);
        while (DateTimeOffset.UtcNow < deadline)
        {
            if (await condition()) return;
            await Task.Delay(100.Milliseconds());
        }

        throw new TimeoutException(await diagnostic());
    }
}

public record MyCatchUpStep(Guid GroupId, int Number);

public static class MyCatchUpStepHandler
{
    public static readonly ConcurrentQueue<(Guid GroupId, int Number)> Started = new();

    public static void Handle(MyCatchUpStep step)
    {
        // Number 0 is the preview's, never sent
        Started.Enqueue((step.GroupId, step.Number));
    }
}
