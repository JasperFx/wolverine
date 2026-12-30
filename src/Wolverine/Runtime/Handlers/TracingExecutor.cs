using System.Diagnostics;
using System.Runtime.CompilerServices;
using Microsoft.Extensions.Logging;
using Microsoft.Extensions.ObjectPool;
using Wolverine.Actors;
using Wolverine.ErrorHandling;
using Wolverine.Logging;
using Wolverine.Transports;
using JasperFx.Core;
using Wolverine.Util;

namespace Wolverine.Runtime.Handlers;

/// <summary>
/// An alternative Executor implementation that adds full structured logging to
/// InvokeAsync() / InvokeInlineAsync() calls — the same log messages that
/// transport-received messages already emit. Activated by setting
/// <see cref="InvokeTracingMode.Full"/> on <see cref="WolverineOptions.InvokeTracing"/>.
/// </summary>
internal class TracingExecutor : IExecutor
{
    public const int MessageSucceededEventId = 104;
    public const int MessageFailedEventId = 105;
    public const int ExecutionStartedEventId = 102;
    public const int ExecutionFinishedEventId = 103;

    private readonly ObjectPool<MessageContext> _contextPool;
    private readonly ILogger _logger;
    private readonly IMessageTracker _tracker;
    private readonly FailureRuleCollection _rules;
    private readonly TimeSpan _timeout;
    private readonly string _messageTypeName;

    // GH-5311. Tracking.RecordExceptionsOnSpans
    private readonly bool _recordExceptions;

    // GH-5661. Stamped on each envelope this executor runs, so a requeue or reschedule logs at this handler's level
    private readonly LogLevel _failureLogLevel;

    private readonly Action<ILogger, string, string, Guid, Exception?> _executionStarted;
    private readonly Action<ILogger, string, string, Guid, long, Exception?> _executionFinished;
    private readonly Action<ILogger, string, Guid, string, Exception?> _messageSucceeded;
    private readonly Action<ILogger, string, Guid, string, Exception> _messageFailed;

    public TracingExecutor(ObjectPool<MessageContext> contextPool, IWolverineRuntime runtime,
        IMessageHandler handler, FailureRuleCollection rules, TimeSpan timeout)
        : this(contextPool, runtime.LoggerFactory.CreateLogger(handler.MessageType), handler,
            runtime.MessageTracking, rules, timeout, runtime.Options.Tracking.RecordExceptionsOnSpans)
    {
    }

    public TracingExecutor(ObjectPool<MessageContext> contextPool, ILogger logger,
        IMessageHandler handler, IMessageTracker tracker, FailureRuleCollection rules, TimeSpan timeout,
        bool recordExceptions = true)
    {
        _recordExceptions = recordExceptions;
        _contextPool = contextPool;
        Handler = handler;
        _tracker = tracker;
        _rules = rules;
        _timeout = timeout;
        _logger = logger;

        _messageTypeName = handler.MessageType.ToMessageTypeName();

        _messageSucceeded =
            LoggerMessage.Define<string, Guid, string>(handler.SuccessLogLevel, MessageSucceededEventId,
                "Successfully processed message {Name}#{envelope} from {ReplyUri}");

        _failureLogLevel = handler.FailureLogLevel;
        _messageFailed = LoggerMessage.Define<string, Guid, string>(_failureLogLevel, MessageFailedEventId,
            "Failed to process message {Name}#{envelope} from {ReplyUri}");

        _executionStarted = LoggerMessage.Define<string, string, Guid>(handler.ProcessingLogLevel,
            ExecutionStartedEventId,
            "{CorrelationId}: Started processing {Name}#{Id}");

        _executionFinished = LoggerMessage.Define<string, string, Guid, long>(handler.ProcessingLogLevel,
            ExecutionFinishedEventId,
            "{CorrelationId}: Finished processing {Name}#{Id}, executed in {Duration} ms");
    }

    public IMessageHandler Handler { get; }

