using System.Diagnostics;
using JasperFx.Core;
using Microsoft.Extensions.Logging;
using Microsoft.Extensions.ObjectPool;
using Wolverine.Configuration;
using Wolverine.ErrorHandling;
using Wolverine.Logging;
using Wolverine.Runtime.Batching;
using Wolverine.Runtime.Handlers;
using Wolverine.Runtime.Serialization;
using Wolverine.Runtime.Serialization.Encryption;
using Wolverine.Transports;

namespace Wolverine.Runtime;

public class HandlerPipeline : IHandlerPipeline
{
    private readonly CancellationToken _cancellation;
    private readonly ObjectPool<MessageContext> _contextPool;

    private readonly LightweightCache<Type, IExecutor> _executors;
    private readonly HandlerGraph _graph;

    private readonly WolverineRuntime _runtime;
    private readonly Endpoint _endpoint = null!;

    // GH-6181. The application's clock, read once: a retry Wolverine schedules is timed from it, because the
    // scheduled message poller compares that time with the same clock
    private readonly TimeProvider _clock;

    internal HandlerPipeline(WolverineRuntime runtime, IExecutorFactory executorFactory)
    {
        _graph = runtime.Handlers;
        _runtime = runtime;
        _clock = runtime.DurabilitySettings.Clock;
        ExecutorFactory = executorFactory;
        _contextPool = runtime.ExecutionPool;
        _cancellation = runtime.Cancellation;

        Logger = runtime.MessageTracking;

        _executors = new LightweightCache<Type, IExecutor>(executorFactory.BuildFor);
    }

    internal HandlerPipeline(WolverineRuntime runtime, IExecutorFactory executorFactory, Endpoint endpoint)
    {
        _graph = runtime.Handlers;
        _runtime = runtime;
        _clock = runtime.DurabilitySettings.Clock;
        _endpoint = endpoint;
        ExecutorFactory = executorFactory;
        _contextPool = runtime.ExecutionPool;
        _cancellation = runtime.Cancellation;

        // CritterWatch GH-907: a system endpoint's received traffic never reaches the meters or the
        // CritterWatch accumulator. Resolved once here, not per envelope.
        Logger = runtime.MessageTrackingFor(endpoint);

        _executors = new LightweightCache<Type, IExecutor>(type => executorFactory.BuildFor(type, endpoint));
    }

    internal IExecutorFactory ExecutorFactory { get; }

    // GH-5257. Cancelled when the listener that owns this pipeline starts a real stop, BEFORE the listener is
    // stopped and joined, so an inline retry cooldown can give up its wait instead of holding that join for
    // the rest of the cooldown. Deliberately not runtime.Cancellation, which shutdown cancels only after every
    // endpoint has drained, because the durability work a draining handler still needs runs on that token.
    private CancellationTokenSource _stopping = new();

    internal CancellationToken Stopping => Volatile.Read(ref _stopping).Token;

    internal async Task SignalStoppingAsync()
    {
        await StopWaitingForBatchesAsync().ConfigureAwait(false);
        await Volatile.Read(ref _stopping).CancelAsync().ConfigureAwait(false);
    }

    // GH-7118. Cancelled when the listener that owns this pipeline stops for any reason, a pause from inside the
    // pipeline included: a message that waits for room in a batch goes back to the broker then
    private CancellationTokenSource _batchWaits = new();

    internal Task StopWaitingForBatchesAsync() => Volatile.Read(ref _batchWaits).CancelAsync();

    /// <summary>
    /// GH-5257. A listener can be stopped and started again with the same pipeline, so a restart needs a
    /// fresh, uncancelled signal
    /// </summary>
    internal void ResetStopping()
    {
        if (Volatile.Read(ref _stopping).IsCancellationRequested)
        {
            Volatile.Write(ref _stopping, new CancellationTokenSource());
        }

        if (Volatile.Read(ref _batchWaits).IsCancellationRequested)
        {
            Volatile.Write(ref _batchWaits, new CancellationTokenSource());
        }
    }

    public IMessageTracker Logger { get; }
    public bool TelemetryEnabled { get; set; } = true;

