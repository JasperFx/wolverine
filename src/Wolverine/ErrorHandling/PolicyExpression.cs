using System.Diagnostics;
using System.Runtime.ExceptionServices;
using Wolverine.ErrorHandling.Matches;
using Wolverine.Runtime;
using Wolverine.Runtime.Handlers;

namespace Wolverine.ErrorHandling;

/// <summary>
///     Base class for a custom continuation action for a runtime message error
/// </summary>
public abstract class UserDefinedContinuation : IContinuationSource, IContinuation
{
    protected UserDefinedContinuation(string description)
    {
        Description = description;
    }

    /// <summary>
    /// Execute the continuation using the current envelope lifecycle and runtime context.
    /// </summary>
    /// <param name="lifecycle">The envelope lifecycle for the failed message.</param>
    /// <param name="runtime">The active Wolverine runtime.</param>
    /// <param name="now">The current timestamp.</param>
    /// <param name="activity">The current tracing activity, if any.</param>
    /// <returns>A task representing the asynchronous operation.</returns>
    public abstract ValueTask ExecuteAsync(IEnvelopeLifecycle lifecycle, IWolverineRuntime runtime, DateTimeOffset now,
        Activity? activity);

    /// <summary>
    /// A descriptive label for this continuation, used for diagnostics.
    /// </summary>
    public string Description { get; }

    /// <summary>
    /// Build the continuation instance to execute for the specified exception and envelope.
    /// </summary>
    /// <param name="ex">The exception that was thrown.</param>
    /// <param name="envelope">The envelope being processed.</param>
    /// <returns>The continuation to execute.</returns>
    public virtual IContinuation Build(Exception ex, Envelope envelope)
    {
        return this;
    }
}

public static class FailureActionExtensions
{
    /// <summary>
    /// Handle the exception by potentially sending compensating actions to handle the failure case. This can
    /// match on any time that can be cast to the "T" type
    /// </summary>
    /// <param name="compensatingAction"></param>
    /// <param name="invokeResult"></param>
    /// <typeparam name="T"></typeparam>
    /// <returns></returns>
    public static IAdditionalActions CompensatingAction<T>(this IFailureActions actions, Func<T, Exception, IMessageBus, ValueTask> compensatingAction, InvokeResult? invokeResult = null)
    {
        return actions.CustomAction(async (runtime, lifecycle, ex) =>
        {
            if (lifecycle.Envelope?.Message is T message)
            {
                var bus = new MessageContext(runtime);
                await compensatingAction(message, ex, bus).ConfigureAwait(false);
                await bus.FlushOutgoingMessagesAsync().ConfigureAwait(false);
            }
        }, "Compensating messages", invokeResult);
    }
}

public interface IAdditionalActions
{
    /// <summary>
    ///     Define actions to take upon subsequent failures
    /// </summary>
    IFailureActions Then { get; }

    /// <summary>
    ///     Pause all processing for the specified time. Will also requeue the
    ///     failed message that caused this to trip off
    /// </summary>
    /// <param name="pauseTime"></param>
    IAdditionalActions AndPauseProcessing(TimeSpan pauseTime);

    /// <summary>
    /// Pause the sending agent for the specified duration, then automatically resume.
    /// Only applicable when used with sending failure policies.
    /// </summary>
    /// <param name="pauseTime">How long to pause sending before automatically resuming</param>
    IAdditionalActions AndPauseSending(TimeSpan pauseTime);


    /// <summary>
    ///     Perform a user defined action as well as the initial action
    /// </summary>
    /// <param name="action"></param>
    /// <param name="description"></param>
    /// <returns></returns>
    IAdditionalActions And(Func<IWolverineRuntime, IEnvelopeLifecycle, Exception, ValueTask> action,
        string description = "User supplied");
    
    /// <summary>
    ///     Take out an additional, user-defined action upon message failures
    /// </summary>
    /// <param name="source"></param>
    /// <param name="description"></param>
    /// <param name="invokeUsage">If specified, this error action will be executed for inline message execution through IMessageBus.InvokeAsync()</param>
    /// <returns></returns>
    IAdditionalActions And(Func<IWolverineRuntime, IEnvelopeLifecycle, Exception, ValueTask> action,
        string description, InvokeResult invokeUsage);


