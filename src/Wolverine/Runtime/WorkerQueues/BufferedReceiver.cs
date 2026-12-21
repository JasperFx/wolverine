using System.Collections.Concurrent;
using System.Diagnostics;
using JasperFx.Blocks;
using JasperFx.Core;
using Microsoft.Extensions.Logging;
using Wolverine.Configuration;
using Wolverine.Logging;
using Wolverine.Persistence.Durability;
using Wolverine.Runtime.Batching;
using Wolverine.Runtime.Partitioning;
using Wolverine.Runtime.Scheduled;
using Wolverine.Transports;
using Wolverine.Transports.Local;
using Wolverine.Transports.Sending;

namespace Wolverine.Runtime.WorkerQueues;

internal class BufferedReceiver : ILocalQueue, IChannelCallback, ISupportNativeScheduling, ISupportDeadLetterQueue,
    IFaultTrackingReceiver, ILatchedReceiver
{
    private readonly RetryBlock<Envelope> _completeBlock;

    private readonly ISender? _deadLetterSender;
    private readonly RetryBlock<Envelope> _deferBlock;
    private readonly Endpoint _endpoint;
    private readonly IWolverineRuntime _runtime;
    private readonly ILogger _logger;
    // GH-5806. The dead-letter sends still retrying in the background, so DrainAsync can wait for them
    private readonly ConcurrentDictionary<DeadLetterRetry, byte> _deadLetterRetries = new();
    private readonly int _boundedCapacity;
    private readonly object _receivingBlockLock = new();
    private volatile IBlock<Envelope> _receivingBlock;
    private readonly InMemoryScheduledJobProcessor _scheduler;
    private readonly DurabilitySettings _settings;

    /// <summary>
    /// GH-3710. Null unless the endpoint opted in with WithInMemoryIdempotency(). Only consulted on the
    /// IReceiver.ReceivedAsync paths -- deliveries that came from a broker. Envelopes enqueued locally
    /// (cascading messages, an in-process retry, a scheduled job firing) never pass through it, because
    /// nothing redelivers those.
    /// </summary>
    private readonly IIncomingIdempotencyGuard? _idempotency;
    private bool _latched;

    // Set as DrainAsync (or Dispose) completes the receiving block, which from then on drops anything posted to it.
    // Volatile because broker deliveries read it on the listener's threads (GH-5217)
    private volatile bool _drained;

    // F3. Built on first use, by the first batch to reach its terminal here
    private readonly object _batchMembersLock = new();
    private BatchMemberInbox? _batchMembers;

    public BufferedReceiver(Endpoint endpoint, IWolverineRuntime runtime, IHandlerPipeline pipeline)
        : this(endpoint, runtime, pipeline, Block<Envelope>.DefaultBoundedCapacity)
    {
    }

    /// <param name="boundedCapacity">
    /// The in-memory buffer size before writers are back-pressured. Broker-backed buffered receivers keep
    /// the bounded default so a fast broker can't flood memory. Local queues that may cascade onto
    /// themselves pass <see cref="Block{T}.Unbounded"/> — a bounded buffer would deadlock a handler that
    /// enqueues to its own queue faster than it drains (GH-3287).
    /// </param>
    protected BufferedReceiver(Endpoint endpoint, IWolverineRuntime runtime, IHandlerPipeline pipeline, int boundedCapacity)
    {
        _endpoint = endpoint;
        _runtime = runtime;
        Uri = endpoint.Uri;
        _logger = runtime.LoggerFactory.CreateLogger<BufferedReceiver>();
        _settings = runtime.DurabilitySettings;
        _idempotency = endpoint.IdempotencyGuard;
        Pipeline = pipeline;

        _scheduler = new InMemoryScheduledJobProcessor(this, _logger)
        {
            Clock = runtime.DurabilitySettings is { } durability ? durability.Clock : TimeProvider.System,

            // GH-6187. Findable by cancelling and rescheduling
            Index = (runtime as WolverineRuntime)?.InMemoryScheduled
        };

        // Guard against a listener-less envelope (e.g. the empty all-zero system/agent-handshake
        // envelope produced during startup) reaching either retry block — env.Listener is null in
        // that case, and an unguarded deref NREs into the retry loop. GH-3013.
        _deferBlock = new RetryBlock<Envelope>(
            (env, _) => env.Listener is { } l ? l.DeferAsync(env).AsTask() : Task.CompletedTask, runtime.Logger,
            runtime.Cancellation);
        _completeBlock = new RetryBlock<Envelope>(
            (env, _) => env.Listener is { } l ? l.CompleteAsync(env).AsTask() : Task.CompletedTask, runtime.Logger,
            runtime.Cancellation);

        _boundedCapacity = boundedCapacity;
        _receivingBlock = buildReceivingBlock();

        if (endpoint.TryBuildDeadLetterSender(runtime, out var dlq))
        {
            _deadLetterSender = dlq;
        }
    }

    /// <summary>
    /// GH-5806. The pauses before each background retry of a failed send to the native dead letter queue, after the
    /// first attempt made inline. Once they are used up the envelope goes to the message store's dead letter storage
    /// </summary>
    internal TimeSpan[] DeadLetterSendPauses { get; set; } = [50.Milliseconds(), 100.Milliseconds(), 250.Milliseconds()];

    private IBlock<Envelope> buildReceivingBlock()
    {
        IBlock<Envelope>? block = null;
        if (_endpoint.GroupShardingSlotNumber == null)
        {
            block = new Block<Envelope>(_endpoint.MaxDegreeOfParallelism, _boundedCapacity, executeAsync);
        }
        else
        {
            var sharded = new ShardedExecutionBlock((int)_endpoint.GroupShardingSlotNumber,
                _runtime.Options.MessagePartitioning, _boundedCapacity, executeAsync,
                // GH-3899: message types exempted from partitioned processing run at the
                // endpoint's normal parallelism instead of a sequential GroupId slot
                _endpoint.MaxDegreeOfParallelism);
            sharded.OnError = (envelope, ex) => onBlockError(block!, envelope, ex);
            block = sharded.DeserializeFirst(Pipeline, _runtime, this);
        }

        // Route block-level failures (an exception escaping the execution machinery itself, or the
        // block faulting terminally per jasperfx#506) through real logging. The JasperFx default sink
        // is stderr, which reads as a silent stall in any structured-logging deployment — and a
        // faulted block freezes QueueCount, which permanently latches a back-pressured listener
        // (GH CritterWatch#922).
        block.OnError = (envelope, ex) => onBlockError(block!, envelope, ex);

        return block;
    }

    /// <summary>
    /// Whether this receiver replaces a terminally faulted receiving block by itself on the next enqueue.
    /// A receiver behind a listener is rebuilt as a whole by its ListeningAgent instead.
    /// </summary>
    protected virtual bool RebuildsFaultedBlock => false;

    // Set on the faulting block's own thread and read without a lock on every enqueue, so a volatile field: an
    // enqueue right after the fault has to see it, or it posts to the dead block (GH-5358)
    private volatile bool _hasFaulted;

    /// <summary>CritterWatch#942 — set when the receiving block faults terminally (jasperfx#506).</summary>
    public bool HasFaulted
    {
        get => _hasFaulted;
        private set => _hasFaulted = value;
    }

    private IBlock<Envelope> currentBlock()
    {
        if (!HasFaulted || !RebuildsFaultedBlock || _drained) return _receivingBlock;

        lock (_receivingBlockLock)
        {
            if (!HasFaulted || _drained) return _receivingBlock;

            // Whatever the faulted block still held is lost, as it would be in a crash; the queue is in-memory.
            // A faulted block's Count freezes at what it held, so it is the number of envelopes lost.
            var faulted = _receivingBlock;
            var lost = faulted.Count;
            _receivingBlock = buildReceivingBlock();
            HasFaulted = false;

            _ = faulted.DisposeAsync().AsTask().ContinueWith(_ => { }, TaskScheduler.Default);

            _logger.LogWarning(
                "The faulted local worker queue for {Uri} was replaced with a new one. {Lost} envelope(s) still buffered in the faulted queue were lost and will not be executed",
                Uri, lost);

            return _receivingBlock;
        }
    }

    private void onBlockError(IBlock<Envelope> block, Envelope? envelope, Exception ex)
    {
        // A terminal block fault (jasperfx#506) reports with a null item. Record the fault FIRST —
        // the flag is what lets ListeningAgent/BackPressureAgent rebuild this receiver — and only
        // then attempt to log: under the memory pressure that typically causes the fault
        // (CritterWatch#942), the logging call itself can throw.
        if (envelope == null)
        {
            // A block that was already replaced must not mark its replacement as faulted
            if (!ReferenceEquals(block, _receivingBlock)) return;

            HasFaulted = true;
            try
            {
                _logger.LogCritical(ex,
                    "The local worker queue for {Uri} has faulted and stopped processing. Messages buffered locally will not be executed",
                    Uri);
            }
            catch
            {
                // Logging failed (e.g. OOM at the GC ceiling). The flag is already set; recovery
                // does not depend on this line landing.
            }
        }
        else
        {
            try
            {
                _logger.LogError(ex, "Error processing envelope {EnvelopeId} ({MessageType}) in the local worker queue for {Uri}",
                    envelope.Id, envelope.MessageType, Uri);
            }
            catch
            {
                // Swallow: an exception escaping this handler would fault the block terminally
                // (Block's onError rung), converting one failed message into a dead listener.
            }
        }
    }

    internal async Task executeAsync(Envelope envelope, CancellationToken _)
    {
        if (_latched && envelope.Listener != null)
        {
            // GH-3710: deferring hands the delivery back to the broker, which may redeliver it. Forget the
            // id, or that redelivery would be dropped as a duplicate of a message that never ran.
            _idempotency?.Release(envelope);
            await _deferBlock.PostAsync(envelope).ConfigureAwait(false);
            return;
        }

        try
        {
            if (envelope.ContentType.IsEmpty())
            {
                envelope.ContentType = EnvelopeConstants.JsonContentType;
            }

            await Pipeline!.InvokeAsync(envelope, this).ConfigureAwait(false);

            // GH-3710. HasBeenAcked answers "did this reach a terminal the broker will not undo?" --
            // MessageContext.CompleteAsync sets it on success and on a native dead-letter move, while a
            // requeue back to the broker (IChannelCallback.DeferAsync -> TryRequeueAsync) does not. Only the
            // former may be remembered; remembering a requeued id would silently discard its redelivery.
            recordOutcome(envelope);
        }
        catch (Exception? e)
        {
            // GH-3710: the pipeline never reached a terminal, so nothing about this id may be remembered.
            _idempotency?.Release(envelope);

            // This *should* never happen, but of course it will
            try
            {
                _logger.LogError(e, "Unexpected error in Pipeline invocation");
            }
            catch
            {
                // CritterWatch#942 — if the log call itself throws (an OOM at the GC hard limit is
                // the observed case), letting it escape here faults the receiving block terminally
                // via Block's error rung, and a faulted block never recovers. Swallowing is the
                // lesser evil: the message fails, the listener survives.
            }

            // GH-5926. The pipeline never reached a terminal, so nothing settled this delivery. Settle it now, as it
            // was on arrival before, rather than hold its broker position for the life of the listener
            if (envelope.Listener is ISettlesAfterHandlingListener)
            {
                try
                {
                    await _completeBlock.PostAsync(envelope).ConfigureAwait(false);
                }
                catch
                {
                    // Same reason as above: nothing may escape into the receiving block
                }
            }
        }
    }

    private void recordOutcome(Envelope envelope)
    {
        if (_idempotency == null) return;

        if (envelope.HasBeenAcked)
        {
            _idempotency.MarkProcessed(envelope);
        }
        else
        {
            _idempotency.Release(envelope);
        }
    }

    /// <summary>
    /// F3. Settles the inbox rows of the members of a batch executing on this queue. A buffered queue has no inbox of
    /// its own, but a member that arrived on a durable listener has a row all the same.
    /// </summary>
    internal BatchMemberInbox BatchMembers
    {
        get
        {
            if (_batchMembers != null) return _batchMembers;

            lock (_batchMembersLock)
            {
                return _batchMembers ??= new BatchMemberInbox(_runtime, _logger, _settings.Cancellation);
            }
        }
    }

    ValueTask IChannelCallback.CompleteAsync(Envelope envelope)
    {
        // When the durability agent recovers a persisted envelope and dispatches it to this
        // non-durable queue (DLQ replay per GH-1942, or scheduled-message firing), the envelope
        // carries a recovery listener: a LocalQueueRecoveryListener from BufferedLocalQueue, or
        // the RetryOnInlineChannelCallback ListeningAgent hands a broker endpoint's receiver.
        // Successful pipeline completion marks the inbox row Handled through it. Without this,
        // the row sits in wolverine_incoming forever. GH-5676: it happens here, inside the
        // pipeline's completion, so a tracked session sees the message succeed only after the
        // row is marked.
        if (envelope.Listener is IRecoveredEnvelopeListener recovery)
        {
            return recovery.CompleteAsync(envelope);
        }

        // GH-5926. A delivery from a listener that settles once the message finishes, not on arrival. Every terminal
        // (success, discard, a dead letter move) funnels through here
        if (envelope.Listener is ISettlesAfterHandlingListener settlesLater)
        {
            return settlesLater.CompleteAsync(envelope);
        }

        // CritterWatch#942 — a grouped batch envelope reaching its terminal on a buffered local
        // queue settles its members' pending-count against their originating listeners, so the
        // listeners' back-pressure accounting sees the batching pipeline drain. All terminals
        // (success, dead-letter move, discard) funnel through this channel callback.
        if (envelope.Batch != null)
        {
            if (_runtime is WolverineRuntime runtime)
            {
                runtime.BatchingPendingCounts.SettleBatch(envelope);
            }

            // F3. A member that arrived on a durable listener has its own inbox row, owned by this node. This is the
            // member's terminal as much as the batch's: without it every member stayed Incoming and ran again after
            // the next restart. A replayed member is not here -- it was taken out of this batch and rides its
            // reduced batch to that batch's own terminal (F1)
            return BatchMembers.MarkMembersAsHandledAsync(envelope);
        }

        return ValueTask.CompletedTask;
    }

    async ValueTask IChannelCallback.DeferAsync(Envelope envelope)
    {
        if (envelope.Listener == null)
        {
            await EnqueueAsync(envelope).ConfigureAwait(false);
            return;
        }

        try
        {
            var nativelyRequeued = await envelope.Listener.TryRequeueAsync(envelope).ConfigureAwait(false);
            if (!nativelyRequeued)
            {
                await EnqueueAsync(envelope).ConfigureAwait(false);
            }
        }
        catch (Exception e)
        {
            _logger.LogError(e, "Error trying to use native dead letter queue for {Uri}", Uri);
            await EnqueueAsync(envelope).ConfigureAwait(false);
        }
    }

    public IHandlerPipeline Pipeline { get; } = null!;

    public Uri Uri { get; }

    public int QueueCount => (int)_receivingBlock.Count;

    /// <summary>
    /// Immediately latch to stop processing new messages without draining.
    /// </summary>
    public void Latch()
    {
        _latched = true;
    }

    public async ValueTask DrainAsync()
    {
        // If _latched was already true, this drain was triggered during shutdown
        // (after StopAndDrainAsync called Latch()). Safe to wait for in-flight items.
        // If _latched was false, this drain may have been triggered from within the handler
        // pipeline (e.g., rate limiting pause via PauseListenerContinuation). Waiting for
        // the receiving block to complete would deadlock because the current message's
        // execute function is still on the call stack.
        var waitForCompletion = _latched;
        _latched = true;

        // GH-5217. Raised BEFORE the block is completed, not after the wait below. Anything posted from here on is
        // dropped by the block, so the ReceivedAsync paths have to see the flag and defer instead of acking for the
        // whole of the wait, not only once it is over.
        _drained = true;
        _receivingBlock.Complete();

        if (waitForCompletion)
        {
            try
            {
                var completion = _receivingBlock.WaitForCompletionAsync();
                await Task.WhenAny(completion, Task.Delay(_settings.DrainTimeout)).ConfigureAwait(false);
            }
            catch (Exception e)
            {
                _logger.LogDebug(e, "Error waiting for in-flight message processing to complete at {Uri}", Uri);
            }
        }

        await _completeBlock.DrainAsync().ConfigureAwait(false);
        await _deferBlock.DrainAsync().ConfigureAwait(false);

        if (_batchMembers != null)
        {
            await _batchMembers.DrainAsync().ConfigureAwait(false);
        }

        await drainDeadLetterRetriesAsync().ConfigureAwait(false);
    }

    /// <summary>
    /// GH-5806. Endpoints drain before the host cancels anything and before the message store shuts down, so a
    /// dead-letter send still retrying here either succeeds or reaches dead letter storage while the store is open
    /// </summary>
    private async Task drainDeadLetterRetriesAsync()
    {
        var pending = _deadLetterRetries.Keys.ToArray();
        if (pending.Length == 0) return;

        var all = Task.WhenAll(pending.Select(x => x.Task));
        if (await Task.WhenAny(all, Task.Delay(_settings.DrainTimeout)).ConfigureAwait(false) == all) return;

        foreach (var retry in pending.Where(x => !x.Task.IsCompleted))
        {
            _logger.LogError(
                "Envelope {EnvelopeId} ({MessageType}) was still being moved to the dead letter queue for {Uri} when the drain timed out",
                retry.Envelope.Id, retry.Envelope.MessageType, Uri);
        }
    }

    public void Enqueue(Envelope envelope)
    {
        if (envelope.IsPing() || droppedBatchAfterDrain(envelope))
        {
            return;
        }

        var activity = _endpoint.TelemetryEnabled ? WolverineTracing.StartReceiving(envelope) : null;
        currentBlock().Post(envelope);
        activity?.Stop();
    }

    public async ValueTask EnqueueAsync(Envelope envelope)
    {
        if (envelope.IsPing() || droppedBatchAfterDrain(envelope))
        {
            return;
        }

        var activity = _endpoint.TelemetryEnabled ? WolverineTracing.StartReceiving(envelope) : null;
        await currentBlock().PostAsync(envelope).ConfigureAwait(false);
        activity?.Stop();
    }

    /// <summary>
    /// F8. A drained receiving block silently drops whatever is posted to it. A batch dropped that way -- assembled
    /// after the drain, or requeued by a failure as the queue stopped -- never reaches a terminal, so release its
    /// members' pending counts here. Members with inbox rows are not settled: the listener that holds them
    /// releases them to be recovered.
    /// </summary>
    private bool droppedBatchAfterDrain(Envelope envelope)
    {
        if (!_drained || envelope.Batch == null) return false;

        if (_runtime is WolverineRuntime runtime)
        {
            runtime.BatchingPendingCounts.SettleBatch(envelope);
        }

        foreach (var member in envelope.Batch)
        {
            member.InBatch = false;
        }

        _logger.LogDebug("Dropping batch envelope {EnvelopeId} ({MessageType}) enqueued after {Uri} was drained",
            envelope.Id, envelope.MessageType, Uri);

        return true;
    }

    async ValueTask IReceiver.ReceivedAsync(IListener listener, Envelope[] messages)
    {
        // wall clock: ReceivedAt is the real receipt time (broker lease extension, receive-dwell tracing); due and expiry read the app clock
        var now = DateTimeOffset.UtcNow;

        if (_settings.Cancellation.IsCancellationRequested)
        {
            throw new OperationCanceledException();
        }

        // GH-5676. Envelopes recovered from the message store have no broker delivery to settle on arrival. Their
        // completion is the inbox row, and IChannelCallback.CompleteAsync marks it once the handler succeeds
        // GH-5926. A listener that settles its deliveries once they finish is not settled on arrival either
        var recovered = listener is IRecoveredEnvelopeListener or ISettlesAfterHandlingListener;

        foreach (var envelope in messages)
        {
            envelope.MarkReceived(listener, now, _settings, _endpoint.WireTap);

            // GH-5217. Checked per envelope: a drain can land part way through a batch
            if (_drained)
            {
                await deferAfterDrainAsync(envelope).ConfigureAwait(false);
                continue;
            }

            if (!envelope.IsExpired() && !isDuplicate(envelope))
            {
                await EnqueueAsync(envelope).ConfigureAwait(false);

                if (recovered) continue;
            }

            await _completeBlock.PostAsync(envelope).ConfigureAwait(false);
        }

        _logger.IncomingBatchReceived(Uri, messages);
    }

    public async ValueTask ReceivedAsync(IListener listener, Envelope envelope)
    {
        // wall clock: ReceivedAt is the real receipt time (broker lease extension, receive-dwell tracing); due and expiry read the app clock
        var now = DateTimeOffset.UtcNow;
        envelope.MarkReceived(listener, now, _settings, _endpoint.WireTap);

        if (_drained)
        {
            await deferAfterDrainAsync(envelope).ConfigureAwait(false);
            return;
        }

        if (envelope.IsExpired())
        {
            await _completeBlock.PostAsync(envelope).ConfigureAwait(false);
            return;
        }

        if (isDuplicate(envelope))
        {
            // Already acked by the _completeBlock post below, exactly as the durable path acks-and-drops a
            // duplicate incoming envelope.
            await _completeBlock.PostAsync(envelope).ConfigureAwait(false);
            return;
        }

        if (envelope.Status == EnvelopeStatus.Scheduled)
        {
            _scheduler.Enqueue(envelope.ScheduledTime!.Value, envelope);
        }
        else
        {
            await EnqueueAsync(envelope).ConfigureAwait(false);
        }

        // GH-5926. Settled by IChannelCallback.CompleteAsync once the message reaches a terminal, so a node that stops
        // with this message still queued or running leaves it with the broker
        if (listener is not ISettlesAfterHandlingListener)
        {
            await _completeBlock.PostAsync(envelope).ConfigureAwait(false);
        }

        _logger.IncomingReceived(envelope, Uri);
    }

    /// <summary>
    /// GH-5217. A drained receiving block drops whatever is posted to it, and the ReceivedAsync paths ack every
    /// delivery right after posting it -- so a broker delivery that reached this receiver after its drain used to be
    /// acked and lost: no handler, no dead letter, no log line. Hand it back to the broker instead, exactly as
    /// <see cref="executeAsync"/> does for a delivery it meets while latched. A delivery should not be able to get
    /// here at all -- the listener feeding this receiver is stopped before the drain -- so one that does means a
    /// consumer was leaked somewhere, and that is worth a warning.
    /// </summary>
    private async ValueTask deferAfterDrainAsync(Envelope envelope)
    {
        try
        {
            _logger.LogWarning(
                "Envelope {EnvelopeId} ({MessageType}) was delivered to the drained receiver for {Uri} and is being deferred back to the broker. This usually means a listener or consumer for this endpoint was left running after it should have been stopped",
                envelope.Id, envelope.MessageType, Uri);
        }
        catch
        {
            // Never let a logging failure turn into an ack or a lost message
        }

        await _deferBlock.PostAsync(envelope).ConfigureAwait(false);
    }

    /// <summary>
    /// GH-3710. Claim this broker delivery for the in-memory idempotency guard, answering true when it is a
    /// redelivery of something already handled (or in flight) within the window. Always false when the
    /// endpoint did not opt in.
    /// </summary>
    private bool isDuplicate(Envelope envelope)
    {
        if (_idempotency == null || _idempotency.TryBeginProcessing(envelope)) return false;

        _logger.LogDebug(
            "Discarding duplicate delivery of envelope {EnvelopeId} ({MessageType}) at {Uri}; it was already handled within the in-memory idempotency window",
            envelope.Id, envelope.MessageType, Uri);

        return true;
    }

    public void Dispose()
    {
        _drained = true;
        _receivingBlock.Complete();
        _completeBlock.Dispose();
        _deferBlock.Dispose();

        if (_deadLetterSender is IDisposable d)
        {
            d.SafeDispose();
        }

        _batchMembers?.Dispose();
    }

    /// <summary>
    /// The first send to the native dead letter queue is made inline. A failed send is retried in the background
    /// (<see cref="DeadLetterSendPauses"/>). GH-5806: the broker delivery was settled on arrival, so this envelope is
    /// the only copy. When no send succeeds, or the host stops first, it goes to the message store's dead letter
    /// storage instead of being discarded
    /// </summary>
    public async Task MoveToErrorsAsync(Envelope envelope, Exception exception)
    {
        DeadLetterQueueConstants.StampFailureMetadata(envelope, exception, _runtime.DurabilitySettings.DeadLetterFingerprinter);

        try
        {
            await sendToDeadLetterQueueAsync(envelope).ConfigureAwait(false);
            return;
        }
        catch (Exception e)
        {
            if (_settings.Cancellation.IsCancellationRequested)
            {
                await fallBackToDeadLetterStorageAsync(envelope, exception, e, 1).ConfigureAwait(false);
                return;
            }

            _logger.LogError(e,
                "Error sending envelope {EnvelopeId} ({MessageType}) to the dead letter queue for {Uri}; retrying",
                envelope.Id, envelope.MessageType, Uri);

            var retry = new DeadLetterRetry(envelope);
            retry.Task = Task.Run(() => retryDeadLetterSendAsync(envelope, exception, e));
            _deadLetterRetries[retry] = 0;
            _ = retry.Task.ContinueWith(_ => _deadLetterRetries.TryRemove(retry, out var _),
                CancellationToken.None, TaskContinuationOptions.ExecuteSynchronously, TaskScheduler.Default);
        }
    }

    private async Task sendToDeadLetterQueueAsync(Envelope envelope)
    {
        await _deadLetterSender!.SendAsync(envelope).ConfigureAwait(false);
        await completeRecoveredDeadLetterAsync(envelope).ConfigureAwait(false);
    }

    private async Task retryDeadLetterSendAsync(Envelope envelope, Exception exception, Exception sendFailure)
    {
        var attempts = 1;
        try
        {
            foreach (var pause in DeadLetterSendPauses)
            {
                if (_settings.Cancellation.IsCancellationRequested) break;

                try
                {
                    await Task.Delay(pause, _settings.Cancellation).ConfigureAwait(false);
                }
                catch (OperationCanceledException)
                {
                    break;
                }

                attempts++;
                try
                {
                    await sendToDeadLetterQueueAsync(envelope).ConfigureAwait(false);
                    return;
                }
                catch (Exception e)
                {
                    sendFailure = e;
                    _logger.LogError(e,
                        "Error sending envelope {EnvelopeId} ({MessageType}) to the dead letter queue for {Uri} on attempt {Attempts}",
                        envelope.Id, envelope.MessageType, Uri, attempts);
                }
            }
        }
        catch (Exception e)
        {
            sendFailure = e;
        }

        await fallBackToDeadLetterStorageAsync(envelope, exception, sendFailure, attempts).ConfigureAwait(false);
    }

    /// <summary>
    /// GH-5806. Never throws. A recovered envelope (GH-5676) is not completed here: the dead-letter move takes its row
    /// out of the inbox, and if the move fails the row has to stay so the envelope is recovered again
    /// </summary>
    private async Task fallBackToDeadLetterStorageAsync(Envelope envelope, Exception exception, Exception sendFailure,
        int attempts)
    {
        var store = envelope.Store ?? _runtime.Storage;
        if (store is NullMessageStore)
        {
            _logger.LogError(sendFailure,
                "Envelope {EnvelopeId} ({MessageType}) could not be sent to the dead letter queue for {Uri} after {Attempts} attempt(s), and there is no message store to fall back to, so it was discarded",
                envelope.Id, envelope.MessageType, Uri, attempts);
            return;
        }

        try
        {
            await store.Inbox.MoveToDeadLetterStorageAsync(envelope, exception).ConfigureAwait(false);
        }
        catch (Exception e)
        {
            if (envelope.Listener is IRecoveredEnvelopeListener)
            {
                _logger.LogError(e,
                    "Envelope {EnvelopeId} ({MessageType}) could not be sent to the dead letter queue for {Uri} after {Attempts} attempt(s), and moving it to dead letter storage failed too. Its inbox row is left in place to be recovered again",
                    envelope.Id, envelope.MessageType, Uri, attempts);
            }
            else
            {
                _logger.LogError(e,
                    "Envelope {EnvelopeId} ({MessageType}) could not be sent to the dead letter queue for {Uri} after {Attempts} attempt(s), and moving it to dead letter storage failed too, so it was discarded",
                    envelope.Id, envelope.MessageType, Uri, attempts);
            }

            return;
        }

        _logger.LogError(sendFailure,
            "Envelope {EnvelopeId} ({MessageType}) could not be sent to the dead letter queue for {Uri} after {Attempts} attempt(s), so it was moved to dead letter storage in the message store instead",
            envelope.Id, envelope.MessageType, Uri, attempts);
    }

    private sealed class DeadLetterRetry(Envelope envelope)
    {
        public Envelope Envelope { get; } = envelope;
        public Task Task { get; set; } = Task.CompletedTask;
    }

    public bool NativeDeadLetterQueueEnabled => _deadLetterSender != null;

    /// <summary>
    /// GH-5676. A recovered envelope moved to the native dead letter queue still has its inbox row, and nothing else
    /// completes it on that path. Mark it once the dead letter queue has the envelope. A failure here is logged and not
    /// rethrown, so the retry block never sends the dead letter twice
    /// </summary>
    private async Task completeRecoveredDeadLetterAsync(Envelope envelope)
    {
        if (envelope.Listener is not IRecoveredEnvelopeListener recovery) return;

        try
        {
            await recovery.CompleteAsync(envelope).ConfigureAwait(false);
        }
        catch (Exception e)
        {
            _logger.LogError(e,
                "Error completing recovered envelope {EnvelopeId} ({MessageType}) after moving it to the dead letter queue for {Uri}",
                envelope.Id, envelope.MessageType, Uri);
        }
    }

    Task ISupportNativeScheduling.MoveToScheduledUntilAsync(Envelope envelope, DateTimeOffset time)
    {
        _logger.LogDebug("Moving envelope {EnvelopeId} ({MessageType}) to scheduled status in buffered receiver until {ScheduledTime}", envelope.Id, envelope.MessageType, time);
        envelope.ScheduledTime = time;

        // A retry: GH-6181, Wolverine computed the time from the application's clock, which the scheduler reads
        _scheduler.Enqueue(time, envelope);

        return Task.CompletedTask;
    }

    public void ScheduleExecution(Envelope envelope)
    {
        if (!envelope.ScheduledTime.HasValue)
        {
            throw new ArgumentOutOfRangeException(nameof(envelope),
                $"There is no {nameof(Envelope.ScheduledTime)} value");
        }

        _logger.LogDebug("Scheduling envelope {EnvelopeId} ({MessageType}) execution via in-memory scheduler at {ExecutionTime}", envelope.Id, envelope.MessageType, envelope.ScheduledTime.Value);

        // GH-6174 / GH-6181: the time is on the application's clock, and so is the scheduler
        _scheduler.Enqueue(envelope.ScheduledTime.Value, envelope);
    }
}