    public Task InvokeAsync(Envelope envelope, IChannelCallback channel)
    {
        if (_cancellation.IsCancellationRequested)
        {
            return Task.CompletedTask;
        }

        // NOT a `using` declaration: this method is synchronous, so a `using` would dispose --
        // and therefore Stop() -- the activity as soon as the async overload below hits its
        // first suspension point, truncating the execution span to the synchronous prefix of
        // message processing. The 3-arg overload's finally owns the Stop.
        var activity = TelemetryEnabled ? WolverineTracing.StartExecuting(envelope) : null;

        // No runtime check for HandlerExecutionDiagnosticsEnabled — diagnostic tag
        // stamping is baked into the generated handler chain via
        // ApplyExecutionDiagnosticTagsFrame when the flag is set at codegen time.
        // See GH-2694.
        return InvokeAsync(envelope, channel, activity);
    }

    public async Task InvokeAsync(Envelope envelope, IChannelCallback channel, Activity? activity)
    {
        try
        {
            // Inside the try so the early return still stops the activity in the finally;
            // the 2-arg overload above relies on this method to stop what it started.
            if (_cancellation.IsCancellationRequested)
            {
                return;
            }

            WolverineTracing.LinkToPreviousAttempt(activity, envelope);

            var context = _contextPool.Get();
            context.ReadEnvelope(envelope, channel);

            try
            {
                var continuation = await executeAsync(context, envelope, activity).ConfigureAwait(false);
                await continuation.ExecuteAsync(context, _runtime, _clock.GetUtcNow(), activity).ConfigureAwait(false);
            }
            catch (ObjectDisposedException)
            {
                // It's shutting down, get out of here
            }
            catch (Exception e) when (context.HasHandedBackDelivery)
            {
                // GH-6932. The store could not settle the failure, so the delivery was handed back to the broker
                logHandedBack(envelope, e, activity);
            }
            catch (Exception e)
            {
                // The pipeline's last line of defense. Containment lives in a guarded helper so a
                // failure in the recovery path itself (e.g. an OutOfMemoryException re-thrown by the
                // allocating CompleteAsync / logging calls) can never escape InvokeAsync, fault the
                // receiver loop, and silently stop the listener. See GH-3111.
                await RecoverFromFailedProcessingAsync(channel, envelope, e, Logger, _runtime.Logger, activity,
                        _runtime.Options.Tracking.RecordExceptionsOnSpans)
                    .ConfigureAwait(false);
            }
            finally
            {
                _contextPool.Return(context);
            }
        }
        finally
        {
            // GH-5547. An inline retry has already stopped this attempt's span before running the next attempt
            // (WolverineTracing.EndAttemptBeforeInlineRetry), and Stop() is a no-op on a stopped activity
            activity?.Stop();
        }
    }

    /// <summary>
    /// GH-6932. The error policy asked for a retry or a dead letter the message store could not take, and the delivery
    /// went back to the broker. The message itself can still be handled. The last resort below completes the delivery,
    /// which lost the only copy: a database outage of a few seconds drained the whole queue, and a dead letter move that
    /// failed under a caller that does not catch <see cref="DeadLetterMoveFailedException" /> was deferred and then
    /// completed, which deletes it on a transport without an ack-after-requeue guard.
    /// </summary>
    private void logHandedBack(Envelope envelope, Exception exception, Activity? activity)
    {
        try
        {
            Logger.LogException(exception, envelope.Id);
            activity?.SetStatus(ActivityStatusCode.Error, exception.GetType().Name);
            activity.RecordException(exception, _runtime.Options.Tracking.RecordExceptionsOnSpans);
        }
        catch (Exception recoveryFailure)
        {
            TryLogContainedFailure(_runtime.Logger, envelope, exception, recoveryFailure, activity);
        }
    }