    /// <summary>
    ///     Perform a user defined action using the IContinuationSource approach
    ///     to determine the next action
    /// </summary>
    /// <typeparam name="T"></typeparam>
    /// <returns></returns>
    IAdditionalActions And<T>() where T : IContinuationSource, new();

    /// <summary>
    ///     Perform a user defined action using the IContinuationSource approach
    ///     to determine the next action
    /// </summary>
    /// <param name="source"></param>
    /// <returns></returns>
    IAdditionalActions And(IContinuationSource source);

    /// <summary>
    /// Apply full additive jitter to every delay in this rule.
    /// Effective delay ∈ [d, 2d]. Mutually exclusive with the other WithXxxJitter methods.
    /// </summary>
    IAdditionalActions WithFullJitter();

    /// <summary>
    /// Apply bounded additive jitter to every delay in this rule.
    /// Effective delay ∈ [d, d × (1 + percent)]. Mutually exclusive with the other WithXxxJitter methods.
    /// </summary>
    /// <param name="percent">Upper bound of the additive range, as a fraction of the configured delay. Must be &gt; 0.</param>
    IAdditionalActions WithBoundedJitter(double percent);

    /// <summary>
    /// Apply attempt-scaled additive jitter to every delay in this rule.
    /// Effective delay ∈ [d, d × (1 + 2·attempt)]. Mutually exclusive with the other WithXxxJitter methods.
    /// </summary>
    IAdditionalActions WithExponentialJitter();
}

internal class FailureActions : IAdditionalActions, IFailureActions
{
    private readonly FailureRule _rule;
    private readonly List<FailureSlot> _slots = new();

    // The rule's "every attempt after that" slot, while it belongs to the current segment of the chain
    private FailureSlot? _infinite;
    private bool _jitterApplied;

    public FailureActions(IExceptionMatch match, FailureRuleCollection parent)
    {
        _rule = new FailureRule(match);
        parent.Add(_rule);
    }

    public IFailureActions Then
    {
        get
        {
            _slots.Clear();
            _infinite = null;
            return this;
        }
    }

    public IAdditionalActions AndPauseProcessing(TimeSpan pauseTime)
    {
        foreach (var slot in currentSlots())
        {
            slot.InsertSourceAtTop(new PauseListenerContinuation(pauseTime));
        }

        return this;
    }

    /// <summary>
    /// Pause the sending agent for the specified duration, then automatically resume.
    /// Only applicable when used with sending failure policies.
    /// </summary>
    public IAdditionalActions AndPauseSending(TimeSpan pauseTime)
    {
        return And(new PauseSendingContinuation(pauseTime));
    }

    /// <summary>
    ///     Take out an additional, user-defined action upon message failures
    /// </summary>
    /// <param name="source"></param>
    /// <param name="description"></param>
    /// <returns></returns>
    public IAdditionalActions And(Func<IWolverineRuntime, IEnvelopeLifecycle, Exception, ValueTask> action,
        string description = "User supplied")
    {
        var source = new UserDefinedContinuationSource(action, description);
        return And(source);
    }
    
    /// <summary>
    ///     Take out an additional, user-defined action upon message failures
    /// </summary>
    /// <param name="source"></param>
    /// <param name="description"></param>
    /// <param name="invokeUsage">If specified, this error action will be executed for inline message execution through IMessageBus.InvokeAsync()</param>
    /// <returns></returns>
    public IAdditionalActions And(Func<IWolverineRuntime, IEnvelopeLifecycle, Exception, ValueTask> action,
        string description, InvokeResult invokeUsage)
    {
        var source = new UserDefinedContinuationSource(action, description)
        {
            InvokeUsage = invokeUsage
        };
        
        return And(source);
    }

    public IAdditionalActions And<T>() where T : IContinuationSource, new()
    {
        return And(new T());
    }

    public IAdditionalActions And(IContinuationSource source)
    {
        foreach (var slot in currentSlots()) slot.AddAdditionalSource(source);

        return this;
    }

