using JasperFx.Blocks;
using Microsoft.Extensions.Logging;
using RabbitMQ.Client;
using Wolverine.Configuration;
using Wolverine.Transports;

namespace Wolverine.RabbitMQ.Internal;

internal class WorkerQueueMessageConsumer : AsyncDefaultBasicConsumer, IDisposable
{
    private readonly Uri _address;
    private readonly CancellationToken _cancellation;
    private readonly RabbitMqListener _listener;
    private readonly ILogger _logger;
    private readonly IRabbitMqEnvelopeMapper _mapper;
    private readonly IReceiver _workerQueue;
    private bool _latched;
    private bool _batchDrained;
    private readonly SemaphoreSlim _cancelOks = new(0);

    // GH-5201. Marks the async flow of a delivery this consumer is dispatching. An Inline handler runs inside
    // HandleBasicDeliverAsync on the client's dispatch thread, so when it stops its own listener
    // (PauseThenRequeue, PauseProcessing) the cancel-ok that DrainWaitForPrefetch waits for cannot be dispatched
    // until the handler returns. Set inside an async method, so it is undone when that method returns.
    private static readonly AsyncLocal<WorkerQueueMessageConsumer?> _dispatching = new();

    /// <summary>
    /// True when called from inside a delivery this consumer is dispatching, where waiting for cancel-ok would
    /// only wait out the drain timeout
    /// </summary>
    internal bool IsDispatchingOnCurrentFlow => ReferenceEquals(_dispatching.Value, this);

    // GH-3492: durable endpoints coalesce prefetched deliveries into Envelope[] batches so the
    // inbox persists them with one multi-VALUES insert instead of gating on one INSERT round
    // trip per message. The 5ms window is a max-age (JasperFx >= 2.30.1), so a lone message
    // pays at most 5ms; a firehose batches at MaximumMessagesToReceive. Null for
    // Buffered/Inline endpoints, which keep the direct per-delivery path.
    private readonly BatchingChannel<Envelope>? _batching;

    public WorkerQueueMessageConsumer(IChannel channel, IReceiver workerQueue, ILogger logger,
        RabbitMqListener listener,
        IRabbitMqEnvelopeMapper mapper, Uri address, CancellationToken cancellation) : base(channel)
    {
        _workerQueue = workerQueue;
        _logger = logger;
        _listener = listener;
        _mapper = mapper;
        _address = address;
        _cancellation = cancellation;

        if (listener.Queue.Mode == EndpointMode.Durable && listener.Queue.MaximumMessagesToReceive > 1)
        {
            var flush = new Block<Envelope[]>((batch, _) => deliverBatchAsync(batch));
            _batching = new BatchingChannel<Envelope>(TimeSpan.FromMilliseconds(5), flush,
                listener.Queue.MaximumMessagesToReceive);
        }
    }

    private async Task deliverBatchAsync(Envelope[] batch)
    {
        try
        {
            await _workerQueue.ReceivedAsync(_listener, batch);
        }
        catch (Exception e)
        {
            _logger.LogError(e,
                "Failure receiving a batch of {Count} incoming messages at {Address}, trying to 'Nack' them",
                batch.Length, _address);

            foreach (var envelope in batch.OfType<RabbitMqEnvelope>())
            {
                try
                {
                    await Channel.BasicNackAsync(envelope.DeliveryTag, false, true, _cancellation);
                }
                catch (Exception nackEx)
                {
                    _logger.LogError(nackEx, "Failed to Nack message {Id} at {Address}", envelope.Id, _address);
                }
            }
        }
    }

    public void Dispose()
    {
        _latched = true;

        // Push any accumulated-but-unflushed deliveries onward; anything genuinely in flight
        // is unacked and will be redelivered by the broker (and deduplicated by the inbox).
        //
        // Pointless once DrainBatchedDeliveriesAsync has completed the channel, which
        // DrainWaitForPrefetch does strictly BEFORE this Dispose. A completed BatchingChannel does
        // not throw here -- it quietly does nothing -- so skipping is about saying which call is
        // load bearing rather than avoiding an exception. See GH-3796.
        if (_batchDrained) return;

        _batching?.TriggerBatch();
    }

    /// <summary>
    /// Wait for the broker's cancel-ok on <paramref name="count"/> cancelled consumer tags. The client
    /// dispatches each cancel-ok only after every prefetched delivery ahead of it in FIFO order, so once
    /// all arrive the prefetch backlog has drained (to the batching channel, in micro-batching mode).
    /// </summary>
    internal async Task WaitForCancelOksAsync(int count, CancellationToken token)
    {
        for (var i = 0; i < count; i++)
        {
            await _cancelOks.WaitAsync(token);
        }
    }

