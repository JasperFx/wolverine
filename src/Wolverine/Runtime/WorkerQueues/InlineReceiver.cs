using System.Diagnostics;
using System.Threading;
using Microsoft.Extensions.Logging;
using Wolverine.Configuration;
using Wolverine.Logging;
using Wolverine.Transports;

namespace Wolverine.Runtime.WorkerQueues;

internal class InlineReceiver : IReceiver, ILatchedReceiver, IHasQueueDepth, IRunsOnTheListenersCallback
{
    private readonly ILogger _logger;
    private readonly Endpoint _endpoint;
    private readonly IHandlerPipeline _pipeline;
    private readonly DurabilitySettings _settings;
    private readonly bool _recordExceptions;

    /// <summary>
    /// GH-3710. Null unless the endpoint opted in with WithInMemoryIdempotency().
    /// </summary>
    private readonly IIncomingIdempotencyGuard? _idempotency;

    private int _inFlightCount;
    private readonly TaskCompletionSource _drainComplete = new(TaskCreationOptions.RunContinuationsAsynchronously);
    private volatile bool _latched;

    public InlineReceiver(Endpoint endpoint, IWolverineRuntime runtime, IHandlerPipeline pipeline)
    {
        _endpoint = endpoint;
        _pipeline = pipeline;
        _logger = runtime.LoggerFactory.CreateLogger<InlineReceiver>();
        _settings = runtime.DurabilitySettings;
        _recordExceptions = runtime.Options.Tracking.RecordExceptionsOnSpans;
        _idempotency = endpoint.IdempotencyGuard;
    }

    public IHandlerPipeline Pipeline => _pipeline;

    // GH-4186. Reachable through IHasQueueDepth. There is no queue in this mode -- the count is what is
    // currently executing -- but that is still the number an operator wants, and it used to contribute a
    // constant 0 to EndpointHealthSnapshot because nothing read it.
    public int QueueCount => Volatile.Read(ref _inFlightCount);

    /// <summary>
    /// GH-4186. Stamped on receipt. Inline runs no BackPressureAgent (see
    /// <see cref="Endpoint.ShouldEnforceBackPressure"/>), and that agent is the only thing that advances
    /// ListeningAgent's change-detection heuristic, so without this LastQueueActivityAt never moved off the
    /// listener's construction time.
    /// </summary>
    public DateTimeOffset? LastReceivedAt
    {
        get
        {
            var ticks = Interlocked.Read(ref _lastReceivedTicks);
            return ticks == 0 ? null : new DateTimeOffset(ticks, TimeSpan.Zero);
        }
    }

    // A DateTimeOffset is too wide to write atomically, so the stamp is kept as UTC ticks.
    private long _lastReceivedTicks;

    private void stampReceipt()
    {
        // wall clock: liveness of real I/O, read by health monitoring on the real clock
        Interlocked.Exchange(ref _lastReceivedTicks, DateTimeOffset.UtcNow.UtcTicks);
    }

    public void Dispose()
    {
        // Nothing
    }

    public void Latch()
    {
        _latched = true;
    }

    // GH-5964. Once latched, the last in-flight message to finish completes _drainComplete
    public Task WaitForInFlightMessagesAsync(TimeSpan timeout)
    {
        if (!_latched) return Task.CompletedTask;

        if (Volatile.Read(ref _inFlightCount) == 0)
        {
            _drainComplete.TrySetResult();
        }

        return _drainComplete.Task.WaitAsync(timeout);
    }

    public ValueTask DrainAsync()
    {
        // If _latched was already true, this drain was triggered during shutdown
        // (after StopAndDrainAsync called LatchReceiver()). Safe to wait for in-flight items.
        // If _latched was false, this drain may have been triggered from within the handler
        // pipeline (e.g., rate limiting pause via PauseListenerContinuation). Waiting for
        // in-flight items to complete would deadlock because the current message's
        // execute function is still on the call stack.
        var waitForCompletion = _latched;
        _latched = true;

        if (!waitForCompletion)
        {
            return ValueTask.CompletedTask;
        }

        if (Volatile.Read(ref _inFlightCount) == 0)
        {
            _drainComplete.TrySetResult();
        }

        return new ValueTask(_drainComplete.Task.WaitAsync(_settings.DrainTimeout));
    }

    public async ValueTask ReceivedAsync(IListener listener, Envelope[] messages)
    {
        if (messages.Length == 0) return;

        stampReceipt();
        Interlocked.Add(ref _inFlightCount, messages.Length);

        foreach (var envelope in messages)
        {
            try
            {
                await ProcessMessageAsync(listener, envelope);
            }
            finally
            {
                DecrementInFlightCount();
            }
        }
    }

    public async ValueTask ReceivedAsync(IListener listener, Envelope envelope)
    {
        stampReceipt();
        Interlocked.Increment(ref _inFlightCount);

        try
        {
            await ProcessMessageAsync(listener, envelope);
        }
        finally
        {
            DecrementInFlightCount();
        }
    }