    /// <summary>
    /// The pipeline's final, allocation-safe recovery step. Normal failures are acked out of the way
    /// and logged exactly as before; the difference is that if that recovery work itself throws — which
    /// happens when the original failure is resource exhaustion, because <see cref="IChannelCallback.CompleteAsync"/>
    /// and structured logging both allocate at the memory ceiling — the failure is contained here instead of
    /// escaping <c>InvokeAsync</c>. An exception escaping the pipeline faults the receiver loop, stops the
    /// listener, and lets the host exit cleanly (exit code 0), which an orchestrator reads as success and
    /// restarts straight back into the same un-acked poison message → permanent crash loop. A single
    /// un-recoverable envelope must never take the whole host down. See GH-3111.
    /// </summary>
    internal static async ValueTask RecoverFromFailedProcessingAsync(
        IChannelCallback channel,
        Envelope envelope,
        Exception exception,
        IMessageTracker tracker,
        ILogger logger,
        Activity? activity,
        bool recordException = true)
    {
        try
        {
            // Gotta get the message out of here because it's something that
            // could never be handled
            await channel.CompleteAsync(envelope).ConfigureAwait(false);

            tracker.LogException(exception, envelope.Id);

            // GH-4125: record a terminal event for the envelope. This path acks the message away and
            // will never touch it again, so from every tracker's point of view the message has failed --
            // but until now the only thing emitted was the free-form LogException, which is not a
            // message event. Two consequences: failure metrics under-counted every envelope that died
            // here (a handler chain that fails to compile, a missing sticky handler), and a tracked
            // session could never see the envelope reach a terminal state, so it stayed "incomplete"
            // until the session timed out. Now that the timeout assertion is no longer suppressed by
            // DoNotAssertOnExceptionsDetected(), that second one is the difference between a test that
            // reports the real failure and one that reports a five second timeout.
            tracker.MessageFailed(envelope, exception);

            activity?.SetStatus(ActivityStatusCode.Error, exception.GetType().Name);
            activity.RecordException(exception, recordException);
        }
        catch (Exception recoveryFailure)
        {
            // The recovery path itself failed — almost always because the original failure was an
            // OutOfMemoryException and CompleteAsync / structured logging also allocate. Swallow it so
            // it cannot escape InvokeAsync and stop the listener; the broker will redeliver the
            // still-un-acked envelope, but the host stays up and keeps processing other messages.
            TryLogContainedFailure(logger, envelope, exception, recoveryFailure, activity);
        }
    }

    private static void TryLogContainedFailure(ILogger logger, Envelope envelope, Exception original,
        Exception recoveryFailure, Activity? activity)
    {
        try
        {
            var fatal = original is OutOfMemoryException || recoveryFailure is OutOfMemoryException;

            logger.LogError(recoveryFailure,
                "Wolverine could not recover from a {Severity} failure while processing envelope {Id} " +
                "(original failure: {Original}). The message was not acknowledged or dead-lettered and may be " +
                "redelivered by the broker; the listener is being kept alive to avoid a poison-message crash loop. See GH-3111.",
                fatal ? "fatal resource-exhaustion" : "cascading", envelope.Id, original.GetType().Name);

            activity?.SetStatus(ActivityStatusCode.Error, original.GetType().Name);
        }
        catch
        {
            // Even minimal structured logging allocates and can itself fail at the memory ceiling.
            // There is nothing more we can safely do here; never let the containment path throw.
        }
    }