    /// <summary>
    /// Flush any batched-but-undelivered envelopes to the receiver and await that flush. cancel-ok only
    /// guarantees deliveries reached the batching channel, so without this the receiver latches first and
    /// the batch is redelivered.
    ///
    /// <para>
    /// Idempotent, because <see cref="RabbitMqListener.StopAsync"/> is not always a terminal shutdown:
    /// <c>RequeueContinuation</c> stops the listener from inside the handler pipeline and the background
    /// <c>PauseAsync</c> then stops it a second time before disposing it. The second stop has nothing
    /// left to drain, and re-running the cancel-ok wait against an already completed channel only spends
    /// shutdown budget. See GH-3796.
    /// </para>
    /// </summary>
    internal async Task DrainBatchedDeliveriesAsync()
    {
        if (_batching == null || _batchDrained)
        {
            return;
        }

        // A BatchingChannel accepts posts after Complete() and silently discards them -- it does not
        // throw -- so a delivery landing between this Complete and Dispose's latch would vanish
        // without ever reaching the receiver, which is precisely the redelivery DrainWaitForPrefetch
        // exists to prevent. Latching first turns that window into an explicit reject-with-requeue.
        // Safe here because this runs only after cancel-ok, and the broker sends no further deliveries
        // on a cancelled consumer.
        _latched = true;
        _batchDrained = true;

        _batching.TriggerBatch();
        _batching.Complete();
        await _batching.WaitForCompletionAsync();
    }

    public override Task HandleBasicCancelOkAsync(string consumerTag, CancellationToken cancellationToken = default)
    {
        _cancelOks.Release();
        return base.HandleBasicCancelOkAsync(consumerTag, cancellationToken);
    }

    /// <summary>
    /// GH-6028. basic.cancel from the BROKER (a client-initiated cancel is answered with cancel-ok instead): a quorum
    /// queue's acknowledgement timeout on RabbitMQ 4.3+, or the queue deleted. The channel stays open, so nothing
    /// else would ever register a consumer again
    /// </summary>
    public override async Task HandleBasicCancelAsync(string consumerTag, CancellationToken cancellationToken = default)
    {
        await base.HandleBasicCancelAsync(consumerTag, cancellationToken);

        if (_latched || _cancellation.IsCancellationRequested) return;

        _listener.ConsumeAgainAfterBrokerCancel(this, consumerTag);
    }

