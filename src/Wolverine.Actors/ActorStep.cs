using JasperFx.CodeGeneration;
using JasperFx.CodeGeneration.Frames;
using JasperFx.CodeGeneration.Model;
using JasperFx.Core.Reflection;
using Microsoft.Extensions.DependencyInjection;
using Wolverine.Persistence.Sagas;
using Wolverine.Runtime;
using Wolverine.Runtime.Handlers;

namespace Wolverine.Actors;

/// <summary>
///     GH-6259. Register any number of these in the container to be told about actors' long-running steps. Progress is
///     throttled; the start and the end of a step are always reported. GH-7094: an observer is told the reports of one
///     step one after another, in the order the step made them, and neither the step nor another observer waits for it.
///     An observer that falls behind hears the latest progress in place of what it missed. Nothing orders the reports of
///     different steps, which includes the runs of one message: <see cref="ActorProgress.Attempt" />,
///     <see cref="ActorProgress.StartedAt" /> and <see cref="ActorProgress.NodeNumber" /> tell those apart
/// </summary>
public interface IActorProgressObserver
{
    /// <summary>
    ///     Called again for the same step only once the task it returned has completed. One that throws is logged, and the
    ///     later reports still arrive
    /// </summary>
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

    // GH-7094. The reports on their way to the application's observers, in order. Null when it has none
    private readonly ActorProgressQueue? _reports;
    private readonly ActorRuntime? _actors;
    private readonly CancellationTokenSource _cancellation;
    private readonly CancellationToken _runtimeCancellation;
    private readonly Dictionary<string, long> _counters = new();
    private readonly object _locker = new();
    private readonly TimeProvider _clock;
    private ActorProgress _progress;

    // GH-6821. A monotonic timestamp, not the application clock: the throttle paces reports to observers in real time,
    // against the real timer that flushes a dropped report
    private long? _lastPublished;

    internal static readonly TimeSpan Throttle = TimeSpan.FromMilliseconds(500);

    internal ActorStep(string actorUri, ActorActivation? activation, Envelope? envelope, IWolverineRuntime runtime,
        CancellationToken runtimeCancellation, CancellationToken executionCancellation = default)
    {
        _activation = activation;
        _clock = runtime.DurabilitySettings.Clock;
        _actors = (runtime as WolverineRuntime)?.Actors as ActorRuntime;

        var observers = runtime.Services.GetServices<IActorProgressObserver>().ToArray();
        if (observers.Length != 0) _reports = new ActorProgressQueue(actorUri, observers, runtime.Logger);

        // GH-6452. The step is not bound by the message's execution timeout. Its token is cancelled by Cancel()
        // (IActorRegistry.CancelStepAsync), by Interrupt() (this node giving the actor's slot up), by the application
        // stopping (runtimeCancellation), and by the handler's own token only when the handler carries an explicit
        // timeout, which is the only thing besides the application stopping that cancels that token
        _runtimeCancellation = runtimeCancellation;
        _cancellation = executionCancellation.CanBeCanceled
            ? CancellationTokenSource.CreateLinkedTokenSource(runtimeCancellation, executionCancellation)
            : CancellationTokenSource.CreateLinkedTokenSource(runtimeCancellation);

        var now = _clock.GetUtcNow();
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

        lock (_locker)
        {
            _progress = _progress with { ExpectedProgressWithin = window };
            if (_activation != null) _activation.Progress = _progress;
        }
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
        // GH-7094. Published under the lock the report was made under, so reports made on different threads are published
        // in the order they were made. Publishing only queues: no observer runs in here
        lock (_locker)
        {
            _progress = change(_progress) with
            {
                LastProgressAt = _clock.GetUtcNow(),
                Transition = ActorProgressTransition.Progressed
            };

            if (_activation != null) _activation.Progress = _progress;
            publish(_progress, false);
        }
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

            if (_activation != null) _activation.Progress = progress;
            publish(progress, true);
        }

        // GH-7094. The step is over and its message goes on. What its observers have yet to hear follows on its own
        if (_reports != null) _actors?.ProgressDeliveries.StepEnded(_reports);

        // GH-6343
        if (ActorIdentity.AliasOf(progress.ActorUri) is { } alias) _actors?.Metrics.StepEnded(alias, progress.Transition);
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
        if (_reports == null) return;

        var now = TimeProvider.System.GetTimestamp();
        lock (_locker)
        {
            if (_ended && !always) return;

            var sinceLast = _lastPublished is { } last ? TimeProvider.System.GetElapsedTime(last, now) : TimeSpan.MaxValue;
            if (!always && sinceLast < Throttle)
            {
                // Arm the one-shot trailing flush if this is the first report dropped in this window
                var arm = _pending == null;
                _pending = progress;
                if (arm)
                {
                    var due = Throttle - sinceLast;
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

            // GH-7094. Queued in here, so a report and the flush of an earlier one cannot trade places
            _reports.Enqueue(progress);
        }
    }

    private void flushPending()
    {
        lock (_locker)
        {
            var progress = _pending;
            _pending = null;
            if (progress == null || _ended) return;

            _lastPublished = TimeProvider.System.GetTimestamp();
            _reports?.Enqueue(progress);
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
