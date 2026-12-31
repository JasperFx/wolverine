using System.Diagnostics;
using System.Runtime.CompilerServices;
using JasperFx.Core;
using Microsoft.Extensions.Logging;
using Microsoft.Extensions.ObjectPool;
using Wolverine.Actors;
using Wolverine.ErrorHandling;
using Wolverine.Logging;
using Wolverine.Persistence.Sagas;
using Wolverine.Runtime.Routing;
using Wolverine.Transports;
using Wolverine.Util;

namespace Wolverine.Runtime.Handlers;

public enum InvokeResult
{
    /// <summary>
    /// The message is successful
    /// </summary>
    Success,
    
    /// <summary>
    /// The message should be retried
    /// </summary>
    TryAgain,
    
    /// <summary>
    /// The message should not be retried
    /// </summary>
    Stop
}

public interface IExecutor : IMessageInvoker
{
    Task<IContinuation> ExecuteAsync(MessageContext context, CancellationToken cancellation);
    Task<InvokeResult> InvokeAsync(MessageContext context, CancellationToken cancellation);
    Task InvokeInlineAsync(Envelope envelope, CancellationToken cancellation);
}

internal class Executor : IExecutor
{
    public const int MessageSucceededEventId = 104;
    public const int MessageFailedEventId = 105;
    public const int ExecutionStartedEventId = 102;
    public const int ExecutionFinishedEventId = 103;

    private readonly ObjectPool<MessageContext> _contextPool;
    private readonly Action<ILogger, string, string, Guid, long, Exception?> _executionFinished;
    private readonly Action<ILogger, string, string, Guid, Exception?> _executionStarted;
    private readonly ILogger _logger;

    private readonly Action<ILogger, string, Guid, string, Exception> _messageFailed;
    private readonly Action<ILogger, string, Guid, string, Exception?> _messageSucceeded;

    private readonly string _messageTypeName;
    private readonly FailureRuleCollection _rules;
    private readonly TimeSpan _timeout;
    private readonly IMessageTracker _tracker;
    private readonly IWolverineRuntime? _runtime;

    // GH-5311. Tracking.RecordExceptionsOnSpans
    private readonly bool _recordExceptions;

    // GH-5661. Stamped on each envelope this executor runs, so a requeue or reschedule logs at this handler's level
    private readonly LogLevel _failureLogLevel;

    /// <summary>
    ///     The tracker this executor reports to. Exposed for tests asserting which traffic is
    ///     metrics-silent (CritterWatch GH-907).
    /// </summary>
    internal IMessageTracker Tracker => _tracker;

    public Executor(ObjectPool<MessageContext> contextPool, IWolverineRuntime runtime, IMessageHandler handler,
        FailureRuleCollection rules, TimeSpan timeout)
        : this(contextPool, runtime.LoggerFactory.CreateLogger(handler.MessageType), handler, runtime.MessageTracking, rules, timeout,
            runtime.Options.Tracking.RecordExceptionsOnSpans)
    {
        _runtime = runtime;
    }

    public Executor(ObjectPool<MessageContext> contextPool, ILogger logger, IMessageHandler handler,
        IMessageTracker tracker, FailureRuleCollection rules, TimeSpan timeout, bool recordExceptions = true)
    {
        _recordExceptions = recordExceptions;
        _contextPool = contextPool;
        Handler = handler;
        _tracker = tracker;
        _rules = rules;
        _timeout = timeout;

        _logger = logger;

        _messageSucceeded =
            LoggerMessage.Define<string, Guid, string>(handler.SuccessLogLevel, MessageSucceededEventId,
                "Successfully processed message {Name}#{envelope} from {ReplyUri}");

        _failureLogLevel = handler.FailureLogLevel;
        _messageFailed = LoggerMessage.Define<string, Guid, string>(_failureLogLevel, MessageFailedEventId,
            "Failed to process message {Name}#{envelope} from {ReplyUri}");

        _messageTypeName = handler.MessageType.ToMessageTypeName();

        _executionStarted = LoggerMessage.Define<string, string, Guid>(handler.ProcessingLogLevel, ExecutionStartedEventId,
            "{CorrelationId}: Started processing {Name}#{Id}");

        _executionFinished = LoggerMessage.Define<string, string, Guid, long>(handler.ProcessingLogLevel, ExecutionFinishedEventId,
            "{CorrelationId}: Finished processing {Name}#{Id}, executed in {Duration} ms");
    }

