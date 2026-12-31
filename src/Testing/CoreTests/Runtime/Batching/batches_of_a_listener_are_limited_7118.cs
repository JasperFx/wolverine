using System.Collections.Concurrent;
using System.Diagnostics;
using JasperFx.Core;
using Microsoft.Extensions.DependencyInjection;
using Microsoft.Extensions.Hosting;
using Shouldly;
using Wolverine;
using Wolverine.Configuration;
using Wolverine.ErrorHandling;
using Wolverine.Runtime;
using Wolverine.Runtime.Batching;
using Wolverine.Runtime.Partitioning;
using Wolverine.Transports;
using Wolverine.Transports.Stub;
using Wolverine.Util;
using Xunit;

namespace CoreTests.Runtime.Batching;

public record LimitedItem7118(int Number);

public record OtherLimitedItem7118(int Number);

public record DroppedItem7118(int Number);

public class LimitedBatches7118
{
    public ConcurrentBag<int> Handled { get; } = new();
    public ConcurrentBag<int> HandledOther { get; } = new();
    public ConcurrentBag<int> BatchSizes { get; } = new();

    /// <summary>The batch handlers wait here</summary>
    public TaskCompletionSource Gate { get; } = new(TaskCreationOptions.RunContinuationsAsynchronously);

    public Func<LimitedItem7118[], Task>? OnBatch { get; set; }
}

public class LimitedBatches7118Handler
{
    public static async Task Handle(LimitedItem7118[] items, LimitedBatches7118 batches)
    {
        await batches.Gate.Task;
        if (batches.OnBatch != null) await batches.OnBatch(items);
        batches.BatchSizes.Add(items.Length);
        foreach (var item in items) batches.Handled.Add(item.Number);
    }

    public static async Task Handle(OtherLimitedItem7118[] items, LimitedBatches7118 batches)
    {
        await batches.Gate.Task;
        foreach (var item in items) batches.HandledOther.Add(item.Number);
    }

    public static void Handle(DroppedItem7118[] items, LimitedBatches7118 batches)
    {
        foreach (var item in items) batches.HandledOther.Add(item.Number);
    }
}

/// <summary>Keeps the even numbers only</summary>
public class DroppingBatcher7118 : IMessageBatcher
{
    public IEnumerable<Envelope> Group(IReadOnlyList<Envelope> envelopes)
    {
        var kept = envelopes.Where(x => ((DroppedItem7118)x.Message!).Number % 2 == 0).ToArray();
        if (kept.Length > 0)
        {
            yield return new Envelope(kept.Select(x => (DroppedItem7118)x.Message!).ToArray(), kept);
        }
    }

    public Type BatchMessageType => typeof(DroppedItem7118[]);
}

/// <summary>
/// GH-7118. In native ack and inline mode a batched message is acknowledged as it enters its batch, so the broker's limit
/// on unsettled deliveries never saw the waiting ones, and the batches could fill the memory. Now the next message waits
/// in front of the batch, unacknowledged, while the listener has its BufferingLimits' worth of messages in batches.
/// </summary>
public class batches_of_a_listener_are_limited_7118 : IAsyncLifetime
{
    private readonly LimitedBatches7118 theBatches = new();
    private readonly List<ListeningAgent> _agents = new();
    private IHost _host = null!;
    private WolverineRuntime theRuntime = null!;

    private int theBatchSize = 5;
    private TimeSpan theTriggerTime = 50.Milliseconds();
    private Action<WolverineOptions> theConfiguration = _ => { };

    public ValueTask InitializeAsync() => ValueTask.CompletedTask;

    public async ValueTask DisposeAsync()
    {
        theBatches.Gate.TrySetResult();
        foreach (var agent in _agents) await agent.DisposeAsync();
        await _host.StopAsync();
        _host.Dispose();
    }

