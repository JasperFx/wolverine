using JasperFx.CodeGeneration;
using JasperFx.CodeGeneration.Frames;
using JasperFx.CodeGeneration.Model;
using JasperFx.Core.Reflection;
using Microsoft.Extensions.DependencyInjection;
using Microsoft.Extensions.Logging;
using Wolverine.Persistence.Sagas;
using Wolverine.Runtime;
using Wolverine.Runtime.Handlers;

namespace Wolverine.Actors;

/// <summary>
///     GH-6259. What an actor is doing in a long-running step, as one serializable snapshot: the progress contract a
///     console such as CritterWatch reads
/// </summary>
public sealed record ActorProgress
{
    public required string ActorUri { get; init; }

    /// <summary>The message type of the step</summary>
    public string? MessageType { get; init; }

    /// <summary>How much has been processed, X of <see cref="Total" /></summary>
    public long Processed { get; init; }

    /// <summary>How much there is to process over the whole run, when known</summary>
    public long? Total { get; init; }

    public long Skipped { get; init; }
    public long Failed { get; init; }

    /// <summary>A name for where the step is, such as a file or a page</summary>
    public string? Step { get; init; }

    public string? Message { get; init; }

    /// <summary>Named counters, separate from the actor's own state</summary>
    public IReadOnlyDictionary<string, long> Counters { get; init; } = new Dictionary<string, long>();

    /// <summary>When progress was last reported, as opposed to when the actor last wrote anything</summary>
    public DateTimeOffset LastProgressAt { get; init; }

    public DateTimeOffset StartedAt { get; init; }

    /// <summary>The attempt of the message running the step, so a late report from an earlier attempt can be dropped</summary>
    public int Attempt { get; init; }

    /// <summary>The node running the step</summary>
    public int NodeNumber { get; init; }

    public ActorProgressTransition Transition { get; init; }

    /// <summary>The failure of a step that failed</summary>
    public string? ExceptionType { get; init; }

    public string? ExceptionMessage { get; init; }

    /// <summary>
    ///     GH-6338. How long the step may go without reporting progress before a reader should suspect it is stuck, as
    ///     the step declared with <see cref="ActorStep.ExpectProgressWithin" /> or its actor type's default. Null when
    ///     nothing was declared, and a reader falls back to a default of its own
    /// </summary>
    public TimeSpan? ExpectedProgressWithin { get; init; }
}

/// <summary>
///     GH-6259. What happened to a long-running step
/// </summary>
public enum ActorProgressTransition
{
    Started,
    Progressed,
    Completed,
    Failed,

    /// <summary>Cancelled from outside with <see cref="IActorRegistry.CancelStepAsync" />: the step is over</summary>
    Cancelled,

    /// <summary>
    ///     GH-6334. Ended because its token was cancelled by something other than
    ///     <see cref="IActorRegistry.CancelStepAsync" />: the application stopping, or this node giving the actor's slot
    ///     up while the step was still running. GH-6454: the actor runtime never completes an interrupted step's message,
    ///     whether its handler threw or returned quietly, and nothing the message did is committed. The message runs again
    ///     on the slot's next owner without counting an attempt, and the step resumes from its own checkpoints. GH-6452:
    ///     never the execution timeout; a step that runs past an explicit <c>[MessageTimeout]</c> on its handler ends
    ///     <see cref="Failed" /> with a <see cref="TimeoutException" />
    /// </summary>
    Interrupted
}

/// <summary>
///     GH-6259. Register any number of these in the container to be told about actors' long-running steps. Progress is
///     throttled; the start and the end of a step are always reported
/// </summary>
public interface IActorProgressObserver
{
    ValueTask OnProgressAsync(ActorProgress progress);
}

