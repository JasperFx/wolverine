using System.Globalization;
using Amazon.SQS.Model;
using JasperFx.Blocks;
using JasperFx.Core;
using Microsoft.Extensions.Logging;
using Wolverine.Configuration;
using Wolverine.Runtime;
using Wolverine.Transports;

namespace Wolverine.AmazonSqs.Internal;

internal class SqsListener : IListener, ISupportDeadLetterQueue, IReportReceiveLoopHealth, ISupportLeaseRenewal,
    IPausesForBackPressure
{
    private readonly RetryBlock<Envelope>? _deadLetterBlock;
    private readonly AmazonSqsQueue? _deadLetterQueue;
    private readonly AmazonSqsQueue _queue;
    private readonly IReceiver _receiver;
    private readonly RetryBlock<AmazonSqsEnvelope> _requeueBlock;
    private readonly BackgroundReceiveLoop _loop;
    private readonly AmazonSqsTransport _transport;
    private readonly ISqsEnvelopeMapper _mapper;
    private readonly TimeSpan _drainTimeout;
    private readonly ILogger _logger;
    private readonly CancellationToken _cancellation;

    // GH-3493 (SO1): completion used to be one DeleteMessage HTTP round trip per message, so a
    // single 10-message receive was paid for with 10 sequential deletes. These coalesce into
    // DeleteMessageBatch calls of up to 10 -- 10x fewer round trips and 10x fewer billable API
    // calls. Null when the endpoint opts out with DeleteMessageBatchSize = 1.
    private readonly BatchingChannel<Message>? _deleteBatching;
    private readonly Block<Message[]>? _deleteBlock;
    private readonly RetryBlock<Message> _singleDeleteBlock;

    // GH-3926: reassembles messages that the sender had to split across several SQS messages.
    // Deliberately unconditional rather than gated on FragmentOversizedMessages -- the fragment
    // framing is unambiguous, so a listener reads it whether or not this same endpoint would send
    // that way, and an asymmetrically configured pair still works.
    private readonly SqsFragmentReassembler _reassembler;

    // GH-4019: inline listeners only. Keeps a received batch invisible while its handlers run, because
    // the inline receiver works through the batch one message at a time and the visibility timeout
    // was only ever set once, on the receive. Null unless the endpoint opts in.
    private readonly SqsVisibilityHeartbeat? _heartbeat;

    // Gives a message that arrives without a Wolverine id of its own the id of its broker identity, so the
    // durable inbox recognizes a redelivery of it
    private readonly SqsMessageIdentity _identity;

    /// <param name="broker">
    /// The protocol of the transport this listener's endpoint was configured on. A tenant's listener consumes
    /// through the tenant's own child transport, which does not carry the name of a named broker.
    /// </param>
    /// <param name="tenantId">The tenant whose own account this listener consumes, or null for the default one</param>
    public SqsListener(IWolverineRuntime runtime, AmazonSqsQueue queue, AmazonSqsTransport transport,
        IReceiver receiver, string? broker = null, string? tenantId = null)
    {
        if (transport.Client == null)
        {
            throw new InvalidOperationException(AmazonSqsTransport.NotInitializedMessage(queue.Uri));
        }

        _mapper = queue.BuildMapper(runtime);
        _identity = new SqsMessageIdentity(broker ?? transport.Protocol, tenantId, queue.QueueName);

        _drainTimeout = runtime.DurabilitySettings.DrainTimeout;
        _cancellation = runtime.Cancellation;

        var logger = runtime.LoggerFactory.CreateLogger<SqsListener>();
        _logger = logger;
        _queue = queue;
        _transport = transport;
        _receiver = receiver;

        if (_queue.DeadLetterQueueName != null && !transport.DisableDeadLetterQueues)
        {
            NativeDeadLetterQueueEnabled = true;
            _deadLetterQueue = _transport.Queues[_queue.DeadLetterQueueName];

            // GH-3926: a listener that accepts fragmented messages has to be able to dead letter one too.
            // The dead letter queue is Wolverine's own, so there is no interop reason to make this a
            // second opt-in, and without it an oversized message could be reassembled and handled but
            // never moved to errors.
            if (_queue.FragmentOversizedMessages)
            {
                _deadLetterQueue.FragmentOversizedMessages = true;
            }
        }

        _requeueBlock = new RetryBlock<AmazonSqsEnvelope>(async (env, _) =>
        {
            // GH-5753: send the copy FIRST and settle the original only once SQS has accepted it. Deleting
            // first lost the message whenever the send failed or the process exited in between -- and a
            // NativeAck endpoint requeues every envelope still in its lanes on a graceful shutdown. If the
            // send fails the original stays put and SQS redelivers it after the visibility timeout, so the
            // worst case is now a duplicate rather than a loss.
            if (!env.RequeueCopySent)
            {
                // GH-5752: on a FIFO queue the copy needs a deduplication id of its own, the same one on
                // every retry of this requeue, and the group the original was received under.
                if (_queue.IsFifoQueue)
                {
                    env.RequeueDeduplicationId ??= Guid.NewGuid().ToString("N");
                }

                if (!await sendOrDiscardAsync(_queue, env, "requeue", env.RequeueDeduplicationId,
                        env.ReceivedMessageGroupId))
                {
                    // The copy can never be sent, so the original is the only copy there is. Leave it to SQS.
                    return;
                }

                // Before the delete: a failed delete retries this block, which must not send a second copy
                env.RequeueCopySent = true;
            }

            if (!env.WasDeleted)
            {
                await CompleteAsync(env.SqsMessages);

                // GH-4489: recorded so a retry does not delete the original a second time.
                //
                // WasDeleted only -- deliberately NOT HasBeenAcked. This path puts a COPY back on the queue,
                // and per GH-3710 a requeue must not be remembered as a terminal: the idempotency layer
                // would mark the id processed and silently discard the redelivery this block just arranged.
                env.WasDeleted = true;
            }
        }, runtime.LoggerFactory.CreateLogger<SqsListener>(), runtime.Cancellation);

        _deadLetterBlock =
            new RetryBlock<Envelope>(async (e, _) => { await sendOrDiscardAsync(_deadLetterQueue!, e, "dead letter"); },
                logger, runtime.Cancellation);

        _reassembler = new SqsFragmentReassembler(queue.FragmentReassemblyTimeout, logger);

        // GH-4012 items 3 and 5: a delete that can never succeed must not burn the retry budget, and the
        // classification lives on the block rather than in a catch inside the callback.
        _singleDeleteBlock = new RetryBlock<Message>(
            (message, token) => SqsSettlement.DeleteAsync(_transport.Client!, _queue.QueueUrl!,
                message.ReceiptHandle, token),
            logger, runtime.Cancellation)
        {
            ShouldRetry = e => !SqsSettlement.IsTerminal(e),
            OnTerminalFailure = (_, e) =>
            {
                SqsSettlement.LogTerminalDelete(logger, _queue.QueueUrl!, e);
                return Task.CompletedTask;
            }
        };

        if (_queue.DeleteMessageBatchSize > 1)
        {
            _deleteBlock = new Block<Message[]>((batch, _) => deleteBatchAsync(batch));
            _deleteBatching = new BatchingChannel<Message>(_queue.DeleteMessageBatchTimeout, _deleteBlock,
                _queue.DeleteMessageBatchSize);
        }

        if (ShouldExtendVisibility(_queue))
        {
            _heartbeat = new SqsVisibilityHeartbeat(TimeSpan.FromSeconds(_queue.VisibilityTimeout),
                _queue.MaximumVisibilityExtension, extendVisibilityAsync, _queue.Uri, logger, runtime.Cancellation);
        }

        // GH-3236: the receive loop is now a shared BackgroundReceiveLoop — it owns the task, the
        // catch -> log -> exponential-backoff -> continue policy, the idle delay when a poll returns nothing, the
        // heartbeat, and safe teardown. The listener just provides one poll-and-process iteration and reports the
        // loop's health through IReportReceiveLoopHealth.
        // GH-5737: the delay after an empty receive is the endpoint's IdleDelay, 250ms unless configured.
        _loop = new BackgroundReceiveLoop(_queue.Uri, logger, pollOnceAsync, runtime.Cancellation,
            IdleDelays.For(_queue))
        {
            // GH-4215: a wiped broker -- LocalStack or an emulator restarting empty, an operator or IaC
            // teardown -- used to kill this listener permanently. The queue was declared by AutoProvision at
            // startup, so the application knows how to declare it; nothing simply re-ran that afterwards.
            IsEntityMissing = e => e is QueueDoesNotExistException,

            // GH-6803: an IAM or queue policy refusal is not a blip worth retrying once a second
            IsNotAuthorized = SqsAuthorization.IsNotAuthorized,

            // Gated on AutoProvision: re-creating a queue the application never created is not Wolverine's
            // call. Without it the loop still reports EntityMissing and backs off, which is the visibility
            // half of the fix.
            // SetupAsync re-creates the queue AND reassigns QueueUrl, so the next poll uses the new one --
            // which matters because a recreated queue is a different entity even when the name is identical.
            RedeclareAsync = _transport.AutoProvision
                ? _ => _queue.SetupAsync(_transport.Client!)
                : null
        };
        _loop.Start();
    }

    /// <summary>
    /// Send one envelope, giving up rather than retrying when it is simply too big for the queue.
    /// </summary>
    /// <remarks>
    /// Both callers are <see cref="RetryBlock{T}" />s, which retry until they succeed. An oversized
    /// message can never succeed -- SQS rejects it with a permanent SenderFault -- so letting that
    /// exception through would spin the block forever on a send that is impossible, which is the very
    /// failure GH-3926 exists to remove.
    /// </remarks>
    private async Task<bool> sendOrDiscardAsync(AmazonSqsQueue queue, Envelope envelope, string operation,
        string? deduplicationId = null, string? groupIdFallback = null)
    {
        try
        {
            await queue.SendMessageAsync(envelope, _logger, deduplicationId, groupIdFallback);
            return true;
        }
        catch (SqsMessageTooLargeException e)
        {
            _logger.LogError(e, "Discarding envelope {Id} on {Operation} to {Queue} - it is too large for SQS and no retry can change that",
                envelope.Id, operation, queue.Uri);
            return false;
        }
    }

    private async Task<bool> pollOnceAsync(CancellationToken token)
    {
        var request = new ReceiveMessageRequest(_queue.QueueUrl);
        _queue.ConfigureRequest(request);

        var results = await _transport.Client!.ReceiveMessageAsync(request, token);

        // GH-4332: .Count, not .Any() -- the latter boxes an enumerator on a List
        if (results.Messages == null || results.Messages.Count == 0)
        {
            // No work — the loop applies its idle delay before polling again.
            return false;
        }

        var envelopes = new List<Envelope>(results.Messages.Count);
        foreach (var message in results.Messages)
        {
            try
            {
                // GH-3926: a fragmented message is N SQS messages carrying Wolverine's own framing.
                // Nothing is acked until the whole set is in hand -- the reassembler holds the partial
                // and never deletes from SQS, so a crash halfway through just makes the fragments
                // visible again rather than losing the message.
                if (SqsMessageFragments.TryReadHeader(message, out var header))
                {
                    if (_reassembler.TryAccept(message, header, out var body, out var fragments))
                    {
                        envelopes.Add(buildEnvelope(fragments, body, header));
                    }

                    continue;
                }

                envelopes.Add(buildEnvelope(message));
            }
            catch (Exception e)
            {
                if (_deadLetterQueue != null)
                {
                    try
                    {
                        await _transport.Client.SendMessageAsync(new SendMessageRequest(
                            _deadLetterQueue.QueueUrl,
                            message.Body));
                    }
                    catch (Exception exception)
                    {
                        _logger.LogError(exception,
                            "Error while trying to directly send a dead letter message {Id} from {Uri}",
                            message.MessageId, _queue.Uri);
                    }
                }

                _logger.LogError(e, "Error while reading message {Id} from {Uri}", message.MessageId, _queue.Uri);
            }
        }

        // ReSharper disable once CoVariantArrayConversion
        if (envelopes.Count > 0)
        {
            // GH-4332: materialize the array once and reuse it on both branches; the heartbeat
            // branch used to build it twice for the same list
            var batch = envelopes.ToArray();

            if (_heartbeat == null)
            {
                await _receiver.ReceivedAsync(this, batch);
            }
            else
            {
                // Only the messages that became envelopes. Fragments still waiting on their siblings in
                // the reassembler are meant to reappear at the visibility timeout if the set never completes.
                var inFlight = envelopes.OfType<AmazonSqsEnvelope>().SelectMany(x => x.SqsMessages).ToArray();
                _heartbeat.Track(inFlight);
                try
                {
                    await _receiver.ReceivedAsync(this, batch);
                }
                finally
                {
                    // The inline receiver has run every handler by now. Anything still unsettled is in
                    // a requeue or dead-letter retry block that deletes it; stop holding it invisible.
                    _heartbeat.Untrack(inFlight);
                }
            }
        }

        return true;
    }

    /// <summary>
    /// GH-4019: this heartbeat covers an <em>inline</em> listener, which works through a received batch one
    /// message at a time against a visibility timeout that was only set once, on the receive. Durable deletes
    /// the message right after the inbox insert and Buffered deletes on receipt, so neither holds a message
    /// under the visibility timeout while a handler runs.
    /// </summary>
    /// <remarks>
    /// GH-4048 corrected the half of the old comment that said no other mode holds a message under the
    /// visibility timeout. <c>NativeAck</c> holds it for lane queue time <em>plus</em> handler time -- longer
    /// than Inline ever does, and unbounded by design. That mode is renewed <b>unconditionally</b>, without
    /// consulting <see cref="AmazonSqsQueue.ExtendVisibilityWhileHandling" />, but the renewal is driven from
    /// core through <see cref="ISupportLeaseRenewal" /> rather than from this heartbeat: the heartbeat's
    /// Track/Untrack pair straddles <c>IReceiver.ReceivedAsync</c>, which under NativeAck returns as soon as
    /// the envelope is enqueued -- i.e. at the very moment the risk window opens. A second tick loop here would
    /// therefore renew nothing. Both loops share <see cref="extendVisibilityAsync" />, which is the whole of
    /// the SQS-side work either one does.
    /// </remarks>
    internal static bool ShouldExtendVisibility(AmazonSqsQueue queue)
    {
        return queue.ExtendVisibilityWhileHandling && queue.Mode == EndpointMode.Inline;
    }

    // GH-7118. Only a native ack listener: it settles each message once it is handled, so stopping the listener would
    // hand its backlog back to SQS. The other modes settle on receipt and are stopped as before
    bool IPausesForBackPressure.PausesForBackPressure => _queue.Mode == EndpointMode.NativeAck;

    ValueTask IPausesForBackPressure.PauseForBackPressureAsync()
    {
        _loop.Pause();
        return ValueTask.CompletedTask;
    }

    ValueTask IPausesForBackPressure.ResumeAfterBackPressureAsync()
    {
        _loop.Resume();
        return ValueTask.CompletedTask;
    }

    public TimeSpan LeaseDuration => TimeSpan.FromSeconds(_queue.VisibilityTimeout);

    public TimeSpan MaximumLeaseExtension => _queue.MaximumVisibilityExtension;

    /// <summary>
    /// GH-4048. Keep these queued-but-unsettled deliveries invisible. Deliberately does NOT consult
    /// <see cref="AmazonSqsQueue.ExtendVisibilityWhileHandling" />: that flag is a cost trade for Inline, where
    /// exposure is bounded by how long one receive of at most ten messages takes to run. Under NativeAck the
    /// exposure is lane depth, which the mode's back-pressure model deliberately allows to grow, so renewal is
    /// mandatory. The same reasoning made fragment reassembly unconditional in this listener.
    /// </summary>
    public async ValueTask<IReadOnlyList<Envelope>> RenewLeasesAsync(IReadOnlyList<Envelope> envelopes,
        CancellationToken token)
    {
        // One envelope can be several SQS messages after GH-3926 fragment reassembly, and the whole set has to
        // stay invisible together -- an incomplete set that reappears can never be reassembled.
        var owners = new Dictionary<string, Envelope>();
        var messages = new List<Message>(envelopes.Count);

        foreach (var envelope in envelopes)
        {
            if (envelope is not AmazonSqsEnvelope sqs) continue;

            foreach (var message in sqs.SqsMessages)
            {
                if (message.ReceiptHandle == null) continue;
                if (owners.TryAdd(message.ReceiptHandle, envelope))
                {
                    messages.Add(message);
                }
            }
        }

        if (messages.Count == 0)
        {
            return [];
        }

        var dropped = await extendVisibilityAsync(messages.ToArray(), token);
        if (dropped.Count == 0)
        {
            return [];
        }

        // Any fragment SQS would not extend loses the lease for the whole envelope.
        var lost = new List<Envelope>();
        foreach (var message in dropped)
        {
            if (message.ReceiptHandle == null) continue;
            if (owners.TryGetValue(message.ReceiptHandle, out var envelope) && !lost.Contains(envelope))
            {
                lost.Add(envelope);
            }
        }

        return lost;
    }

    /// <summary>
    /// GH-4019: re-arm the visibility timeout on these in-flight messages. Returns the ones SQS would
    /// not extend -- a stale receipt handle means the message was already deleted or redelivered, and
    /// there is nothing left to keep alive.
    /// </summary>
    private async Task<IReadOnlyList<Message>> extendVisibilityAsync(Message[] messages, CancellationToken token)
    {
        var dropped = new List<Message>();

        foreach (var chunk in messages.Chunk(AmazonSqsQueue.MaximumDeleteBatchSize))
        {
            var entries = new List<ChangeMessageVisibilityBatchRequestEntry>(chunk.Length);
            for (var i = 0; i < chunk.Length; i++)
            {
                entries.Add(new ChangeMessageVisibilityBatchRequestEntry(i.ToString(), chunk[i].ReceiptHandle)
                {
                    VisibilityTimeout = _queue.VisibilityTimeout
                });
            }

            var response = await _transport.Client!.ChangeMessageVisibilityBatchAsync(_queue.QueueUrl, entries, token);
            if (response.Failed == null || response.Failed.Count == 0)
            {
                continue;
            }

            foreach (var entry in response.Failed)
            {
                if (int.TryParse(entry.Id, out var index) && index >= 0 && index < chunk.Length)
                {
                    _logger.LogDebug(
                        "SQS would not extend the visibility of message {MessageId} at {Uri}: {Code} - {Message}. No longer keeping it invisible",
                        chunk[index].MessageId, _queue.Uri, entry.Code, entry.Message);
                    dropped.Add(chunk[index]);
                }
            }
        }

        return dropped;
    }

    public ReceiveLoopStatus ReceiveLoopStatus => _loop.ReceiveLoopStatus;

    public DateTimeOffset? LastReceiveLoopActivityAt => _loop.LastReceiveLoopActivityAt;

    public ValueTask CompleteAsync(Envelope envelope)
    {
        if (envelope is AmazonSqsEnvelope e)
        {
            return new ValueTask(completeEnvelopeAsync(e));
        }

        return ValueTask.CompletedTask;
    }

    /// <summary>
    /// GH-4489. The terminal settle for one envelope: delete its SQS message(s) and record that it happened.
    ///
    /// <para><c>WasDeleted</c> existed and was read by the requeue block, but nothing ever assigned it, so
    /// that guard could never fire. <c>HasBeenAcked</c> is the cross-transport half of the same question --
    /// "did this reach a terminal the broker will not undo?" -- which <c>MessageContext.CompleteAsync</c>
    /// short-circuits on and RabbitMQ and Azure Service Bus (GH-4481) both report. Setting it here rather
    /// than relying on the caller means a settle issued straight at the listener is recorded too.</para>
    ///
    /// <para>Marked AFTER the delete, unlike RabbitMQ's ack flag: a delete that threw has not settled
    /// anything, and its retry has to be allowed to try again. The guard is for the other order -- the
    /// delete succeeded and a LATER step in the same retried block failed, which is exactly the shape the
    /// requeue block is in.</para>
    /// </summary>
    private async Task completeEnvelopeAsync(AmazonSqsEnvelope envelope)
    {
        if (envelope.WasDeleted) return;

        await CompleteAsync(envelope.SqsMessages);

        envelope.WasDeleted = true;
        envelope.HasBeenAcked = true;
    }

    public IHandlerPipeline? Pipeline => _receiver.Pipeline;

    public async ValueTask DeferAsync(Envelope envelope)
    {
        if (envelope is AmazonSqsEnvelope e)
        {
            await _requeueBlock.PostAsync(e);
        }
    }

    public async ValueTask DisposeAsync()
    {
        await _loop.DisposeAsync();
        if (_heartbeat != null)
        {
            await _heartbeat.DisposeAsync();
        }

        await flushPendingDeletesAsync();
        _requeueBlock.Dispose();
        _deadLetterBlock?.Dispose();
        _singleDeleteBlock.Dispose();

        if (_deleteBatching != null)
        {
            await _deleteBatching.DisposeAsync();
        }

        if (_deleteBlock != null)
        {
            await _deleteBlock.DisposeAsync();
        }
    }

    /// <summary>
    /// Push any accumulated-but-unsent deletes at SQS. Anything still in flight simply reappears
    /// after its visibility timeout.
    /// </summary>
    private async Task flushPendingDeletesAsync()
    {
        if (_deleteBatching == null)
        {
            return;
        }

        try
        {
            _deleteBatching.TriggerBatch();
            _deleteBatching.Complete();
            await _deleteBatching.WaitForCompletionAsync().WaitAsync(_drainTimeout);
        }
        catch (Exception e)
        {
            _logger.LogDebug(e, "Error flushing pending SQS deletes for {Uri}", _queue.Uri);
        }
    }

    public Uri Address => _queue.Uri;

    // #5980. A scheduled retry this listener cannot schedule natively goes to the durable inbox, and the original
    // delivery is then acknowledged, or the broker redelivers it and the handler runs twice
    public bool RequiresAckAfterPersistedRetry => true;

    public async ValueTask StopAsync()
    {
        await _loop.StopAsync(_drainTimeout);

        // Don't leave completed messages sitting in the batch window while this listener is paused
        // -- they'd reappear at the visibility timeout and be handled twice.
        _deleteBatching?.TriggerBatch();
    }

    public async Task<bool> TryRequeueAsync(Envelope envelope)
    {
        if (envelope is AmazonSqsEnvelope e)
        {
            await _requeueBlock.PostAsync(e);
            return true;
        }

        return false;
    }

    public Task MoveToErrorsAsync(Envelope envelope, Exception exception)
    {
        DeadLetterQueueConstants.StampFailureMetadata(envelope, exception);

        // GH-6852. MoveToErrorQueue deletes the original through CompleteAsync as soon as this returns, so on an
        // endpoint where SQS still holds the original the copy has to be sent first
        if (HoldsTheOriginalUntilSettled(_queue) && envelope is AmazonSqsEnvelope { WasDeleted: false })
        {
            return deadLetterBeforeSettlingAsync(envelope);
        }

        return _deadLetterBlock!.PostAsync(envelope);
    }

    /// <summary>
    /// GH-6852. Inline and NativeAck delete the SQS message only when the envelope is settled. Buffered deletes it on
    /// receipt, and a Durable endpoint dead letters to its message store, so for those there is no original left
    /// on SQS to keep.
    /// </summary>
    internal static bool HoldsTheOriginalUntilSettled(AmazonSqsQueue queue)
    {
        return queue.Mode is EndpointMode.Inline or EndpointMode.NativeAck;
    }

    private enum DeadLetterCopy
    {
        Full,
        WithoutExceptionDetail,
        WithoutBody
    }

    /// <summary>
    /// GH-6852. Header on a minimal dead-letter copy whose message body was dropped because the copy exceeded the SQS
    /// message size limit. Its value is the size of the dropped body in bytes.
    /// </summary>
    internal const string BodyDroppedHeader = "dead-letter-body-dropped";

    /// <summary>
    /// GH-6852. The dead-letter copy of last resort, for a message whose copy is too large for SQS even without the
    /// exception message and stack trace: the envelope's identity and the failure headers that say why it failed,
    /// with no message body and none of the message's own headers. <see cref="BodyDroppedHeader" /> marks it.
    /// </summary>
    internal static Envelope MinimalDeadLetterCopyOf(Envelope envelope)
    {
        var copy = new Envelope
        {
            Id = envelope.Id,
            MessageType = envelope.MessageType,
            ContentType = envelope.ContentType,
            CorrelationId = envelope.CorrelationId,
            ConversationId = envelope.ConversationId,
            ParentId = envelope.ParentId,
            SagaId = envelope.SagaId,
            TenantId = envelope.TenantId,
            Source = envelope.Source,
            SentAt = envelope.SentAt,
            Attempts = envelope.Attempts,
            Destination = envelope.Destination,

            // A FIFO dead letter queue needs both
            GroupId = envelope.GroupId,
            DeduplicationId = envelope.DeduplicationId,

            Data = []
        };

        foreach (var header in DeadLetterQueueConstants.DiagnosticHeaders.Append(DeadLetterQueueConstants.DeadLetterTagHeader))
        {
            if (header is DeadLetterQueueConstants.ExceptionMessageHeader or DeadLetterQueueConstants.ExceptionStackHeader)
            {
                continue;
            }

            if (envelope.Headers.TryGetValue(header, out var value) && value != null)
            {
                copy.Headers[header] = value;
            }
        }

        copy.Headers[BodyDroppedHeader] = (envelope.Data?.Length ?? 0).ToString(CultureInfo.InvariantCulture);

        return copy;
    }

    /// <summary>
    /// GH-6852. The number of times a dead-letter copy is sent before the original is left on SQS instead
    /// </summary>
    internal const int DeadLetterSendAttempts = 4;

    /// <summary>GH-6852. The waits between those attempts, about 1.5 seconds in all.</summary>
    internal static readonly TimeSpan[] DeadLetterRetryDelays =
        [TimeSpan.FromMilliseconds(100), TimeSpan.FromMilliseconds(400), TimeSpan.FromSeconds(1)];

    /// <summary>
    /// GH-6852. Send the dead-letter copy inline, a fixed number of times, instead of through the fire-and-forget
    /// <c>RetryBlock</c>. When it cannot be sent -- even a copy without the body is too large for SQS, the send keeps
    /// failing, or the host
    /// is stopping -- throw <see cref="DeadLetterMoveFailedException" />, so that the error policy does not delete
    /// the original. SQS delivers the original again when its visibility timeout runs out, and a redrive policy on
    /// the queue moves it to the dead letter queue in the end.
    /// </summary>
    /// <remarks>
    /// The failure headers make the copy larger than the original, so a copy can be too large even though the
    /// original was received. Such a copy is sent once more without the exception message and stack trace, which
    /// are the headers that can be large; the copy then keeps the exception type. A copy still too large after that
    /// is replaced by a minimal copy without the message body (see <see cref="MinimalDeadLetterCopyOf" />), so the
    /// dead letter queue still records that the message failed and why.
    /// </remarks>
    private async Task deadLetterBeforeSettlingAsync(Envelope envelope)
    {
        var deadLetterQueue = _deadLetterQueue!;
        Exception? failure = null;
        var copy = envelope;
        var tier = DeadLetterCopy.Full;

        for (var attempt = 1; attempt <= DeadLetterSendAttempts; attempt++)
        {
            try
            {
                await deadLetterQueue.SendMessageAsync(copy, _logger);
                return;
            }
            catch (SqsMessageTooLargeException e) when (tier == DeadLetterCopy.Full)
            {
                failure = e;
                tier = DeadLetterCopy.WithoutExceptionDetail;

                envelope.Headers.Remove(DeadLetterQueueConstants.ExceptionMessageHeader);
                envelope.Headers.Remove(DeadLetterQueueConstants.ExceptionStackHeader);

                _logger.LogWarning(e,
                    "The dead-letter copy of envelope {EnvelopeId} from {Uri} is too large for {DeadLetterQueue}; sending it again without the exception message and stack trace",
                    envelope.Id, _queue.Uri, deadLetterQueue.Uri);

                // Straight away: this is not a transient failure, so there is nothing to wait for
                attempt--;
                continue;
            }
            catch (SqsMessageTooLargeException e) when (tier == DeadLetterCopy.WithoutExceptionDetail)
            {
                failure = e;
                tier = DeadLetterCopy.WithoutBody;
                copy = MinimalDeadLetterCopyOf(envelope);

                _logger.LogWarning(e,
                    "The dead-letter copy of envelope {EnvelopeId} from {Uri} is too large for {DeadLetterQueue} even without the exception message and stack trace; sending a copy WITHOUT THE MESSAGE BODY, which is dropped. Consider Wolverine's database-backed dead letter queue for messages this large",
                    envelope.Id, _queue.Uri, deadLetterQueue.Uri);

                attempt--;
                continue;
            }
            catch (SqsMessageTooLargeException e)
            {
                // Even without the body. No retry can change that
                failure = e;
                break;
            }
            catch (Exception e)
            {
                failure = e;
            }

            if (attempt == DeadLetterSendAttempts || _cancellation.IsCancellationRequested) break;

            _logger.LogWarning(failure,
                "Sending envelope {EnvelopeId} from {Uri} to the dead letter queue {DeadLetterQueue} failed (attempt {Attempt} of {MaxAttempts}); retrying",
                envelope.Id, _queue.Uri, deadLetterQueue.Uri, attempt, DeadLetterSendAttempts);

            try
            {
                await Task.Delay(DeadLetterRetryDelays[attempt - 1], _cancellation);
            }
            catch (OperationCanceledException)
            {
                break;
            }
        }

        _logger.LogError(failure,
            "Could not send envelope {EnvelopeId} from {Uri} to the dead letter queue {DeadLetterQueue}{Stopping}. The original is left on SQS, which delivers it again when its visibility timeout runs out",
            envelope.Id, _queue.Uri, deadLetterQueue.Uri,
            _cancellation.IsCancellationRequested ? " (the host is stopping)" : "");

        // Nothing was dead lettered and the original is still on SQS, so the error policy must not complete the
        // envelope, which would delete the only copy there is
        throw new DeadLetterMoveFailedException(
            $"Envelope {envelope.Id} could not be sent to the dead letter queue {deadLetterQueue.Uri}; the original is left on {_queue.Uri} so that SQS delivers it again",
            failure);
    }

    public bool NativeDeadLetterQueueEnabled { get; }

    private AmazonSqsEnvelope buildEnvelope(Message message)
    {
        return buildEnvelope([message], message.Body, null);
    }

    /// <summary>
    /// GH-4012 item 4. SQS's own delivery count, requested as a system attribute in
    /// <c>AmazonSqsQueue.ConfigureRequest</c>. Null when absent -- an older queue, a custom receive, or a
    /// broker emulator that does not populate it -- which leaves the redelivery bound simply inactive
    /// rather than guessing.
    /// </summary>
    private static int? readApproximateReceiveCount(Message message)
    {
        if (message.Attributes == null) return null;

        return message.Attributes.TryGetValue("ApproximateReceiveCount", out var raw)
               && int.TryParse(raw, out var count)
            ? count
            : null;
    }

    /// <summary>
    /// Build one envelope from the message(s) that carried it. A fragmented message hands over every
    /// SQS message in the set plus the reassembled body; everything else is a set of one.
    /// </summary>
    private AmazonSqsEnvelope buildEnvelope(Message[] messages, string body, SqsFragmentHeader? fragments)
    {
        var envelope = new AmazonSqsEnvelope(messages);
        var provisionalId = envelope.Id;

        // SQS only returns MessageAttributes when they were explicitly requested, and
        // brokers/SDKs may hand back a null collection when a message carries none (as is
        // the case for MassTransit/NServiceBus messages that keep their metadata in the body).
        // Guarantee a non-null dictionary so ISqsEnvelopeMapper implementations can read freely.
        var attributes = messages[0].MessageAttributes ?? new Dictionary<string, MessageAttributeValue>();
        _mapper.ReadEnvelopeData(envelope, body, attributes);

        // After the mapper, so an id the message carried, or one a custom mapper assigned, still wins. For every
        // endpoint mode, not only Durable: Envelope.Id is also the key of the transactional idempotency check
        // (IdempotencyStyle) on Inline and Buffered endpoints, and one SHA-1 of a short name costs nothing beside
        // the HTTP round trip that received the message.
        _identity.AssignIdIfMissing(envelope, provisionalId, fragments);

        // GH-4012 item 4. Read AFTER the mapper, so a custom ISqsEnvelopeMapper cannot accidentally clear
        // it -- this is Wolverine's own bookkeeping rather than user-mapped data. A fragmented message is
        // one logical delivery, so the first fragment's count speaks for the set.
        envelope.BrokerDeliveryCount = readApproximateReceiveCount(messages[0]);

        // CritterWatch#942 — the Body string (base64, UTF-16, ~2.7× the wire payload size) is fully
        // mapped into the envelope now, and every later use of SqsMessage — single delete, batched
        // delete, requeue-then-delete — reads only ReceiptHandle. The envelope pins SqsMessage for
        // its whole time in flight (which, for buffered endpoints feeding a batching pipeline, can
        // be a long, deep queue), so release the one big thing on it. The mapping-failure path above
        // (raw forward to the dead-letter queue) still has Body because it never reaches here.
        foreach (var message in messages)
        {
            message.Body = null;
        }

        return envelope;
    }

    /// <summary>
    /// Complete every SQS message that carried one envelope. A fragmented message is only really
    /// handled once all of its fragments are deleted; deleting some of them would leave the rest to
    /// reappear at the visibility timeout as an incomplete set that can never be reassembled.
    /// </summary>
    public Task CompleteAsync(Message[] sqsMessages)
    {
        if (sqsMessages.Length == 1)
        {
            return CompleteAsync(sqsMessages[0]);
        }

        return Task.WhenAll(sqsMessages.Select(CompleteAsync));
    }

    public Task CompleteAsync(Message sqsMessage)
    {
        _heartbeat?.Settled(sqsMessage);

        if (_deleteBatching == null)
        {
            return _transport.Client!.DeleteMessageAsync(_queue.QueueUrl, sqsMessage.ReceiptHandle);
        }

        return _deleteBatching.PostAsync(sqsMessage).AsTask();
    }

    /// <summary>
    /// Delete up to <c>DeleteMessageBatchSize</c> messages in one request. DeleteMessageBatch is
    /// not transactional -- SQS can reject individual entries inside an otherwise successful
    /// response -- so each failed entry falls back to a retried single delete. A delete that never
    /// lands only means the message reappears after its visibility timeout, which the durable inbox
    /// deduplicates.
    /// </summary>
    private async Task deleteBatchAsync(Message[] batch)
    {
        var entries = new List<DeleteMessageBatchRequestEntry>(batch.Length);
        for (var i = 0; i < batch.Length; i++)
        {
            entries.Add(new DeleteMessageBatchRequestEntry(i.ToString(), batch[i].ReceiptHandle));
        }

        DeleteMessageBatchResponse response;
        try
        {
            response = await _transport.Client!.DeleteMessageBatchAsync(
                new DeleteMessageBatchRequest(_queue.QueueUrl, entries));
        }
        catch (Exception e)
        {
            _logger.LogError(e,
                "Error deleting a batch of {Count} messages from {Uri}; falling back to individual deletes",
                batch.Length, _queue.Uri);

            foreach (var message in batch)
            {
                await _singleDeleteBlock.PostAsync(message);
            }

            return;
        }

        if (response.Failed == null || response.Failed.Count == 0)
        {
            return;
        }

        foreach (var entry in response.Failed)
        {
            if (int.TryParse(entry.Id, out var index) && index >= 0 && index < batch.Length)
            {
                _logger.LogWarning(
                    "SQS batch delete from {Uri} failed for entry {Id}: {Code} - {Message} (SenderFault: {SenderFault}). Retrying as a single delete",
                    _queue.Uri, entry.Id, entry.Code, entry.Message, entry.SenderFault);

                await _singleDeleteBlock.PostAsync(batch[index]);
            }
            else
            {
                _logger.LogError(
                    "SQS batch delete from {Uri} reported a failed entry with unrecognized Id {Id}: {Code} - {Message}",
                    _queue.Uri, entry.Id, entry.Code, entry.Message);
            }
        }
    }
}