    //TODO do something with the token passed in here
    public override async Task HandleBasicDeliverAsync(string consumerTag, ulong deliveryTag, bool redelivered, string exchange,
        string routingKey, IReadOnlyBasicProperties properties, ReadOnlyMemory<byte> body,
        CancellationToken cancellationToken = new())
    {
        _dispatching.Value = this;

        if (_latched || _cancellation.IsCancellationRequested || !_listener.IsConnected)
        {
            // Give it back on the DELIVERING channel, not on whatever the listener currently holds. One of the
            // conditions above is !IsConnected, which is exactly when the listener's channel has been
            // torn down and nulled -- dereferencing it here threw a NullReferenceException. The tag is
            // channel-scoped anyway, so the listener's channel would have been the wrong one regardless.
            //
            // GH-5123. A nack, not a reject: on a quorum queue every requeued reject counts against the
            // delivery limit (20 by default since RabbitMQ 4), so a listener giving the same message back
            // through an outage could run it out of deliveries. Newer 4.x brokers no longer count a nack;
            // 4.2.5 still did, so this is no worse there. See Bug_5123_quorum_queue_delivery_limit.
            if (Channel.IsOpen)
            {
                await Channel.BasicNackAsync(deliveryTag, false, true, _cancellation);
            }

            return;
        }

        // Capture the delivering channel on the envelope. Delivery tags are channel-scoped, so every
        // later settle path has to check the tag against THIS channel rather than whatever channel the
        // listener happens to hold by then.
        var envelope = new RabbitMqEnvelope(_listener, deliveryTag, Channel);

        try
        {
            // GH-4333. The copy itself is not optional -- the RabbitMQ client's buffer is only valid for
            // the duration of this callback -- but above Envelope.PooledBodyThreshold it lands in a
            // pooled array instead of a fresh LOH allocation. Below the threshold this is byte-for-byte
            // the ToArray() it replaces.
            envelope.CopyBodyFrom(body.Span);
            _mapper.MapIncomingToEnvelope(envelope, properties);

            // GH-4012 item 4. Read AFTER the mapper so a custom envelope mapper cannot clear it -- this is
            // Wolverine's own bookkeeping, not user-mapped data.
            envelope.BrokerDeliveryCount = readDeathCount(properties.Headers);

            if (_listener.KeepOriginalMessage)
            {
                envelope.KeepOriginalDelivery(properties, exchange, routingKey);
            }
        }
        catch (Exception e)
        {
            _logger.LogError(e, "Error trying to map an incoming RabbitMQ message {MessageId} to an Envelope", properties.MessageId);

            // MoveToErrorsAsync keys the envelope by Id; the mapper threw before
            // setting one, so synthesize a Guid to satisfy the dead-letter store contract.
            if (envelope.Id == Guid.Empty)
            {
                envelope.Id = Guid.NewGuid();
            }

            try
            {
                if (_workerQueue is ISupportDeadLetterQueue dlq)
                {
                    await dlq.MoveToErrorsAsync(envelope, e);

                    // GH-3706: settle it. This is the receiver's dead letter path -- the message has been
                    // written to Wolverine's dead letter storage (or handed to a dead letter sender), so
                    // Wolverine owns it now and the broker's copy has to go. Until acks became per-message
                    // this delivery was left permanently unacked and only got reclaimed by the cumulative
                    // sweep from some later BasicAckAsync(tag, multiple: true) on the same channel. Ack
                    // rather than nack, for the same reason as RabbitMqInteropFriendlyCallback: a nack with
                    // requeue: false would ALSO route the original through the queue's
                    // x-dead-letter-exchange and leave two copies dead lettered.
                    try
                    {
                        await Channel.BasicAckAsync(deliveryTag, multiple: false, _cancellation);
                    }
                    catch (Exception ackEx)
                    {
                        _logger.LogError(ackEx,
                            "Failed to ack a dead lettered, un-mappable RabbitMQ message {MessageId}",
                            properties.MessageId);
                    }

                    return;
                }
            }
            catch (Exception moveEx)
            {
                _logger.LogError(moveEx,
                    "Failed to move un-mappable RabbitMQ message {MessageId} to the dead-letter store; falling back to broker DLX",
                    properties.MessageId);
            }

            try
            {
                await Channel.BasicNackAsync(envelope.DeliveryTag, multiple: false, requeue: false, _cancellation);
            }
            catch (Exception nackEx)
            {
                _logger.LogError(nackEx,
                    "Failed to Nack un-mappable RabbitMQ message {MessageId}",
                    properties.MessageId);
            }

            return;
        }

        if (envelope.IsPing())
        {
            await Channel.BasicAckAsync(deliveryTag, false, _cancellation);
            return;
        }

        if (_batching != null)
        {
            // Durable micro-batching (GH-3492): hand off to the batching channel and return so
            // the dispatch loop can pull the next prefetched delivery; the flush block owns
            // failure handling + nacks from here.
            await _batching.PostAsync(envelope);
            return;
        }

        try
        {
            await _workerQueue.ReceivedAsync(_listener, envelope);
        }
        catch (Exception e)
        {
            _logger.LogError(e, "Failure to receive an incoming message with {Id}, trying to 'Nack' the message", envelope.Id);
            try
            {
                await Channel.BasicNackAsync(deliveryTag, false, true, _cancellation);
            }
            catch (Exception ex)
            {
                _logger.LogError(ex, "Failure trying to Nack a previously failed message {Id}", envelope.Id);
            }
        }
    }

    /// <summary>
    /// GH-4012 item 4. RabbitMQ's own delivery count, when it has one.
    /// </summary>
    /// <remarks>
    /// Weaker than the Azure Service Bus and SQS signals, and deliberately not faked up to match them.
    /// The <c>redelivered</c> flag is a BOOLEAN -- it says "not the first delivery" and nothing more --
    /// so the only real count RabbitMQ carries is <c>x-death</c>, which the broker adds when a message
    /// has been dead-lettered and routed back. That makes the redelivery bound effective on the
    /// dead-letter-and-retry topologies where a loop actually accumulates, and inactive on plain
    /// nack-requeue, where the broker simply does not count. Returning a made up 2 for "redelivered"
    /// would bound the wrong thing on the first requeue.
    /// </remarks>
    private static int? readDeathCount(IDictionary<string, object?>? headers)
    {
        if (headers == null) return null;
        if (!headers.TryGetValue("x-death", out var raw)) return null;
        if (raw is not IList<object> deaths || deaths.Count == 0) return null;
        if (deaths[0] is not IDictionary<string, object> latest) return null;

        return latest.TryGetValue("count", out var c) && c is long count ? (int)count : null;
    }
}
