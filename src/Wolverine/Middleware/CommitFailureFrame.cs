using JasperFx;
using JasperFx.CodeGeneration;
using JasperFx.CodeGeneration.Frames;
using JasperFx.CodeGeneration.Model;
using JasperFx.Core.Reflection;
using Wolverine.Configuration;
using Wolverine.Persistence;
using Wolverine.Runtime;
using Wolverine.Runtime.Handlers;

namespace Wolverine.Middleware;

/// <summary>
///     GH-6551. How a kind of chain runs its <c>OnCommitFailed</c> methods
/// </summary>
public sealed class CommitFailureStyle
{
    /// <summary>
    ///     A message handler: the methods run on the final attempt only, what they return is cascaded, and the message
    ///     is then complete
    /// </summary>
    public static readonly CommitFailureStyle MessageHandler = new() { AnswersWithResponses = false };

    /// <summary>
    ///     True for an HTTP endpoint: a method that returns a response (an <c>IResult</c>, a <c>ProblemDetails</c>)
    ///     answers the request, and when none does, the commit's exception goes on to the endpoint's other exception
    ///     handling
    /// </summary>
    public bool AnswersWithResponses { get; init; }

    /// <summary>
    ///     A static <c>bool</c> method taking the exception, used as the catch clause's <c>when</c> filter. Null for none.
    /// </summary>
    public string? Filter { get; init; }

    /// <summary>
    ///     GH-7035. Builds the frames that run first in every catch clause, ahead of the <c>OnCommitFailed</c> methods:
    ///     an HTTP endpoint takes back there what its response type already set on the response before the commit, such
    ///     as the <c>Location</c> of a <c>CreationResponse</c>. Called once per clause. Null for none.
    /// </summary>
    public Func<IEnumerable<Frame>>? ResetResponse { get; init; }
}

/// <summary>
///     GH-6551. Wraps the frames that commit a chain's unit of work in a try/catch whose catch clauses run the chain's
///     <c>OnCommitFailed</c> methods. Everything the chain created before the commit is still in scope there.
/// </summary>
[FSharpEmit(Skip = true,
    Reason = "Renders C# catch clauses around the commit frames. An F# chain with OnCommitFailed methods is not supported yet.")]
public class CommitFailureFrame : Frame
{
    private readonly IChain _chain;
    private readonly Frame[] _commit;
    private readonly CommitFailureStyle _style;
    private readonly List<Clause> _clauses = [];
    private Variable? _context;

    private CommitFailureFrame(IChain chain, Frame[] commit, GenerationRules rules, CommitFailureStyle style) : base(true)
    {
        _chain = chain;
        _commit = commit;
        _style = style;

        var handlers = chain.CommitFailureHandlers;
        var exceptionTypes = handlers.Select(x => x.ExceptionType).Distinct()
            .OrderByDescending(TryCatchFinallyFrame.InheritanceDepth)
            .ToArray();

        foreach (var exceptionType in exceptionTypes)
        {
            _clauses.Add(new Clause(this, exceptionType, handlersFor(handlers, exceptionType), rules));
        }
    }

    /// <summary>The OnCommitFailed methods for one clause, in the order they run</summary>
    private static CommitFailureHandler[] handlersFor(IReadOnlyList<CommitFailureHandler> handlers, Type exceptionType)
    {
        // Within one type, only its most specific method for the exception runs, as an overload would. Across types,
        // every one that matches does: the handler or endpoint type's own first, then middleware in order
        return handlers
            .Where(x => x.ExceptionType.IsAssignableFrom(exceptionType))
            .GroupBy(x => (x.DeclaringType, x.FromMiddleware))
            .Select(group => group.OrderByDescending(x => TryCatchFinallyFrame.InheritanceDepth(x.ExceptionType)).First())
            .OrderBy(x => x.FromMiddleware)
            .ThenBy(x => handlers.ToList().IndexOf(x))
            .ToArray();
    }

    /// <summary>
    ///     The postprocessors with the run from the first to the last <see cref="ICommitFrame" /> wrapped in a
    ///     <see cref="CommitFailureFrame" />, when the chain has OnCommitFailed methods and commits anything at all
    /// </summary>
    public static IEnumerable<Frame> Wrap(IChain chain, IReadOnlyList<Frame> postprocessors, GenerationRules rules,
        CommitFailureStyle style)
    {
        var first = -1;
        var last = -1;
        for (var i = 0; i < postprocessors.Count; i++)
        {
            if (postprocessors[i] is not ICommitFrame) continue;
            if (first < 0) first = i;
            last = i;
        }

        if (chain.CommitFailureHandlers.Count == 0 || first < 0)
        {
            foreach (var frame in postprocessors) yield return frame;
            yield break;
        }

        for (var i = 0; i < first; i++) yield return postprocessors[i];

        yield return new CommitFailureFrame(chain, postprocessors.Skip(first).Take(last - first + 1).ToArray(), rules,
            style);

        for (var i = last + 1; i < postprocessors.Count; i++) yield return postprocessors[i];
    }

    /// <summary>
    ///     GH-6898. A saga or an actor commits inside the branches its chain generates (the saga is new, it exists, it
    ///     was retained), not from the postprocessors, so each place that saves and commits it is wrapped on its own.
    ///     <paramref name="commit" /> is the frames that save the saga and commit the unit of work, in order, whatever
    ///     the storage: where the save itself is the write (the lightweight database saga storage), a failed save is the
    ///     failed commit. The frames are returned as they are when the chain has no OnCommitFailed methods
    /// </summary>
    internal static Frame[] WrapSagaCommit(IChain chain, GenerationRules rules, params Frame[] commit)
    {
        if (chain.CommitFailureHandlers.Count == 0 || commit.Length == 0) return commit;

        return [new CommitFailureFrame(chain, commit, rules, CommitFailureStyle.MessageHandler)];
    }

