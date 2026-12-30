using System.Text;
using JasperFx.Blocks;
using JasperFx.Core;
using Microsoft.Extensions.Logging;
using MQTTnet;
using MQTTnet.Extensions.ManagedClient;
using MQTTnet.Protocol;
using Wolverine.Runtime;
using Wolverine.Transports;

namespace Wolverine.MQTT.Internals;

internal class MqttListener : IListener, IReportConnectionState
{
    private readonly MqttTransport _broker;
    private readonly CancellationTokenSource _cancellation = new();
    private readonly RetryBlock<MqttEnvelope> _complete;

    // GH-5770. Cancelled by StopAsync (and DisposeAsync): from then on a deferred message is handed back rather
    // than offered to the receiver again. Never disposed, because a pending redelivery may still read it.
    private readonly CancellationTokenSource _stopping = new();

    // GH-5770. Deferred messages this listener handed back after it stopped. They are still unacknowledged, so
    // the broker counts them as in flight on this connection: the listener that replaces this one on the same
    // connection takes them over (TakeOverHandedBackMessages), and if none does, the broker redelivers them when
    // a persistent session resumes. In the order they arrived, guarded by itself.
    private readonly List<MqttEnvelope> _handedBack = new();

    // GH-7119. How many of those came at QoS 0, and how many more had to be dropped. Guarded by _handedBack. The broker
    // stops at a number of unacknowledged messages, but it does not count QoS 0, which has no acknowledgement
    private int _handedBackAtMostOnce;
    private int _dropped;

    // The listener that took over from this one. A handler that outlasts the drain hands its messages back after that,
    // and nobody would ever ask this listener for them again. Guarded by _handedBack
    private MqttListener? _successor;
    private readonly ILogger _logger;
    private readonly IReceiver _receiver;
    private readonly MqttTopic _topic;

    // Broker-per-tenant (GH-3307): the managed client this listener consumes from — the default/shared client
    // for the untenanted listener, or a tenant's own dedicated client. ConnectionState reports on this specific
    // connection so a dropped tenant connection is surfaced independently of the default one.
    private readonly IManagedMqttClient _client;

    // GH-3231: surface the managed MQTT client's connection state so external monitors can detect a listener whose
    // broker connection has dropped (and not resubscribed) while it still reports Accepting.
    public TransportConnectionState ConnectionState =>
        _client.IsConnected ? TransportConnectionState.Connected : TransportConnectionState.Disconnected;

    public MqttListener(MqttTransport broker, ILogger logger, MqttTopic topic, IReceiver receiver,
        IManagedMqttClient client)
    {
        _broker = broker;
        _logger = logger;
        _topic = topic;
        _receiver = receiver;
        _client = client;
        Address = topic.Uri;

        TopicName = topic.ListeningTopic;

        _complete = new RetryBlock<MqttEnvelope>(async (e, _) =>
        {
            // MQTTnet throws on a second acknowledgement, and a message deferred after BufferedInMemory acked it
            // on receipt comes back through receipt and is completed again
            if (e.IsAcked) return;

            await e.Args.AcknowledgeAsync(_cancellation.Token);
            e.IsAcked = true;
        }, _logger, _cancellation.Token);
    }

    /// <summary>
    ///     GH-5770. How long a deferred message waits before it is offered to the receiver again. This bounds how
    ///     fast a receiver that keeps deferring can spin.
    /// </summary>
    internal static TimeSpan DeferredRedeliveryDelay { get; set; } = TimeSpan.FromSeconds(1);

    public string TopicName { get; }

    public Uri Address { get; }

    // #5980. A scheduled retry this listener cannot schedule natively goes to the durable inbox, and the original
    // delivery is then acknowledged, or the broker redelivers it and the handler runs twice
    public bool RequiresAckAfterPersistedRetry => true;

    internal bool IsStopped => _stopping.IsCancellationRequested;

    public async ValueTask StopAsync()
    {
        await _stopping.CancelAsync();
    }

    public IHandlerPipeline? Pipeline => _receiver.Pipeline;

    public ValueTask CompleteAsync(Envelope envelope)
    {
        if (envelope is MqttEnvelope e)
        {
            return new ValueTask(_complete.PostAsync(e));
        }

        return ValueTask.CompletedTask;
    }