    private async Task<(ListeningAgent Agent, BatchedStubEndpoint Endpoint)> startAsync(EndpointMode mode,
        int maximum, int restart, Action<BatchedStubEndpoint>? configure = null)
    {
        _host = await Host.CreateDefaultBuilder()
            .UseWolverine(opts =>
            {
                opts.Services.AddSingleton(theBatches);
                opts.Discovery.DisableConventionalDiscovery().IncludeType<LimitedBatches7118Handler>();
                opts.Durability.DrainTimeout = 5.Seconds();

                opts.BatchMessagesOf<LimitedItem7118>(x =>
                {
                    x.BatchSize = theBatchSize;
                    x.TriggerTime = theTriggerTime;
                });
                opts.BatchMessagesOf<OtherLimitedItem7118>(x =>
                {
                    x.BatchSize = theBatchSize;
                    x.TriggerTime = theTriggerTime;
                });
                opts.BatchMessagesOf<DroppedItem7118>(x =>
                {
                    x.BatchSize = theBatchSize;
                    x.TriggerTime = theTriggerTime;
                    x.Batcher = new DroppingBatcher7118();
                });

                theConfiguration(opts);
            }).StartAsync(TestContext.Current.CancellationToken);

        theRuntime = (WolverineRuntime)_host.Services.GetRequiredService<IWolverineRuntime>();

        var endpoint = new BatchedStubEndpoint("batched-" + Guid.NewGuid().ToString("N"))
        {
            IsListener = true, Mode = mode, BufferingLimits = new BufferingLimits(maximum, restart),
            MaxDegreeOfParallelism = 5
        };
        configure?.Invoke(endpoint);
        endpoint.Compile(theRuntime);

        var agent = new ListeningAgent(endpoint, theRuntime);
        _agents.Add(agent);
        await agent.StartAsync();
        return (agent, endpoint);
    }

    // Each on its own task, as a broker client does it: an inline listener's delivery is over once it is handled
    private static void deliver<T>(BatchedStubEndpoint endpoint, IEnumerable<T> messages,
        Action<Envelope, int>? configure = null)
    {
        var index = 0;
        foreach (var message in messages)
        {
            var envelope = new Envelope(message!) { MessageType = typeof(T).ToMessageTypeName() };
            configure?.Invoke(envelope, index++);
            _ = Task.Run(async () => await endpoint.Receiver!.ReceivedAsync(endpoint.Listener, envelope));
        }
    }

    private static IEnumerable<LimitedItem7118> items(int start, int count)
        => Enumerable.Range(start, count).Select(x => new LimitedItem7118(x));

    [Theory]
    [InlineData(EndpointMode.NativeAck)]
    [InlineData(EndpointMode.Inline)]
    public async Task messages_over_the_limit_wait_unacknowledged_until_a_batch_is_finished(EndpointMode mode)
    {
        var (agent, endpoint) = await startAsync(mode, 10, 5);

        deliver(endpoint, items(0, 14));

        await waitUntil(() => endpoint.Listener.Completed.Count == 10 && endpoint.BatchMemberLimit.Waiting == 4);
        await Task.Delay(300.Milliseconds(), TestContext.Current.CancellationToken);

        endpoint.Listener.Completed.Count.ShouldBe(10);
        endpoint.BatchMemberLimit.Held.ShouldBe(10);
        theRuntime.BatchingPendingCounts.PendingFor(endpoint.Uri).ShouldBe(10);

        theBatches.Gate.SetResult();

        await waitUntil(() => theBatches.Handled.Count == 14);
        theBatches.Handled.Order().ShouldBe(Enumerable.Range(0, 14));
        await waitUntil(() => endpoint.Listener.Completed.Count == 14 && endpoint.BatchMemberLimit.Held == 0);
        endpoint.Listener.Deferred.ShouldBeEmpty();
        agent.Status.ShouldBe(ListeningStatus.Accepting);
    }