/// <summary>
///     GH-6259. Take this as a parameter of an actor's handler to run a long-running step: one handler call that runs
///     for a long time with checkpoints of its own, such as an import or a backfill that runs to completion. Its
///     <see cref="Cancellation" /> is cancelled from outside the mailbox by
///     <see cref="IActorRegistry.CancelStepAsync" /> (a stop message would queue behind the step it is trying to
///     stop), and <see cref="Report" /> publishes progress while the step runs. A crash in the middle reruns the
///     message, and the step resumes from its own checkpoints.
/// </summary>
public sealed class ActorStep
{
    private readonly ActorActivation? _activation;
    private readonly IReadOnlyList<IActorProgressObserver> _observers;
    private readonly ILogger _logger;
    private readonly ActorMetrics? _metrics;
    private readonly CancellationTokenSource _cancellation;
    private readonly CancellationToken _runtimeCancellation;
    private readonly Dictionary<string, long> _counters = new();
    private readonly object _locker = new();
    private ActorProgress _progress;
    private DateTimeOffset _lastPublished = DateTimeOffset.MinValue;

    internal static readonly TimeSpan Throttle = TimeSpan.FromMilliseconds(500);

    internal ActorStep(string actorUri, ActorActivation? activation, Envelope? envelope, IWolverineRuntime runtime,
        CancellationToken runtimeCancellation, CancellationToken executionCancellation = default)
    {
        _activation = activation;
        _observers = runtime.Services.GetServices<IActorProgressObserver>().ToArray();
        _logger = runtime.Logger;
        _metrics = (runtime as WolverineRuntime)?.Actors is ActorRuntime actors ? actors.Metrics : null;

        // GH-6452. The step is not bound by the message's execution timeout. Its token is cancelled by Cancel()
        // (IActorRegistry.CancelStepAsync), by Interrupt() (this node giving the actor's slot up), by the application
        // stopping (runtimeCancellation), and by the handler's own token only when the handler carries an explicit
        // timeout, which is the only thing besides the application stopping that cancels that token
        _runtimeCancellation = runtimeCancellation;
        _cancellation = executionCancellation.CanBeCanceled
            ? CancellationTokenSource.CreateLinkedTokenSource(runtimeCancellation, executionCancellation)
            : CancellationTokenSource.CreateLinkedTokenSource(runtimeCancellation);

        var now = DateTimeOffset.UtcNow;
        _progress = new ActorProgress
        {
            ActorUri = actorUri,
            MessageType = envelope?.MessageType,
            Attempt = envelope?.Attempts ?? 0,
            NodeNumber = runtime.Options.Durability.AssignedNodeNumber,
            StartedAt = now,
            LastProgressAt = now,
            Transition = ActorProgressTransition.Started,

            // GH-6338. The actor type's default, if it has one, until the step declares its own
            ExpectedProgressWithin = defaultExpectationFor(runtime, actorUri)
        };

        if (activation != null) activation.Progress = _progress;
        publish(_progress, true);
    }

    private static TimeSpan? defaultExpectationFor(IWolverineRuntime runtime, string actorUri)
    {
        if (runtime is not WolverineRuntime { Actors: ActorRuntime actors }) return null;
        return actors.TryResolve(actorUri, out var type, out _, out _) ? type.ExpectProgressWithin : null;
    }

    /// <summary>
    ///     GH-6338. Declare how long this step may go without reporting progress before a reader, such as a console,
    ///     should suspect it is stuck. Carried on every <see cref="ActorProgress" /> the step reports from now on as
    ///     <see cref="ActorProgress.ExpectedProgressWithin" />. Wolverine states the expectation; readers apply it
    /// </summary>
    public void ExpectProgressWithin(TimeSpan window)
    {
        if (window <= TimeSpan.Zero)
        {
            throw new ArgumentOutOfRangeException(nameof(window), "The window must be positive");
        }

        ActorProgress progress;
        lock (_locker)
        {
            _progress = _progress with { ExpectedProgressWithin = window };
            progress = _progress;
        }

        if (_activation != null) _activation.Progress = progress;
    }

    /// <summary>
    ///     Cancelled when the step is cancelled from outside with <see cref="IActorRegistry.CancelStepAsync" />, when the
    ///     application stops, when this node gives the actor's slot up while the step runs, or when the handler runs past
    ///     an explicit <c>[MessageTimeout]</c>. GH-6452: not by <see cref="WolverineOptions.DefaultExecutionTimeout" />,
    ///     which does not apply to a long-running step
    /// </summary>
    public CancellationToken Cancellation => _cancellation.Token;

