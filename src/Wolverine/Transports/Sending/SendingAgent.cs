using JasperFx.Blocks;
using JasperFx.Core;
using Microsoft.Extensions.Logging;
using Wolverine.Configuration;
using Wolverine.ErrorHandling;
using Wolverine.Logging;
using Wolverine.Persistence.Durability;
using Wolverine.Runtime;
using Wolverine.Util;

namespace Wolverine.Transports.Sending;

public abstract class SendingAgent : ISendingAgent, ISenderCallback, ISenderCircuit, IAsyncDisposable, ISendingQueueDepth, IRetriesSendsLater
{
    private readonly SemaphoreSlim _failureCountLock = new(1, 1);
    private readonly ILogger _logger;
    private readonly IMessageTracker _messageLogger;
    protected readonly ISender _sender;

    protected readonly RetryBlock<Envelope> _sending;
    protected readonly DurabilitySettings _settings;
    private CircuitWatcher? _circuitWatcher;
    private int _failureCount;
    private volatile bool _disposed;

    // GH-6708. The timer of a pause a PauseSending rule started, so resuming early can stop it from resuming again
    // later, in the middle of whatever happens next
    private CancellationTokenSource? _pause;
    // wall clock: liveness of real I/O, read by health monitoring and idle-sender cleanup on the real clock
    private DateTimeOffset _lastMessageSentAt = DateTimeOffset.UtcNow;

    private readonly IWolverineRuntime? _runtime;
    private readonly SendingFailurePolicies? _sendingFailurePolicies;

    // GH-6779. Envelopes handed to the send loop that it has not finished with, counted here unless the sender
    // counts them itself (a BatchedSender holds them long after the send loop has handed them over)
    private int _sendingNow;
    private readonly bool _countsOwnSends;
    private readonly ISendingQueueDepth? _senderDepth;

    public SendingAgent(ILogger logger, IMessageTracker messageLogger, ISender sender, DurabilitySettings settings,
        Endpoint endpoint) : this(logger, messageLogger, sender, settings, endpoint, null, null)
    {
    }

    public SendingAgent(ILogger logger, IMessageTracker messageLogger, ISender sender, DurabilitySettings settings,
        Endpoint endpoint, IWolverineRuntime? runtime, SendingFailurePolicies? sendingFailurePolicies)
    {
        _logger = logger;
        _messageLogger = messageLogger;
        _sender = sender;
        _settings = settings;
        Endpoint = endpoint;
        _runtime = runtime;
        _sendingFailurePolicies = sendingFailurePolicies;

        Func<Envelope, CancellationToken, Task> senderDelegate = _sender is ISenderRequiresCallback
            ? sendWithCallbackHandlingAsync
            : sendWithExplicitHandlingAsync;

        _sending = new RetryBlock<Envelope>(senderDelegate, logger, _settings.Cancellation);

        _senderDepth = _sender as ISendingQueueDepth;
        _countsOwnSends = !(_sender is ISenderRequiresCallback && _senderDepth != null);
    }

    public ISender Sender => _sender;

    /// <summary>
    ///     GH-6779. The envelopes this agent holds in memory and in flight: handed to it and not yet sent, failed for
    ///     good or set aside for retry. See <see cref="ISendingQueueDepth" />
    /// </summary>
    public int QueueDepth => Volatile.Read(ref _sendingNow) + (_senderDepth?.QueueDepth ?? 0);

    /// <summary>
    ///     GH-6779. Hand an envelope to the send loop from outside it, counted in <see cref="QueueDepth" /> until the
    ///     loop is done with it. The send loop's own re-post of a failed send is the same envelope, still counted by
    ///     the call that handed it over, so it posts to the loop directly
    /// </summary>
    protected Task postToSendingAsync(Envelope envelope)
    {
        if (!_countsOwnSends) return _sending.PostAsync(envelope);

        Interlocked.Increment(ref _sendingNow);
        Task posted;
        try
        {
            posted = _sending.PostAsync(envelope);
        }
        catch
        {
            Interlocked.Decrement(ref _sendingNow);
            throw;
        }

        if (posted.IsCompleted)
        {
            Interlocked.Decrement(ref _sendingNow);
            return posted;
        }

        return countUntilDoneAsync(posted);
    }