    // Additional actions apply to every attempt the last policy covers, including the open-ended ones
    // after its listed attempts. Before that, ScheduleRetryIndefinitely(...).AndPauseProcessing(...)
    // paused only for as many attempts as it had delays, and RequeueIndefinitely() never paused at all
    private IEnumerable<FailureSlot> currentSlots()
    {
        return _infinite == null ? _slots : _slots.Append(_infinite);
    }

    private void setInfiniteSource(IContinuationSource source)
    {
        _rule.InfiniteSource = source;
        _infinite = _rule.InfiniteSlot;
    }

    public IAdditionalActions ContinueWith(IContinuationSource source)
    {
        if (source == null) throw new ArgumentNullException(nameof(source));

        var slot = _rule.AddSlot(source);
        _slots.Add(slot);
        setInfiniteSource(source);

        return this;
    }

    public IAdditionalActions MoveToErrorQueue()
    {
        var slot = _rule.AddSlot(new MoveToErrorQueueSource());
        _slots.Add(slot);
        return this;
    }

    public IAdditionalActions Requeue(int maxAttempts = 3)
    {
        if (maxAttempts > 25)
            throw new ArgumentOutOfRangeException(nameof(maxAttempts),
                "Wolverine allows a maximum of 25 attempts, see the RequeueIndefinitely() option");
        
        for (var i = 0; i < maxAttempts - 1; i++)
        {
            var slot = _rule.AddSlot(RequeueContinuation.Instance);
            _slots.Add(slot);
        }

        return this;
    }
    
    public IAdditionalActions RequeueIndefinitely()
    {
        setInfiniteSource(RequeueContinuation.Instance);

        return this;
    }

    public IAdditionalActions PauseThenRequeue(TimeSpan delay)
    {
        var slot = _rule.AddSlot(new RequeueContinuation(delay));
        _slots.Add(slot);
        return this;
    }

    public IAdditionalActions CustomAction(Func<IWolverineRuntime, IEnvelopeLifecycle, Exception, ValueTask> action, string description, InvokeResult? invokeUsage = null)
    {
        var source = new UserDefinedContinuationSource(action, description)
        {
            InvokeUsage = invokeUsage
        };

        var slot = _rule.AddSlot(source);
        _slots.Add(slot);
        return this;
    }

    public IAdditionalActions CustomActionIndefinitely(Func<IWolverineRuntime, IEnvelopeLifecycle, Exception, ValueTask> action, string description, InvokeResult? invokeUsage = null)
    {
        var source = new UserDefinedContinuationSource(action, description)
        {
            InvokeUsage = invokeUsage
        };

        setInfiniteSource(source);
        return this;
    }

    public IAdditionalActions DoThenRetry(Func<IWolverineRuntime, IEnvelopeLifecycle, Exception, ValueTask> action,
        int maxAttempts = 3, string description = "Do then retry")
    {
        if (action == null) throw new ArgumentNullException(nameof(action));

        if (maxAttempts < 2)
            throw new ArgumentOutOfRangeException(nameof(maxAttempts),
                "maxAttempts counts the original attempt, so it must be at least 2 for the action to run");

        if (maxAttempts > 25)
            throw new ArgumentOutOfRangeException(nameof(maxAttempts),
                "Wolverine allows a maximum of 25 attempts");

        var source = new DoThenRetryContinuationSource(action, description);
        for (var i = 0; i < maxAttempts - 1; i++)
        {
            var slot = _rule.AddSlot(source);
            _slots.Add(slot);
        }

        return this;
    }

    public IAdditionalActions Discard()
    {
        var slot = _rule.AddSlot(DiscardEnvelopeSource.Instance);
        _slots.Add(slot);
        return this;
    }

    public IAdditionalActions IsolateBatchMembers()
    {
        return ContinueWith(new Runtime.Batching.ProbeIndividuallyContinuationSource());
    }

    public IAdditionalActions PauseSending(TimeSpan pauseTime)
    {
        var slot = _rule.AddSlot(new PauseSendingContinuation(pauseTime, holdsMessage: true));
        _slots.Add(slot);
        return this;
    }