    public IMessageHandler Handler { get; }

    /// <summary>
    /// Acquire an envelope for an <c>InvokeAsync</c>-style invocation. Wraps
    /// <see cref="WolverineRuntime.AcquireInternalEnvelope"/> with the
    /// <see cref="Envelope.Message"/>-stamping ritual, and falls back to
    /// direct allocation when no runtime is wired (the test-only constructor
    /// path). See wolverine#2726.
    /// </summary>
    private (Envelope envelope, bool fromPool) AcquireInternalEnvelope(object message)
    {
        // Helpers live on the concrete WolverineRuntime, not IWolverineRuntime,
        // so an internal hot-path detail doesn't leak into the public-ish
        // interface. In practice _runtime is always WolverineRuntime; the
        // test-only constructor path leaves _runtime null and we fall back
        // to direct allocation below.
        if (_runtime is not WolverineRuntime runtime)
        {
            return (new Envelope(message), false);
        }

        var envelope = runtime.AcquireInternalEnvelope(out var fromPool);
        // The Message setter also stamps MessageType — that's what the
        // Envelope(object) constructor does, so the pool path matches the
        // direct-allocation path's post-condition.
        envelope.Message = message;
        return (envelope, fromPool);
    }

    private void ReleaseInternalEnvelope(Envelope envelope, bool fromPool)
    {
        if (_runtime is WolverineRuntime runtime)
        {
            runtime.ReleaseInternalEnvelope(envelope, fromPool);
        }
    }

    public async Task InvokeInlineAsync(Envelope envelope, CancellationToken cancellation)
    {
        using var activity = Handler.TelemetryEnabled ? WolverineTracing.StartExecuting(envelope) : null;

        _tracker.ExecutionStarted(envelope);

        var context = _contextPool.Get();
        context.ReadEnvelope(envelope, InvocationCallback.Instance);

        envelope.Attempts = 1;

        try
        {
            while (await InvokeAsync(context, cancellation).ConfigureAwait(false) == InvokeResult.TryAgain)
            {
                envelope.Attempts++;
            }

            await context.FlushOutgoingMessagesFromPipelineAsync().ConfigureAwait(false);
            activity?.SetStatus(ActivityStatusCode.Ok);
            _tracker.ExecutionFinished(envelope);
        }
        catch (Exception e)
        {
            activity?.SetStatus(ActivityStatusCode.Error, e.GetType().Name);
            activity.RecordException(e, _recordExceptions);
            _tracker.ExecutionFinished(envelope, e);
            throw;
        }
        finally
        {
            _contextPool.Return(context);
            activity?.Stop();
        }
    }

    public async Task<T> InvokeAsync<T>(object message, MessageBus bus, CancellationToken cancellation = default,
        TimeSpan? timeout = null, DeliveryOptions? options = null)
    {
        // Pool when ActiveSession is null (production hot path); allocate
        // fresh when tracking is on, so EnvelopeRecord captures aren't
        // corrupted by a recycle. See wolverine#2726.
        var (envelope, fromPool) = AcquireInternalEnvelope(message);
        envelope.ReplyUri = TransportConstants.RepliesUri;
        envelope.ReplyRequested = typeof(T).ToMessageTypeName();
        envelope.ResponseType = typeof(T);
        envelope.TenantId = options?.TenantId ?? bus.TenantId;
        envelope.DoNotCascadeResponse = true;

        options?.Override(envelope);

        bus.TrackEnvelopeCorrelation(envelope, Activity.Current);

        try
        {
            await InvokeInlineAsync(envelope, cancellation).ConfigureAwait(false);

            if (envelope.Response == null)
            {
                return default!;
            }

            return (T)envelope.Response;
        }
        finally
        {
            ReleaseInternalEnvelope(envelope, fromPool);
        }
    }