    private async Task countUntilDoneAsync(Task posted)
    {
        try
        {
#pragma warning disable VSTHRD003 // started by postToSendingAsync for exactly this method to finish
            await posted.ConfigureAwait(false);
#pragma warning restore VSTHRD003
        }
        finally
        {
            Interlocked.Decrement(ref _sendingNow);
        }
    }

    /// <summary>
    ///     GH-6779. Count a send that bypasses the send loop, like a serverless inline send, while it runs
    /// </summary>
    protected async Task countWhileSendingAsync(Func<Task> send)
    {
        Interlocked.Increment(ref _sendingNow);
        try
        {
            await send().ConfigureAwait(false);
        }
        finally
        {
            Interlocked.Decrement(ref _sendingNow);
        }
    }

    public virtual async ValueTask DisposeAsync()
    {
        _disposed = true;

        // Stop the circuit-breaker ping loop before tearing down the sender it pings through --
        // otherwise it keeps running against a disposed/unreachable destination indefinitely.
        _circuitWatcher?.SafeDispose();
        _circuitWatcher = null;
        cancelPendingPause();

        await _sender.MaybeDisposeAsync().ConfigureAwait(false);

        _sending.Dispose();
        _failureCountLock.Dispose();
    }

    Task ISenderCallback.MarkTimedOutAsync(OutgoingMessageBatch outgoing)
    {
        _logger.OutgoingBatchFailed(outgoing);
        return markFailedAsync(outgoing);
    }

    /// <summary>
    ///     The envelopes in this batch can never be sent to this destination -- the transport has already
    ///     decided that retrying would fail identically forever, like an envelope its mapper cannot turn into
    ///     a broker message. GH-5055: they are moved to dead letter storage when the application has a message
    ///     store, so they can be seen and replayed, rather than only logged. A durable agent also has to clear
    ///     them out of the outgoing table, which is why this is virtual.
    /// </summary>
    public virtual async Task MarkSerializationFailureAsync(OutgoingMessageBatch outgoing)
    {
        await MoveUnsendableToDeadLetterStorageAsync(outgoing);
    }

    /// <summary>
    ///     GH-5055. Move what the transport can never send to dead letter storage. Answers the envelopes whose dead
    ///     letter could not be written, which a durable agent leaves in its outbox. Without a message store there is
    ///     nowhere to move them, so they are only logged, as before
    /// </summary>
    internal async Task<IReadOnlyList<Envelope>> MoveUnsendableToDeadLetterStorageAsync(OutgoingMessageBatch outgoing)
    {
        _logger.OutgoingBatchFailed(outgoing);

        if (_runtime == null || _runtime.Storage is NullMessageStore)
        {
            var exception = new Exception("Serialization failure with outgoing envelopes " +
                                          outgoing.Messages.Select(x => x.ToString()).Join(", "));
            _logger.LogError(exception, "Serialization failure");
            return [];
        }

        List<Envelope>? notMoved = null;
        foreach (var envelope in outgoing.Messages)
        {
            var exception = new UnsendableEnvelopeException(envelope, outgoing.Destination);
            if (!await UnsendableOutgoingEnvelopes.TryMoveToDeadLetterStorageAsync(_runtime,
                    envelope.Store ?? _runtime.Storage, envelope, exception, _logger))
            {
                (notMoved ??= new()).Add(envelope);
            }
        }

        return notMoved ?? (IReadOnlyList<Envelope>)[];
    }

    Task ISenderCallback.MarkQueueDoesNotExistAsync(OutgoingMessageBatch outgoing)
    {
        _logger.OutgoingBatchFailed(outgoing, new QueueDoesNotExistException(outgoing));

        return Task.CompletedTask;
    }

    Task ISenderCallback.MarkProcessingFailureAsync(OutgoingMessageBatch outgoing)
    {
        _logger.OutgoingBatchFailed(outgoing);
        return markFailedAsync(outgoing);
    }

    public Task MarkProcessingFailureAsync(OutgoingMessageBatch outgoing, Exception? exception)
    {
        if (isShutdownCancellation(exception))
        {
            logInterruptedByShutdown(outgoing);
            return Task.CompletedTask;
        }

        // GH-6681. One line per failed attempt. This also logged "Failure trying to send a message batch" at
        // Error with the same exception, so every attempt showed up twice
        _logger.OutgoingBatchFailed(outgoing, exception);
        return markFailedAsync(outgoing, exception);
    }

