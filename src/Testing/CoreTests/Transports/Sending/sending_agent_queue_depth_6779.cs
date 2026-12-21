using JasperFx.Core;
using Microsoft.Extensions.Logging.Abstractions;
using NSubstitute;
using Wolverine.ComplianceTests;
using Wolverine.Logging;
using Wolverine.Transports;
using Wolverine.Transports.Local;
using Wolverine.Transports.Sending;
using Xunit;

namespace CoreTests.Transports.Sending;

/// <summary>
///     GH-6779. A sending agent counts the envelopes it holds in memory and in flight, so outbox recovery can stop
///     claiming more of a destination's outbox than the agent can send. Handed over, the envelope counts; sent, failed
///     for good or set aside for retry while latched, it no longer does. Retried by the agent, it is still one envelope
/// </summary>
public class sending_agent_queue_depth_6779 : IAsyncDisposable
{
    private readonly LocalQueue theEndpoint = new("queue-depth-6779")
    {
        PingIntervalForCircuitResume = 1.Hours()
    };

    private readonly List<IAsyncDisposable> _disposables = [];

    private BufferedSendingAgent agentFor(ISender sender)
    {
        var agent = new BufferedSendingAgent(NullLogger.Instance, Substitute.For<IMessageTracker>(), sender,
            new DurabilitySettings(), theEndpoint);
        _disposables.Add(agent);
        return agent;
    }

    public async ValueTask DisposeAsync()
    {
        foreach (var disposable in _disposables) await disposable.DisposeAsync();
    }

    private static async Task waitUntilAsync(Func<bool> condition)
    {
        using var timeout = new CancellationTokenSource(10.Seconds());
        while (!condition()) await Task.Delay(10, timeout.Token);
    }

    [Fact]
    public async Task an_envelope_counts_while_it_is_being_sent()
    {
        var sender = new GatedSender();
        var agent = agentFor(sender);

        var sends = Enumerable.Range(0, 3).Select(_ => agent.EnqueueOutgoingAsync(ObjectMother.Envelope()).AsTask())
            .ToArray();

        await waitUntilAsync(() => sender.Inside == 3);
        agent.QueueDepth.ShouldBe(3);

        sender.Open();
        await Task.WhenAll(sends);

        agent.QueueDepth.ShouldBe(0);
    }

    [Fact]
    public async Task an_envelope_the_agent_sends_again_after_a_failure_is_still_one_envelope()
    {
        var sender = new GatedSender { FailuresToGo = 1 };
        sender.Open();
        var agent = agentFor(sender);
        sender.Agent = agent;

        await agent.EnqueueOutgoingAsync(ObjectMother.Envelope());

        // The first attempt failed and the agent sent it again from inside the first send
        sender.DepthOnEachAttempt.ShouldBe([1, 1]);
        agent.QueueDepth.ShouldBe(0);
        agent.Latched.ShouldBeFalse();
    }

    [Fact]
    public async Task an_envelope_set_aside_for_retry_when_the_agent_latches_no_longer_counts()
    {
        theEndpoint.FailuresBeforeCircuitBreaks = 1;
        var agent = agentFor(new AlwaysFailingSender());

        await agent.EnqueueOutgoingAsync(ObjectMother.Envelope());

        agent.Latched.ShouldBeTrue();
        agent.QueueDepth.ShouldBe(0);
    }

    [Fact]
    public async Task what_a_batched_sender_holds_counts_once()
    {
        var protocol = new GatedProtocol();
        var sender = new BatchedSender(theEndpoint, protocol, CancellationToken.None, NullLogger.Instance);
        var agent = agentFor(sender);
        sender.RegisterCallback(agent);

        for (var i = 0; i < 5; i++) await agent.EnqueueOutgoingAsync(ObjectMother.Envelope());

        // Handed over and waiting in the batching, counted by the sender and not by the agent as well
        await waitUntilAsync(() => protocol.Inside == 1);
        agent.QueueDepth.ShouldBe(5);

        protocol.Open();
        await waitUntilAsync(() => agent.QueueDepth == 0);
        protocol.Sent.Count.ShouldBe(5);
    }

    [Fact]
    public async Task a_batch_that_fails_counts_again_when_it_is_sent_again_and_not_once_it_succeeds()
    {
        var protocol = new GatedProtocol { FailuresToGo = 1 };
        protocol.Open();
        var sender = new BatchedSender(theEndpoint, protocol, CancellationToken.None, NullLogger.Instance);
        var agent = agentFor(sender);
        sender.RegisterCallback(agent);
        protocol.Agent = agent;

        for (var i = 0; i < 5; i++) await agent.EnqueueOutgoingAsync(ObjectMother.Envelope());

        await waitUntilAsync(() => protocol.Sent.Count == 5);
        await waitUntilAsync(() => agent.QueueDepth == 0);

        // The same five envelopes each time, never ten
        protocol.DepthOnEachAttempt.ShouldBe([5, 5]);
    }

    [Fact]
    public async Task an_inline_agent_counts_the_sends_in_progress()
    {
        var sender = new GatedSender();
        var agent = new InlineSendingAgent(NullLogger.Instance, sender, theEndpoint, Substitute.For<IMessageTracker>(),
            new DurabilitySettings());
        _disposables.Add(agent);

        var send = agent.EnqueueOutgoingAsync(ObjectMother.Envelope()).AsTask();
        await waitUntilAsync(() => sender.Inside == 1);
        agent.QueueDepth.ShouldBe(1);

        sender.Open();
        await send;
        agent.QueueDepth.ShouldBe(0);
    }