    public bool IsCancellationRequested => _cancellation.IsCancellationRequested;

    /// <summary>The latest progress of this step</summary>
    public ActorProgress Progress
    {
        get
        {
            lock (_locker) return _progress;
        }
    }

    /// <summary>
    ///     Report progress: <paramref name="processed" /> of <paramref name="total" />, where the step is and a message
    /// </summary>
    public void Report(long processed, long? total = null, string? step = null, string? message = null)
    {
        update(p => p with
        {
            Processed = processed,
            Total = total ?? p.Total,
            Step = step ?? p.Step,
            Message = message ?? p.Message
        });
    }

    /// <summary>Count something skipped</summary>
    public void Skip(long count = 1) => update(p => p with { Skipped = p.Skipped + count });

    /// <summary>Count something that failed without failing the step</summary>
    public void Fail(long count = 1) => update(p => p with { Failed = p.Failed + count });

    /// <summary>Add to a named counter</summary>
    public void Count(string counter, long by = 1)
    {
        update(p =>
        {
            _counters[counter] = _counters.GetValueOrDefault(counter) + by;
            return p with { Counters = new Dictionary<string, long>(_counters) };
        });
    }

    private void update(Func<ActorProgress, ActorProgress> change)
    {
        ActorProgress progress;
        lock (_locker)
        {
            _progress = change(_progress) with
            {
                LastProgressAt = DateTimeOffset.UtcNow,
                Transition = ActorProgressTransition.Progressed
            };
            progress = _progress;
        }

        if (_activation != null) _activation.Progress = progress;
        publish(progress, false);
    }

    // GH-6334. Set only by Cancel(), so End() can tell an operator's cancellation from a shutdown or a handover
    private volatile bool _cancelledFromOutside;

    // GH-6452. Set only by Interrupt(), so End() can tell a handover from the handler's own timeout
    private volatile bool _interrupted;

    internal void Cancel()
    {
        _cancelledFromOutside = true;
        cancel();
    }

    /// <summary>
    ///     GH-6452. This node is giving the actor's slot up while the step still runs: stop it, and report it as
    ///     <see cref="ActorProgressTransition.Interrupted" />
    /// </summary>
    internal void Interrupt()
    {
        _interrupted = true;
        cancel();
    }

    // GH-6454. Whether the message running the step is held for the slot's next owner, decided once: just before the
    // actor's transaction commits, or when the message ends without reaching that point
    private bool _decided;
    private bool _held;

    // Interrupted rather than cancelled from outside or timed out: the application stopping, or a handover
    private bool wasInterrupted() =>
        !_cancelledFromOutside && _cancellation.IsCancellationRequested &&
        (_interrupted || _runtimeCancellation.IsCancellationRequested);

    /// <summary>
    ///     GH-6454. Whether the message running this step must be left for the slot's next owner instead of completed,
    ///     however its handler returned, because the step was interrupted. Decided the first time it is asked, so a step
    ///     that got past the commit is never held afterwards
    /// </summary>
    internal bool HoldsMessage()
    {
        lock (_locker)
        {
            if (!_decided)
            {
                _decided = true;
                _held = wasInterrupted();
            }

            return _held;
        }
    }

    // GH-6470. Cancelled by the explicit execution timeout on its handler: the only cancellation left once an operator's
    // CancelStepAsync(), a handover and the application stopping are ruled out
    private bool wasTimedOut() =>
        !_cancelledFromOutside && _cancellation.IsCancellationRequested && !_interrupted &&
        !_runtimeCancellation.IsCancellationRequested;

    internal const string TimedOutMessage =
        "The long-running step ran past the execution timeout set on its handler, and was cancelled";

    /// <summary>
    ///     Called just before the actor's transaction commits, so nothing the message did is committed (the inbox row's
    ///     mark included) when the step did not finish. GH-6454: an interrupted step throws here, and the runtime hands the
    ///     message to the slot's next owner without counting an attempt. GH-6470: a step that ran past the explicit
    ///     timeout on its handler throws a <see cref="TimeoutException" />, so the message goes through the error policies
    ///     however the handler returned. A step cancelled with <see cref="IActorRegistry.CancelStepAsync" /> commits
    /// </summary>
    internal void CheckBeforeCommit()
    {
        if (HoldsMessage())
        {
            throw new ActorStepInterruptedException(_progress.ActorUri);
        }

        if (wasTimedOut())
        {
            throw new TimeoutException(TimedOutMessage);
        }
    }

