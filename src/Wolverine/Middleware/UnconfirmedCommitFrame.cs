using JasperFx.CodeGeneration;
using JasperFx.CodeGeneration.Frames;
using JasperFx.CodeGeneration.Model;
using JasperFx.Core.Reflection;
using Wolverine.Persistence;
using Wolverine.Runtime;

namespace Wolverine.Middleware;

/// <summary>
///     GH-7098. Wraps the frames that commit an HTTP endpoint's unit of work. When one of them throws, the commit may have
///     applied all the same, so the message store is asked in the background for the endpoint's outgoing messages, and the
///     exception goes on. A message handler does not need this: its failure ends in
///     <see cref="MessageContext.ClearAllAsync" />, which has the store asked. An endpoint's <see cref="MessageContext" /> is
///     just dropped with the request.
/// </summary>
/// <remarks>
///     A commit that succeeds makes the same calls in the same order as without this frame, inside a try block
/// </remarks>
internal class UnconfirmedCommitFrame : Frame, ICommitFrame
{
    private const string FSharpExceptionName = "unconfirmedCommitException";

    private readonly Frame[] _commit;
    private readonly List<Variable> _results = [];
    private Variable? _context;

    private UnconfirmedCommitFrame(Frame[] commit) : base(true)
    {
        _commit = commit;

        foreach (var call in commit.OfType<MethodCall>())
        {
            if (call.ReturnVariable == null) continue;

            // EF Core's SaveChangesAsync() returns the number of rows it wrote. Declared ahead of the try block, so a
            // postprocessor that takes it still can
            var result = new Variable(call.ReturnVariable.VariableType, call.ReturnVariable.Usage, this);
            call.AssignResultTo(result);
            _results.Add(result);
        }
    }

    /// <summary>
    ///     The postprocessors of a chain with each run of <see cref="ICommitFrame" /> wrapped, when the chain has an outbox
    ///     to flush. Without one there is no message to lose, and the postprocessors come back as they are
    /// </summary>
    public static IReadOnlyList<Frame> Wrap(IReadOnlyList<Frame> middleware, IReadOnlyList<Frame> postprocessors)
    {
        if (!postprocessors.OfType<ICommitFrame>().Any()) return postprocessors;
        if (!middleware.Concat(postprocessors).Any(flushesMessages)) return postprocessors;

        var frames = new List<Frame>();
        var commit = new List<Frame>();

        foreach (var frame in postprocessors)
        {
            if (frame is ICommitFrame)
            {
                commit.Add(frame);
                continue;
            }

            wrapCommit();
            frames.Add(frame);
        }

        wrapCommit();

        return frames;

        void wrapCommit()
        {
            if (commit.Count == 0) return;
            frames.Add(new UnconfirmedCommitFrame(commit.ToArray()));
            commit.Clear();
        }
    }

    // Either the persistence provider's own flush, or a call that is given the MessageContext to flush. Asking for the
    // MessageContext in any other chain would add one to its generated code
    private static bool flushesMessages(Frame frame)
    {
        return frame is IFlushesMessages || (frame is MethodCall call &&
                                             call.Method.GetParameters()
                                                 .Any(x => x.ParameterType == typeof(MessageContext)));
    }

    public override IEnumerable<Variable> Creates => _results;

    public override IEnumerable<Variable> FindVariables(IMethodVariables chain)
    {
        var own = new HashSet<Variable>(_commit.SelectMany(x => x.Creates).Concat(_results));

        _context = chain.FindVariable(typeof(MessageContext));
        yield return _context;

        foreach (var frame in _commit)
        {
            foreach (var variable in frame.FindVariables(chain))
            {
                if (!own.Contains(variable)) yield return variable;
            }
        }
    }

    public override void GenerateCode(GeneratedMethod method, ISourceWriter writer)
    {
        foreach (var result in _results)
        {
            writer.Write($"{result.VariableType.FullNameInCode()} {result.Usage};");
        }

        writer.Write("BLOCK:try");
        link();
        _commit[0].GenerateCode(method, writer);
        writer.FinishBlock();
        writer.Write($"BLOCK:catch ({typeof(Exception).FullNameInCode()})");
        writer.WriteComment("GH-7098. The commit may have applied. If it did, its outgoing messages are recovered");
        writer.Write(
            $"{typeof(CommitFailures).FullNameInCode()}.{nameof(CommitFailures.RememberUnconfirmedMessages)}({_context!.Usage});");
        writer.Write("throw;");
        writer.FinishBlock();

        Next?.GenerateCode(method, writer);
    }

    public override void GenerateFSharpCode(GeneratedMethod method, ISourceWriter writer)
    {
        writer.Write("BLOCK:try");
        link();
        _commit[0].GenerateFSharpCode(method, writer);
        writer.Write("()");
        writer.FinishBlock();

        // reraise() is illegal inside a computation expression (FS0413)
        writer.Write($"BLOCK:with {FSharpExceptionName} ->");
        writer.WriteComment("GH-7098. The commit may have applied. If it did, its outgoing messages are recovered");
        writer.Write(
            $"{typeof(CommitFailures).FSharpName()}.{nameof(CommitFailures.RememberUnconfirmedMessages)}({_context!.FSharpUsage})");
        writer.Write(
            $"{typeof(System.Runtime.ExceptionServices.ExceptionDispatchInfo).FSharpName()}.Capture({FSharpExceptionName}).Throw()");
        writer.FinishBlock();

        Next?.GenerateFSharpCode(method, writer);
    }

    private void link()
    {
        for (var i = 0; i < _commit.Length - 1; i++)
        {
            _commit[i].Next = _commit[i + 1];
        }

        _commit[^1].Next = null;
    }

    public override string ToString() =>
        $"Remember the messages of a failed commit around {string.Join(", ", _commit.Select(x => x.ToString()))}";
}
