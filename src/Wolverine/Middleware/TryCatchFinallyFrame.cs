using JasperFx;
using JasperFx.CodeGeneration;
using JasperFx.CodeGeneration.Frames;
using JasperFx.CodeGeneration.Model;
using JasperFx.Core.Reflection;
using System.Diagnostics.CodeAnalysis;
using System.Reflection;
using Wolverine.Configuration;

namespace Wolverine.Middleware;

/// <summary>
/// A composite frame that wraps the rest of the chain in a try/catch/finally block.
/// Catch blocks are ordered by exception type specificity (most derived first).
/// Finally blocks execute cleanup code regardless of exceptions.
/// </summary>
public class TryCatchFinallyFrame : Frame
{
    private readonly List<CatchBlock> _catchBlocks = [];
    private readonly List<Frame> _finallyBlocks = [];

    public TryCatchFinallyFrame() : base(true)
    {
    }

    public IReadOnlyList<CatchBlock> CatchBlocks => _catchBlocks;
    public IReadOnlyList<Frame> FinallyBlocks => _finallyBlocks;

    public void AddCatchBlock(Type exceptionType, Frame[] frames)
    {
        AddCatchBlock(exceptionType, frames, null);
    }

    /// <summary>
    /// Add a catch block, optionally guarded by a C# exception filter
    /// (<c>catch (T ex) when (Filter(ex))</c>). A filtered clause that does not match leaves the
    /// exception to propagate to the sibling clauses, which a rethrow from inside the clause cannot do.
    /// </summary>
    /// <param name="exceptionType"></param>
    /// <param name="frames"></param>
    /// <param name="filter">A public static bool method taking the exception as its only argument</param>
    public void AddCatchBlock(Type exceptionType, Frame[] frames, MethodInfo? filter)
    {
        if (filter != null && (!filter.IsStatic || filter.ReturnType != typeof(bool) ||
                               filter.GetParameters().Length != 1 ||
                               !filter.GetParameters()[0].ParameterType.IsAssignableFrom(exceptionType)))
        {
            throw new ArgumentException(
                $"Catch filter '{filter.DeclaringType?.FullName}.{filter.Name}' must be a static method returning bool that takes the {exceptionType.Name} as its only argument",
                nameof(filter));
        }

        // C# rejects a second unfiltered catch clause for the same type (CS0160). Clauses with different
        // filters stay separate (filtered ones sort ahead of the unfiltered one); only an identical
        // type + filter pair joins the existing clause.
        var existing = _catchBlocks.FirstOrDefault(x => x.ExceptionType == exceptionType && Equals(x.Filter, filter));
        if (existing != null)
        {
            // The merged handlers share one scope, so a variable can't reuse an earlier handler's name (CS0128).
            var used = existing.Frames.SelectMany(x => x.Creates).Select(x => x.Usage).ToHashSet();
            foreach (var variable in frames.SelectMany(x => x.Creates).Where(x => !x.VariableType.IsValueTuple()))
            {
                var name = variable.Usage;
                for (var i = 1; used.Contains(name); i++)
                {
                    name = $"{variable.Usage}{i}";
                }

                variable.OverrideName(name);
                used.Add(name);
            }

            existing.Frames = [..existing.Frames, ..frames];
            return;
        }

        _catchBlocks.Add(new CatchBlock(exceptionType, frames) { Filter = filter });
        SortCatchBlocks();
    }

    public void AddFinallyBlock(Frame frame)
    {
        _finallyBlocks.Add(frame);
    }

    private void SortCatchBlocks()
    {
        // Sort by inheritance depth descending - most specific exception types first
        // Within one exception type, filtered clauses go first (and the sort is stable): an unfiltered clause
        // of the same type ahead of a filtered one would make the filtered one unreachable (CS0160).
        var sorted = _catchBlocks
            .Select((block, index) => (block, index))
            .OrderByDescending(x => InheritanceDepth(x.block.ExceptionType))
            .ThenByDescending(x => x.block.Filter != null)
            .ThenBy(x => x.index)
            .Select(x => x.block)
            .ToList();

        _catchBlocks.Clear();
        _catchBlocks.AddRange(sorted);
    }