    public async ValueTask<IContinuation> TryDeserializeEnvelope(Envelope envelope)
    {
        if (envelope.Message != null) return NullContinuation.Instance;

        // Opt-in via WolverineOptions.Tracking.DeserializationSpanEnabled.
        // The span only starts when the flag is on AND we have a current Activity
        // listener — ActivitySource.StartActivity returns null otherwise, which
        // keeps the no-op cost trivial.
        using var activity = _runtime.Options.Tracking.DeserializationSpanEnabled
            ? WolverineTracing.ActivitySource.StartActivity(WolverineTracing.Deserialize, ActivityKind.Internal)
            : null;

        // Try to deserialize
        try
        {
            if (RequiresEncryption(envelope)
                && envelope.ContentType != EncryptionHeaders.EncryptedContentType)
            {
                return new MoveToErrorQueue(new EncryptionPolicyViolationException(envelope));
            }

            var serializer = envelope.Serializer ?? serializerFor(envelope);
            serializer.UnwrapEnvelopeIfNecessary(envelope);

            if (envelope.Data == null)
            {
                throw new ArgumentOutOfRangeException(nameof(envelope),
                    "Envelope does not have a message or deserialized message data");
            }

            activity?.SetTag(WolverineTracing.PayloadSizeBytes, envelope.Data.Length);

            if (envelope.Message != null)
            {
                return NullContinuation.Instance;
            }

            if (string.IsNullOrEmpty(envelope.MessageType))
            {
                throw new ArgumentOutOfRangeException(nameof(envelope),
                    "The envelope has no Message or MessageType name");
            }

            if (_graph.TryFindMessageType(envelope.MessageType, out var messageType))
            {
                if (serializer is IAsyncMessageSerializer asyncMessageSerializer)
                {
                    envelope.Message = await asyncMessageSerializer.ReadFromDataAsync(messageType, envelope).ConfigureAwait(false);
                }
                else
                {
                    envelope.Message = serializer.ReadFromData(messageType, envelope);
                }
            }
            else
            {
                return new NoHandlerContinuation(_runtime.MissingHandlers(), _runtime);
            }

            if (envelope.Message == null)
            {
                return new MoveToErrorQueue(new InvalidOperationException(
                    "No message body could be de-serialized from the raw data in this envelope"));
            }

            return NullContinuation.Instance;
        }
        catch (Exception? e)
        {
            activity?.SetStatus(ActivityStatusCode.Error, e.GetType().Name);

            // Record the caught exception as an OpenTelemetry "exception" event so
            // OTLP exporters see exception.type / exception.message / exception.stacktrace
            // for the malformed or incompatible payload, instead of only the generic
            // "Serialization Failure" status the parent activity is later stamped with.
            // Nothing is recorded when activity is null (span not started because
            // DeserializationSpanEnabled is off), so the opt-in cost stays trivial, and
            // Tracking.RecordExceptionsOnSpans = false suppresses it (GH-5311).
            activity.RecordException(e, _runtime.Options.Tracking.RecordExceptionsOnSpans);

            return new MoveToErrorQueue(e);
        }
        finally
        {
            recordReceivedOnce(envelope);
        }
    }

    /// <summary>
    /// GH-4135: report Received exactly once per receipt. Both the deserialization path and the
    /// already-deserialized path report it, and partitioned processing goes through BOTH -- it
    /// deserializes up front so it can read the group id, then hands the pipeline an envelope that
    /// already carries a Message. Reporting twice double-counted the received metric, double-fed the
    /// CritterWatch accumulator, logged each receipt twice, and left two Received records in a tracked
    /// session, which is what made Received.SingleMessage&lt;T&gt;() fail on correct behaviour.
    /// </summary>
    private void recordReceivedOnce(Envelope envelope)
    {
        if (envelope.WasTrackedAsReceived)
        {
            return;
        }

        envelope.WasTrackedAsReceived = true;
        Logger.Received(envelope);
    }

    // Resolve the serializer for an envelope whose runtime-only Serializer reference
    // is no longer set. This happens on replay paths (scheduled retry, durable
    // recovery) where the envelope is rehydrated from storage: ContentType and
    // Destination survive, but Serializer does not. Resolve from the originating
    // endpoint first so endpoint-scoped serializers are honored on replay exactly
    // as they are at first receipt. This matters most for the MassTransit and
    // NServiceBus interop serializers wired by UseMassTransitInterop() /
    // UseNServiceBusInterop(): they register only on the listener endpoint, never in
    // the global content-type registry. Without this, DetermineSerializer falls back
    // to the default JSON serializer, which deserializes the un-unwrapped interop
    // envelope root and yields an all-default message. Mirrors DeadLetterEnvelope.TryReadData.
    private IMessageSerializer serializerFor(Envelope envelope)
    {
        // _endpoint is set on per-listener pipelines and is the most reliable
        // source; fall back to the persisted Destination for the global pipeline.
        return envelope.ContentType.IsNotEmpty()
            ? SerializerFor(_endpoint ?? endpointFor(envelope.Destination), _runtime.Options, envelope)
            : _runtime.Options.DetermineSerializer(envelope);
    }