    public async Task InvokeAsync(object message, MessageBus bus, CancellationToken cancellation = default,
        TimeSpan? timeout = null, DeliveryOptions? options = null)
    {
        var (envelope, fromPool) = AcquireInternalEnvelope(message);
        envelope.TenantId = options?.TenantId ?? bus.TenantId;

        options?.Override(envelope);

        bus.TrackEnvelopeCorrelation(envelope, Activity.Current);
        try
        {
            await InvokeInlineAsync(envelope, cancellation).ConfigureAwait(false);
        }
        finally
        {
            ReleaseInternalEnvelope(envelope, fromPool);
        }
    }

    // GH-6454. Nothing the message did is kept: its cascades are dropped, as for a failure, and the actor's transaction
    // never committed
    private async Task<IContinuation> handBackInterruptedStepAsync(MessageContext context, Envelope envelope)
    {
        _tracker.ExecutionFinished(envelope);
        await context.ClearAllAsync().ConfigureAwait(false);
        return HandBackInterruptedActorStep.Instance;
    }

    private async Task<IContinuation> putBackActorMessageAsync(MessageContext context, Envelope envelope)
    {
        _tracker.ExecutionFinished(envelope);
        await context.ClearAllAsync().ConfigureAwait(false);
        return PutBackActorMessage.Instance;
    }