    /// <summary>
    ///     GH-5770. A deferred message is NOT acknowledged. MQTT has no way to hand a delivery back to the broker
    ///     on a live connection, so a running listener offers it to the receiver again, on its own task after
    ///     <see cref="DeferredRedeliveryDelay" />, and it is acknowledged only once something completes it. A stopped
    ///     listener hands it back instead (see <see cref="_handedBack" />).
    ///
    ///     <para>This used to PUBACK the message and then feed it straight back into the receiver inline. Once
    ///     acknowledged the broker never redelivers it, so a re-feed that failed, or a process exit, lost it; and a
    ///     latched receiver deferred the re-feed again, recursing for as long as the listener object lived.</para>
    /// </summary>
    public ValueTask DeferAsync(Envelope envelope)
    {
        if (envelope is MqttEnvelope e)
        {
            defer(e);
        }

        return ValueTask.CompletedTask;
    }

    private void defer(MqttEnvelope envelope)
    {
        if (IsStopped)
        {
            handBack(envelope);
            return;
        }

        _ = Task.Run(async () =>
        {
            try
            {
                await Task.Delay(DeferredRedeliveryDelay, _stopping.Token).ConfigureAwait(false);
            }
            catch (OperationCanceledException)
            {
                handBack(envelope);
                return;
            }

            try
            {
                await _receiver.ReceivedAsync(this, envelope).ConfigureAwait(false);
            }
            catch (Exception e)
            {
                _logger.LogError(e, "Error redelivering deferred MQTT message {MessageId} at {Uri}", envelope.Id,
                    Address);

                // Still unacknowledged, so it is still ours to deliver
                defer(envelope);
            }
        }, CancellationToken.None);
    }

    private void handBack(MqttEnvelope envelope)
    {
        MqttListener? successor;
        lock (_handedBack)
        {
            successor = _successor;
            if (successor == null && isAtMostOnce(envelope))
            {
                if (_handedBackAtMostOnce >= maximumHandedBackAtMostOnce)
                {
                    _dropped++;
                    return;
                }

                _handedBackAtMostOnce++;
            }

            if (successor == null) _handedBack.Add(envelope);
        }

        if (successor != null)
        {
            successor.defer(envelope);
            return;
        }

        if (_logger.IsEnabled(LogLevel.Debug))
        {
            _logger.LogDebug(
                "Handing back deferred MQTT message {MessageId} at {Uri} unacknowledged because the listener has stopped",
                envelope.Id, Address);
        }
    }

    private int maximumHandedBackAtMostOnce => Math.Max(1, _topic.BufferingLimits.Maximum);

    private static bool isAtMostOnce(MqttEnvelope envelope) =>
        envelope.Args.ApplicationMessage.QualityOfServiceLevel == MqttQualityOfServiceLevel.AtMostOnce;

    /// <summary>
    ///     GH-7119. Messages this listener took over and could not pass on before it was stopped itself. They are older
    ///     than what it has handed back since, so they go in front, and the newest ones are dropped if that is too many.
    /// </summary>
    private void handBackInFront(MqttEnvelope[] envelopes)
    {
        MqttListener? successor;
        lock (_handedBack)
        {
            successor = _successor;
            if (successor == null) insertInFront(envelopes);
        }

        successor?.receiveInOrder(envelopes);
    }

    // Called with _handedBack locked
    private void insertInFront(MqttEnvelope[] envelopes)
    {
        _handedBack.InsertRange(0, envelopes);
        _handedBackAtMostOnce += envelopes.Count(isAtMostOnce);

        for (var i = _handedBack.Count - 1; i >= 0 && _handedBackAtMostOnce > maximumHandedBackAtMostOnce; i--)
        {
            if (!isAtMostOnce(_handedBack[i])) continue;

            _handedBack.RemoveAt(i);
            _handedBackAtMostOnce--;
            _dropped++;
        }
    }

    /// <summary>
    ///     GH-7119. One warning for each pause, once it is over and the number is known.
    /// </summary>
    internal void ReportDroppedMessages()
    {
        int dropped;
        lock (_handedBack)
        {
            dropped = _dropped;
            _dropped = 0;
        }

        if (dropped == 0) return;

        _logger.LogWarning(
            "Dropped {Count} QoS 0 messages that arrived at {Uri} while the listener was stopped. A stopped listener keeps {Maximum} of them, its BufferingLimits.Maximum, and an MQTT broker can't hold back messages at QoS 0. Subscribe at QoS 1 or 2 if they must not be lost",
            dropped, Address, maximumHandedBackAtMostOnce);
    }

    /// <summary>
    ///     GH-5770. Called on the listener that replaces <paramref name="previous" /> on the same connection, for
    ///     instance when a paused listener restarts. The broker will not redeliver the messages the previous
    ///     listener handed back while this connection stays up, so this listener offers them to its receiver, in the
    ///     order they arrived.
    /// </summary>
    internal void TakeOverHandedBackMessages(MqttListener previous)
    {
        MqttEnvelope[] envelopes;
        lock (previous._handedBack)
        {
            previous._successor = this;
            envelopes = previous._handedBack.ToArray();
            previous._handedBack.Clear();
            previous._handedBackAtMostOnce = 0;
        }

        previous.ReportDroppedMessages();

        if (envelopes.Length > 0) receiveInOrder(envelopes);
    }