    private static void detachAmbientActivity()
    {
        if (Activity.Current != null)
        {
            Activity.Current = null;
        }
    }

    private async ValueTask ProcessMessageAsync(IListener listener, Envelope envelope)
    {
        if (_latched && (!_endpoint.ProcessInlineWhileDraining || _drainComplete.Task.IsCompleted))
        {
            try
            {
                await listener.DeferAsync(envelope);
            }
            catch (Exception e)
            {
                _logger.LogError(e, "Error deferring envelope {EnvelopeId} after latch", envelope.Id);
            }

            return;
        }

        // GH-4649. Inline has no worker-pool boundary: this runs on whatever task drives the listener,
        // and that task is a bare Task.Run that captured whatever Activity.Current was set when the
        // listener STARTED -- the Solo-mode startup wolverine_node_assignments span, or the request
        // that started the listener -- and keeps it for the listener's lifetime. StartReceiving falls
        // back to Activity.Current for an envelope with no ParentId, so every such message on this
        // listener was parented under that one stale span. The receivers for the other modes hand off
        // to a Block<Envelope>, which drops the ambient activity per item (jasperfx#904); this is the
        // same clear at the same point for the mode that never touches a block. Per message because
        // each ProcessMessageAsync call starts from the loop's captured context afresh, and guarded
        // because the common case is already null and the write would copy the execution context.
        // It cannot reach the loop: an AsyncLocal write inside an awaited method does not propagate
        // back to the awaiter.
        detachAmbientActivity();

        using var activity = _endpoint.TelemetryEnabled ? WolverineTracing.StartReceiving(envelope) : null;

        // Inbox recovery owns this attempt. Its id can already be in the broker guard because the
        // original delivery was acknowledged as soon as its retry was durably scheduled.
        var brokerGuard = listener is IRecoveredEnvelopeListener ? null : _idempotency;

        try
        {
            // wall clock: ReceivedAt is the real receipt time (broker lease extension, receive-dwell tracing); due and expiry read the app clock
            envelope.MarkReceived(listener, DateTimeOffset.UtcNow, _settings, _endpoint.WireTap);

            // GH-3710. Ack-and-drop a redelivery of something already handled within the window, the
            // non-durable analogue of DurableReceiver.handleDuplicateIncomingEnvelope.
            if (brokerGuard != null && !brokerGuard.TryBeginProcessing(envelope))
            {
                _logger.LogDebug(
                    "Discarding duplicate delivery of envelope {EnvelopeId} ({MessageType}) at {Uri}; it was already handled within the in-memory idempotency window",
                    envelope.Id, envelope.MessageType, listener.Address);

                await listener.CompleteAsync(envelope);
                return;
            }

            await _pipeline.InvokeAsync(envelope, listener, activity!);

            // GH-3710. Only a delivery the broker will not redeliver -- acked, or natively dead lettered --
            // may be remembered. A nack or requeue releases the id so the redelivery still runs.
            recordOutcome(envelope, brokerGuard);
            _logger.IncomingReceived(envelope, listener.Address);

            // Don't clobber an Error status already set by the HandlerPipeline / Executor.
            // When a message fails but the failure is contained by an error-handling
            // continuation (dead-letter, discard, retries exhausted, ...), no exception
            // propagates out of InvokeAsync, so this success path still runs. Only mark
            // Ok when the activity isn't already flagged as an Error. See GH-3288.
            if (activity is { Status: not ActivityStatusCode.Error })
            {
                activity.SetStatus(ActivityStatusCode.Ok);
            }
        }
        catch (Exception? e)
        {
            brokerGuard?.Release(envelope);

            activity?.SetStatus(ActivityStatusCode.Error, e.GetType().Name);
            activity.RecordException(e, _recordExceptions);
            _logger.LogError(e, "Failure to receive an incoming message for envelope {EnvelopeId}", envelope.Id);

            try
            {
                await listener.DeferAsync(envelope);
            }
            catch (Exception? ex)
            {
                _logger.LogError(ex,
                    "Error when trying to Nack a Rabbit MQ message that failed in the HandlerPipeline ({ConversationId})",
                    envelope.CorrelationId);
            }
        }
        finally
        {
            activity?.Stop();
        }
    }

    private static void recordOutcome(Envelope envelope, IIncomingIdempotencyGuard? brokerGuard)
    {
        if (brokerGuard == null) return;

        if (envelope.HasBeenAcked)
        {
            brokerGuard.MarkProcessed(envelope);
        }
        else
        {
            brokerGuard.Release(envelope);
        }
    }

    private void DecrementInFlightCount()
    {
        if (Interlocked.Decrement(ref _inFlightCount) == 0 && _latched)
        {
            _drainComplete.TrySetResult();
        }
    }
}