    public async Task<IContinuation> ExecuteAsync(MessageContext context, CancellationToken cancellation)
    {
        // Completion continuations report through the tracker this executor resolved — see
        // CompletionTrackerExtensions (CritterWatch GH-907 / wolverine#3774).
        context.Tracker = _tracker;

        var envelope = context.Envelope;
        _tracker.ExecutionStarted(envelope!);
        _executionStarted(_logger, envelope!.CorrelationId!, _messageTypeName, envelope.Id, null);

        // GH-6939. An ask the actor's mailbox refused without running it, such as one to a paused actor: the caller is
        // told at once, and the message is done with
        if (envelope.ActorAskRefusal is { } refusal)
        {
            await context.SendActorAskFailureAsync(EnvelopeConstants.ActorAskRefusedKey, refusal.Reason, refusal.Message)
                .ConfigureAwait(false);

            // GH-7088. A refused reply to an actor's request asked for an acknowledgement, which is only for a reply that
            // was handled
            if (envelope.AckRequested) await context.ClearAllAsync().ConfigureAwait(false);

            _tracker.ExecutionFinished(envelope);
            return MessageSucceededContinuation.Instance;
        }

        // GH-6942. A message that arrived at its actor's full mailbox goes where the actor type's overflow policy says,
        // without running
        if (envelope.ActorMailboxOverflow is { } overflow)
        {
            _tracker.ExecutionFinished(envelope, overflow);
            return envelope.ActorMailboxOverflowDiscards ? new DiscardEnvelope(overflow) : new MoveToErrorQueue(overflow);
        }

        envelope.Attempts++;
        envelope.HandlerFailureLogLevel = _failureLogLevel;

        // GH-4322: one linked source with CancelAfter replaces the previous timeout-CTS +
        // linked-CTS pair — the token still cancels on whichever of the execution timeout or the
        // caller's token fires first, at half the per-message allocations and registrations.
        // GH-6183: linked through a per-thread intermediate rather than straight to the receiver's token, which every
        // message on every thread would otherwise register on: see CancellationShards
        using var cts = cancellation.CanBeCanceled
            ? CancellationTokenSource.CreateLinkedTokenSource(CancellationShards.For(cancellation))
            : new CancellationTokenSource();
        // GH-6452. Infinite for an actor's long-running step, which the default execution timeout does not bound
        var limit = _timeout;

        // GH-6939. An ask through an actor's mailbox is told to stop at its caller's deadline
        var stopsAtAskDeadline = false;
        if (envelope.ActorActivation != null && envelope.DeliverBy is { } deadline && envelope.HasHeaders &&
            envelope.Headers.ContainsKey(EnvelopeConstants.ActorAskKey))
        {
            var left = deadline - (envelope.Clock ?? TimeProvider.System).GetUtcNow();
            if (left < TimeSpan.Zero) left = TimeSpan.Zero;
            if (limit == Timeout.InfiniteTimeSpan || left < limit)
            {
                limit = left;
                stopsAtAskDeadline = true;
            }
        }

        if (limit != Timeout.InfiniteTimeSpan) cts.CancelAfter(limit);

        try
        {
            await Handler.HandleAsync(context, cts.Token).ConfigureAwait(false);

            // GH-6454. An actor's interrupted long-running step whose handler returned quietly, on a path that never
            // reached the check before its commit: handed to the slot's next owner, not completed
            if (InterruptedActorSteps.ShouldHandBack(envelope))
            {
                return await handBackInterruptedStepAsync(context, envelope).ConfigureAwait(false);
            }

            if (context.Envelope!.ReplyRequested.IsNotEmpty())
            {
                await context.AssertAnyRequiredResponseWasGenerated().ConfigureAwait(false);
            }

            // GH-5962: inside the try, so a store that refuses the handler's messages fails the message
            await context.PersistOutgoingBeforeCompletionAsync(cts.Token).ConfigureAwait(false);

            Activity.Current?.SetStatus(ActivityStatusCode.Ok);

            _messageSucceeded(_logger, _messageTypeName, envelope.Id,
                envelope.Destination!.ToString(), null);

            _tracker.ExecutionFinished(envelope);

            return MessageSucceededContinuation.Instance;
        }
        catch (Exception e)
        {
            // GH-6454. An actor's interrupted long-running step is not a failure, however it ended: no error policy, no
            // attempt counted, and the message is handed to the slot's next owner
            if (InterruptedActorSteps.ShouldHandBack(envelope))
            {
                return await handBackInterruptedStepAsync(context, envelope).ConfigureAwait(false);
            }

            // GH-7105. Nor is the failure of an actor's message on a node that may have lost the actor's slot meanwhile
            if (ActorMessagesOutOfTouch.ShouldPutBack(envelope, e))
            {
                return await putBackActorMessageAsync(context, envelope).ConfigureAwait(false);
            }

            _messageFailed(_logger, _messageTypeName, envelope.Id, envelope.Destination!.ToString(), e);

            _tracker
                .ExecutionFinished(envelope, e); // Need to do this to make the MessageHistory complete

            await context.ClearAllAsync().ConfigureAwait(false);

            var current = Activity.Current;
            current?.SetStatus(ActivityStatusCode.Error, e.GetType().Name);
            current.RecordException(e, _recordExceptions);

            // The deadline is set a moment before the caller's own timer starts, so this failure could reach the caller
            // first and be reported as a failed handler instead of a timeout
            envelope.ActorAskDeadlinePassed = stopsAtAskDeadline && cts.IsCancellationRequested &&
                                              !cancellation.IsCancellationRequested;

            return _rules.DetermineExecutionContinuation(e, envelope);
        }
        finally
        {
            // StopTiming() has already been called via _tracker.ExecutionFinished in the
            // try/catch above, so envelope.ExecutionTime is populated by this point. GH-3063.
            _executionFinished(_logger, envelope.CorrelationId!, _messageTypeName, envelope.Id,
                envelope.ExecutionTime, null);
        }
    }