    private void receiveInOrder(MqttEnvelope[] envelopes)
    {
        // On its own task, so that registering this listener does not wait for them
        _ = Task.Run(async () =>
        {
            for (var i = 0; i < envelopes.Length; i++)
            {
                if (IsStopped)
                {
                    handBackInFront(envelopes[i..]);
                    return;
                }

                try
                {
                    await _receiver.ReceivedAsync(this, envelopes[i]).ConfigureAwait(false);
                }
                catch (Exception e)
                {
                    _logger.LogError(e, "Error receiving the handed back MQTT message {MessageId} at {Uri}",
                        envelopes[i].Id, Address);
                    defer(envelopes[i]);
                }
            }
        }, CancellationToken.None);
    }

    /// <summary>
    ///     GH-5790. Messages that reached this connection before this listener registered, held unacknowledged by
    ///     the transport. Received in order, on their own task so registration does not wait on them.
    /// </summary>
    internal void ReceiveHeldMessages(IReadOnlyList<MqttApplicationMessageReceivedEventArgs> held)
    {
        _ = Task.Run(async () =>
        {
            foreach (var args in held)
            {
                try
                {
                    await ReceiveAsync(args).ConfigureAwait(false);
                }
                catch (Exception e)
                {
                    _logger.LogError(e, "Error receiving a held MQTT message for topic {TopicName}",
                        args.ApplicationMessage.Topic);
                }
            }
        }, CancellationToken.None);
    }

    public async ValueTask DisposeAsync()
    {
        await _stopping.CancelAsync();
        await _cancellation.CancelAsync();
        _cancellation.Dispose();
        _complete.SafeDispose();
    }

    public async Task ReceiveAsync(MqttApplicationMessageReceivedEventArgs args)
    {
        // Wolverine should handle this regardless
        args.AutoAcknowledge = false;

        var envelope = new MqttEnvelope(_topic, args);

        try
        {
            _topic.EnvelopeMapper.MapIncomingToEnvelope(envelope, args.ApplicationMessage);
        }
        catch (Exception e)
        {
            _logger.LogError(e, "Error trying to map an incoming MQTT message {MessageId} to an Envelope",
                args.ApplicationMessage.CorrelationData != null
                    ? Encoding.UTF8.GetString(args.ApplicationMessage.CorrelationData)
                    : "(none)");

            // MoveToErrorsAsync keys the envelope by Id; the mapper threw before
            // setting one, so synthesize a Guid to satisfy the dead-letter store contract.
            // MqttEnvelope already populates Data and Destination in its constructor.
            if (envelope.Id == Guid.Empty)
            {
                envelope.Id = Guid.NewGuid();
            }

            var dlq = _receiver as ISupportDeadLetterQueue;
            if (dlq is not null)
            {
                try
                {
                    await dlq.MoveToErrorsAsync(envelope, e);
                }
                catch (Exception moveEx)
                {
                    _logger.LogError(moveEx,
                        "Failed to move un-mappable MQTT message {MessageId} to the dead-letter store; falling back to ack to avoid poison redelivery",
                        envelope.Id);
                }
            }

            // Always PUBACK. If MoveToErrorsAsync succeeded, the dead-letter store has
            // the record. If not (no durable inbox, or it threw), acking is still the
            // best available option because MQTT has no broker DLQ and leaving the
            // message unacked would cause a poison-redelivery loop.
            try
            {
                await _complete.PostAsync(envelope);
            }
            catch (Exception ackEx)
            {
                _logger.LogError(ackEx,
                    "Failed to ack un-mappable MQTT message {MessageId}",
                    envelope.Id);
            }
            return;
        }

        if (envelope.IsPing())
        {
            await _complete.PostAsync(envelope);
            return;
        }

        // GH-5770. A stopped listener stays registered for its topic until a new one replaces it, and its
        // receiver is latched or gone, so keep the message unacknowledged for that replacement
        if (IsStopped)
        {
            handBack(envelope);
            return;
        }

        try
        {
            await _receiver.ReceivedAsync(this, envelope);
        }
        catch (Exception e)
        {
            _logger.LogError(e, "Failure to receive an incoming message with {Id}, trying to 'Nack' the message",
                envelope.Id);
            defer(envelope);
        }
    }
}