    internal static int InheritanceDepth(Type type)
    {
        var depth = 0;
        var current = type;
        while (current != null && current != typeof(object))
        {
            depth++;
            current = current.BaseType;
        }
        return depth;
    }

    public override void GenerateCode(GeneratedMethod method, ISourceWriter writer)
    {
        writer.Write("BLOCK:try");
        Next?.GenerateCode(method, writer);
        writer.FinishBlock();

        foreach (var catchBlock in _catchBlocks)
        {
            var exceptionVarName = catchBlock.ExceptionVariable.Usage;
            var whenClause = catchBlock.Filter == null
                ? string.Empty
                : $" when ({catchBlock.Filter.DeclaringType!.FullNameInCode()}.{catchBlock.Filter.Name}({exceptionVarName}))";
            writer.Write($"BLOCK:catch ({catchBlock.ExceptionType.FullNameInCode()} {exceptionVarName}){whenClause}");

            // Chain the catch frames together
            if (catchBlock.Frames.Length > 1)
            {
                for (var i = 0; i < catchBlock.Frames.Length - 1; i++)
                {
                    catchBlock.Frames[i].Next = catchBlock.Frames[i + 1];
                }
            }

            // Null out the last frame's Next to prevent it from continuing the chain
            if (catchBlock.Frames.Length > 0)
            {
                catchBlock.Frames[^1].Next = null;
                catchBlock.Frames[0].GenerateCode(method, writer);
            }

            writer.FinishBlock();
        }

        if (_finallyBlocks.Count > 0)
        {
            writer.Write("BLOCK:finally");

            if (_finallyBlocks.Count > 1)
            {
                for (var i = 0; i < _finallyBlocks.Count - 1; i++)
                {
                    _finallyBlocks[i].Next = _finallyBlocks[i + 1];
                }
            }

            _finallyBlocks[^1].Next = null;
            _finallyBlocks[0].GenerateCode(method, writer);

            writer.FinishBlock();
        }
    }

    /// <summary>
    ///     GH-6753. Every OnException method reaches this frame, on message handlers and HTTP endpoints alike. In F#
    ///     the catch clauses are the arms of one try/with, tried in the same order, and a try/finally goes around it.
    ///     An exception no arm matches is rethrown, just as C# leaves it to propagate.
    /// </summary>
    public override void GenerateFSharpCode(GeneratedMethod method, ISourceWriter writer)
    {
        var hasFinally = _finallyBlocks.Count > 0;
        if (hasFinally)
        {
            writer.Write("BLOCK:try");
        }

        if (_catchBlocks.Count > 0)
        {
            writer.Write("BLOCK:try");
            writeNext(method, writer, Next);
            writer.FinishBlock();

            writer.Write("BLOCK:with");
            foreach (var catchBlock in _catchBlocks)
            {
                var exceptionVarName = catchBlock.ExceptionVariable.Usage;
                var whenClause = catchBlock.Filter == null
                    ? string.Empty
                    : $" when {catchBlock.Filter.DeclaringType!.FSharpName()}.{catchBlock.Filter.Name}({exceptionVarName})";
                writer.Write($"BLOCK:| :? {catchBlock.ExceptionType.FSharpName()} as {exceptionVarName}{whenClause} ->");

                if (catchBlock.Frames.Length > 1)
                {
                    for (var i = 0; i < catchBlock.Frames.Length - 1; i++)
                    {
                        catchBlock.Frames[i].Next = catchBlock.Frames[i + 1];
                    }
                }

                if (catchBlock.Frames.Length > 0)
                {
                    catchBlock.Frames[^1].Next = null;
                    catchBlock.Frames[0].GenerateFSharpCode(method, writer);
                }
                else
                {
                    writer.Write(FSharpEmitHelpers.AbortExpression(method));
                }

                writer.FinishBlock();
            }

            writer.FinishBlock();
        }
        else
        {
            writeNext(method, writer, Next);
        }

        if (hasFinally)
        {
            writer.FinishBlock();
            writer.Write("BLOCK:finally");

            if (_finallyBlocks.Count > 1)
            {
                for (var i = 0; i < _finallyBlocks.Count - 1; i++)
                {
                    _finallyBlocks[i].Next = _finallyBlocks[i + 1];
                }
            }

            _finallyBlocks[^1].Next = null;
            _finallyBlocks[0].GenerateFSharpCode(method, writer);

            writer.FinishBlock();
        }
    }