    /// <summary>
    ///     The retry block a sending agent posts to runs the first attempt inline and queues the retries of an attempt
    ///     that throws. A SendingAgent's send never throws: it sends a failed envelope again itself, inside the call
    ///     that handed it over and is still counting it, so nothing is ever left waiting in the retry block uncounted
    /// </summary>
    [Fact]
    public async Task a_sending_agent_never_leaves_a_failed_send_waiting_uncounted_in_its_retry_block()
    {
        var sender = new GatedSender { FailuresToGo = 1 };
        sender.Open();
        var agent = agentFor(sender);

        await agent.EnqueueOutgoingAsync(ObjectMother.Envelope());

        // Both attempts were made before the hand-off returned
        sender.Attempts.ShouldBe(2);
        agent.QueueDepth.ShouldBe(0);
    }

    [Fact]
    public async Task an_inline_agent_counts_an_envelope_waiting_in_the_retry_block_for_another_attempt()
    {
        var sender = new GatedSender { FailuresToGo = 1 };
        sender.Open();
        var agent = new InlineSendingAgent(NullLogger.Instance, sender, theEndpoint, Substitute.For<IMessageTracker>(),
            new DurabilitySettings());
        _disposables.Add(agent);

        // The inline attempt failed, and the retry block holds the envelope for its next attempt
        await agent.EnqueueOutgoingAsync(ObjectMother.Envelope());
        sender.Attempts.ShouldBe(1);
        agent.QueueDepth.ShouldBe(1);

        await waitUntilAsync(() => sender.Attempts == 2);
        await waitUntilAsync(() => agent.QueueDepth == 0);
    }

    [Fact]
    public async Task an_inline_agent_lets_go_of_an_envelope_the_retry_block_gives_up_on()
    {
        var sender = new GatedSender { FailuresToGo = int.MaxValue };
        sender.Open();
        var agent = new InlineSendingAgent(NullLogger.Instance, sender, theEndpoint, Substitute.For<IMessageTracker>(),
            new DurabilitySettings());
        _disposables.Add(agent);

        await agent.EnqueueOutgoingAsync(ObjectMother.Envelope());
        agent.QueueDepth.ShouldBe(1);

        // The inline attempt and the retry block's three
        await waitUntilAsync(() => sender.Attempts == 4);
        await waitUntilAsync(() => agent.QueueDepth == 0);
    }

    [Fact]
    public async Task a_tenanted_sender_adds_up_the_senders_beneath_it_counting_each_once()
    {
        var defaultSender = new FixedDepthSender(3);
        var tenanted = new TenantedSender("stub://tenanted".ToUri(), TenantedIdBehavior.FallbackToDefault, defaultSender);
        tenanted.RegisterSender("red", new FixedDepthSender(4));

        // Falls back to the default sender, and is remembered as it
        await tenanted.SendAsync(new Envelope { TenantId = "blue" });

        tenanted.QueueDepth.ShouldBe(7);
    }

    private class GatedSender : ISender
    {
        private readonly TaskCompletionSource _open = new(TaskCreationOptions.RunContinuationsAsynchronously);
        private int _inside;

        public int Inside => Volatile.Read(ref _inside);
        private int _attempts;
        public int Attempts => Volatile.Read(ref _attempts);
        public int FailuresToGo { get; set; }
        public ISendingQueueDepth? Agent { get; set; }
        public List<int> DepthOnEachAttempt { get; } = [];

        public void Open() => _open.TrySetResult();

        public bool SupportsNativeScheduledSend => false;
        public Uri Destination { get; } = "stub://gated-6779".ToUri();
        public Task<bool> PingAsync() => Task.FromResult(true);

        public async ValueTask SendAsync(Envelope envelope)
        {
            if (Agent != null) DepthOnEachAttempt.Add(Agent.QueueDepth);

            Interlocked.Increment(ref _inside);
            try
            {
                await _open.Task;
            }
            finally
            {
                Interlocked.Decrement(ref _inside);
            }

            Interlocked.Increment(ref _attempts);
            if (FailuresToGo-- > 0) throw new InvalidOperationException("Not this time");
        }
    }

    private class GatedProtocol : ISenderProtocol
    {
        private readonly TaskCompletionSource _open = new(TaskCreationOptions.RunContinuationsAsynchronously);
        private int _inside;

        public int Inside => Volatile.Read(ref _inside);
        public int FailuresToGo { get; set; }
        public ISendingQueueDepth? Agent { get; set; }
        public List<int> DepthOnEachAttempt { get; } = [];
        public List<Envelope> Sent { get; } = [];

        public void Open() => _open.TrySetResult();

        public async Task SendBatchAsync(ISenderCallback callback, OutgoingMessageBatch batch)
        {
            if (Agent != null) DepthOnEachAttempt.Add(Agent.QueueDepth);

            Interlocked.Increment(ref _inside);
            try
            {
                await _open.Task;
            }
            finally
            {
                Interlocked.Decrement(ref _inside);
            }

            if (FailuresToGo-- > 0) throw new InvalidOperationException("Not this time");

            lock (Sent) Sent.AddRange(batch.Messages);
            await callback.MarkSuccessfulAsync(batch);
        }
    }

    private class FixedDepthSender(int depth) : ISender, ISendingQueueDepth
    {
        public int QueueDepth => depth;
        public bool SupportsNativeScheduledSend => false;
        public Uri Destination { get; } = "stub://fixed".ToUri();
        public Task<bool> PingAsync() => Task.FromResult(true);
        public ValueTask SendAsync(Envelope envelope) => ValueTask.CompletedTask;
    }
}