    public IAdditionalActions ScheduleRetry(params TimeSpan[] delays)
    {
        if (delays.Length == 0)
        {
            throw new InvalidOperationException("You must specify at least one delay time");
        }
        
        if (delays.Length > 25)
            throw new ArgumentOutOfRangeException(nameof(delays),
                "Wolverine allows a maximum of 25 attempts, see the ScheduleRetryIndefinitely() option");

        for (var i = 0; i < delays.Length; i++)
        {
            var slot = _rule.AddSlot(new ScheduledRetryContinuation(delays[i]));
            _slots.Add(slot);
        }

        return this;
    }

    public IAdditionalActions ScheduleRetryIndefinitely(params TimeSpan[] delays)
    {
        if (delays.Length == 0)
        {
            throw new InvalidOperationException("You must specify at least one delay time");
        }

        for (var i = 0; i < delays.Length; i++)
        {
            var slot = _rule.AddSlot(new ScheduledRetryContinuation(delays[i]));
            _slots.Add(slot);
        }

        setInfiniteSource(new ScheduledRetryContinuation(delays.Last()));

        return this;
    }

    public IAdditionalActions RetryOnce()
    {
        var slot = _rule.AddSlot(RetryInlineContinuation.Instance);
        _slots.Add(slot);

        return this;
    }

    public IAdditionalActions RetryTimes(int attempts)
    {
        if (attempts <= 0)
        {
            throw new ArgumentOutOfRangeException(nameof(attempts));
        }
        
        if (attempts > 25)
            throw new ArgumentOutOfRangeException(nameof(attempts),
                "Wolverine allows a maximum of 25 attempts, maybe see one of the indefinite requeue or reschedule policies");

        for (var i = 0; i < attempts; i++)
        {
            var slot = _rule.AddSlot(RetryInlineContinuation.Instance);
            _slots.Add(slot);
        }

        return this;
    }

    public IAdditionalActions RetryWithCooldown(params TimeSpan[] delays)
    {
        if (delays.Length == 0)
        {
            throw new InvalidOperationException("You must specify at least one delay time");
        }

        if (delays.Length > 25)
            throw new ArgumentOutOfRangeException(nameof(delays),
                "Wolverine allows a maximum of 25 attempts, maybe see one of the indefinite requeue or reschedule policies");


        for (var i = 0; i < delays.Length; i++)
        {
            var slot = _rule.AddSlot(new RetryInlineContinuation(delays[i]));
            _slots.Add(slot);
        }

        return this;
    }

    public IAdditionalActions WithFullJitter()
        => ApplyJitterStrategy(new FullJitter());

    public IAdditionalActions WithBoundedJitter(double percent)
        => ApplyJitterStrategy(new BoundedJitter(percent));

    public IAdditionalActions WithExponentialJitter()
        => ApplyJitterStrategy(new ExponentialJitter());

    private IAdditionalActions ApplyJitterStrategy(IJitterStrategy strategy)
    {
        if (_jitterApplied)
        {
            throw new InvalidOperationException(
                "A jitter strategy has already been applied to this error rule. " +
                "Only one of WithFullJitter / WithBoundedJitter / WithExponentialJitter is allowed per rule.");
        }

        var applied = false;

        foreach (var slot in _rule)
        {
            if (slot.ApplyJitter(strategy)) applied = true;
        }

        if (_rule.InfiniteSource is IJitterable infiniteJitterable
            && infiniteJitterable.TrySetJitter(strategy))
        {
            applied = true;
        }

        if (!applied)
        {
            throw new InvalidOperationException(
                "Jitter can only be applied after a delay-carrying policy such as " +
                "RetryWithCooldown, ScheduleRetry, ScheduleRetryIndefinitely, or PauseThenRequeue.");
        }

        _jitterApplied = true;
        return this;
    }
}

internal class UserDefinedContinuationSource : IContinuationSource
{
    private readonly Func<IWolverineRuntime, IEnvelopeLifecycle, Exception, ValueTask> _source;

    public UserDefinedContinuationSource(Func<IWolverineRuntime, IEnvelopeLifecycle, Exception, ValueTask> source,
        string description = "User supplied")
    {
        Description = description;
        _source = source;
    }

    public string Description { get; }
    public InvokeResult? InvokeUsage { get; set; }

    public IContinuation Build(Exception ex, Envelope envelope)
    {
        return new LambdaContinuation(_source, ex){InvokeUsage = InvokeUsage};
    }
}