    /// <summary>
    /// The serializer an envelope with no <see cref="Envelope.Serializer" /> is read with: the one its endpoint has for
    /// its content type, else the application's. GH-6688: <see cref="Endpoint.ReadRawMessageAsync(byte[], IReadOnlyDictionary{string, string?}?)" />
    /// reads a raw payload by the same rule, so a contract test cannot drift from the pipeline
    /// </summary>
    internal static IMessageSerializer SerializerFor(Endpoint? endpoint, WolverineOptions options, Envelope envelope)
    {
        if (envelope.ContentType.IsNotEmpty())
        {
            var serializer = endpoint?.TryFindSerializer(envelope.ContentType);
            if (serializer != null)
            {
                return serializer;
            }
        }

        return options.DetermineSerializer(envelope);
    }

    private Endpoint? endpointFor(Uri? destination)
    {
        return destination == null ? null : _runtime.Endpoints.EndpointFor(destination);
    }

    private bool RequiresEncryption(Envelope envelope)
    {
        var options = _runtime.Options;

        // GH-4322: for the overwhelmingly common no-encryption configuration, answer from two
        // count reads instead of paying the message-type map probe below on every envelope. Read
        // per call rather than cached at construction because policies may register encrypted
        // types lazily after this pipeline is built.
        if (options.RequiredEncryptedListenerUris.Count == 0 && options.RequiredEncryptedTypes.Count == 0)
        {
            return false;
        }

        // Use the listener's own URI, not envelope.Destination: the latter is sender-
        // controlled and not populated on broker transports (Rabbit/Kafka/SB).
        // For per-type enforcement, defer to IsEncryptionRequired so the check
        // mirrors the polymorphic send-side rule (CanBeCastTo<T>) and a plaintext
        // envelope for a concrete subtype of an interface/abstract marker is rejected.
        return (_endpoint?.Uri is not null
                    && options.RequiredEncryptedListenerUris.Contains(_endpoint.Uri))
               || (!string.IsNullOrEmpty(envelope.MessageType)
                    && _graph.TryFindMessageType(envelope.MessageType, out var type)
                    && options.IsEncryptionRequired(type));
    }

