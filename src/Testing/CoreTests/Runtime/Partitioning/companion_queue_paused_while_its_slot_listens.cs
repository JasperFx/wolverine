using System.Collections;
using System.Collections.Concurrent;
using System.Reflection;
using Bobcat;
using JasperFx.Blocks;
using JasperFx.Core;
using Microsoft.Extensions.DependencyInjection;
using Microsoft.Extensions.Hosting;
using Shouldly;
using Wolverine;
using Wolverine.ErrorHandling;
using Wolverine.Persistence.Durability;
using Wolverine.Runtime;
using Wolverine.Runtime.Agents;
using Wolverine.Runtime.Partitioning;
using Wolverine.Runtime.WorkerQueues;
using Wolverine.Tracking;
using Wolverine.Transports;
using Wolverine.Transports.Local;
using Xunit;

namespace CoreTests.Runtime.Partitioning;

/// <summary>
/// GH-7102. A message sent on the node that owns its slot goes straight to the slot's companion local queue. When it fails,
/// an error policy or the circuit breaker pauses that queue, and only that queue: the slot's listener receives on. The
/// paused queue had no receiver, so each of those deliveries threw. A broker delivered it again at once, over and over. A
/// message from a database queue, which is in the inbox by then, never ran.
/// </summary>
public class companion_queue_paused_while_its_slot_listens : IAsyncLifetime
{
    private readonly ReleaseRecordingStore theStore = new();
    private IHost _host = null!;
    private WolverineRuntime theRuntime = null!;
    private string theGroup = null!;

    public ValueTask InitializeAsync()
    {
        CompanionPauseHandler.Handled.Clear();
        CompanionPauseHandler.Reset();
        return ValueTask.CompletedTask;
    }

    public async ValueTask DisposeAsync()
    {
        if (_host == null) return;

        theStore.Gate.TrySetResult();
        CompanionPauseHandler.Release.Set();
        await _host.StopAsync();
        _host.Dispose();
    }

    private async Task startAsync(PausedBy pausedBy, bool fromInbox, TimeSpan pause)
    {
        _host = await Host.CreateDefaultBuilder()
            .UseWolverine(opts =>
            {
                opts.Durability.Mode = DurabilityMode.Solo;
                opts.Discovery.DisableConventionalDiscovery().IncludeType(typeof(CompanionPauseHandler));
                opts.Services.AddSingleton<IMessageStore>(theStore);

                opts.MessagePartitioning.GlobalPartitioned(topology =>
                {
                    topology.Message<CompanionPauseMessage>();
                    topology.SetExternalTopology(o => new OrderedBrokerTopology(o, "slot", 2), "slot");
                });

                if (pausedBy == PausedBy.ErrorPolicy)
                {
                    opts.OnException<CompanionPauseException>().Discard().AndPauseProcessing(pause);
                }
                else
                {
                    opts.OnException<CompanionPauseException>().Discard();
                    opts.LocalQueue("global-slot1").CircuitBreaker(cb =>
                    {
                        cb.MinimumThreshold = 1;
                        cb.FailurePercentageThreshold = 1;
                        cb.SamplingPeriod = 50.Milliseconds();
                        cb.PauseTime = pause;
                    });
                }

                foreach (var queue in opts.Transports.GetOrCreate<OrderedBrokerTransport>().Queues)
                {
                    queue.DeliversFromInbox = fromInbox;
                }
            }).StartAsync(TestContext.Current.CancellationToken);

        theRuntime = _host.GetRuntime();
        theSlot.GlobalPartitionLocalQueueUri.ShouldBe(new Uri("local://global-slot1"));

        // A group of the first slot
        theGroup = Enumerable.Range(0, 100).Select(x => $"group{x}").First(x =>
            new Envelope { GroupId = x }.SlotForSending(2, theRuntime.Options.MessagePartitioning) == 0);

        // GH-7122. A slot that just started catches up by a round trip through its queue before it takes the shortcut,
        // and these specifications are about the shortcut after that
        await _host.MessageBus().PublishAsync(new CompanionPauseMessage(WarmUp, false), new DeliveryOptions { GroupId = theGroup });
        await waitForAsync(() => theSlot.GlobalPartitionCatchUp is { IsCaughtUp: true } && CompanionPauseHandler.Handled.Contains(WarmUp),
            () => "the slot never caught up");
        CompanionPauseHandler.Handled.Clear();
        theSlot.ResetCounts();
    }