    Task ISenderCallback.MarkSenderIsLatchedAsync(OutgoingMessageBatch outgoing)
    {
        return markFailedAsync(outgoing);
    }

    public abstract Task MarkSuccessfulAsync(OutgoingMessageBatch outgoing);

    public Task<bool> TryToResumeAsync(CancellationToken cancellationToken)
    {
        return _sender.PingAsync();
    }

    TimeSpan ISenderCircuit.RetryInterval => Endpoint.PingIntervalForCircuitResume;

    async Task ISenderCircuit.ResumeAsync(CancellationToken cancellationToken)
    {
        using var activity = WolverineTracing.ActivitySource.StartActivity(WolverineTracing.SendingResumed);
        activity?.SetTag(WolverineTracing.EndpointAddress, Endpoint.Uri);

        await closeCircuitAsync();

        await replaySetAsideAsync();
    }

    // Send again what was set aside for retry while the agent was latched. Each envelope is taken out of what is set
    // aside before it is sent, so replays that overlap never send one twice
    private async Task replaySetAsideAsync()
    {
        Interlocked.Increment(ref _replaying);
        try
        {
            await replaySetAsideWithRetriesAsync().ConfigureAwait(false);
        }
        finally
        {
            Interlocked.Decrement(ref _replaying);
        }
    }

    private async Task replaySetAsideWithRetriesAsync()
    {
        var attempts = 0;

        // Nothing is left to send through once the runtime is stopping or the agent is disposed, and the retries would
        // otherwise never end
        while (!isStopping())
        {
            try
            {
                await afterRestartingAsync(_sender).ConfigureAwait(false);
                return;
            }
            catch (Exception e)
            {
                // A replay that DisposeAsync or the shutdown raced, sending through a sender or send loop that is going
                // away. That is the shutdown, not a failure worth an error in the log
                if (isStopping())
                {
                    _logger.LogDebug(e, "Stopped resending what was set aside for retry to {Destination} because the application is shutting down", Destination);
                    return;
                }

                _logger.LogError(e, "Unexpected failure resending what was set aside for retry to {Destination}", Destination);
                attempts++;
                await Task.Delay(attempts * 100).ConfigureAwait(false);
            }
        }
    }

    // Replays started or about to start. What is set aside is on its way while there is one, even in the moment it is in
    // neither place
    private int _replaying;

    /// <summary>
    ///     Whether something handed to this agent, or taken out of what it set aside, is still on its way to the broker
    /// </summary>
    internal bool IsSending => QueueDepth > 0 || Volatile.Read(ref _replaying) > 0 ||
                               _scheduledRetries is { IsHandingOver: true };

    // Set once a shutdown has warned about everything this agent still held, so nothing warns about it a second time
    protected bool _warnedAboutUnsent;

    private bool isStopping() => _disposed || _settings.Cancellation.IsCancellationRequested;

    // For a caller that may be running inside the sender's own block, like the callbacks of a BatchedSender. The blocks
    // of a sender are bounded, so posting to them from inside one, and waiting for room, could wait forever
    private void replaySetAsideInBackground()
    {
        // Counted from here on, not from when the task gets to run
        Interlocked.Increment(ref _replaying);
        _ = Task.Run(async () =>
        {
            try
            {
                await replaySetAsideAsync().ConfigureAwait(false);
            }
            finally
            {
                Interlocked.Decrement(ref _replaying);
            }
        });
    }

    public Endpoint Endpoint { get; }

    public Uri? ReplyUri { get; set; }

    public Uri Destination => _sender.Destination;

    public bool Latched { get; private set; }
    public abstract bool IsDurable { get; }

    public async ValueTask EnqueueOutgoingAsync(Envelope envelope)
    {
        setDefaults(envelope);

        // GH-6863. A durable envelope's outbox row is already written by the time it gets here
        StampOutboxFence(envelope);

        // An outbox transaction may already have written this envelope's row
        if (await tryDeadLetterUnknownTenantAsync(envelope, true)) return;

        var pooled = envelope.FromPool;
        if (pooled) _messageLogger.Sent(envelope);

        await postToSendingAsync(envelope);

        // wall clock: liveness of real I/O, read by health monitoring and idle-sender cleanup on the real clock
        _lastMessageSentAt = DateTimeOffset.UtcNow;
        if (!pooled) _messageLogger.Sent(envelope);
    }