    public async Task InvokeInlineAsync(Envelope envelope, CancellationToken cancellation)
    {
        using var activity = Handler.TelemetryEnabled ? WolverineTracing.StartExecuting(envelope) : null;

        _tracker.ExecutionStarted(envelope);
        _executionStarted(_logger, envelope.CorrelationId!, _messageTypeName, envelope.Id, null);

        var context = _contextPool.Get();
        context.ReadEnvelope(envelope, InvocationCallback.Instance);

        envelope.Attempts = 1;

        try
        {
            while (await InvokeAsync(context, cancellation) == InvokeResult.TryAgain)
            {
                envelope.Attempts++;
            }

            await context.FlushOutgoingMessagesFromPipelineAsync();
            activity?.SetStatus(ActivityStatusCode.Ok);
            _tracker.ExecutionFinished(envelope);
            _messageSucceeded(_logger, _messageTypeName, envelope.Id,
                envelope.Destination?.ToString() ?? "local", null);
        }
        catch (Exception e)
        {
            activity?.SetStatus(ActivityStatusCode.Error, e.GetType().Name);
            activity.RecordException(e, _recordExceptions);
            _tracker.ExecutionFinished(envelope, e);
            _messageFailed(_logger, _messageTypeName, envelope.Id,
                envelope.Destination?.ToString() ?? "local", e);
            throw;
        }
        finally
        {
            _contextPool.Return(context);
            _executionFinished(_logger, envelope.CorrelationId!, _messageTypeName, envelope.Id,
                envelope.ExecutionTime, null);
            activity?.Stop();
        }
    }

    public async Task<T> InvokeAsync<T>(object message, MessageBus bus, CancellationToken cancellation = default,
        TimeSpan? timeout = null, DeliveryOptions? options = null)
    {
        var envelope = new Envelope(message)
        {
            // GH-7064. Stamped from the application's clock
            SentAt = bus.Runtime.DurabilitySettings.Clock.GetUtcNow(),
            ReplyUri = TransportConstants.RepliesUri,
            ReplyRequested = typeof(T).ToMessageTypeName(),
            ResponseType = typeof(T),
            TenantId = options?.TenantId ?? bus.TenantId,
            DoNotCascadeResponse = true
        };

        options?.Override(envelope);

        bus.TrackEnvelopeCorrelation(envelope, Activity.Current);

        await InvokeInlineAsync(envelope, cancellation);

        if (envelope.Response == null)
        {
            return default!;
        }

        return (T)envelope.Response;
    }