    private const int WarmUp = 1_000_000;

    private OrderedBrokerQueue theSlot =>
        theRuntime.Options.Transports.GetOrCreate<OrderedBrokerTransport>().Queues["slot1"];

    private ListeningAgent theSlotListener =>
        (ListeningAgent)theRuntime.Endpoints.FindListeningAgent(theSlot.Uri)!;

    private DurableLocalQueue theCompanion => (DurableLocalQueue)theRuntime.Endpoints
        .AgentForLocalQueue(theSlot.GlobalPartitionLocalQueueUri!)!;

    private ListeningStatus theCompanionStatus => ((IListenerCircuit)theCompanion).Status;

    // Sent on the node that owns the slot, so it takes the shortcut, and fails
    private async Task pauseTheCompanionAsync()
    {
        await _host.MessageBus().PublishAsync(new CompanionPauseMessage(0, true), new DeliveryOptions { GroupId = theGroup });
        await waitForAsync(() => theCompanionStatus == ListeningStatus.Paused, () => $"The companion queue is {theCompanionStatus}");

        theSlot.Deliveries.ShouldBe(0, "the failing message has to take the shortcut");
        theSlotListener.Status.ShouldBe(ListeningStatus.Accepting);
    }

    private void deliver(int from, int count)
    {
        for (var i = from; i < from + count; i++) theSlot.Publish(new CompanionPauseMessage(i, false), theGroup);
    }

    private static async Task waitForAsync(Func<bool> condition, Func<string> failure)
    {
        var deadline = DateTime.UtcNow.Add(20.Seconds());
        while (!condition())
        {
            if (DateTime.UtcNow > deadline) throw new TimeoutException(failure());
            await Task.Delay(10.Milliseconds(), TestContext.Current.CancellationToken);
        }
    }

    private static async Task areHandledOnceInOrderAsync(params int[] numbers)
    {
        await waitForAsync(() => CompanionPauseHandler.Handled.Count >= numbers.Length,
            () => $"Handled only {CompanionPauseHandler.Handled.Count} of {numbers.Length}");

        // Long enough for a second copy of a message to show up
        await Task.Delay(250.Milliseconds(), TestContext.Current.CancellationToken);
        CompanionPauseHandler.Handled.ShouldBe(numbers);
    }

    [Theory]
    [InlineData(PausedBy.ErrorPolicy, false)]
    [InlineData(PausedBy.ErrorPolicy, true)]
    [InlineData(PausedBy.CircuitBreaker, false)]
    [InlineData(PausedBy.CircuitBreaker, true)]
    public async Task what_the_slot_delivers_during_the_pause_runs_after_it_in_order(PausedBy pausedBy, bool fromInbox)
    {
        await startAsync(pausedBy, fromInbox, 3.Seconds());
        await pauseTheCompanionAsync();

        deliver(1, 10);
        await waitForAsync(() => theSlot.Deliveries >= (fromInbox ? 10 : theSlot.PreFetch), () => $"Delivered {theSlot.Deliveries}");
        await Task.Delay(500.Milliseconds(), TestContext.Current.CancellationToken);

        // Each delivery once, and none of them runs yet
        theSlot.Refused.ShouldBe(0);
        theSlot.Deliveries.ShouldBe(fromInbox ? 10 : theSlot.PreFetch);
        CompanionPauseHandler.Handled.ShouldBeEmpty();

        // What back pressure on the slot's listener is decided by
        theSlotListener.QueueCount.ShouldBe(theSlot.Deliveries);

        // The pause ends by itself
        await areHandledOnceInOrderAsync(Enumerable.Range(1, 10).ToArray());
        theCompanionStatus.ShouldBe(ListeningStatus.Accepting);

        deliver(11, 5);
        await areHandledOnceInOrderAsync(Enumerable.Range(1, 15).ToArray());
        theSlot.Deliveries.ShouldBe(15);
    }