    public async ValueTask StoreAndForwardAsync(Envelope envelope)
    {
        setDefaults(envelope);

        // Checked before the envelope is stored, so an unknown-tenant message never enters the outbox
        if (await tryDeadLetterUnknownTenantAsync(envelope, false)) return;

        // GH-3709. Handing a POOLED envelope to the sending block publishes it to another thread that may
        // send it, succeed, and return it to the pool -- Envelope.Reset(), which nulls Destination and
        // MessageType -- before this frame resumes. Reading it afterwards for metrics is therefore a data
        // race, and it surfaced as an intermittent NullReferenceException out of Envelope.ToMetricsHeaders()
        // (Destination non-null at its own guard, null one line later) under concurrent publishing. It was
        // found through EndpointMode.NativeAck, which mapped to BufferedSendingAgent at the time; GH-4061 has
        // since moved NativeAck onto the inline agent, so the remaining exposure is any BufferedInMemory
        // endpoint. Non-pooled envelopes -- every durable send, and anything published inside a tracking
        // session -- keep the original ordering, so a store that throws still reports no send.
        var pooled = envelope.FromPool;
        if (pooled) _messageLogger.Sent(envelope);

        await storeAndForwardAsync(envelope);

        // wall clock: liveness of real I/O, read by health monitoring and idle-sender cleanup on the real clock
        _lastMessageSentAt = DateTimeOffset.UtcNow;
        if (!pooled) _messageLogger.Sent(envelope);
    }

    /// <summary>
    ///     GH-4824. Only an agent with an outbox behind it can answer true; see
    ///     <see cref="ISendingAgent.TryStoreOutgoingAsync" />. <c>DurableSendingAgent</c> overrides this.
    /// </summary>
    public virtual ValueTask<bool> TryStoreOutgoingAsync(Envelope envelope)
    {
        return new ValueTask<bool>(false);
    }

    public bool SupportsNativeScheduledSend => _sender.SupportsNativeScheduledSend;

    public DateTimeOffset LastMessageSentAt => _lastMessageSentAt;

    protected async Task executeWithRetriesAsync(Func<Task> action)
    {
        var i = 0;
        while (true)
        {
            try
            {
                await action().ConfigureAwait(false);
                return;
            }
            catch (Exception e)
            {
                _logger.LogError(e, "Unexpected failure");
                i++;
                await Task.Delay(i * 100).ConfigureAwait(false);
            }
        }
    }

    // GH-4824: protected rather than private so DurableSendingAgent.TryStoreOutgoingAsync can apply the
    // same defaults before writing the outbox row. Pure assignments, so applying them twice is a no-op.
    protected void setDefaults(Envelope envelope)
    {
        envelope.Status = EnvelopeStatus.Outgoing;
        envelope.OwnerId = _settings.OutgoingOwnerId;
        envelope.ReplyUri ??= ReplyUri;
    }

    protected abstract Task storeAndForwardAsync(Envelope envelope);

    protected abstract Task afterRestartingAsync(ISender sender);

    public abstract Task MarkSuccessfulAsync(Envelope outgoing);

    public async Task LatchAndDrainAsync()
    {
        Latched = true;

        try
        {
            await drainOtherAsync();
            await _sending.DrainAsync();
        }
        catch (Exception e)
        {
            _logger.LogError(e, "Error while trying to drain the outgoing sender for {Uri}", Destination);
        }

        _logger.CircuitBroken(Destination);
    }

    /// <summary>
    /// Pause sending for the specified duration, then automatically resume.
    /// </summary>
    public async Task PauseAsync(TimeSpan pauseTime)
    {
        await LatchAndDrainAsync();

        _logger.LogInformation("Pausing sending to {Destination} for {PauseTime}", Destination, pauseTime);

        // GH-6708. A pause of its own, so ResumeSendingAsync() can call it off. A later pause replaces an earlier one
        var pause = CancellationTokenSource.CreateLinkedTokenSource(_settings.Cancellation);
        var previous = Interlocked.Exchange(ref _pause, pause);
        cancel(previous);

        var token = pause.Token;
        _ = Task.Delay(pauseTime, token).ContinueWith(async _ =>
        {
            if (token.IsCancellationRequested) return;

            // This pause is over: nothing is left for ResumeSendingAsync() to call off
            if (Interlocked.CompareExchange(ref _pause, null, pause) == pause) pause.Dispose();

            try
            {
                _logger.LogInformation("Resuming sending to {Destination} after pause", Destination);
                await (this as ISenderCircuit).ResumeAsync(_settings.Cancellation);
            }
            catch (Exception e)
            {
                _logger.LogError(e, "Error trying to resume sending to {Destination} after pause", Destination);

                // Fall back to the circuit watcher to keep trying
                await startCircuitWatcherAsync();
            }
        }, TaskScheduler.Default);
    }