    [Theory]
    [InlineData(EndpointMode.NativeAck)]
    [InlineData(EndpointMode.Inline)]
    public async Task a_batch_bigger_than_the_limit_still_fills_up(EndpointMode mode)
    {
        // Only a full batch runs in this test, never the timer
        theBatchSize = 10;
        theTriggerTime = 10.Minutes();
        theBatches.Gate.SetResult();
        var (_, endpoint) = await startAsync(mode, 4, 2);

        deliver(endpoint, items(0, 10));

        await waitUntil(() => theBatches.Handled.Count == 10);
        theBatches.BatchSizes.ShouldHaveSingleItem().ShouldBe(10);
        endpoint.BatchMemberLimit.Maximum.ShouldBe(10);
    }

    [Theory]
    [InlineData(EndpointMode.NativeAck)]
    [InlineData(EndpointMode.Inline)]
    public async Task every_message_type_of_a_listener_can_still_fill_its_batch(EndpointMode mode)
    {
        theBatchSize = 6;
        theTriggerTime = 10.Minutes();
        theBatches.Gate.SetResult();
        var (_, endpoint) = await startAsync(mode, 4, 2);

        // One short of a batch, so these stay
        deliver(endpoint, items(0, 5));
        await waitUntil(() => endpoint.Listener.Completed.Count == 5);

        deliver(endpoint, Enumerable.Range(0, 6).Select(x => new OtherLimitedItem7118(x)));
        await waitUntil(() => theBatches.HandledOther.Count == 6);
        theBatches.Handled.ShouldBeEmpty();

        deliver(endpoint, items(5, 1));
        await waitUntil(() => theBatches.Handled.Count == 6);
        await waitUntil(() => endpoint.BatchMemberLimit.Held == 0);
    }

    [Theory]
    [InlineData(EndpointMode.NativeAck)]
    [InlineData(EndpointMode.Inline)]
    public async Task a_batch_that_was_half_full_at_the_limit_is_triggered(EndpointMode mode)
    {
        var (_, endpoint) = await startAsync(mode, 7, 3);

        // A full batch of 5, and 2 of the next
        deliver(endpoint, items(0, 12));
        await waitUntil(() => endpoint.Listener.Completed.Count == 7 && endpoint.BatchMemberLimit.Waiting > 0);

        theBatches.Gate.SetResult();
        await waitUntil(() => theBatches.Handled.Count == 12);
        theBatches.Handled.Order().ShouldBe(Enumerable.Range(0, 12));
        await waitUntil(() => endpoint.BatchMemberLimit.Held == 0);
    }

    [Theory]
    [InlineData(EndpointMode.NativeAck)]
    [InlineData(EndpointMode.Inline)]
    public async Task a_stop_hands_the_waiting_messages_back_at_once(EndpointMode mode)
    {
        var (agent, endpoint) = await startAsync(mode, 5, 2);
        deliver(endpoint, items(0, 8));
        await waitUntil(() => endpoint.Listener.Completed.Count == 5 && endpoint.BatchMemberLimit.Waiting == 3);

        var watch = Stopwatch.StartNew();
        await agent.StopAndDrainAsync();

        // Well inside the drain timeout, though the batch in front of them is still busy
        watch.Elapsed.ShouldBeLessThan(3.Seconds());
        await waitUntil(() => endpoint.Listener.Deferred.Count == 3);

        // Not acknowledged, and neither a failure nor an attempt
        endpoint.Listener.Completed.Count.ShouldBe(5);
        endpoint.Listener.Deferred.ShouldAllBe(x => x.Attempts == 0 && !x.InBatch);
        endpoint.BatchMemberLimit.Waiting.ShouldBe(0);
        endpoint.BatchMemberLimit.Held.ShouldBe(5);
    }