    [Fact]
    public async Task a_second_pause_while_the_held_deliveries_are_received_keeps_the_rest()
    {
        await startAsync(PausedBy.ErrorPolicy, false, 1.Minutes());
        await pauseTheCompanionAsync();
        deliver(1, 5);
        await waitForAsync(() => theSlot.Deliveries == 5, () => $"Delivered {theSlot.Deliveries}");

        // The queue resumes, and is paused again while the first of them is being written to the inbox
        theStore.Gate = new TaskCompletionSource(TaskCreationOptions.RunContinuationsAsynchronously);
        var resuming = ((IListenerCircuit)theCompanion).StartAsync().AsTask();
        await waitForAsync(() => theStore.Waiting == 1, () => "Nothing was written to the inbox");
        await theCompanion.PauseAsync(1.Minutes());
        theStore.Gate.SetResult();
        await resuming.WaitAsync(10.Seconds(), TestContext.Current.CancellationToken);

        theCompanionStatus.ShouldBe(ListeningStatus.Paused);
        CompanionPauseHandler.Handled.ShouldBeEmpty();

        await ((IListenerCircuit)theCompanion).StartAsync();

        // The first is in the inbox, which hands it back to recovery like everything a pause finds in the queue
        await areHandledOnceInOrderAsync(2, 3, 4, 5);
        theSlot.Refused.ShouldBe(0);
        theSlot.Deliveries.ShouldBe(5);
    }

    [Theory]
    [InlineData(false)]
    [InlineData(true)]
    public async Task a_slot_given_up_during_the_pause_hands_them_back(bool fromInbox)
    {
        await startAsync(PausedBy.ErrorPolicy, fromInbox, 2.Seconds());
        await pauseTheCompanionAsync();
        deliver(1, 5);
        await waitForAsync(() => theSlot.Deliveries >= 5, () => $"Delivered {theSlot.Deliveries}");

        await theRuntime.Endpoints.StopListenerAsync(theSlot, TestContext.Current.CancellationToken);

        // The end of the pause does not start the queue again, beside the slot's next owner
        (await SpecAssert.ContinuallyAsync(() => theCompanionStatus != ListeningStatus.Accepting, 3.Seconds(),
            cancellation: TestContext.Current.CancellationToken)).ShouldBeTrue("the companion queue stays stopped");
        CompanionPauseHandler.Handled.ShouldBeEmpty();

        if (fromInbox)
        {
            theStore.HandedBack.Distinct().Count().ShouldBe(5);
            return;
        }

        theSlot.Waiting.ShouldBe(5);
        await theRuntime.Endpoints.StartListenerAsync(theSlot, TestContext.Current.CancellationToken);
        await areHandledOnceInOrderAsync(1, 2, 3, 4, 5);
    }