    /// <summary>
    ///     GH-6708. Resume sending to this destination now, rather than when a <c>PauseSending</c> rule's pause runs out
    ///     or the circuit watcher's next ping gets through: the pending pause is called off, the agent is unlatched,
    ///     the circuit watcher is stopped, and what was held back for retry while the agent was latched is sent again.
    ///     The agent is unlatched before anything is awaited, so a send made right after the call goes straight through
    ///     even when the call is not awaited. Harmless on an agent that is neither latched nor paused. For a test that
    ///     made a destination fail on purpose; in production the pause or the circuit watcher resumes the agent
    /// </summary>
    public async Task ResumeSendingAsync()
    {
        cancelPendingPause();
        Unlatch();

        await ((ISenderCircuit)this).ResumeAsync(_settings.Cancellation);
    }

    // Set by the one last attempt a paused agent makes when the application stops
    private volatile bool _isLastAttempt;

    /// <summary>
    ///     Send once more what is held back, because the application stops: a paused agent resumes, and messages that wait
    ///     for a scheduled retry go out now. False when nothing is held back, when the circuit is open, or when the agent
    ///     has had its last attempt. Does not wait for the sends
    /// </summary>
    internal bool TryResumeForLastAttempt()
    {
        if (_isLastAttempt || _circuitWatcher != null || (Latched && _pause == null)) return false;

        var isPaused = Latched;
        if (!isPaused && scheduledRetries.Waiting.Length == 0) return false;

        _isLastAttempt = true;
        if (isPaused)
        {
            cancelPendingPause();
            Interlocked.Exchange(ref _failureCount, 0);
            Unlatch();
            replaySetAsideInBackground();
        }

        scheduledRetries.SendAllNow();
        return true;
    }

    /// <summary>
    ///     GH-6708. Whether this agent is latched, paused or still pinging its destination to resume: what
    ///     <see cref="ResumeSendingAsync" /> undoes
    /// </summary>
    internal bool IsPausedOrLatched => Latched || _circuitWatcher != null || _pause is { IsCancellationRequested: false };

    private void cancelPendingPause() => cancel(Interlocked.Exchange(ref _pause, null));

    private static void cancel(CancellationTokenSource? pause)
    {
        if (pause == null) return;

        try
        {
            pause.Cancel();
        }
        catch (ObjectDisposedException)
        {
            // Already gone
        }

        pause.Dispose();
    }

    // GH-6528. Under the same lock as the failure path in MarkFailedAsync and the clean up in MarkSuccessAsync, so a
    // resume failing after a pause and a failing send can't each start a watcher and leak one of them pinging forever
    private async Task startCircuitWatcherAsync()
    {
        try
        {
            await _failureCountLock.WaitAsync(_settings.Cancellation);
        }
        catch (Exception e) when (e is OperationCanceledException or ObjectDisposedException)
        {
            // Shutting down, nothing to watch
            return;
        }

        try
        {
            _circuitWatcher ??= new CircuitWatcher(this, _settings.Cancellation);
        }
        finally
        {
            _failureCountLock.Release();
        }
    }

    protected virtual Task drainOtherAsync()
    {
        return Task.CompletedTask;
    }

    public void Unlatch()
    {
        if (Latched)
        {
            _logger.CircuitResumed(Destination);
        }

        Latched = false;
    }

    /// <summary>
    ///     GH-5196. Dead letter, rather than store or send, a message for a tenant id the transport does not know
    ///     under <see cref="TenantedIdBehavior.DeadLetterUnknownTenants" />. Throws when there is no message
    ///     store to hold the dead letter, so the publish call fails
    /// </summary>
    private async ValueTask<bool> tryDeadLetterUnknownTenantAsync(Envelope envelope, bool mayHaveOutboxRow)
    {
        var unknown = UnknownBrokerTenants.Check(_sender, envelope);
        if (unknown == null) return false;

        await UnknownBrokerTenants.DeadLetterAsync(_runtime, envelope, unknown, _logger);
        if (mayHaveOutboxRow)
        {
            await afterDeadLetteringUnknownTenantAsync(envelope);
        }

        return true;
    }

