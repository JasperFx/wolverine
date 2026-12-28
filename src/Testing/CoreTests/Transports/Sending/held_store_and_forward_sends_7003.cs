using JasperFx.Core;
using Microsoft.Extensions.Logging.Abstractions;
using NSubstitute;
using Shouldly;
using Wolverine;
using Wolverine.ComplianceTests;
using Wolverine.Logging;
using Wolverine.Transports;
using Wolverine.Transports.Local;
using Wolverine.Transports.Sending;
using Xunit;

namespace CoreTests.Transports.Sending;

/// <summary>
///     GH-7003. A buffered sending agent that is latched, because its circuit is open or a PauseSending rule paused it,
///     holds a new <see cref="SendingAgent.StoreAndForwardAsync" /> send as <c>Envelope.QuickSendAsync</c> always did:
///     set aside behind what is already waiting, in the order it arrived, under the endpoint's
///     <see cref="Wolverine.Configuration.Endpoint.MaximumEnvelopeRetryStorage" />, and sent when the agent resumes. It
///     used to go straight to the sender, which is the path of every <c>IMessageBus.PublishAsync</c> outside a handler
/// </summary>
public class held_store_and_forward_sends_7003 : IAsyncDisposable
{
    // Long enough that the circuit watcher never pings during a test
    private readonly LocalQueue theEndpoint = new("held-sends-7003")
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

    private BufferedSendingAgent bufferedAgentFor(RecordingProtocol protocol)
    {
        var sender = new BatchedSender(theEndpoint, protocol, CancellationToken.None, NullLogger.Instance);
        var agent = new BufferedSendingAgent(NullLogger.Instance, Substitute.For<IMessageTracker>(), sender, theSettings,
            theEndpoint, null, null);
        sender.RegisterCallback(agent);
        _disposables.Add(agent);
        return agent;
    }

    private Envelope envelope()
    {
        var envelope = ObjectMother.Envelope();
        envelope.Destination = theEndpoint.Uri;
        return envelope;
    }

    private static async Task waitUntilAsync(Func<bool> condition, string description)
    {
        var deadline = DateTime.UtcNow.Add(10.Seconds());
        while (!condition())
        {
            if (DateTime.UtcNow > deadline) throw new TimeoutException($"Timed out waiting until {description}");
            await Task.Delay(10, TestContext.Current.CancellationToken);
        }
    }

    // Long enough for a send that should not happen to show up
    private static Task longEnoughForASendAsync() => Task.Delay(200, TestContext.Current.CancellationToken);

    [Fact]
    public async Task a_new_send_while_the_circuit_is_open_is_held_and_sent_after_what_was_set_aside_when_it_closes()
    {
        var protocol = new RecordingProtocol();
        var agent = bufferedAgentFor(protocol);

        await agent.LatchAndDrainAsync();
        var setAside = new[] { envelope(), envelope() };
        await agent.EnqueueForRetryAsync(new OutgoingMessageBatch(theEndpoint.Uri, setAside));

        var fresh = new[] { envelope(), envelope(), envelope() };
        foreach (var e in fresh) await agent.StoreAndForwardAsync(e);

        await longEnoughForASendAsync();
        protocol.SentIds.ShouldBeEmpty();
        agent.Latched.ShouldBeTrue();

        await agent.ResumeSendingAsync();

        var expected = setAside.Concat(fresh).Select(x => x.Id).ToArray();
        await waitUntilAsync(() => protocol.SentIds.Length >= expected.Length, $"{expected.Length} envelopes are sent");
        await longEnoughForASendAsync();

        // In the order they came to the agent, each once
        protocol.SentIds.ShouldBe(expected);
    }

    [Fact]
    public async Task a_new_send_while_paused_is_held_until_the_pause_ends()
    {
        var protocol = new RecordingProtocol();
        var agent = bufferedAgentFor(protocol);

        await agent.PauseAsync(1.Hours());

        var held = envelope();
        await agent.StoreAndForwardAsync(held);

        await longEnoughForASendAsync();
        protocol.SentIds.ShouldBeEmpty();

        await agent.ResumeSendingAsync();

        await waitUntilAsync(() => protocol.SentIds.Length == 1, "the held envelope is sent");
        protocol.SentIds.ShouldBe([held.Id]);

        // Once resumed, a send goes straight through again
        var later = envelope();
        await agent.StoreAndForwardAsync(later);
        await waitUntilAsync(() => protocol.SentIds.Length == 2, "the later envelope is sent");
        protocol.SentIds.ShouldBe([held.Id, later.Id]);
    }

    [Fact]
    public async Task held_sends_count_against_the_retry_storage_and_the_oldest_are_dropped_past_it()
    {
        theEndpoint.MaximumEnvelopeRetryStorage = 3;

        var protocol = new RecordingProtocol();
        var agent = bufferedAgentFor(protocol);

        await agent.LatchAndDrainAsync();
        var sent = Enumerable.Range(0, 5).Select(_ => envelope()).ToArray();
        foreach (var e in sent) await agent.StoreAndForwardAsync(e);

        await agent.ResumeSendingAsync();

        var newest = sent.Skip(2).Select(x => x.Id).ToArray();
        await waitUntilAsync(() => protocol.SentIds.Length >= newest.Length, "the newest three are sent");
        await longEnoughForASendAsync();
        protocol.SentIds.ShouldBe(newest);
    }

    [Fact]
    public async Task a_send_while_not_latched_goes_straight_to_the_sender()
    {
        var protocol = new RecordingProtocol();
        var agent = bufferedAgentFor(protocol);

        var e = envelope();
        await agent.StoreAndForwardAsync(e);

        await waitUntilAsync(() => protocol.SentIds.Length == 1, "the envelope is sent");
        protocol.SentIds.ShouldBe([e.Id]);
    }

    private class RecordingProtocol : ISenderProtocol
    {
        private readonly List<Guid> _sent = [];

        public Guid[] SentIds
        {
            get
            {
                lock (_sent) return _sent.ToArray();
            }
        }

        public async Task SendBatchAsync(ISenderCallback callback, OutgoingMessageBatch batch)
        {
            lock (_sent) _sent.AddRange(batch.Messages.Where(x => !x.IsPing()).Select(x => x.Id));
            await callback.MarkSuccessfulAsync(batch);
        }
    }
}
