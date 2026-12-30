using System.Collections.Concurrent;
using Bobcat;
using JasperFx.Core;
using Microsoft.Extensions.DependencyInjection;
using Microsoft.Extensions.Hosting;
using Shouldly;
using Wolverine;
using Wolverine.ComplianceTests;
using Wolverine.Configuration;
using Wolverine.Persistence.Durability;
using Wolverine.Runtime;
using Wolverine.Tracking;
using Wolverine.Transports;
using Xunit;

namespace CoreTests.Runtime.Partitioning;

/// <summary>
/// GH-7102. A global partition slot's messages are written to the inbox by the slot's companion local queue. When that write
/// failed, the queue looked for a listener at its OWN address to pause, found none, and the slot's listener kept receiving:
/// every message went round between the broker and the application, as fast as both could go, until the database was back.
/// </summary>
public class inbox_outage_pauses_the_slot_listener_7102 : IAsyncLifetime
{
    private readonly ProbedInboxOutageStore theStore = new();
    private IHost _host = null!;
    private WolverineRuntime theRuntime = null!;

    public ValueTask InitializeAsync()
    {
        SlotOutageHandler.Reset();
        return ValueTask.CompletedTask;
    }

    public async ValueTask DisposeAsync()
    {
        SlotOutageHandler.Gate.TrySetResult();
        if (_host == null) return;

        theStore.InboxIsDown = false;
        await _host.StopAsync();
        _host.Dispose();
    }

    private async Task startAsync(bool listenOnlySlots = false, bool keepsUnsettled = true)
    {
        _host = await Host.CreateDefaultBuilder()
            .UseWolverine(opts =>
            {
                opts.Durability.Mode = DurabilityMode.Solo;
                opts.Discovery.DisableConventionalDiscovery().IncludeType(typeof(SlotOutageHandler));
                opts.Services.AddSingleton<IMessageStore>(theStore);

                opts.MessagePartitioning.GlobalPartitioned(topology =>
                {
                    topology.Message<SlotOutageMessage>();
                    if (listenOnlySlots)
                    {
                        topology.AllowListenOnlySlots();
                        topology.SetExternalTopology(o => new OrderedBrokerTopology(o, "other", 2), "other");
                    }

                    topology.SetExternalTopology(o => new OrderedBrokerTopology(o, "slot", 2), "slot");
                });

                foreach (var queue in opts.Transports.GetOrCreate<OrderedBrokerTransport>().Queues)
                {
                    queue.KeepsUnsettledDeliveries = keepsUnsettled;
                }

                opts.ListenForMessagesFrom(new Uri($"{OrderedBrokerTransport.ProtocolName}://plain")).UseDurableInbox();
            }).StartAsync(TestContext.Current.CancellationToken);

        theRuntime = _host.GetRuntime();
    }

    private OrderedBrokerQueue queueFor(string name) =>
        theRuntime.Options.Transports.GetOrCreate<OrderedBrokerTransport>().Queues[name];

    private ListeningAgent agentFor(string name) =>
        (ListeningAgent)theRuntime.Endpoints.FindListeningAgent(queueFor(name).Uri)!;

    private IListenerCircuit theCompanion => (IListenerCircuit)theRuntime.Endpoints
        .AgentForLocalQueue(queueFor("slot1").GlobalPartitionLocalQueueUri!)!;

    private void publish(string queue, int from, int count, params string[] groups)
    {
        for (var i = from; i < from + count; i++)
        {
            foreach (var group in groups) queueFor(queue).Publish(new SlotOutageMessage(group, i), group);
        }
    }

    private static Task isPausedAsync(ListeningAgent agent) => waitForAsync(() => agent.Status == ListeningStatus.Paused,
        () => $"The listener at {agent.Uri} is {agent.Status}, not paused");

    private static async Task waitForAsync(Func<bool> condition, Func<string> failure)
    {
        var deadline = DateTime.UtcNow.Add(20.Seconds());
        while (!condition())
        {
            if (DateTime.UtcNow > deadline) throw new TimeoutException(failure());
            await Task.Delay(10.Milliseconds(), TestContext.Current.CancellationToken);
        }
    }