    [Theory]
    [InlineData(EndpointMode.NativeAck)]
    [InlineData(EndpointMode.Inline)]
    public async Task a_pause_hands_the_waiting_messages_back_and_the_restarted_listener_goes_on(EndpointMode mode)
    {
        var (agent, endpoint) = await startAsync(mode, 5, 2);
        deliver(endpoint, items(0, 8));
        await waitUntil(() => endpoint.Listener.Completed.Count == 5 && endpoint.BatchMemberLimit.Waiting == 3);

        // The pause an error policy or a rate limit asks for, which does not wait for the messages in flight
        await agent.PauseAsync(1.Hours());
        await waitUntil(() => endpoint.Listener.Deferred.Count == 3);

        await agent.StartAsync();
        agent.Status.ShouldBe(ListeningStatus.Accepting);

        // The batch from before the pause still counts, and the wait works as before
        endpoint.Listener.Completed.Clear();
        deliver(endpoint, endpoint.Listener.Deferred.Select(x => (LimitedItem7118)x.Message!).ToArray());
        await waitUntil(() => endpoint.BatchMemberLimit.Waiting == 3);

        theBatches.Gate.SetResult();
        await waitUntil(() => theBatches.Handled.Count == 8);
        theBatches.Handled.Order().ShouldBe(Enumerable.Range(0, 8));
        await waitUntil(() => endpoint.Listener.Completed.Count == 3 && endpoint.BatchMemberLimit.Held == 0);
    }

    [Theory]
    [InlineData(EndpointMode.NativeAck)]
    [InlineData(EndpointMode.Inline)]
    public async Task the_wait_is_not_part_of_the_execution_timeout(EndpointMode mode)
    {
        theConfiguration = opts => opts.DefaultExecutionTimeout = 500.Milliseconds();
        var (_, endpoint) = await startAsync(mode, 5, 2);

        // The batch handler must not time out itself
        theBatches.OnBatch = _ => Task.CompletedTask;
        endpoint.BatchMemberLimit.Maximum.ShouldBe(5);

        // Holds every place without a batch that could time out
        var blockers = Enumerable.Range(0, 5).Select(_ => new Envelope()).ToArray();
        var batching = theRuntime.Options.BatchDefinitions.Single(x => x.ElementType == typeof(LimitedItem7118));
        foreach (var blocker in blockers)
        {
            (await endpoint.BatchMemberLimit.TryEnterAsync(blocker, batching, CancellationToken.None,
                CancellationToken.None)).ShouldBeTrue();
        }

        theBatches.Gate.SetResult();
        deliver(endpoint, items(0, 3));
        await waitUntil(() => endpoint.BatchMemberLimit.Waiting == 3);
        await Task.Delay(1500.Milliseconds(), TestContext.Current.CancellationToken);
        endpoint.Listener.Completed.ShouldBeEmpty();

        foreach (var blocker in blockers) blocker.ReleaseBatchPlace();

        await waitUntil(() => theBatches.Handled.Count == 3);
        await waitUntil(() => endpoint.Listener.Completed.Count == 3);
        endpoint.Listener.Completed.ShouldAllBe(x => x.Attempts == 1);
        endpoint.Listener.Deferred.ShouldBeEmpty();
    }

    [Theory]
    [InlineData(EndpointMode.NativeAck)]
    [InlineData(EndpointMode.Inline)]
    public async Task batches_that_fail_give_their_places_back(EndpointMode mode)
    {
        theConfiguration = opts => opts.Policies.OnException<DivideByZeroException>().RetryOnce();
        theBatches.Gate.SetResult();

        // Every batch fails once and is retried, and the batches with a 7 in them are dead lettered
        var seen = new ConcurrentDictionary<int, bool>();
        theBatches.OnBatch = batch =>
        {
            if (seen.TryAdd(batch[0].Number, true) || batch.Any(x => x.Number == 7)) throw new DivideByZeroException();
            return Task.CompletedTask;
        };

        var (_, endpoint) = await startAsync(mode, 5, 2);
        deliver(endpoint, items(0, 23));

        await waitUntil(() => endpoint.Listener.Completed.Count == 23 && endpoint.BatchMemberLimit.Held == 0);
        theBatches.Handled.Count.ShouldBeInRange(18, 22);
        endpoint.Listener.Deferred.ShouldBeEmpty();
    }