    /// <summary>Is there anything for OnCommitFailed methods to wrap?</summary>
    public static bool Commits(IEnumerable<Frame> postprocessors) => postprocessors.OfType<ICommitFrame>().Any();

    public override IEnumerable<Variable> FindVariables(IMethodVariables chain)
    {
        var own = new HashSet<Variable>(_commit.SelectMany(x => x.Creates)
            .Concat(_clauses.SelectMany(x => x.Frames).SelectMany(x => x.Creates)));

        _context = chain.FindVariable(typeof(MessageContext));
        yield return _context;

        foreach (var frame in _commit)
        {
            foreach (var variable in frame.FindVariables(chain))
            {
                if (!own.Contains(variable)) yield return variable;
            }
        }

        foreach (var clause in _clauses)
        {
            var wrapped = new CatchBlockMethodVariables(chain, clause.ExceptionVariable);
            foreach (var frame in clause.Frames)
            {
                // A frame that reads a value an OnCommitFailed method returned must not expose it: the arranger would
                // then link the clause's frames itself, which this frame does
                foreach (var variable in frame.FindVariables(wrapped))
                {
                    if (variable == clause.ExceptionVariable || own.Contains(variable)) continue;
                    yield return variable;
                }
            }
        }
    }

    public override void GenerateCode(GeneratedMethod method, ISourceWriter writer)
    {
        writer.WriteComment("GH-6551. OnCommitFailed methods run if the commit below fails");
        writer.Write("BLOCK:try");
        link(_commit);
        _commit[0].GenerateCode(method, writer);
        writer.FinishBlock();

        foreach (var clause in _clauses)
        {
            var name = clause.ExceptionVariable.Usage;
            var when = _style.AnswersWithResponses
                ? _style.Filter == null ? string.Empty : $" when ({_style.Filter}({name}))"
                : $" when ({typeof(CommitFailures).FullNameInCode()}.{nameof(CommitFailures.IsFinalAttempt)}({name}, {_context!.Usage}))";

            writer.Write($"BLOCK:catch ({clause.ExceptionType.FullNameInCode()} {name}){when}");

            var reset = _style.AnswersWithResponses
                ? nameof(CommitFailures.ResetAfterFailedCommitWithoutAnEnvelopeAsync)
                : nameof(CommitFailures.ResetAfterFailedCommitAsync);
            writer.WriteComment("Nothing the failed unit of work sent through its outbox goes out");
            writer.Write($"await {typeof(CommitFailures).FullNameInCode()}.{reset}({_context!.Usage}).ConfigureAwait(false);");

            link(clause.Frames);
            clause.Frames[0].GenerateCode(method, writer);

            if (_style.AnswersWithResponses)
            {
                writer.WriteComment("No OnCommitFailed method answered the request, so the commit's exception goes on");
                writer.Write("throw;");
            }
            else
            {
                writer.WriteComment("OnCommitFailed handled the failed commit, so the message is complete");
                writer.Write("return;");
            }

            writer.FinishBlock();
        }

        Next?.GenerateCode(method, writer);
    }

    private static void link(Frame[] frames)
    {
        for (var i = 0; i < frames.Length - 1; i++)
        {
            frames[i].Next = frames[i + 1];
        }

        frames[^1].Next = null;
    }

    public override string ToString() =>
        $"OnCommitFailed around {string.Join(", ", _commit.Select(x => x.ToString()))}";

    private sealed class Clause
    {
        public Clause(CommitFailureFrame parent, Type exceptionType, CommitFailureHandler[] handlers,
            GenerationRules rules)
        {
            ExceptionType = exceptionType;
            ExceptionVariable = new Variable(exceptionType,
                "commitFailure" + exceptionType.Name.Replace("`", "_"));

            var frames = new List<Frame>();
            if (parent._style.ResetResponse != null) frames.AddRange(parent._style.ResetResponse());

            var names = new HashSet<string>(StringComparer.Ordinal);
            foreach (var handler in handlers)
            {
                var call = handler.BuildCall(parent._chain);

                // Two methods in one clause returning the same type would declare the same local twice (CS0128)
                foreach (var created in call.Creates)
                {
                    var name = created.Usage;
                    for (var i = 2; !names.Add(name); i++) name = created.Usage + i;
                    if (name != created.Usage) created.OverrideName(name);
                }

                frames.Add(call);

                Frame? continuation = null;
                if (parent._style.AnswersWithResponses)
                {
                    rules.TryFindContinuationHandler(parent._chain, call, out continuation);
                }

                var answers = continuation == null
                    ? []
                    : continuation.Uses.ToArray();

                // Everything else it returns is a side effect, run now, or a message: a cascade, OutgoingMessages, a
                // collection of them
                foreach (var created in call.Creates)
                {
                    if (answers.Contains(created)) continue;

                    if (created.VariableType.CanBeCastTo<ISideEffect>())
                    {
                        frames.Add(SideEffectPolicy.BuildExecutionFrame(created));
                    }
                    else
                    {
                        frames.Add(new CaptureCascadingMessagesInCatch(created));
                    }
                }

                if (continuation != null) frames.Add(continuation);
            }

            Frames = frames.ToArray();
        }

        public Type ExceptionType { get; }
        public Variable ExceptionVariable { get; }
        public Frame[] Frames { get; }
    }
}