    public async Task<InvokeResult> InvokeAsync(MessageContext context, CancellationToken cancellation)
    {
        if (context.Envelope == null)
        {
            throw new ArgumentOutOfRangeException(nameof(context.Envelope));
        }

        try
        {
            await Handler.HandleAsync(context, cancellation).ConfigureAwait(false);
            if (context.Envelope.ReplyRequested.IsNotEmpty())
            {
                await context.AssertAnyRequiredResponseWasGenerated().ConfigureAwait(false);
            }

            // GH-5962: inside the try, so the inline error policies see a store that refuses these messages
            await context.PersistOutgoingBeforeCompletionAsync(cancellation).ConfigureAwait(false);
            
            return InvokeResult.Success;
        }
        catch (Exception e)
        {
            _logger.Log(Handler.FailureLogLevel, e, "Invocation of {Message} failed!", context.Envelope.Message);

            // GH-5311. An inline retry reuses this span for its next attempt, so the failure is recorded
            // now; a rethrow reaches the caller's catch with the same exception, which is not recorded twice
            Activity.Current.RecordException(e, _recordExceptions);

            var retry = _rules.TryFindInlineContinuation(e, context.Envelope);
            if (retry == null)
            {
                // GH-6899. The handler's error policies, the application-wide ones included, are done with it
                InlineFailures.MarkPoliciesApplied(e);
                throw;
            }

            // The failed attempt's cascaded and published messages describe work that is about to be
            // redone, so drop them as the queued path does before it retries
            await context.ResetForInlineRetryAsync().ConfigureAwait(false);

            return await retry
                .ExecuteInlineAsync(context, context.Runtime, context.Runtime.DurabilitySettings.Clock.GetUtcNow(),
                    Activity.Current, cancellation)
                .ConfigureAwait(false);
        }
    }

    public IAsyncEnumerable<T> StreamAsync<T>(object message, MessageBus bus,
        CancellationToken cancellation = default,
        DeliveryOptions? options = null)
    {
        var envelope = new Envelope(message)
        {
            // GH-7064. Stamped from the application's clock
            SentAt = bus.Runtime.DurabilitySettings.Clock.GetUtcNow(),
            ResponseType = typeof(IAsyncEnumerable<T>),
            TenantId = options?.TenantId ?? bus.TenantId,
            DoNotCascadeResponse = true
        };

        options?.Override(envelope);
        bus.TrackEnvelopeCorrelation(envelope, Activity.Current);

        return StreamCoreAsync<T>(envelope, cancellation);
    }

    private async IAsyncEnumerable<T> StreamCoreAsync<T>(Envelope envelope,
        [EnumeratorCancellation] CancellationToken cancellation)
    {
        using var activity = Handler.TelemetryEnabled ? WolverineTracing.StartStreaming(envelope) : null;

        _tracker.ExecutionStarted(envelope);

        var context = _contextPool.Get();
        context.ReadEnvelope(envelope, InvocationCallback.Instance);
        envelope.Attempts = 1;

        IAsyncEnumerable<T>? stream = null;

        try
        {
            // GH-7052. Nothing has gone to the caller yet, so a retry rule that matches a failure before the handler
            // returned its stream runs the handler again, as InvokeInlineAsync() does. An exception left after the
            // retries is thrown from InvokeAsync() and reaches the caller below
            while (await InvokeAsync(context, cancellation).ConfigureAwait(false) == InvokeResult.TryAgain)
            {
                envelope.Attempts++;
            }

            await context.FlushOutgoingMessagesFromPipelineAsync().ConfigureAwait(false);
            stream = envelope.Response as IAsyncEnumerable<T>;
            activity?.AddEvent(new ActivityEvent(WolverineTracing.StreamingStarted));
        }
        catch (Exception e)
        {
            activity?.SetStatus(ActivityStatusCode.Error, e.GetType().Name);
            activity.RecordException(e, _recordExceptions);
            _tracker.ExecutionFinished(envelope, e);
            _contextPool.Return(context);
            throw;
        }

        if (stream == null)
        {
            activity?.SetStatus(ActivityStatusCode.Ok);
            _tracker.ExecutionFinished(envelope);
            _contextPool.Return(context);
            yield break;
        }

        await using var enumerator = stream.GetAsyncEnumerator(cancellation);
        try
        {
            while (true)
            {
                T current;
                try
                {
                    if (!await enumerator.MoveNextAsync().ConfigureAwait(false))
                    {
                        activity?.AddEvent(new ActivityEvent(WolverineTracing.StreamingCompleted));
                        activity?.SetStatus(ActivityStatusCode.Ok);
                        _tracker.ExecutionFinished(envelope);
                        yield break;
                    }

                    current = enumerator.Current;
                }
                catch (Exception e)
                {
                    activity?.SetStatus(ActivityStatusCode.Error, e.GetType().Name);
                    activity.RecordException(e, _recordExceptions);
                    _tracker.ExecutionFinished(envelope, e);
                    throw;
                }

                yield return current;
            }
        }
        finally
        {
            _contextPool.Return(context);
        }
    }

