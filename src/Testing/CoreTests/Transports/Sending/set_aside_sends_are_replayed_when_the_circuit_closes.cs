using Bobcat;
using JasperFx.Core;
using Microsoft.Extensions.Logging.Abstractions;
using NSubstitute;
using Shouldly;
using Wolverine.ComplianceTests;
using Wolverine.Logging;
using Wolverine.Persistence.Durability;
using Wolverine.Transports;
using Wolverine.Transports.Local;
using Wolverine.Transports.Sending;
using Xunit;

namespace CoreTests.Transports.Sending;

/// <summary>
///     A sending agent sets failed envelopes aside while its circuit is open. Whatever closes the circuit has to send
///     them again: the circuit watcher's ping, but also a batch the <see cref="BatchedSender" /> was already holding that
///     gets through before the next ping. That batch used to close the circuit and stop the watcher without sending what
///     was set aside, so it stayed in memory until some later outage happened to replay it
/// </summary>
public class set_aside_sends_are_replayed_when_the_circuit_closes : IAsyncDisposable
{
    // Long enough that the circuit watcher never pings during a test, unless the test shortens it
    private readonly LocalQueue theEndpoint = new("set-aside-sends")
    {
        PingIntervalForCircuitResume = 1.Hours(),
        MessageBatchSize = 1
    };

    private readonly DurabilitySettings theSettings = new();
    private readonly List<IAsyncDisposable> _disposables = [];

    public async ValueTask DisposeAsync()
    {
        foreach (var disposable in _disposables) await disposable.DisposeAsync();
    }

    private T agentFor<T>(ISenderProtocol protocol, Func<ISender, T> build) where T : SendingAgent
    {
        var sender = new BatchedSender(theEndpoint, protocol, CancellationToken.None, NullLogger.Instance);
        var agent = build(sender);
        sender.RegisterCallback(agent);
        _disposables.Add(agent);
        return agent;
    }

    private BufferedSendingAgent bufferedAgentFor(ISenderProtocol protocol) => agentFor(protocol,
        sender => new BufferedSendingAgent(NullLogger.Instance, Substitute.For<IMessageTracker>(), sender, theSettings,
            theEndpoint));

    private static async Task<Envelope[]> enqueueAsync(SendingAgent agent, int count)
    {
        var envelopes = Enumerable.Range(0, count).Select(_ => ObjectMother.Envelope()).ToArray();
        foreach (var envelope in envelopes) await agent.EnqueueOutgoingAsync(envelope);
        return envelopes;
    }

    private static async Task waitUntilAsync(Func<bool> condition, string description)
    {
        var deadline = DateTime.UtcNow.Add(5.Seconds());
        while (!condition())
        {
            if (DateTime.UtcNow > deadline) throw new TimeoutException($"Timed out waiting until {description}");
            await Task.Delay(10, TestContext.Current.CancellationToken);
        }
    }

    private static async Task assertEachSentOnceAsync(StubProtocol protocol, Envelope[] envelopes)
    {
        await waitUntilAsync(() => protocol.SentIds.Length >= envelopes.Length,
            $"{envelopes.Length} envelopes are sent, {protocol.SentIds.Length} were at first");

        // Long enough for a second send of any of them to show up
        (await SpecAssert.ContinuallyAsync(() => protocol.SentIds.Length == envelopes.Length, TimeSpan.FromMilliseconds(100), cancellation: TestContext.Current.CancellationToken)).ShouldBeTrue("no envelope is sent a second time within 100ms");
        protocol.SentIds.ShouldBe(envelopes.Select(x => x.Id), ignoreOrder: true);
    }

    // With the default FailuresBeforeCircuitBreaks of 3 the first two failures are sent again right away. The third
    // opens the circuit, and it and any failure after it are set aside
    [Theory]
    [InlineData(3)]
    [InlineData(4)]
    [InlineData(6)]
    public async Task a_batch_that_gets_through_while_the_circuit_is_open(int failures)
    {
        theEndpoint.FailuresBeforeCircuitBreaks.ShouldBe(3);

        var protocol = new ProbingProtocol { FailuresToGo = failures };
        var agent = bufferedAgentFor(protocol);

        // Nothing is sent until every envelope is waiting in the sender
        var envelopes = await enqueueAsync(agent, Math.Max(4, failures));
        protocol.Open();

        await assertEachSentOnceAsync(protocol, envelopes);
        agent.Latched.ShouldBeFalse();
    }