    // Everything handled once, and each group in the order it was published
    private static async Task isHandledOnceInOrderAsync(int count, params string[] groups)
    {
        await waitForAsync(() => SlotOutageHandler.Handled.Count >= count * groups.Length,
            () => $"Handled only {SlotOutageHandler.Handled.Count} of {count * groups.Length}");

        // Long enough for a second copy of a message to show up
        await Task.Delay(250.Milliseconds(), TestContext.Current.CancellationToken);

        foreach (var group in groups)
        {
            SlotOutageHandler.Handled.Where(x => x.Group == group).Select(x => x.Number)
                .ShouldBe(Enumerable.Range(1, count), $"group {group}");
        }
    }

    [Fact]
    public async Task the_slot_listener_pauses_and_the_messages_wait_in_order_at_the_broker()
    {
        await startAsync();
        var slot = agentFor("slot1");
        var queue = queueFor("slot1");

        theStore.InboxIsDown = true;
        publish("slot1", 1, 25, "a", "b");

        await isPausedAsync(slot);

        // What the consumer had prefetched, and nothing since
        var deliveries = queue.Deliveries;
        deliveries.ShouldBeLessThanOrEqualTo(queue.PreFetch);
        (await SpecAssert.ContinuallyAsync(() => slot.Status == ListeningStatus.Paused && queue.Deliveries == deliveries,
            3.Seconds(), cancellation: TestContext.Current.CancellationToken)).ShouldBeTrue("nothing is delivered while the inbox is down");
        queue.Waiting.ShouldBe(50);

        // The node still owns the slot, so the companion queue keeps working and the other slot is not involved
        theCompanion.Status.ShouldBe(ListeningStatus.Accepting);
        agentFor("slot2").Status.ShouldBe(ListeningStatus.Accepting);

        theStore.InboxIsDown = false;

        await isHandledOnceInOrderAsync(25, "a", "b");
        slot.Status.ShouldBe(ListeningStatus.Accepting);
        queue.Deliveries.ShouldBeLessThanOrEqualTo(50 + queue.PreFetch);
    }

    // The companion queue and its receiver outlive the slot listener's pause, so what they remember of the first outage
    // must not hide the second
    [Fact]
    public async Task a_second_outage_pauses_the_slot_again()
    {
        await startAsync();
        var slot = agentFor("slot1");
        var queue = queueFor("slot1");

        for (var outage = 0; outage < 3; outage++)
        {
            var before = queue.Deliveries;

            theStore.InboxIsDown = true;
            publish("slot1", outage * 10 + 1, 10, "a");
            await isPausedAsync(slot);

            (queue.Deliveries - before).ShouldBeLessThanOrEqualTo(queue.PreFetch);

            theStore.InboxIsDown = false;
            await isHandledOnceInOrderAsync((outage + 1) * 10, "a");
            slot.Status.ShouldBe(ListeningStatus.Accepting);
        }
    }

    [Fact]
    public async Task what_was_stored_before_the_outage_runs_during_it_and_stays_ahead_of_the_rest()
    {
        await startAsync();
        var slot = agentFor("slot1");

        SlotOutageHandler.Gate = new TaskCompletionSource(TaskCreationOptions.RunContinuationsAsynchronously);
        publish("slot1", 1, 10, "a");
        await waitForAsync(() => theStore.Stored == 10, () => $"Stored {theStore.Stored}");

        theStore.InboxIsDown = true;
        publish("slot1", 11, 10, "a");
        await isPausedAsync(slot);

        // The backlog this node had already taken in is still its own to run
        SlotOutageHandler.Gate.SetResult();
        await isHandledOnceInOrderAsync(10, "a");
        slot.Status.ShouldBe(ListeningStatus.Paused);

        theStore.InboxIsDown = false;
        await isHandledOnceInOrderAsync(20, "a");
    }

    [Fact]
    public async Task a_transport_that_cannot_keep_deliveries_unsettled_defers_them_and_loses_nothing()
    {
        await startAsync(keepsUnsettled: false);
        var slot = agentFor("slot1");
        var queue = queueFor("slot1");

        theStore.InboxIsDown = true;
        publish("slot1", 1, 10, "a");
        await isPausedAsync(slot);

        var deliveries = queue.Deliveries;
        (await SpecAssert.ContinuallyAsync(() => queue.Deliveries == deliveries, 1.Seconds(),
            cancellation: TestContext.Current.CancellationToken)).ShouldBeTrue("nothing is delivered while the inbox is down");
        queue.Waiting.ShouldBe(10);

        theStore.InboxIsDown = false;
        await waitForAsync(() => SlotOutageHandler.Handled.Count >= 10, () => $"Handled only {SlotOutageHandler.Handled.Count}");
        SlotOutageHandler.Handled.Select(x => x.Number).ShouldBe(Enumerable.Range(1, 10), ignoreOrder: true);
    }