    [Theory]
    [InlineData(EndpointMode.NativeAck)]
    [InlineData(EndpointMode.Inline)]
    public async Task a_batch_handler_can_send_to_its_own_listener(EndpointMode mode)
    {
        theBatches.Gate.SetResult();
        var (_, endpoint) = await startAsync(mode, 5, 2);
        theBatches.OnBatch = batch =>
        {
            // Another round, arriving over the same listener
            deliver(endpoint, batch.Where(x => x.Number < 40).Select(x => new LimitedItem7118(x.Number + 20)));
            return Task.CompletedTask;
        };

        deliver(endpoint, items(0, 20));

        await waitUntil(() => theBatches.Handled.Count == 60);
        theBatches.Handled.Order().ShouldBe(Enumerable.Range(0, 60));
        await waitUntil(() => endpoint.BatchMemberLimit.Held == 0);
    }

    [Fact]
    public async Task leases_are_renewed_while_a_message_waits_in_front_of_its_batch()
    {
        var (_, endpoint) = await startAsync(EndpointMode.NativeAck, 5, 2);
        deliver(endpoint, items(0, 8));
        await waitUntil(() => endpoint.Listener.Completed.Count == 5 && endpoint.BatchMemberLimit.Waiting == 3);

        await waitUntil(() => endpoint.Listener.Renewals.Count(x => x.Value >= 2) >= 3);

        // Only the three that wait. The others are acknowledged, so there is nothing left to renew
        var waiting = endpoint.Listener.Renewals.Where(x => x.Value >= 2).Select(x => x.Key).ToArray();
        waiting.Intersect(endpoint.Listener.Completed.Select(x => x.Id)).ShouldBeEmpty();
    }

    [Fact]
    public async Task partitioned_lanes_go_on_after_waiting()
    {
        theConfiguration = opts => opts.MessagePartitioning.ByMessage<LimitedItem7118>(x => (x.Number % 7).ToString());
        var (_, endpoint) = await startAsync(EndpointMode.NativeAck, 5, 2,
            x => x.GroupShardingSlotNumber = PartitionSlots.Three);

        deliver(endpoint, items(0, 40));
        await waitUntil(() => endpoint.BatchMemberLimit.Held == 5 && endpoint.BatchMemberLimit.Waiting > 0);

        theBatches.Gate.SetResult();
        await waitUntil(() => theBatches.Handled.Count == 40);
        theBatches.Handled.Order().ShouldBe(Enumerable.Range(0, 40));
    }

    [Theory]
    [InlineData(EndpointMode.NativeAck)]
    [InlineData(EndpointMode.Inline)]
    public async Task messages_a_custom_batcher_leaves_out_do_not_keep_their_places(EndpointMode mode)
    {
        theBatches.Gate.SetResult();
        var (_, endpoint) = await startAsync(mode, 5, 2);

        deliver(endpoint, Enumerable.Range(0, 60).Select(x => new DroppedItem7118(x)));

        await waitUntil(() => theBatches.HandledOther.Count == 30);
        await waitUntil(() => endpoint.Listener.Completed.Count == 60 && endpoint.BatchMemberLimit.Held == 0);
        theRuntime.BatchingPendingCounts.PendingFor(endpoint.Uri).ShouldBe(0);
    }

    [Theory]
    [InlineData(EndpointMode.NativeAck)]
    [InlineData(EndpointMode.Inline)]
    public async Task raising_the_limit_lets_waiting_messages_in_at_once_7130(EndpointMode mode)
    {
        var (_, endpoint) = await startAsync(mode, 5, 2);
        deliver(endpoint, items(0, 12));
        await waitUntil(() => endpoint.Listener.Completed.Count == 5 && endpoint.BatchMemberLimit.Waiting > 0);

        // The batches in front of them are still busy
        endpoint.BufferingLimits = new BufferingLimits(20, 10);

        await waitUntil(() => endpoint.Listener.Completed.Count == 12);
        endpoint.BatchMemberLimit.Maximum.ShouldBe(20);
        endpoint.BatchMemberLimit.Held.ShouldBe(12);

        theBatches.Gate.SetResult();
        await waitUntil(() => theBatches.Handled.Count == 12 && endpoint.BatchMemberLimit.Held == 0);
    }