    // GH-7129. The first of two listeners has delivered to the companion queue by the time the second one cannot be built
    [Fact]
    public async Task a_slot_start_that_fails_hands_back_what_its_listener_had_delivered()
    {
        await startAsync(PausedBy.ErrorPolicy, false, 1.Minutes());
        await theRuntime.Endpoints.StopListenerAsync(theSlot, TestContext.Current.CancellationToken);

        var builds = 0;
        theSlot.ListenerCount = 2;
        theSlot.BeforeBuild = async () =>
        {
            if (++builds < 2) return;

            await theCompanion.PauseAsync(1.Minutes());
            deliver(1, 5);
            await waitForAsync(() => theSlot.Deliveries == 5, () => $"Delivered {theSlot.Deliveries}");
            throw new DivideByZeroException("The broker refused this one");
        };

        await Should.ThrowAsync<DivideByZeroException>(() =>
            theRuntime.Endpoints.StartListenerAsync(theSlot, TestContext.Current.CancellationToken));

        // All of them are back in the queue, nobody takes them again, and the companion queue is not left running
        theSlot.Waiting.ShouldBe(5);
        await Task.Delay(250.Milliseconds(), TestContext.Current.CancellationToken);
        theSlot.Deliveries.ShouldBe(5);
        theCompanionStatus.ShouldNotBe(ListeningStatus.Accepting);
        CompanionPauseHandler.Handled.ShouldBeEmpty();

        theSlot.ListenerCount = 1;
        theSlot.BeforeBuild = null;
        await theRuntime.Endpoints.StartListenerAsync(theSlot, TestContext.Current.CancellationToken);
        await areHandledOnceInOrderAsync(1, 2, 3, 4, 5);
    }

    // GH-7129. The stop drains the companion queue, and the start under way has started it again by the time it fails
    [Fact]
    public async Task a_paused_slot_given_up_during_a_start_that_fails_leaves_its_companion_queue_stopped()
    {
        await startAsync(PausedBy.ErrorPolicy, false, 1.Minutes());
        var listener = theSlotListener;
        await listener.PauseAsync(1.Minutes());

        theSlot.BeforeBuild = async () =>
        {
            await listener.StopAndDrainAsync();
            await ((IListenerCircuit)theCompanion).StartAsync();
            throw new DivideByZeroException("The broker refused this one");
        };

        await Should.ThrowAsync<DivideByZeroException>(() => listener.StartAsync().AsTask());

        listener.Status.ShouldBe(ListeningStatus.Stopped);
        theCompanionStatus.ShouldNotBe(ListeningStatus.Accepting);
    }

    // GH-7129. This node still owns the slot, so what fails is only tried again
    [Fact]
    public async Task a_slot_that_fails_to_resume_from_back_pressure_keeps_its_companion_queue_running()
    {
        await startAsync(PausedBy.ErrorPolicy, false, 1.Minutes());
        await theSlotListener.MarkAsTooBusyAndStopReceivingAsync();
        theSlotListener.Status.ShouldBe(ListeningStatus.TooBusy);

        theSlot.BeforeBuild = () => throw new DivideByZeroException("The broker refused this one");
        await Should.ThrowAsync<DivideByZeroException>(() => theSlotListener.ResumeFromBackPressureAsync().AsTask());

        theSlotListener.Status.ShouldBe(ListeningStatus.TooBusy);
        theCompanionStatus.ShouldBe(ListeningStatus.Accepting);

        theSlot.BeforeBuild = null;
        (await theSlotListener.ResumeFromBackPressureAsync()).ShouldBeTrue();
        deliver(1, 5);
        await areHandledOnceInOrderAsync(1, 2, 3, 4, 5);
    }

    // A local queue replaces a receiver that broke down for good on the next message that is sent to it (GH-5358). What came
    // through the slot's listener did not count, and the listener itself only sees the bridge in front of the queue
    [Theory]
    [InlineData(false)]
    [InlineData(true)]
    public async Task a_companion_queue_that_broke_down_is_rebuilt_for_what_the_slot_delivers(bool fromInbox)
    {
        await startAsync(PausedBy.ErrorPolicy, fromInbox, 1.Minutes());

        var receiver = (DurableReceiver)typeof(DurableLocalQueue)
            .GetField("_receiver", BindingFlags.NonPublic | BindingFlags.Instance)!.GetValue(theCompanion)!;
        var blocks = blocksIn(receiver).ToArray();
        blocks.ShouldNotBeEmpty();
        foreach (var block in blocks)
        {
            typeof(Block<Envelope>).GetMethod("fault", BindingFlags.NonPublic | BindingFlags.Instance)!
                .Invoke(block, [new OutOfMemoryException()]);
        }

        receiver.HasFaulted.ShouldBeTrue();

        deliver(1, 10);
        await areHandledOnceInOrderAsync(Enumerable.Range(1, 10).ToArray());
    }