internal class LambdaContinuation : IContinuation, IInlineContinuation
{
    private readonly Func<IWolverineRuntime, IEnvelopeLifecycle, Exception, ValueTask> _action;
    private readonly Exception _exception;

    public LambdaContinuation(Func<IWolverineRuntime, IEnvelopeLifecycle, Exception, ValueTask> action,
        Exception exception)
    {
        _action = action;
        _exception = exception;
    }

    public InvokeResult? InvokeUsage { get; set; }

    public ValueTask ExecuteAsync(IEnvelopeLifecycle lifecycle, IWolverineRuntime runtime, DateTimeOffset now,
        Activity? activity)
    {
        return _action(runtime, lifecycle, _exception);
    }

    public async ValueTask<InvokeResult> ExecuteInlineAsync(IEnvelopeLifecycle lifecycle, IWolverineRuntime runtime, DateTimeOffset now,
        Activity? activity, CancellationToken cancellation)
    {
        if (InvokeUsage == null)
        {
            ExceptionDispatchInfo.Throw(_exception);
            return InvokeResult.Stop;
        }

        await _action(runtime, lifecycle, _exception);
        
        return InvokeUsage.Value;
    }
}

public interface IFailureActions
{
    /// <summary>
    ///     Immediately move the message to the error queue when the exception
    ///     caught matches this criteria
    /// </summary>
    IAdditionalActions MoveToErrorQueue();

    /// <summary>
    ///     Requeue the message back to the incoming transport, with the message being
    ///     dead lettered when the maximum number of attempts is reached
    /// </summary>
    /// <param name="maxAttempts">The maximum number of attempts to process the message. The default is 3</param>
    IAdditionalActions Requeue(int maxAttempts = 3);

    /// <summary>
    /// Requeue the message back to the incoming transport no matter how many times
    /// the message has failed. Use with caution obviously!!!!!
    /// </summary>
    /// <returns></returns>
    IAdditionalActions RequeueIndefinitely();

    /// <summary>
    ///     Discard the message without any further attempt to process the message
    /// </summary>
    IAdditionalActions Discard();

    /// <summary>
    ///     For a batched message handler, isolate the failing member(s): re-run each member of the batch
    ///     as its own size-1 batch so only the message that actually causes this exception is
    ///     dead-lettered, while the healthy members succeed. No effect on non-batched messages. GH-3289.
    /// </summary>
    IAdditionalActions IsolateBatchMembers();


    /// <summary>
    ///     Schedule the message for additional attempts with a delay. Use this
    ///     method to effect an "exponential backoff" policy
    /// </summary>
    /// <param name="delays"></param>
    /// <exception cref="InvalidOperationException"></exception>
    IAdditionalActions ScheduleRetry(params TimeSpan[] delays);
    
    /// <summary>
    ///     Schedule the message for additional attempts with a scheduled delay. The last delay will be used indefinitively.
    ///     Use this method to effect an indefinite "exponential backoff" policy where the message is removed from the queue
    /// so other messages can proceed
    /// </summary>
    /// <param name="delays"></param>
    /// <exception cref="InvalidOperationException"></exception>
    IAdditionalActions ScheduleRetryIndefinitely(params TimeSpan[] delays);

    /// <summary>
    ///     Retry the message processing inline one time
    /// </summary>
    /// <param name="maxAttempts"></param>
    IAdditionalActions RetryOnce();

    /// <summary>
    ///     Retry the message the given number attempts without any delay
    ///     or moving the message back to the original queue
    /// </summary>
    /// <param name="attempts">The number of immediate retries allowed</param>
    IAdditionalActions RetryTimes(int attempts);

    /// <summary>
    ///     Retry message failures a define number of times with user-specified cooldown times
    ///     between events. This allows for "exponential backoff" strategies
    /// </summary>
    /// <param name="delays"></param>
    /// <param name="maxAttempts"></param>
    IAdditionalActions RetryWithCooldown(params TimeSpan[] delays);