    [Fact]
    public async Task lowering_the_limit_waits_for_the_messages_in_batches_7130()
    {
        var (_, endpoint) = await startAsync(EndpointMode.NativeAck, 10, 5);
        var limit = endpoint.BatchMemberLimit;
        var members = await enterAsync(limit, 8);

        endpoint.BufferingLimits = new BufferingLimits(6, 3);

        // The messages in batches keep their places
        limit.Maximum.ShouldBe(6);
        limit.Held.ShouldBe(8);

        using var stopping = new CancellationTokenSource();
        var next = new Envelope();
        var entering = limit.TryEnterAsync(next, theItemBatching, stopping.Token, CancellationToken.None).AsTask();

        // Down to the new limit, so there is still no room
        members[0].ReleaseBatchPlace();
        members[1].ReleaseBatchPlace();
        limit.Held.ShouldBe(6);
        limit.Waiting.ShouldBe(1);

        members[2].ReleaseBatchPlace();
        (await entering.WaitAsync(5.Seconds(), TestContext.Current.CancellationToken)).ShouldBeTrue();
        limit.Held.ShouldBe(6);

        foreach (var member in members.Append(next)) member.ReleaseBatchPlace();
        limit.Held.ShouldBe(0);

        // And exactly the new number fits
        await enterAsync(limit, 6);
        await stopping.CancelAsync();
        (await limit.TryEnterAsync(new Envelope(), theItemBatching, stopping.Token, CancellationToken.None))
            .ShouldBeFalse();
    }

    [Fact]
    public async Task raising_the_limit_again_before_the_batches_are_finished_7130()
    {
        var (_, endpoint) = await startAsync(EndpointMode.NativeAck, 10, 5);
        var limit = endpoint.BatchMemberLimit;
        var members = await enterAsync(limit, 10);

        endpoint.BufferingLimits = new BufferingLimits(5, 2);
        endpoint.BufferingLimits = new BufferingLimits(12, 6);

        limit.Held.ShouldBe(10);
        members.AddRange(await enterAsync(limit, 2));

        var stopped = new CancellationToken(true);
        (await limit.TryEnterAsync(new Envelope(), theItemBatching, stopped, CancellationToken.None)).ShouldBeFalse();

        foreach (var member in members) member.ReleaseBatchPlace();
        limit.Held.ShouldBe(0);
    }

    [Fact]
    public async Task lowering_the_limit_leaves_room_for_every_batch_7130()
    {
        var (_, endpoint) = await startAsync(EndpointMode.NativeAck, 20, 10);
        var limit = endpoint.BatchMemberLimit;

        // Two message types with batches of 5
        var other = theRuntime.Options.BatchDefinitions.Single(x => x.ElementType == typeof(OtherLimitedItem7118));
        await enterAsync(limit, 1);
        (await limit.TryEnterAsync(new Envelope(), other, CancellationToken.None, CancellationToken.None))
            .ShouldBeTrue();

        endpoint.BufferingLimits = new BufferingLimits(3, 1);

        limit.Maximum.ShouldBe(10);
        await enterAsync(limit, 8);
        limit.Held.ShouldBe(10);
    }

    [Fact]
    public async Task a_change_while_the_limit_is_built_is_not_lost_7130()
    {
        await startAsync(EndpointMode.NativeAck, 10, 5);

        for (var i = 0; i < 2000; i++)
        {
            var endpoint = new BatchedStubEndpoint("changing") { BufferingLimits = new BufferingLimits(10, 5) };
            using var start = new Barrier(2);

            var building = Task.Run(() =>
            {
                start.SignalAndWait();
                return endpoint.BatchMemberLimit;
            }, TestContext.Current.CancellationToken);
            var changing = Task.Run(() =>
            {
                start.SignalAndWait();
                endpoint.BufferingLimits = new BufferingLimits(20, 10);
            }, TestContext.Current.CancellationToken);

            await Task.WhenAll(building, changing);
            endpoint.BatchMemberLimit.Maximum.ShouldBe(20);
        }
    }