    private void cancel()
    {
        try
        {
            _cancellation.Cancel();
        }
        catch (ObjectDisposedException)
        {
            // The step already ended
        }
    }

    /// <summary>
    ///     The message running the step finished
    /// </summary>
    internal void End(bool succeeded, Exception? failure)
    {
        ActorProgress progress;
        lock (_locker)
        {
            // A cancelled step is reported as cancelled whether the handler gave up quietly or threw. GH-6334: only
            // IActorRegistry.CancelStepAsync() cancels it; the application stopping or a handover interrupted it.
            // GH-6452: anything else that cancelled its token is the handler's explicit execution timeout, after which
            // nothing takes the step over, so it failed rather than being interrupted
            var timedOut = false;
            ActorProgressTransition transition;
            if (_cancelledFromOutside)
            {
                transition = ActorProgressTransition.Cancelled;
            }
            else if (_cancellation.IsCancellationRequested)
            {
                timedOut = !_interrupted && !_runtimeCancellation.IsCancellationRequested;

                // GH-6454. Interrupted only after its message got past the commit, which then completed it
                var completedFirst = succeeded && _decided && !_held;
                transition = timedOut ? ActorProgressTransition.Failed :
                    completedFirst ? ActorProgressTransition.Completed : ActorProgressTransition.Interrupted;
            }
            else
            {
                transition = succeeded ? ActorProgressTransition.Completed : ActorProgressTransition.Failed;
            }

            if (timedOut && failure is null or OperationCanceledException)
            {
                failure = new TimeoutException(TimedOutMessage);
            }

            _progress = _progress with
            {
                Transition = transition,
                ExceptionType = failure?.GetType().FullNameInCode(),
                ExceptionMessage = failure?.Message
            };
            progress = _progress;

            // GH-6335. The end is always published, so a report still waiting for its window is dropped
            _ended = true;
            _pending = null;
            _flush?.Change(Timeout.Infinite, Timeout.Infinite);
        }

        if (_activation != null) _activation.Progress = progress;
        publish(progress, true);

        // GH-6343
        if (ActorIdentity.AliasOf(progress.ActorUri) is { } alias) _metrics?.StepEnded(alias, progress.Transition);
        _cancellation.Dispose();

        lock (_locker)
        {
            _flush?.Dispose();
            _flush = null;
        }
    }

    // GH-6335. The latest report the throttle dropped, published once the window closes unless another report gets
    // there first
    private ActorProgress? _pending;
    private Timer? _flush;
    private bool _ended;

    private void publish(ActorProgress progress, bool always)
    {
        if (_observers.Count == 0) return;

        var now = DateTimeOffset.UtcNow;
        lock (_locker)
        {
            if (_ended && !always) return;

            if (!always && now - _lastPublished < Throttle)
            {
                // Arm the one-shot trailing flush if this is the first report dropped in this window
                var arm = _pending == null;
                _pending = progress;
                if (arm)
                {
                    var due = Throttle - (now - _lastPublished);
                    _flush ??= new Timer(static state => ((ActorStep)state!).flushPending(), this, Timeout.Infinite,
                        Timeout.Infinite);
                    _flush.Change(due < TimeSpan.FromMilliseconds(1) ? TimeSpan.FromMilliseconds(1) : due,
                        Timeout.InfiniteTimeSpan);
                }

                return;
            }

            _lastPublished = now;

            // This report supersedes anything still waiting for the window to close
            if (_pending != null)
            {
                _pending = null;
                _flush?.Change(Timeout.Infinite, Timeout.Infinite);
            }
        }

        notify(progress);
    }

    private void flushPending()
    {
        ActorProgress? progress;
        lock (_locker)
        {
            progress = _pending;
            _pending = null;
            if (progress == null || _ended) return;

            _lastPublished = DateTimeOffset.UtcNow;
        }

        notify(progress);
    }