    /// <summary>
    /// Pause the current thread for a set amount of time, then requeue the message.
    /// This was created specifically to create retries without incurring concurrency
    /// issues from subsequent messages being processed simultaneously
    /// </summary>
    /// <param name="delay"></param>
    /// <returns></returns>
    IAdditionalActions PauseThenRequeue(TimeSpan delay);
    
    /// <summary>
    ///     Take out an additional, user-defined action upon message failures
    /// </summary>
    /// <param name="source"></param>
    /// <param name="description">Diagnostic description of the failure action</param>
    /// <param name="invokeUsage">If specified, this error action will be executed for inline message execution through IMessageBus.InvokeAsync()</param>
    /// <returns></returns>
    IAdditionalActions CustomAction(Func<IWolverineRuntime, IEnvelopeLifecycle, Exception, ValueTask> action,
        string description, InvokeResult? invokeUsage = null);

    /// <summary>
    ///     Execute a user-defined action for every attempt until the custom action decides to stop.
    ///     This allows the custom action to handle its own retry logic and termination conditions.
    /// </summary>
    /// <param name="source"></param>
    /// <param name="description">Diagnostic description of the failure action</param>
    /// <param name="invokeUsage">If specified, this error action will be executed for inline message execution through IMessageBus.InvokeAsync()</param>
    /// <returns></returns>
    /// <summary>
    /// Handle matching failures with a custom <see cref="IContinuationSource"/>, applied on every attempt.
    /// The plug-in point for custom or transport-specific continuations in the error-handling DSL.
    /// </summary>
    IAdditionalActions ContinueWith(IContinuationSource source);

    IAdditionalActions CustomActionIndefinitely(Func<IWolverineRuntime, IEnvelopeLifecycle, Exception, ValueTask> action,
        string description, InvokeResult? invokeUsage = null);

    /// <summary>
    ///     Run a recovery action, then retry the message immediately. This works the same way for messages
    ///     received from a queue or a local endpoint and for inline execution through
    ///     <c>IMessageBus.InvokeAsync()</c>. Once <paramref name="maxAttempts" /> is reached, the message
    ///     is handled the same way as when <see cref="RetryTimes" /> runs out of attempts: it is moved to the
    ///     dead letter queue when it came from a queue, and the exception is thrown to the caller of
    ///     <c>InvokeAsync()</c> -- unless another policy follows with <c>Then</c>
    /// </summary>
    /// <param name="action">The recovery work to do before the message is retried</param>
    /// <param name="maxAttempts">
    ///     The maximum number of attempts to process the message, counting the original attempt. As with
    ///     <see cref="Requeue" />, this policy accounts for <c>maxAttempts - 1</c> retries. The default is 3
    /// </param>
    /// <param name="description">Diagnostic description of the failure action</param>
    /// <returns></returns>
    IAdditionalActions DoThenRetry(Func<IWolverineRuntime, IEnvelopeLifecycle, Exception, ValueTask> action,
        int maxAttempts = 3, string description = "Do then retry");

    /// <summary>
    /// Pause the sending agent for the specified duration, then automatically resume.
    /// Only applicable when used with sending failure policies.
    /// </summary>
    /// <param name="pauseTime">How long to pause sending before automatically resuming</param>
    IAdditionalActions PauseSending(TimeSpan pauseTime);
}

public class PolicyExpression : IFailureActions
{
    private readonly FailureRuleCollection _parent;

    private IExceptionMatch _match;

    internal PolicyExpression(FailureRuleCollection parent, IExceptionMatch match)
    {
        _parent = parent;
        _match = match;
    }

    public IAdditionalActions CustomAction(Func<IWolverineRuntime, IEnvelopeLifecycle, Exception, ValueTask> action, string description, InvokeResult? invokeUsage = null)
    {
        return new FailureActions(_match, _parent).CustomAction(action, description, invokeUsage);
    }

    public IAdditionalActions CustomActionIndefinitely(Func<IWolverineRuntime, IEnvelopeLifecycle, Exception, ValueTask> action, string description, InvokeResult? invokeUsage = null)
    {
        return new FailureActions(_match, _parent).CustomActionIndefinitely(action, description, invokeUsage);
    }