    private BatchingOptions theItemBatching
        => theRuntime.Options.BatchDefinitions.Single(x => x.ElementType == typeof(LimitedItem7118));

    // Members of a batch that is never finished by itself
    private async Task<List<Envelope>> enterAsync(BatchMemberLimit limit, int count)
    {
        using var timeout = new CancellationTokenSource(5.Seconds());
        var members = new List<Envelope>();
        for (var i = 0; i < count; i++)
        {
            var member = new Envelope();
            (await limit.TryEnterAsync(member, theItemBatching, timeout.Token, CancellationToken.None)).ShouldBeTrue();
            members.Add(member);
        }

        return members;
    }

    [Fact]
    public async Task a_buffered_listener_does_not_wait()
    {
        // Back pressure stops this listener at its limit instead, as before. Checked every 2 seconds, so not yet
        var (agent, endpoint) = await startAsync(EndpointMode.BufferedInMemory, 10, 5);
        agent.BackPressure!.Dispose();

        deliver(endpoint, items(0, 30));

        await waitUntil(() => theRuntime.BatchingPendingCounts.PendingFor(endpoint.Uri) == 30);
        endpoint.BatchMemberLimit.Held.ShouldBe(0);
    }

    private static async Task waitUntil(Func<bool> condition,
        [System.Runtime.CompilerServices.CallerArgumentExpression(nameof(condition))] string? what = null)
    {
        var watch = Stopwatch.StartNew();
        while (!condition())
        {
            if (watch.Elapsed > 10.Seconds()) throw new TimeoutException("Timed out waiting for " + what);
            await Task.Delay(10);
        }
    }

    private class BatchedStubEndpoint : StubEndpoint
    {
        public BatchedStubEndpoint(string name) : base(name, new StubTransport())
        {
            Listener = new SettlingListener(Uri);
        }

        public IReceiver? Receiver { get; private set; }
        public SettlingListener Listener { get; }

        protected override bool supportsNativeAck => true;

        public override ValueTask<IListener> BuildListenerAsync(IWolverineRuntime runtime, IReceiver receiver)
        {
            Receiver = receiver;
            return ValueTask.FromResult<IListener>(Listener);
        }
    }

    private class SettlingListener(Uri address) : IListener, ISupportLeaseRenewal
    {
        public ConcurrentDictionary<Guid, int> Renewals { get; } = new();

        // Renewed every second
        public TimeSpan LeaseDuration => 2.Seconds();
        public TimeSpan MaximumLeaseExtension => 1.Hours();

        public ValueTask<IReadOnlyList<Envelope>> RenewLeasesAsync(IReadOnlyList<Envelope> envelopes,
            CancellationToken token)
        {
            foreach (var envelope in envelopes) Renewals.AddOrUpdate(envelope.Id, 1, (_, count) => count + 1);
            return ValueTask.FromResult<IReadOnlyList<Envelope>>([]);
        }

        public ConcurrentBag<Envelope> Completed { get; } = new();
        public ConcurrentBag<Envelope> Deferred { get; } = new();

        public Uri Address { get; } = address;
        public IHandlerPipeline? Pipeline => null;

        public ValueTask CompleteAsync(Envelope envelope)
        {
            Completed.Add(envelope);
            return ValueTask.CompletedTask;
        }

        public ValueTask DeferAsync(Envelope envelope)
        {
            Deferred.Add(envelope);
            return ValueTask.CompletedTask;
        }

        public ValueTask StopAsync() => ValueTask.CompletedTask;
        public ValueTask DisposeAsync() => ValueTask.CompletedTask;
    }
}