    // A message that took the shortcut and is still running in the companion queue
    private async Task startASlowMessageAsync()
    {
        CompanionPauseHandler.Release.Reset();
        await _host.MessageBus().PublishAsync(new CompanionPauseMessage(-1, false), new DeliveryOptions { GroupId = theGroup });
        await waitForAsync(() => CompanionPauseHandler.Running == 1, () => "The slow message is not running");
        theSlot.Deliveries.ShouldBe(0, "the slow message has to take the shortcut");
    }

    // GH-7156. The pause ends while the agent restriction holds the listener: it does not start, and the slot's companion
    // queue, which the pause left working, still has to be drained when the node gives the slot up
    [Fact]
    public async Task a_slot_held_by_a_restriction_at_the_end_of_its_pause_drains_its_companion_queue_when_given_up()
    {
        await startAsync(PausedBy.ErrorPolicy, false, 1.Minutes());
        await theSlotListener.PauseAsync(500.Milliseconds());
        theSlotListener.Status.ShouldBe(ListeningStatus.Paused);
        theCompanionStatus.ShouldBe(ListeningStatus.Accepting);

        // What the leader does to a slot that an operator paused: the restriction is read on every start of its listener
        var restrictions = new AgentRestrictions();
        restrictions.PauseAgent(theSlot.Uri);
        theRuntime.Restrictions = restrictions;
        theRuntime.Options.Durability.Mode = DurabilityMode.Balanced;
        try
        {
            await waitForAsync(() => theSlotListener.Status == ListeningStatus.GloballyLatched,
                () => $"The slot's listener is {theSlotListener.Status}");
        }
        finally
        {
            theRuntime.Options.Durability.Mode = DurabilityMode.Solo;
        }

        await theSlotListener.StopAndDrainAsync();

        theCompanionStatus.ShouldNotBe(ListeningStatus.Accepting);
        theSlotListener.Status.ShouldBe(ListeningStatus.GloballyLatched);
    }

    // GH-7156. A pause takes the companion queue's receiver away and drains it in the background. A message that was running
    // before the pause may still run when the node gives the slot up, so that stop waits for it
    [Fact]
    public async Task a_slot_given_up_while_its_companion_queue_is_paused_waits_for_what_still_runs()
    {
        await startAsync(PausedBy.ErrorPolicy, false, 1.Minutes());
        await startASlowMessageAsync();
        await theCompanion.PauseAsync(1.Minutes());
        theCompanionStatus.ShouldBe(ListeningStatus.Paused);

        var stopping = theSlotListener.StopAndDrainAsync().AsTask();
        await Task.WhenAny(stopping, Task.Delay(500.Milliseconds(), TestContext.Current.CancellationToken));
        stopping.IsCompleted.ShouldBeFalse("the stop has to wait for the message that still runs");

        CompanionPauseHandler.Release.Set();
        await stopping.WaitAsync(10.Seconds(), TestContext.Current.CancellationToken);
        CompanionPauseHandler.Handled.ShouldBe([-1]);
    }

    // GH-7156. The pause of the companion queue ends, and its restart is past every check when the node gives the slot up.
    // The restart must not start the queue again on a node that no longer owns the slot
    [Fact]
    public async Task the_end_of_a_pause_that_meets_the_drain_does_not_start_the_companion_queue_again()
    {
        await startAsync(PausedBy.ErrorPolicy, false, 1.Minutes());
        await startASlowMessageAsync();

        // The restart waits for the slow message, through the drain of the pause, past the checks before it
        await theCompanion.PauseAsync(200.Milliseconds());
        await Task.Delay(1.Seconds(), TestContext.Current.CancellationToken);
        theCompanionStatus.ShouldBe(ListeningStatus.Paused);

        var stopping = theSlotListener.StopAndDrainAsync().AsTask();
        await Task.Delay(250.Milliseconds(), TestContext.Current.CancellationToken);
        CompanionPauseHandler.Release.Set();
        await stopping.WaitAsync(10.Seconds(), TestContext.Current.CancellationToken);

        (await SpecAssert.ContinuallyAsync(() => theCompanionStatus != ListeningStatus.Accepting, 2.Seconds(),
            cancellation: TestContext.Current.CancellationToken)).ShouldBeTrue("the companion queue stays stopped");
    }