    public Task InvokeAsync(object message, MessageBus bus, CancellationToken cancellation = default,
        TimeSpan? timeout = null, DeliveryOptions? options = null)
    {
        var envelope = new Envelope(message)
        {
            // GH-7064. Stamped from the application's clock
            SentAt = bus.Runtime.DurabilitySettings.Clock.GetUtcNow(),
            TenantId = options?.TenantId ?? bus.TenantId
        };

        options?.Override(envelope);

        bus.TrackEnvelopeCorrelation(envelope, Activity.Current);
        return InvokeInlineAsync(envelope, cancellation);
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
        var envelope = context.Envelope;
        _tracker.ExecutionStarted(envelope!);
        _executionStarted(_logger, envelope!.CorrelationId!, _messageTypeName, envelope.Id, null);

        envelope.Attempts++;
        envelope.HandlerFailureLogLevel = _failureLogLevel;

        // GH-4322: same single-CTS shape as Executor.ExecuteAsync — see the comment there.
        using var cts = cancellation.CanBeCanceled
            ? CancellationTokenSource.CreateLinkedTokenSource(cancellation)
            : new CancellationTokenSource();
        // GH-6452. Infinite for an actor's long-running step, which the default execution timeout does not bound
        if (_timeout != Timeout.InfiniteTimeSpan) cts.CancelAfter(_timeout);

        try
        {
            await Handler.HandleAsync(context, cts.Token);

            // GH-6454. An actor's interrupted long-running step whose handler returned quietly, on a path that never
            // reached the check before its commit: handed to the slot's next owner, not completed
            if (InterruptedActorSteps.ShouldHandBack(envelope))
            {
                return await handBackInterruptedStepAsync(context, envelope).ConfigureAwait(false);
            }
            if (context.Envelope!.ReplyRequested.IsNotEmpty())
            {
                await context.AssertAnyRequiredResponseWasGenerated();
            }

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
                .ExecutionFinished(envelope, e);

            await context.ClearAllAsync();

            var current = Activity.Current;
            current?.SetStatus(ActivityStatusCode.Error, e.GetType().Name);
            current.RecordException(e, _recordExceptions);
            return _rules.DetermineExecutionContinuation(e, envelope);
        }
        finally
        {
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
            await Handler.HandleAsync(context, cancellation);
            if (context.Envelope.ReplyRequested.IsNotEmpty())
            {
                await context.AssertAnyRequiredResponseWasGenerated();
            }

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
        _executionStarted(_logger, envelope.CorrelationId!, _messageTypeName, envelope.Id, null);

        var context = _contextPool.Get();
        context.ReadEnvelope(envelope, InvocationCallback.Instance);
        envelope.Attempts = 1;

        IAsyncEnumerable<T>? stream = null;

        try
        {
            // GH-7052. As in Executor: a retry rule that matches a failure before the stream was returned runs the
            // handler again, and an exception left after the retries reaches the caller
            while (await InvokeAsync(context, cancellation) == InvokeResult.TryAgain)
            {
                envelope.Attempts++;
            }

            await context.FlushOutgoingMessagesFromPipelineAsync();
            stream = envelope.Response as IAsyncEnumerable<T>;
            activity?.AddEvent(new ActivityEvent(WolverineTracing.StreamingStarted));
        }
        catch (Exception e)
        {
            activity?.SetStatus(ActivityStatusCode.Error, e.GetType().Name);
            activity.RecordException(e, _recordExceptions);
            _tracker.ExecutionFinished(envelope, e);
            _messageFailed(_logger, _messageTypeName, envelope.Id,
                envelope.Destination?.ToString() ?? "local", e);
            _contextPool.Return(context);
            _executionFinished(_logger, envelope.CorrelationId!, _messageTypeName, envelope.Id,
                envelope.ExecutionTime, null);
            throw;
        }

        if (stream == null)
        {
            activity?.SetStatus(ActivityStatusCode.Ok);
            _tracker.ExecutionFinished(envelope);
            _messageSucceeded(_logger, _messageTypeName, envelope.Id,
                envelope.Destination?.ToString() ?? "local", null);
            _contextPool.Return(context);
            _executionFinished(_logger, envelope.CorrelationId!, _messageTypeName, envelope.Id,
                envelope.ExecutionTime, null);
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
                    if (!await enumerator.MoveNextAsync())
                    {
                        activity?.AddEvent(new ActivityEvent(WolverineTracing.StreamingCompleted));
                        activity?.SetStatus(ActivityStatusCode.Ok);
                        _tracker.ExecutionFinished(envelope);
                        _messageSucceeded(_logger, _messageTypeName, envelope.Id,
                            envelope.Destination?.ToString() ?? "local", null);
                        yield break;
                    }

                    current = enumerator.Current;
                }
                catch (Exception e)
                {
                    activity?.SetStatus(ActivityStatusCode.Error, e.GetType().Name);
                    activity.RecordException(e, _recordExceptions);
                    _tracker.ExecutionFinished(envelope, e);
                    _messageFailed(_logger, _messageTypeName, envelope.Id,
                        envelope.Destination?.ToString() ?? "local", e);
                    throw;
                }

                yield return current;
            }
        }
        finally
        {
            _contextPool.Return(context);
            _executionFinished(_logger, envelope.CorrelationId!, _messageTypeName, envelope.Id,
                envelope.ExecutionTime, null);
        }
    }
}