    /// <summary>
    ///     GH-5196. From the send loop, for an unknown-tenant message that reached it without passing
    ///     <see cref="EnqueueOutgoingAsync" /> or <see cref="StoreAndForwardAsync" />, like an outbox row
    ///     recovered after a restart. Never retried: no retry would find the tenant
    /// </summary>
    private async Task deadLetterUnknownTenantFromSendLoopAsync(Envelope envelope, UnknownBrokerTenantException exception)
    {
        try
        {
            await UnknownBrokerTenants.DeadLetterAsync(_runtime, envelope, exception, _logger);
        }
        catch (Exception e)
        {
            // No message store, or the dead letter could not be written: leave any outbox row where it is
            _logger.LogError(e,
                "Unable to move outgoing message {Name}#{Id} to {Destination} for unknown tenant '{TenantId}' to dead letter storage",
                envelope.MessageType, envelope.Id, Destination, exception.TenantId);
            return;
        }

        await afterDeadLetteringUnknownTenantAsync(envelope);
    }

    /// <summary>
    ///     GH-5196. A durable agent removes the envelope's outbox row, which a transaction may already have
    ///     written, once its dead letter is written, so the durability agent never sends it
    /// </summary>
    protected virtual Task afterDeadLetteringUnknownTenantAsync(Envelope envelope)
    {
        return Task.CompletedTask;
    }

    /// <summary>
    ///     GH-6863. Record the node's current <see cref="DurabilitySettings.OutboxFence" /> on a durable envelope. Only
    ///     ever called AFTER the envelope's outbox row is written: an envelope stamped before a raise then has a row
    ///     written before the raise, which the node releases right after the raise, so dropping the envelope here can
    ///     never strand its row.
    /// </summary>
    internal void StampOutboxFence(Envelope envelope)
    {
        if (IsDurable) envelope.OutboxFence = Volatile.Read(ref _settings.OutboxFence);
    }

    // GH-6863. This node was ejected while it held the envelope, which released its outbox row for recovery
    // elsewhere. Sending it now would be a duplicate whenever that recovery already sent it; if nobody has, the row
    // the node released after the ejection is recovered and sent instead
    private bool droppedBehindOutboxFence(Envelope envelope)
    {
        if (!IsDurable || envelope.OutboxFence == Volatile.Read(ref _settings.OutboxFence)) return false;

        _logger.LogDebug(
            "Not sending outgoing message {Name}#{Id} to {Destination}: this node was ejected while it held it, and its outbox row was released for recovery",
            envelope.GetMessageTypeName(), envelope.Id, envelope.Destination);
        return true;
    }

    private async Task sendWithCallbackHandlingAsync(Envelope envelope, CancellationToken token)
    {
        if (droppedBehindOutboxFence(envelope)) return;

        try
        {
            await _sender.SendAsync(envelope);
        }
        catch (UnknownBrokerTenantException unknown)
        {
            await deadLetterUnknownTenantFromSendLoopAsync(envelope, unknown);
        }
        catch (Exception e)
        {
            try
            {
                await MarkProcessingFailureAsync(envelope, e);
            }
            catch (Exception? exception)
            {
                _logger.LogError(exception, "Error while trying to process a failure");
            }
        }
    }

    private async Task sendWithExplicitHandlingAsync(Envelope envelope, CancellationToken token)
    {
        if (droppedBehindOutboxFence(envelope)) return;

        try
        {
            await _sender.SendAsync(envelope);

            await MarkSuccessfulAsync(envelope);

            // wolverine#2955: success branch only — a retried/failed envelope is
            // re-queued by MarkProcessingFailureAsync and must not be released
            // out from under the retry. _runtime is null in test paths that
            // hand-construct a SendingAgent; pooling is opt-in for those.
            if (envelope.FromPool && _runtime is Runtime.WolverineRuntime runtime)
            {
                runtime.ReleaseInternalEnvelope(envelope, true);
            }
        }
        catch (NotSupportedException)
        {
            // Ignore it, most likely a failure ack that should not have been sent
        }
        catch (UnknownBrokerTenantException unknown)
        {
            await deadLetterUnknownTenantFromSendLoopAsync(envelope, unknown);
        }
        catch (Exception e)
        {
            try
            {
                await MarkProcessingFailureAsync(envelope, e);
            }
            catch (Exception exception)
            {
                _logger.LogError(exception, "Error while trying to process a batch send failure");
            }
        }
    }