    internal Executor WrapWithMessageTracking(IMessageSuccessTracker tracker)
    {
        return new Executor(_contextPool, _logger, new CircuitBreakerWrappedMessageHandler(Handler, tracker), _tracker,
            _rules, _timeout, _recordExceptions);
    }

    public static IExecutor Build(IWolverineRuntime runtime, ObjectPool<MessageContext> contextPool,
        HandlerGraph handlerGraph, Type messageType)
    {
        var handler = handlerGraph.HandlerFor(messageType);
        if (handler == null )
        {
            var batching = handlerGraph.BatchFor(messageType);
            if (batching != null)
            {
                handler = batching.BuildHandler((WolverineRuntime)runtime);
            }
        }

        if (handler == null)
        {
            return new NoHandlerExecutor(messageType, (WolverineRuntime)runtime);
        }

        var chain = (handler as MessageHandler)?.Chain;
        var timeoutSpan = chain?.DetermineMessageTimeout(runtime.Options) ?? 5.Seconds();
        var rules = chain?.Failures.CombineRules(handlerGraph.Failures) ?? handlerGraph.Failures;

        // GH-5556: a saga chain compensates after its retries
        if (chain is SagaChain sagaChain) SagaCompensations.ApplyTo(sagaChain, rules, runtime);

        if (runtime.Options.InvokeTracing == InvokeTracingMode.Full)
        {
            return new TracingExecutor(contextPool, runtime, handler, rules, timeoutSpan);
        }

        return new Executor(contextPool, runtime, handler, rules, timeoutSpan);
    }

    public static IExecutor Build(IWolverineRuntime runtime, ObjectPool<MessageContext> contextPool,
        HandlerGraph handlerGraph, IMessageHandler handler, IMessageTracker tracker)
    {
        var chain = (handler as MessageHandler)?.Chain;
        var timeoutSpan = chain?.DetermineMessageTimeout(runtime.Options) ?? 5.Seconds();
        var rules = chain?.Failures.CombineRules(handlerGraph.Failures) ?? handlerGraph.Failures;

        // GH-5556: a saga chain compensates after its retries
        if (chain is SagaChain sagaChain) SagaCompensations.ApplyTo(sagaChain, rules, runtime);

        var logger = runtime.LoggerFactory.CreateLogger(handler.MessageType);

        if (runtime.Options.InvokeTracing == InvokeTracingMode.Full)
        {
            return new TracingExecutor(contextPool, logger, handler, tracker, rules, timeoutSpan,
                runtime.Options.Tracking.RecordExceptionsOnSpans);
        }

        return new Executor(contextPool, logger, handler, tracker, rules, timeoutSpan,
            runtime.Options.Tracking.RecordExceptionsOnSpans);
    }
}