    private void notify(ActorProgress progress)
    {
        foreach (var observer in _observers)
        {
            try
            {
                var task = observer.OnProgressAsync(progress);
                if (!task.IsCompleted) _ = observeAsync(task);
            }
            catch (Exception e)
            {
                _logger.LogError(e, "Actor progress observer {Observer} failed", observer.GetType().FullNameInCode());
            }
        }
    }

    private async Task observeAsync(ValueTask task)
    {
        try
        {
            await task.ConfigureAwait(false);
        }
        catch (Exception e)
        {
            _logger.LogError(e, "An actor progress observer failed");
        }
    }

    /// <summary>
    ///     GH-6452. Does a handler of this chain take an <see cref="ActorStep" />, and so run a long-running step?
    /// </summary>
    internal static bool IsRunBy(HandlerChain chain)
    {
        // GH-5331: a saga chain clears Handlers when it compiles, and keeps its saga calls sorted elsewhere
        var calls = chain is SagaChain saga ? saga.SagaHandlerCalls().Concat(chain.Handlers) : chain.Handlers;
        return calls.Any(call => call.Method.GetParameters().Any(p => p.ParameterType == typeof(ActorStep)));
    }

    /// <summary>
    ///     Called by generated code: the long-running step of the message being handled
    /// </summary>
    public static ActorStep For(MessageContext context, CancellationToken cancellation)
    {
        var activation = context.Envelope?.ActorActivation as ActorActivation;

        // GH-6452. The handler's token is the execution's, which only an explicit timeout on the handler or the
        // application stopping cancels; the step separates the two
        if (activation != null) return activation.BeginStep(context, cancellation);

        // Outside an actor's mailbox (InvokeAsync), a step only knows the application's cancellation
        return new ActorStep(context.Envelope?.ActorId ?? "", null, context.Envelope, context.Runtime, cancellation);
    }
}

/// <summary>
///     GH-6259. Makes <see cref="ActorStep" /> a parameter an actor handler can take
/// </summary>
internal class ActorStepVariableSource : IVariableSource
{
    public bool Matches(Type type) => type == typeof(ActorStep);

    public Variable Create(Type type) => new ActorStepFrame().Step;
}

internal class ActorStepFrame : SyncFrame
{
    private Variable? _context;
    private Variable? _cancellation;

    public ActorStepFrame()
    {
        Step = new Variable(typeof(ActorStep), "actorStep", this);
    }

    public Variable Step { get; }

    public override IEnumerable<Variable> FindVariables(IMethodVariables chain)
    {
        _context = chain.FindVariable(typeof(MessageContext));
        yield return _context;

        _cancellation = chain.FindVariable(typeof(CancellationToken));
        yield return _cancellation;
    }

    public override void GenerateCode(GeneratedMethod method, ISourceWriter writer)
    {
        writer.WriteLine(
            $"var {Step.Usage} = {typeof(ActorStep).FullNameInCode()}.{nameof(ActorStep.For)}({_context!.Usage}, {_cancellation!.Usage});");
        Next?.GenerateCode(method, writer);
    }

    public override void GenerateFSharpCode(GeneratedMethod method, ISourceWriter writer)
    {
        writer.WriteLine(
            $"let {Step.FSharpUsage} = {typeof(ActorStep).FSharpName()}.{nameof(ActorStep.For)}({_context!.FSharpUsage}, {_cancellation!.FSharpUsage})");
        Next?.GenerateFSharpCode(method, writer);
    }
}

/// <summary>
///     GH-6454. Thrown just before an actor's transaction commits when the message's long-running step was interrupted
///     (the application stopping, or this node giving the actor's slot up), so nothing the message did is committed. The
///     actor runtime never puts it through the error policies: the message is handed to the slot's next owner
/// </summary>
internal sealed class ActorStepInterruptedException : Exception
{
    public ActorStepInterruptedException(string actorUri) : base(
        $"The long-running step of actor {actorUri} was interrupted, so its message is left for the actor slot's next owner")
    {
    }
}