    /// <summary>
    /// Handle matching failures with a custom <see cref="IContinuationSource"/>, applied on every attempt.
    /// This is the extension point for plugging your own (or a transport-specific) continuation into the
    /// error-handling DSL, e.g. <c>OnException&lt;T&gt;().ContinueWith(mySource)</c>.
    /// </summary>
    public IAdditionalActions ContinueWith(IContinuationSource source)
    {
        return new FailureActions(_match, _parent).ContinueWith(source);
    }

    /// <summary>
    ///     Run a recovery action, then retry the message immediately, both for messages received from a
    ///     queue and for inline execution through <c>IMessageBus.InvokeAsync()</c>. Once
    ///     <paramref name="maxAttempts" /> is reached, the message is dead lettered (queued) or the
    ///     exception is thrown to the caller (inline), the same as <see cref="RetryTimes" />
    /// </summary>
    /// <param name="action">The recovery work to do before the message is retried</param>
    /// <param name="maxAttempts">The maximum number of attempts to process the message, counting the original attempt. The default is 3</param>
    /// <param name="description">Diagnostic description of the failure action</param>
    public IAdditionalActions DoThenRetry(Func<IWolverineRuntime, IEnvelopeLifecycle, Exception, ValueTask> action,
        int maxAttempts = 3, string description = "Do then retry")
    {
        return new FailureActions(_match, _parent).DoThenRetry(action, maxAttempts, description);
    }

    /// <summary>
    ///     Immediately move the message to the error queue when the exception
    ///     caught matches this criteria
    /// </summary>
    public IAdditionalActions MoveToErrorQueue()
    {
        return new FailureActions(_match, _parent).MoveToErrorQueue();
    }

    /// <summary>
    ///     Requeue the message back to the incoming transport, with the message being
    ///     dead lettered when the maximum number of attempts is reached
    /// </summary>
    /// <param name="maxAttempts">The maximum number of attempts to process the message. The default is 3</param>
    public IAdditionalActions Requeue(int maxAttempts = 3)
    {
        return new FailureActions(_match, _parent).Requeue(maxAttempts);
    }

    public IAdditionalActions RequeueIndefinitely()
    {
        return new FailureActions(_match, _parent).RequeueIndefinitely();
    }

    /// <summary>
    ///     Discard the message without any further attempt to process the message
    /// </summary>
    public IAdditionalActions Discard()
    {
        return new FailureActions(_match, _parent).Discard();
    }

    /// <summary>
    ///     For a batched message handler, isolate the failing member(s): re-run each member of the batch
    ///     as its own size-1 batch so only the message that actually causes this exception is
    ///     dead-lettered, while the healthy members succeed. Composes with the retry verbs on other
    ///     exception types (e.g. RetryWithCooldown for transient errors). No effect on non-batched
    ///     messages. See GH-3289.
    /// </summary>
    public IAdditionalActions IsolateBatchMembers()
    {
        return new FailureActions(_match, _parent).IsolateBatchMembers();
    }

    /// <summary>
    /// Pause the sending agent for the specified duration, then automatically resume.
    /// Only applicable when used with sending failure policies.
    /// </summary>
    public IAdditionalActions PauseSending(TimeSpan pauseTime)
    {
        return new FailureActions(_match, _parent).PauseSending(pauseTime);
    }

    /// <summary>
    ///     Schedule the message for additional attempts with a delay. Use this
    ///     method to effect an "exponential backoff" policy
    /// </summary>
    /// <param name="delays"></param>
    /// <exception cref="InvalidOperationException"></exception>
    public IAdditionalActions ScheduleRetry(params TimeSpan[] delays)
    {
        return new FailureActions(_match, _parent).ScheduleRetry(delays);
    }

    public IAdditionalActions ScheduleRetryIndefinitely(params TimeSpan[] delays)
    {
        return new FailureActions(_match, _parent).ScheduleRetryIndefinitely(delays);
    }

    /// <summary>
    ///     Retry the current message exactly one additional time
    /// </summary>
    /// <returns></returns>
    public IAdditionalActions RetryOnce()
    {
        return new FailureActions(_match, _parent).RetryOnce();
    }

    /// <summary>
    ///     Retry the current message up to this number of additional times
    /// </summary>
    /// <param name="attempts"></param>
    /// <returns></returns>
    public IAdditionalActions RetryTimes(int attempts)
    {
        return new FailureActions(_match, _parent).RetryTimes(attempts);
    }