    // Slot 1 of two transports feeds one companion queue (GH-6499). Each of the two listeners has to be paused
    [Fact]
    public async Task every_listener_that_feeds_the_companion_queue_is_paused()
    {
        await startAsync(listenOnlySlots: true);
        queueFor("other1").GlobalPartitionLocalQueueUri.ShouldBe(queueFor("slot1").GlobalPartitionLocalQueueUri);

        theStore.InboxIsDown = true;
        publish("slot1", 1, 10, "a");
        publish("other1", 1, 10, "b");

        await isPausedAsync(agentFor("slot1"));
        await isPausedAsync(agentFor("other1"));
        queueFor("slot1").Waiting.ShouldBe(10);
        queueFor("other1").Waiting.ShouldBe(10);

        theStore.InboxIsDown = false;
        await isHandledOnceInOrderAsync(10, "a", "b");

        agentFor("slot1").Status.ShouldBe(ListeningStatus.Accepting);
        agentFor("other1").Status.ShouldBe(ListeningStatus.Accepting);
    }

    // The stop of a slot that moves to another node used to return at once on a paused listener: the probe that ends the
    // pause then started it here again, beside the new owner, and the companion queue kept running its backlog
    [Fact]
    public async Task a_slot_given_up_during_the_outage_does_not_come_back()
    {
        await startAsync();
        var slot = agentFor("slot1");

        theStore.InboxIsDown = true;
        publish("slot1", 1, 10, "a");
        await isPausedAsync(slot);

        await theRuntime.Endpoints.StopListenerAsync(slot.Endpoint, TestContext.Current.CancellationToken);
        slot.Status.ShouldBe(ListeningStatus.Stopped);
        theCompanion.Status.ShouldNotBe(ListeningStatus.Accepting);

        // The first probe comes 2 seconds after the pause
        theStore.InboxIsDown = false;
        (await SpecAssert.ContinuallyAsync(() => slot.Status == ListeningStatus.Stopped, 4.Seconds(),
            cancellation: TestContext.Current.CancellationToken)).ShouldBeTrue("the listener stays stopped");
        SlotOutageHandler.Handled.ShouldBeEmpty();
        queueFor("slot1").Waiting.ShouldBe(10);

        // And this node can take the slot again
        await theRuntime.Endpoints.StartListenerAsync(slot.Endpoint, TestContext.Current.CancellationToken);
        await isHandledOnceInOrderAsync(10, "a");
    }

    [Fact]
    public async Task a_slot_given_up_while_the_pause_is_still_stopping_its_listener_does_not_come_back()
    {
        await startAsync();
        var slot = agentFor("slot1");
        var queue = queueFor("slot1");
        queue.StopGate = new TaskCompletionSource(TaskCreationOptions.RunContinuationsAsynchronously);

        theStore.InboxIsDown = true;
        var pausing = slot.PauseForInboxRecoveryAsync().AsTask();
        var stopping = theRuntime.Endpoints.StopListenerAsync(slot.Endpoint, TestContext.Current.CancellationToken);

        stopping.IsCompleted.ShouldBeFalse();
        queue.StopGate.SetResult();

        await pausing.WaitAsync(10.Seconds(), TestContext.Current.CancellationToken);
        await stopping.WaitAsync(10.Seconds(), TestContext.Current.CancellationToken);

        theStore.InboxIsDown = false;
        (await SpecAssert.ContinuallyAsync(() => slot.Status == ListeningStatus.Stopped, 3.Seconds(),
            cancellation: TestContext.Current.CancellationToken)).ShouldBeTrue("the listener stays stopped");
        theCompanion.Status.ShouldNotBe(ListeningStatus.Accepting);
    }

    // The same hole for a timed pause: an error policy's, a circuit breaker's or an operator's
    [Fact]
    public async Task a_slot_given_up_during_a_timed_pause_does_not_come_back()
    {
        await startAsync();
        var slot = agentFor("slot1");

        await slot.PauseAsync(500.Milliseconds());
        await theRuntime.Endpoints.StopListenerAsync(slot.Endpoint, TestContext.Current.CancellationToken);

        (await SpecAssert.ContinuallyAsync(() => slot.Status == ListeningStatus.Stopped, 2.Seconds(),
            cancellation: TestContext.Current.CancellationToken)).ShouldBeTrue("the listener stays stopped");
        theCompanion.Status.ShouldNotBe(ListeningStatus.Accepting);
    }