    /// <summary>
    /// Try to apply sending failure policies to each envelope in the batch.
    /// Returns true if all envelopes were handled by policies; false if any were not.
    /// </summary>
    private async Task<bool> tryApplySendingFailurePoliciesAsync(OutgoingMessageBatch batch, Exception? exception)
    {
        if (_sendingFailurePolicies == null || !_sendingFailurePolicies.HasAnyRules || _runtime == null || exception == null)
        {
            return false;
        }

        var allHandled = true;

        foreach (var envelope in batch.Messages)
        {
            envelope.SendAttempts++;

            var continuation = _sendingFailurePolicies.DetermineAction(exception, envelope, out var match);
            if (continuation != null)
            {
                // GH-6681. Say which rule took the failure and what it does
                _logger.SendingFailureRuleApplied(envelope, batch.Destination, match!);

                try
                {
                    var outbox = resolveOutbox();
                    var lifecycle = new SendingEnvelopeLifecycle(envelope, _runtime, this, outbox);
                    await continuation.ExecuteAsync(lifecycle, _runtime, _runtime.DurabilitySettings.Clock.GetUtcNow(), null);
                }
                catch (Exception ex)
                {
                    _logger.LogError(ex, "Error executing sending failure policy for envelope {EnvelopeId}", envelope.Id);
                    allHandled = false;
                }
            }
            else
            {
                allHandled = false;
            }
        }

        return allHandled;
    }

    /// <summary>
    /// Resolve the outbox for creating SendingEnvelopeLifecycle instances.
    /// Overridden in DurableSendingAgent to provide the actual outbox.
    /// </summary>
    protected virtual IMessageOutbox? resolveOutbox() => null;

    private async Task markFailedAsync(OutgoingMessageBatch batch, Exception? exception = null)
    {
        // The last attempt before the application stops failed. Without a message store no rule can do more for these
        // messages than hold them, so that the shutdown's warning names them
        if (_isLastAttempt && _sendingFailurePolicies is { HasAnyRules: true } &&
            _runtime?.Storage is null or NullMessageStore)
        {
            Latched = true;
            await EnqueueForRetryAsync(batch);
            return;
        }

        // Try sending failure policies first
        if (exception != null && await tryApplySendingFailurePoliciesAsync(batch, exception))
        {
            return;
        }

        // If it's already latched, just enqueue again
        if (Latched)
        {
            await setAsideForRetryAsync(batch);
            return;
        }

        var count = Interlocked.Increment(ref _failureCount);

        if (count >= Endpoint.FailuresBeforeCircuitBreaks)
        {
            // Only take the lock for the circuit breaker state transition
            await _failureCountLock.WaitAsync();
            try
            {
                if (!Latched)
                {
                    using var activity =
                        WolverineTracing.ActivitySource.StartActivity(WolverineTracing.SendingPaused);
                    activity?.SetTag(WolverineTracing.StopReason, WolverineTracing.TooManySenderFailures);
                    activity?.SetTag(WolverineTracing.EndpointAddress, Endpoint.Uri);

                    await LatchAndDrainAsync();

                    _circuitWatcher ??= new CircuitWatcher(this, _settings.Cancellation);
                }
            }
            finally
            {
                _failureCountLock.Release();
            }

            await setAsideForRetryAsync(batch);
            return;
        }

        foreach (var envelope in batch.Messages) await _sending.PostAsync(envelope);
    }

    public abstract Task EnqueueForRetryAsync(OutgoingMessageBatch batch);

    /// <summary>
    ///     GH-7003. Sets a new envelope aside while the agent is latched, behind what is already set aside, as a failed
    ///     batch is. If sending resumed in the meantime, the replay sends it
    /// </summary>
    protected Task holdWhileLatchedAsync(Envelope envelope)
    {
        var destination = envelope.Destination ?? Destination;
        return setAsideForRetryAsync(new OutgoingMessageBatch(destination, new[] { envelope }));
    }

    // GH-7145
    private ScheduledSendRetries? _scheduledRetries;

    // Built on first use, because a durable agent's outbox is not there yet in this class's constructor
    private protected ScheduledSendRetries scheduledRetries => LazyInitializer.EnsureInitialized(ref _scheduledRetries,
        () => new ScheduledSendRetries(_settings, _logger, resolveOutbox(), sendScheduledRetryAsync))!;