    [Fact]
    public async Task what_was_set_aside_is_replayed_in_the_order_it_was_set_aside()
    {
        theEndpoint.FailuresBeforeCircuitBreaks = 1;

        var protocol = new ProbingProtocol { FailuresToGo = 5 };
        var agent = bufferedAgentFor(protocol);

        var envelopes = await enqueueAsync(agent, 6);
        protocol.Open();

        await assertEachSentOnceAsync(protocol, envelopes);

        // The first five were set aside, and the sixth got through and closed the circuit
        protocol.SentIds.ShouldBe([envelopes[5].Id, .. envelopes.Take(5).Select(x => x.Id)]);
    }

    /// <summary>
    ///     The resume probe of a protocol that cannot ping its broker is a batch of its own, so its success reaches the
    ///     agent as any other batch's does, and stops the circuit watcher before the watcher can resume the agent
    /// </summary>
    [Fact]
    public async Task a_ping_sent_through_a_protocol_that_cannot_probe_its_broker()
    {
        theEndpoint.FailuresBeforeCircuitBreaks = 1;
        theEndpoint.PingIntervalForCircuitResume = 100.Milliseconds();

        var protocol = new StubProtocol { FailuresToGo = 3 };
        var agent = bufferedAgentFor(protocol);

        var envelopes = await enqueueAsync(agent, 3);
        protocol.Open();

        await assertEachSentOnceAsync(protocol, envelopes);
        agent.Latched.ShouldBeFalse();
    }

    /// <summary>
    ///     A batch that failed while the circuit was open, but is only set aside once the circuit has closed and what was
    ///     set aside before has been replayed
    /// </summary>
    [Fact]
    public async Task a_buffered_envelope_set_aside_after_the_replay_has_run()
    {
        var gate = new SetAsideGate();
        await setAsideAfterTheReplayAsync(gate, protocol => agentFor(protocol,
            sender => new GatedBufferedAgent(gate, sender, theSettings, theEndpoint)));
    }

    /// <summary>
    ///     A durable envelope still has its outbox row, but the row belongs to this node, and outbox recovery only takes
    ///     rows that belong to no node. Only <see cref="DurabilitySettings.OutboxStaleTime" /> would release it, an hour
    ///     later by default
    /// </summary>
    [Fact]
    public async Task a_durable_envelope_set_aside_after_the_replay_has_run()
    {
        var gate = new SetAsideGate();
        await setAsideAfterTheReplayAsync(gate, protocol => agentFor(protocol,
            sender => new GatedDurableAgent(gate, sender, theSettings, theEndpoint)));
    }

    private async Task setAsideAfterTheReplayAsync(SetAsideGate gate, Func<ISenderProtocol, SendingAgent> build)
    {
        theEndpoint.FailuresBeforeCircuitBreaks = 1;

        var protocol = new ProbingProtocol { FailuresToGo = 1 };
        protocol.Open();
        var agent = build(protocol);

        var envelopes = await enqueueAsync(agent, 1);
        await gate.Reached.WaitAsync(5.Seconds(), TestContext.Current.CancellationToken);
        agent.Latched.ShouldBeTrue();

        await agent.ResumeSendingAsync();
        gate.Release();

        await assertEachSentOnceAsync(protocol, envelopes);
        agent.Latched.ShouldBeFalse();
    }

    [Fact]
    public async Task a_durable_agent_keeps_its_circuit_open_until_a_ping_gets_through_and_then_sends_everything()
    {
        var protocol = new ProbingProtocol { FailuresToGo = 3 };
        var agent = agentFor(protocol, sender => new DurableSendingAgent(sender, theSettings, NullLogger.Instance,
            Substitute.For<IMessageTracker>(), Substitute.For<IMessageOutbox>(), theEndpoint));

        var envelopes = await enqueueAsync(agent, 4);
        protocol.Open();

        // The fourth and the two sent again get through, and none of them closes a durable agent's circuit
        await waitUntilAsync(() => protocol.SentIds.Length == 3, "three envelopes are sent");
        agent.Latched.ShouldBeTrue();
        (await agent.HeldEnvelopeIdsAsync()).ShouldBe([envelopes[2].Id]);

        await agent.ResumeSendingAsync();

        await assertEachSentOnceAsync(protocol, envelopes);
        (await agent.HeldEnvelopeIdsAsync()).ShouldBeEmpty();
    }

