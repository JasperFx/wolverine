using JasperFx.CodeGeneration;
using JasperFx.CodeGeneration.Frames;
using JasperFx.CodeGeneration.Model;
using JasperFx.Core.Reflection;
using Wolverine.Configuration;
using Wolverine.Runtime;

namespace Wolverine.Persistence.Sagas.Children;

/// <summary>GH-5669. In a child saga's starting chain: the new child keeps the parent named on the envelope</summary>
internal class CaptureParentSagaFrame : SyncFrame
{
    private readonly Variable _saga;
    private Variable? _context;

    public CaptureParentSagaFrame(Variable saga)
    {
        _saga = saga;
        uses.Add(saga);
    }

    public override IEnumerable<Variable> FindVariables(IMethodVariables chain)
    {
        _context = chain.FindVariable(typeof(MessageContext));
        yield return _context;
    }

    public override void GenerateCode(GeneratedMethod method, ISourceWriter writer)
    {
        writer.WriteComment("GH-5669: a child saga keeps the parent that started it");
        writer.Write($"{typeof(ChildSagaLinks).FullNameInCode()}.{nameof(ChildSagaLinks.CaptureParent)}({_saga.Usage}, {_context!.Usage});");
        Next?.GenerateCode(method, writer);
    }

    public override void GenerateFSharpCode(GeneratedMethod method, ISourceWriter writer)
    {
        writer.WriteLine("// GH-5669: a child saga keeps the parent that started it");
        writer.Write($"{typeof(ChildSagaLinks).FSharpName()}.{nameof(ChildSagaLinks.CaptureParent)}({_saga.FSharpUsage}, {_context!.Usage})");
        Next?.GenerateFSharpCode(method, writer);
    }
}

/// <summary>GH-5669. In a child saga's chains: once the child has completed, it reports to its parent</summary>
internal class ReportToParentSagaFrame : AsyncFrame
{
    private readonly Variable _saga;
    private Variable? _context;

    public ReportToParentSagaFrame(Variable saga)
    {
        _saga = saga;
        uses.Add(saga);
    }

    public override IEnumerable<Variable> FindVariables(IMethodVariables chain)
    {
        _context = chain.FindVariable(typeof(MessageContext));
        yield return _context;
    }

    public override void GenerateCode(GeneratedMethod method, ISourceWriter writer)
    {
        writer.WriteComment("GH-5669: a completed child saga reports to its parent, in this unit of work");
        writer.Write(
            $"await {typeof(ChildSagaLinks).FullNameInCode()}.{nameof(ChildSagaLinks.ReportAsync)}<{_saga.VariableType.FullNameInCode()}>({_saga.Usage}, {_context!.Usage}).ConfigureAwait(false);");
        Next?.GenerateCode(method, writer);
    }

    public override void GenerateFSharpCode(GeneratedMethod method, ISourceWriter writer)
    {
        writer.WriteLine("// GH-5669: a completed child saga reports to its parent, in this unit of work");
        writer.WriteLine(
            $"do! {typeof(ChildSagaLinks).FSharpName()}.{nameof(ChildSagaLinks.ReportAsync)}<{_saga.VariableType.FSharpName()}>({_saga.FSharpUsage}, {_context!.Usage}).AsTask()");
        Next?.GenerateFSharpCode(method, writer);
    }
}

/// <summary>
/// GH-5669. In a parent saga's chains: a parent that has completed with children still running cancels them
/// </summary>
internal class CancelRunningChildSagasFrame : AsyncFrame
{
    private readonly Variable _saga;
    private Variable? _context;

    public CancelRunningChildSagasFrame(Variable saga)
    {
        _saga = saga;
        uses.Add(saga);
    }

    public override IEnumerable<Variable> FindVariables(IMethodVariables chain)
    {
        _context = chain.FindVariable(typeof(MessageContext));
        yield return _context;
    }

    public override void GenerateCode(GeneratedMethod method, ISourceWriter writer)
    {
        writer.WriteComment("GH-5669: a completed parent saga cancels the children it still has running");
        writer.Write(
            $"await {typeof(ChildSagaLinks).FullNameInCode()}.{nameof(ChildSagaLinks.CancelRunningChildrenAsync)}({_saga.Usage}, {_context!.Usage}).ConfigureAwait(false);");
        Next?.GenerateCode(method, writer);
    }

    public override void GenerateFSharpCode(GeneratedMethod method, ISourceWriter writer)
    {
        writer.WriteLine("// GH-5669: a completed parent saga cancels the children it still has running");
        writer.WriteLine(
            $"do! {typeof(ChildSagaLinks).FSharpName()}.{nameof(ChildSagaLinks.CancelRunningChildrenAsync)}({_saga.FSharpUsage}, {_context!.Usage}).AsTask()");
        Next?.GenerateFSharpCode(method, writer);
    }
}

/// <summary>
/// GH-5669. In a parent saga's chain for a child's report: a report for a child the parent is no longer waiting for
/// reaches neither the parent's handler nor its storage
/// </summary>
internal class ChildReportGuardFrame : Frame
{
    private readonly Variable _saga;
    private readonly Type _messageType;
    private readonly Frame[] _inner;
    private Variable? _message;

    public ChildReportGuardFrame(Variable saga, Type messageType, Frame[] inner) : base(true)
    {
        _saga = saga;
        _messageType = messageType;
        _inner = inner;
        uses.Add(saga);
    }

    public override IEnumerable<Variable> FindVariables(IMethodVariables chain)
    {
        _message = chain.FindVariable(_messageType);
        yield return _message;

        foreach (var frame in _inner)
        {
            foreach (var variable in frame.FindVariables(chain))
            {
                if (_inner.Any(x => x.Creates.Contains(variable))) continue;
                yield return variable;
            }
        }
    }

    public override void GenerateCode(GeneratedMethod method, ISourceWriter writer)
    {
        writer.WriteComment("GH-5669: a report for a child the parent is no longer waiting for is a duplicate");
        writer.Write(
            $"BLOCK:if ({typeof(ChildSagaLinks).FullNameInCode()}.{nameof(ChildSagaLinks.Finish)}({_saga.Usage}, {_message!.Usage}))");
        foreach (var frame in _inner) frame.GenerateCode(method, writer);
        writer.FinishBlock();
        Next?.GenerateCode(method, writer);
    }

    public override void GenerateFSharpCode(GeneratedMethod method, ISourceWriter writer)
    {
        writer.WriteLine("// GH-5669: a report for a child the parent is no longer waiting for is a duplicate");
        writer.Write(
            $"BLOCK:if {typeof(ChildSagaLinks).FSharpName()}.{nameof(ChildSagaLinks.Finish)}({_saga.FSharpUsage}, {_message!.Usage}) then");
        foreach (var frame in _inner) frame.GenerateFSharpCode(method, writer);
        writer.FinishBlock();
        Next?.GenerateFSharpCode(method, writer);
    }
}