    /// <summary>
    ///     Retry message failures a define number of times with user-specified cooldown times
    ///     between events. This allows for "exponential backoff" strategies
    /// </summary>
    /// <param name="delays"></param>
    /// <param name="maxAttempts"></param>
    public IAdditionalActions RetryWithCooldown(params TimeSpan[] delays)
    {
        return new FailureActions(_match, _parent).RetryWithCooldown(delays);
    }

    /// <summary>
    /// Pause the current thread to slow down processing, then requeue this message
    /// </summary>
    /// <param name="delay"></param>
    /// <returns></returns>
    public IAdditionalActions PauseThenRequeue(TimeSpan delay)
    {
        return new FailureActions(_match, _parent).PauseThenRequeue(delay);
    }

    /// <summary>
    ///     Specifies that the exception message must contain this fragment. The check is case insensitive.
    /// </summary>
    /// <param name="text"></param>
    /// <returns></returns>
    public PolicyExpression AndMessageContains(string text)
    {
        _match = _match.And(new MessageContains(text));
        return this;
    }

    /// <summary>
    ///     Specifies an additional type of exception that this policy can handle.
    /// </summary>
    /// <typeparam name="TException">The type of the exception to handle.</typeparam>
    /// <returns>The PolicyBuilder instance.</returns>
    public PolicyExpression Or<TException>() where TException : Exception
    {
        _match = _match.Or(new TypeMatch<TException>());

        return this;
    }

    /// <summary>
    ///     Specifies an additional type of exception that this policy can handle with additional filters on this exception
    ///     type.
    /// </summary>
    /// <param name="exceptionPredicate">The exception predicate to filter the type of exception this policy can handle.</param>
    /// <param name="description">Optional description of the filter for diagnostic purposes</param>
    /// <returns>The PolicyBuilder instance.</returns>
    public PolicyExpression Or(Func<Exception, bool> exceptionPredicate, string description = "User supplied filter")
    {
        _match = _match.Or(new UserSupplied(exceptionPredicate, description));
        return this;
    }

    /// <summary>
    ///     Specifies an additional type of exception that this policy can handle with additional filters on this exception
    ///     type.
    /// </summary>
    /// <typeparam name="TException">The type of the exception.</typeparam>
    /// <param name="exceptionPredicate">The exception predicate to filter the type of exception this policy can handle.</param>
    /// <param name="description">Optional description of the filter for diagnostic purposes</param>
    /// <returns>The PolicyBuilder instance.</returns>
    public PolicyExpression Or<TException>(Func<TException, bool> exceptionPredicate,
        string description = "User supplied filter")
        where TException : Exception
    {
        _match = _match.Or(new UserSupplied<TException>(exceptionPredicate, description));
        return this;
    }

    /// <summary>
    ///     Specifies an additional type of exception that this policy can handle if found as an InnerException of a regular
    ///     <see cref="Exception" />, or at any level of nesting within an <see cref="AggregateException" />.
    /// </summary>
    /// <typeparam name="TException">The type of the exception to handle.</typeparam>
    /// <returns>The PolicyBuilder instance, for fluent chaining.</returns>
    public PolicyExpression OrInner<TException>() where TException : Exception
    {
        _match = _match.Or(new InnerMatch(new TypeMatch<TException>()));
        return this;
    }

    /// <summary>
    ///     Specifies an additional type of exception that this policy can handle, with additional filters on this exception
    ///     type, if
    ///     found as an InnerException of a regular <see cref="Exception" />, or at any level of nesting within an
    ///     <see cref="AggregateException" />.
    /// </summary>
    /// <typeparam name="TException">The type of the exception to handle.</typeparam>
    /// <param name="description">Optional description of the filter for diagnostic purposes</param>
    /// <returns>The PolicyBuilder instance, for fluent chaining.</returns>
    public PolicyExpression OrInner<TException>(Func<TException, bool> exceptionPredicate,
        string description = "User supplied filter")
        where TException : Exception
    {
        _match = _match.Or(new InnerMatch(new UserSupplied<TException>(exceptionPredicate, description)));
        return this;
    }
}