    private static void writeNext(GeneratedMethod method, ISourceWriter writer, Frame? next)
    {
        if (next != null)
        {
            next.GenerateFSharpCode(method, writer);
        }
        else
        {
            writer.Write(FSharpEmitHelpers.AbortExpression(method));
        }
    }

    public override IEnumerable<Variable> FindVariables(IMethodVariables chain)
    {
        // For catch blocks, we need to filter out the exception type variables
        // since those come from the catch clause, not from the method variables chain.
        // We wrap the chain to provide the exception variable when asked.
        foreach (var catchBlock in _catchBlocks)
        {
            var wrappedChain = new CatchBlockMethodVariables(chain, catchBlock.ExceptionVariable);
            foreach (var frame in catchBlock.Frames)
            {
                foreach (var variable in frame.FindVariables(wrappedChain))
                {
                    // Skip the exception variable itself - it's provided by the catch clause
                    if (variable == catchBlock.ExceptionVariable) continue;
                    yield return variable;
                }
            }
        }

        foreach (var finallyFrame in _finallyBlocks)
        {
            foreach (var variable in finallyFrame.FindVariables(chain))
            {
                yield return variable;
            }
        }
    }
}

/// <summary>
/// Wraps IMethodVariables to provide the exception variable for catch block frames
/// </summary>
internal class CatchBlockMethodVariables : IMethodVariables
{
    private readonly IMethodVariables _inner;
    private readonly Variable _exceptionVariable;

    public CatchBlockMethodVariables(IMethodVariables inner, Variable exceptionVariable)
    {
        _inner = inner;
        _exceptionVariable = exceptionVariable;
    }

    public Variable FindVariable(Type type)
    {
        if (type == _exceptionVariable.VariableType || type.IsAssignableFrom(_exceptionVariable.VariableType))
        {
            return _exceptionVariable;
        }
        return _inner.FindVariable(type);
    }

    public Variable FindVariable(System.Reflection.ParameterInfo parameter)
    {
        if (parameter.ParameterType == _exceptionVariable.VariableType ||
            parameter.ParameterType.IsAssignableFrom(_exceptionVariable.VariableType))
        {
            return _exceptionVariable;
        }
        return _inner.FindVariable(parameter);
    }

    public Variable FindVariableByName(Type dependency, string name)
    {
        if (name == _exceptionVariable.Usage &&
            (dependency == _exceptionVariable.VariableType || dependency.IsAssignableFrom(_exceptionVariable.VariableType)))
        {
            return _exceptionVariable;
        }
        return _inner.FindVariableByName(dependency, name);
    }

    public bool TryFindVariableByName(Type dependency, string name, [NotNullWhen(true)] out Variable? variable)
    {
        if (name == _exceptionVariable.Usage &&
            (dependency == _exceptionVariable.VariableType || dependency.IsAssignableFrom(_exceptionVariable.VariableType)))
        {
            variable = _exceptionVariable;
            return true;
        }
        return _inner.TryFindVariableByName(dependency, name, out variable);
    }

    public Variable? TryFindVariable(Type type, VariableSource source)
    {
        if (type == _exceptionVariable.VariableType || type.IsAssignableFrom(_exceptionVariable.VariableType))
        {
            return _exceptionVariable;
        }
        return _inner.TryFindVariable(type, source);
    }

}

public class CatchBlock
{
    public CatchBlock(Type exceptionType, Frame[] frames)
    {
        ExceptionType = exceptionType;
        Frames = frames;
        ExceptionVariable = new Variable(exceptionType, DefaultExceptionVariableName(exceptionType));
    }

    public Type ExceptionType { get; }

    /// <summary>
    /// Optional static bool method rendered as a <c>when (...)</c> exception filter on the clause
    /// </summary>
    public MethodInfo? Filter { get; init; }

    public Frame[] Frames { get; internal set; }
    public Variable ExceptionVariable { get; }

    internal static string DefaultExceptionVariableName(Type exceptionType)
    {
        // Use a simple, readable variable name based on the exception type
        var name = exceptionType.Name;
        return char.ToLowerInvariant(name[0]) + name[1..];
    }
}