    // GH-4322: ValueTask because the deserialization pre-checks complete synchronously for the
    // common already-deserialized case and the success result is a singleton — Task<IContinuation>
    // was one box per message.
    private async ValueTask<IContinuation> executeAsync(MessageContext context, Envelope envelope, Activity? activity)
    {
        // GH-5196: a tenant-aware broker endpoint dead letters a message for a tenant nobody registered
        if (_endpoint?.UnknownTenantGuard?.Check(envelope) is { } unknownTenant)
        {
            // It was received, just not handled; a tracked session needs the receipt to close the sender's record
            recordReceivedOnce(envelope);
            activity?.SetStatus(ActivityStatusCode.Error, unknownTenant.GetType().Name);
            return new MoveToErrorQueue(unknownTenant);
        }

        // GH-6821: expiry reads the application's clock, also for an envelope recovered from a store
        envelope.Clock ??= _clock;
        if (envelope.IsExpired())
        {
            return new DiscardEnvelope(new EnvelopeExpiredException(envelope));
        }

        if (envelope.Message == null)
        {
            var deserializationResult = await TryDeserializeEnvelope(envelope).ConfigureAwait(false);

            // GH-5673: a reply about a saga's undo message needs no body of its own, and its type -- a business reply,
            // the undo message's fault -- is often unknown here
            if (deserializationResult is not NullContinuation &&
                !(envelope.IsResponse && Persistence.Sagas.SagaUndo.TryConvertToUndoReply(envelope)))
            {
                activity?.SetStatus(ActivityStatusCode.Error, "Serialization Failure");
                return deserializationResult;
            }
        }
        else
        {
            recordReceivedOnce(envelope);
        }

        if (envelope.IsResponse)
        {
            // If a reply listener is registered (from InvokeAsync), complete it directly.
            // If not (from PublishAsync + RequireResponse), fall through to normal handler execution
            // so the response can be handled by a registered message handler.
            if (_runtime.Replies.Complete(envelope))
            {
                return MessageSucceededContinuation.Instance;
            }

            // GH-5673: a reply about a saga's undo message carries its sequential unwind on
            Persistence.Sagas.SagaUndo.TryConvertToUndoReply(envelope);
        }

        IExecutor executor;
        try
        {
            executor = _executors[envelope.Message!.GetType()];
        }
        catch (ObjectDisposedException)
        {
            // GH-4213: the container is already disposed, which means the node is shutting down rather than
            // misconfigured -- building the executor resolves services, and IHost.Dispose() flags the
            // IServiceProvider before it disposes WolverineRuntime and drains. Rethrowing hands this to
            // InvokeAsync's ObjectDisposedException guard, which leaves the envelope unsettled so the broker
            // or the inbox redelivers it to a live node. Dead-lettering it here instead would discard work
            // whose handler never ran, on a shutdown that succeeds everywhere else.
            throw;
        }
        catch (Exception e)
        {
            // GH-4151: building the executor happens *before* any HandlerChain instance exists, so there
            // is no chain.Failures for a failure policy to hang off of -- not even a MoveToErrorQueue rule
            // written specifically for this message type. Without this catch the exception escapes to
            // InvokeAsync's last line of defense, which acks the envelope away: on a durable transport the
            // row is marked Handled with attempts=0 and then swept by ordinary inbox cleanup, so a
            // configuration error silently discards durable messages with no DLQ row and a healthy host.
            // Every cause takes this same path -- a missing pre-built type in TypeLoadMode.Static, a chain
            // that will not compile, a sticky-handler misconfiguration -- and none of them will ever
            // succeed on a retry, so the dead letter queue is where the envelope belongs.
            activity?.SetStatus(ActivityStatusCode.Error, e.GetType().Name);
            activity.RecordException(e, _runtime.Options.Tracking.RecordExceptionsOnSpans);
            return new MoveToErrorQueue(e);
        }

        // GH-7118. Nothing else limits how many messages of such a listener wait in batches
        if (_endpoint is { LimitsMessagesInBatches: true } &&
            _graph.BatchFor(envelope.Message!.GetType()) is { } batch)
        {
            return await enterBatchAsync(executor, batch, context, envelope).ConfigureAwait(false);
        }

        return await executor.ExecuteAsync(context, _cancellation).ConfigureAwait(false);
    }

    /// <summary>
    /// GH-7118. Wait for room before the message enters its batch, which acknowledges it. Out here rather than in the
    /// batch's own handler, because the execution timeout, the retries and the metrics would take the wait for a slow or
    /// failed handler
    /// </summary>
    private async ValueTask<IContinuation> enterBatchAsync(IExecutor executor, BatchingOptions batch,
        MessageContext context, Envelope envelope)
    {
        var entering = _endpoint.BatchMemberLimit.TryEnterAsync(envelope, batch, Volatile.Read(ref _batchWaits).Token,
            _cancellation);

        if (!entering.IsCompleted) logWaitingForBatches();

        if (!await entering.ConfigureAwait(false))
        {
            // A buffered receiver answers a defer by queueing the message again, right back to this wait
            return _endpoint.Mode == EndpointMode.BufferedInMemory
                ? HandBackBatchMember.ToListener
                : HandBackBatchMember.Instance;
        }

        try
        {
            return await executor.ExecuteAsync(context, _cancellation).ConfigureAwait(false);
        }
        finally
        {
            // It failed on the way in, or this endpoint runs another handler for this message type
            if (!envelope.InBatch) envelope.ReleaseBatchPlace();
        }
    }

    private long _lastBatchWaitLogged = long.MinValue / 2;

    // At most once a minute. A listener that is faster than its batches waits all the time
    private void logWaitingForBatches()
    {
        var now = Environment.TickCount64;
        var last = Interlocked.Read(ref _lastBatchWaitLogged);
        if (now - last < 60_000 || Interlocked.CompareExchange(ref _lastBatchWaitLogged, now, last) != last) return;

        _runtime.Logger.LogInformation(
            "The listener at {Uri} has {Maximum} messages in batches that are not finished, so the next ones wait, unacknowledged, until there is room. Raise the listener's BufferingLimits if its batches need more messages in memory",
            _endpoint.Uri, _endpoint.BatchMemberLimit.Maximum);
    }
}