    // The flag that keeps one outage from asking for a hundred pauses was never cleared. An ordinary listener gets a new
    // receiver after a pause, so it only mattered when the first request came at a moment the listener could not pause
    [Fact]
    public async Task an_ordinary_listener_that_was_too_busy_to_pause_still_pauses_in_the_next_outage()
    {
        await startAsync();
        var agent = agentFor("plain");
        var queue = queueFor("plain");
        var listener = queue.Current!;

        await agent.MarkAsTooBusyAndStopReceivingAsync();

        // Still on its way in when the listener stopped
        theStore.InboxIsDown = true;
        await listener.Receiver.ReceivedAsync(listener, [new OrderedBrokerEnvelope
        {
            Id = Guid.NewGuid(), Message = new UnpartitionedOutageMessage(1), MessageType = "late", Position = -1
        }]);
        await waitForAsync(() => theStore.FailedWrites >= 2, () => "The write was not tried");
        await Task.Delay(100.Milliseconds(), TestContext.Current.CancellationToken);
        agent.Status.ShouldBe(ListeningStatus.TooBusy);

        theStore.InboxIsDown = false;
        (await agent.ResumeFromBackPressureAsync()).ShouldBeTrue();

        theStore.InboxIsDown = true;
        for (var i = 2; i <= 4; i++) queue.Publish(new UnpartitionedOutageMessage(i), "a");
        await isPausedAsync(agent);

        theStore.InboxIsDown = false;
        await waitForAsync(() => SlotOutageHandler.Unpartitioned.Count >= 3,
            () => $"Handled only {SlotOutageHandler.Unpartitioned.Count}");
        SlotOutageHandler.Unpartitioned.ShouldBe([2, 3, 4], ignoreOrder: true);
    }
}

/// <summary>An inbox that refuses an id it already holds, and whose probe fails for as long as its writes do</summary>
internal class ProbedInboxOutageStore : InboxOutageMessageStore, IMessageInbox
{
    private readonly ConcurrentDictionary<Guid, bool> _ids = new();

    public int Stored => _ids.Count;

    public new async Task StoreIncomingAsync(Envelope envelope)
    {
        await base.StoreIncomingAsync(envelope);
        if (!_ids.TryAdd(envelope.Id, true)) throw new DuplicateIncomingEnvelopeException(envelope);
    }

    public new async Task StoreIncomingAsync(IReadOnlyList<Envelope> envelopes)
    {
        await base.StoreIncomingAsync(envelopes);

        var duplicates = envelopes.Where(x => _ids.ContainsKey(x.Id)).ToArray();
        if (duplicates.Length > 0) throw new DuplicateIncomingEnvelopeException(duplicates);
        foreach (var envelope in envelopes) _ids.TryAdd(envelope.Id, true);
    }

    public new Task ReleaseIncomingAsync(int ownerId, Uri receivedAt)
    {
        return InboxIsDown
            ? Task.FromException(new TimeoutException("The inbox is unreachable"))
            : base.ReleaseIncomingAsync(ownerId, receivedAt);
    }
}

public record SlotOutageMessage(string Group, int Number);

// Not in the global partitioned topology, which would send it on to a slot instead of storing it
public record UnpartitionedOutageMessage(int Number);

public static class SlotOutageHandler
{
    public static ConcurrentQueue<SlotOutageMessage> Handled { get; private set; } = new();
    public static ConcurrentQueue<int> Unpartitioned { get; private set; } = new();
    public static TaskCompletionSource Gate { get; set; } = new();

    public static void Reset()
    {
        Handled = new ConcurrentQueue<SlotOutageMessage>();
        Unpartitioned = new ConcurrentQueue<int>();
        Gate = new TaskCompletionSource();
        Gate.SetResult();
    }

    public static void Handle(UnpartitionedOutageMessage message) => Unpartitioned.Enqueue(message.Number);

    public static async Task Handle(SlotOutageMessage message)
    {
        await Gate.Task;
        Handled.Enqueue(message);
    }
}