    void IRetriesSendsLater.RetryAt(Envelope envelope, DateTimeOffset time) => scheduledRetries.Add(envelope, time);

    /// <summary>
    ///     GH-7145. For a durable agent, before the node gives up its outbox rows: whoever owns them next sends the
    ///     messages that wait here for a retry
    /// </summary>
    internal void StopScheduledRetries() => scheduledRetries.Stop();

    // Straight to the send loop, as every other retry goes: a durable envelope keeps the outbox fence it was stamped with
    private Task sendScheduledRetryAsync(Envelope envelope) =>
        Latched ? holdWhileLatchedAsync(envelope) : postToSendingAsync(envelope);

    /// <summary>
    ///     The message whose failed send paused this agent waits with the others and is sent when sending resumes
    /// </summary>
    internal Task HoldUntilResumedAsync(Envelope envelope) => holdWhileLatchedAsync(envelope);

    // Sending may have resumed between the caller seeing the agent latched and the batch being set aside, in which case
    // the replay has already run and nothing else would send this batch until the next outage. Resuming unlatches first
    // and then takes what is set aside, so either that replay took this batch or the agent reads as unlatched here
    private async Task setAsideForRetryAsync(OutgoingMessageBatch batch)
    {
        await EnqueueForRetryAsync(batch);

        if (!Latched) replaySetAsideInBackground();
    }

    /// <summary>
    ///     A send got through: forget the failures before it and, if the circuit is open, close it and send again what
    ///     was set aside while it was open. A <see cref="BatchedSender" /> goes on sending the batches it already holds
    ///     while this agent is latched, so one of those can close the circuit before the circuit watcher's next ping. That
    ///     stops the watcher, so it falls to this method to do what the watcher would have done
    /// </summary>
    public async Task MarkSuccessAsync()
    {
        if (await closeCircuitAsync())
        {
            replaySetAsideInBackground();
        }
    }

    // True when there was an open circuit to close
    private async Task<bool> closeCircuitAsync()
    {
        Interlocked.Exchange(ref _failureCount, 0);

        // Only take the lock if there's circuit breaker state to clean up
        if (!Latched && _circuitWatcher == null) return false;

        await _failureCountLock.WaitAsync();
        try
        {
            Unlatch();
            _circuitWatcher?.SafeDispose();
            _circuitWatcher = null;
        }
        finally
        {
            _failureCountLock.Release();
        }

        return true;
    }

    public Task MarkProcessingFailureAsync(Envelope outgoing, Exception? exception)
    {
        if (outgoing.Destination == null)
        {
            throw new InvalidOperationException("This envelope has not been routed");
        }

        var batch = new OutgoingMessageBatch(outgoing.Destination, new[] { outgoing });
        if (isShutdownCancellation(exception))
        {
            logInterruptedByShutdown(batch);
            return Task.CompletedTask;
        }

        _logger.OutgoingBatchFailed(batch, exception);
        return markFailedAsync(batch, exception);
    }

    /// <summary>
    ///     GH-5286. A transport that hands the runtime's own cancellation token to its broker client, like Azure
    ///     Service Bus, sees an in-flight send cancelled by an orderly shutdown. That is not a transport failure:
    ///     it must not be logged as an error, count toward the circuit breaker, or go through the sending failure
    ///     policies. A cancellation that arrives while the runtime is still running is a real failure, and takes
    ///     the normal path
    /// </summary>
    private bool isShutdownCancellation(Exception? exception)
    {
        return exception is OperationCanceledException && _settings.Cancellation.IsCancellationRequested;
    }

    private void logInterruptedByShutdown(OutgoingMessageBatch batch)
    {
        if (IsDurable)
        {
            // The envelopes were never accepted by the broker, so their outbox rows stay behind for the
            // durability agent to recover after a restart
            _logger.LogInformation(
                "Sending {Count} message(s) to {Destination} was interrupted by the application shutting down. They remain in the outbox and will be recovered",
                batch.Messages.Count, batch.Destination);
        }
        else if (!_warnedAboutUnsent)
        {
            _logger.LogWarning(
                "Sending {Count} message(s) to {Destination} was interrupted by the application shutting down. They were not sent",
                batch.Messages.Count, batch.Destination);
        }
    }
}