    // The blocks that run the messages, wherever the receiver keeps them
    private static IEnumerable<Block<Envelope>> blocksIn(DurableReceiver receiver)
    {
        var seen = new HashSet<object>(ReferenceEqualityComparer.Instance);
        var queue = new Queue<object?>();
        queue.Enqueue(typeof(DurableReceiver).GetField("_receiver", BindingFlags.NonPublic | BindingFlags.Instance)!
            .GetValue(receiver));

        while (queue.TryDequeue(out var current))
        {
            if (current == null || !seen.Add(current)) continue;
            if (current is Block<Envelope> block) yield return block;

            if (current is IEnumerable items and not string)
            {
                foreach (var item in items) queue.Enqueue(item);
                continue;
            }

            for (var type = current.GetType(); type != null && type != typeof(object); type = type.BaseType)
            {
                foreach (var field in type.GetFields(BindingFlags.NonPublic | BindingFlags.Public | BindingFlags.Instance |
                                                     BindingFlags.DeclaredOnly))
                {
                    var name = field.FieldType.IsArray ? field.FieldType.GetElementType()!.Name : field.FieldType.Name;
                    if (name.Contains("Block") || name.StartsWith("IReadOnlyList") || name.StartsWith("List"))
                    {
                        queue.Enqueue(field.GetValue(current));
                    }
                }
            }
        }
    }
}

public enum PausedBy
{
    ErrorPolicy,
    CircuitBreaker
}

internal class ReleaseRecordingStore : ProbedInboxOutageStore, IMessageStore, IMessageInbox
{
    private int _waiting;

    public ReleaseRecordingStore() => Gate.SetResult();

    /// <summary>Holds every write to the inbox until it is completed</summary>
    public TaskCompletionSource Gate { get; set; } = new();

    public int Waiting => Volatile.Read(ref _waiting);

    public ConcurrentQueue<Guid> HandedBack { get; } = new();

    public new async Task StoreIncomingAsync(Envelope envelope)
    {
        var gate = Gate;
        if (!gate.Task.IsCompleted) Interlocked.Increment(ref _waiting);
        await gate.Task;
        await base.StoreIncomingAsync(envelope);
    }

    public new Task ReassignIncomingAsync(int ownerId, IReadOnlyList<Envelope> incoming)
    {
        if (ownerId == TransportConstants.AnyNode)
        {
            foreach (var envelope in incoming) HandedBack.Enqueue(envelope.Id);
        }

        return Task.CompletedTask;
    }

    // GH-7105. How a receiver hands back what it never ran
    public new Task ReleaseClaimedIncomingAsync(int ownerId, IReadOnlyList<Envelope> incoming) =>
        ReassignIncomingAsync(TransportConstants.AnyNode, incoming);
}

public record CompanionPauseMessage(int Number, bool Fails);

public class CompanionPauseException : Exception;

public static class CompanionPauseHandler
{
    public static ConcurrentQueue<int> Handled { get; } = new();

    /// <summary>GH-7156. What a message with a number below zero waits for</summary>
    public static ManualResetEventSlim Release { get; } = new(true);

    private static int _running;
    public static int Running => Volatile.Read(ref _running);

    public static void Reset()
    {
        Release.Set();
        Volatile.Write(ref _running, 0);
    }

    public static void Handle(CompanionPauseMessage message)
    {
        if (message.Fails) throw new CompanionPauseException();

        if (message.Number < 0)
        {
            Interlocked.Increment(ref _running);
            Release.Wait();
        }

        Handled.Enqueue(message.Number);
    }
}