    [Fact]
    public async Task nothing_is_lost_when_envelopes_are_set_aside_concurrently()
    {
        const int writers = 8;
        const int each = 500;
        theEndpoint.MaximumEnvelopeRetryStorage = writers * each;

        var protocol = new ProbingProtocol();
        protocol.Open();
        var agent = bufferedAgentFor(protocol);
        await agent.LatchAndDrainAsync();

        var envelopes = Enumerable.Range(0, writers * each).Select(_ => ObjectMother.Envelope()).ToArray();
        using var start = new Barrier(writers);
        await Task.WhenAll(envelopes.Chunk(each).Select(chunk => Task.Factory.StartNew(() =>
        {
            start.SignalAndWait();
            foreach (var envelope in chunk)
            {
                agent.EnqueueForRetryAsync(new OutgoingMessageBatch(theEndpoint.Uri, [envelope])).GetAwaiter()
                    .GetResult();
            }
        }, CancellationToken.None, TaskCreationOptions.LongRunning, TaskScheduler.Default)));

        await agent.ResumeSendingAsync();

        await assertEachSentOnceAsync(protocol, envelopes);
    }

    /// <summary>
    ///     Everything at once: batches sent in parallel through an outage in the middle of them, with successes and pings
    ///     closing the circuit while other batches are still failing
    /// </summary>
    [Fact]
    public async Task an_outage_in_the_middle_of_parallel_batches_loses_and_repeats_nothing()
    {
        theEndpoint.MessageBatchMaxDegreeOfParallelism = 4;
        theEndpoint.MaximumEnvelopeRetryStorage = 2000;
        theEndpoint.PingIntervalForCircuitResume = 20.Milliseconds();

        var protocol = new ProbingProtocol { SucceedsFirst = 200, FailuresToGo = 500, FailsEveryOther = true };
        protocol.Open();
        var agent = bufferedAgentFor(protocol);

        var envelopes = await enqueueAsync(agent, 2000);

        await assertEachSentOnceAsync(protocol, envelopes);
        agent.Latched.ShouldBeFalse();
    }

    private class SetAsideGate
    {
        private readonly TaskCompletionSource _reached = new(TaskCreationOptions.RunContinuationsAsynchronously);
        private readonly TaskCompletionSource _released = new(TaskCreationOptions.RunContinuationsAsynchronously);

        public Task Reached => _reached.Task;
        public void Release() => _released.TrySetResult();

        public Task PassAsync()
        {
            _reached.TrySetResult();
            return _released.Task;
        }
    }

    private class GatedBufferedAgent(SetAsideGate gate, ISender sender, DurabilitySettings settings, LocalQueue endpoint)
        : BufferedSendingAgent(NullLogger.Instance, Substitute.For<IMessageTracker>(), sender, settings, endpoint)
    {
        public override async Task EnqueueForRetryAsync(OutgoingMessageBatch batch)
        {
            await gate.PassAsync();
            await base.EnqueueForRetryAsync(batch);
        }
    }

    private class GatedDurableAgent(SetAsideGate gate, ISender sender, DurabilitySettings settings, LocalQueue endpoint)
        : DurableSendingAgent(sender, settings, NullLogger.Instance, Substitute.For<IMessageTracker>(),
            Substitute.For<IMessageOutbox>(), endpoint)
    {
        public override async Task EnqueueForRetryAsync(OutgoingMessageBatch batch)
        {
            await gate.PassAsync();
            await base.EnqueueForRetryAsync(batch);
        }
    }

    private class StubProtocol : ISenderProtocol
    {
        private readonly TaskCompletionSource _open = new(TaskCreationOptions.RunContinuationsAsynchronously);
        private readonly List<Guid> _sent = [];
        private int _failuresToGo;
        private int _attempts;

        public int FailuresToGo
        {
            init => _failuresToGo = value;
        }

        public int SucceedsFirst { get; init; }

        // Rather than every one until the failures run out
        public bool FailsEveryOther { get; init; }

        public Guid[] SentIds
        {
            get
            {
                lock (_sent) return _sent.ToArray();
            }
        }

        public void Open() => _open.TrySetResult();

        public async Task SendBatchAsync(ISenderCallback callback, OutgoingMessageBatch batch)
        {
            await _open.Task;

            var attempt = Interlocked.Increment(ref _attempts);
            var mayFail = attempt > SucceedsFirst && (!FailsEveryOther || attempt % 2 == 0);
            if (mayFail && Interlocked.Decrement(ref _failuresToGo) >= 0)
            {
                throw new InvalidOperationException("Not this time");
            }

            lock (_sent) _sent.AddRange(batch.Messages.Where(x => !x.IsPing()).Select(x => x.Id));

            await callback.MarkSuccessfulAsync(batch);
        }
    }

    private class ProbingProtocol : StubProtocol, ISenderProtocolWithPing
    {
        public Task<bool> PingAsync() => Task.FromResult(true);
    }
}
