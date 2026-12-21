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
    private readonly Variable? _stream;
    private Variable? _message;

    /// <param name="stream">GH-6731: an event-sourced parent's stream, which records the child it heard back from</param>
    public ChildReportGuardFrame(Variable saga, Type messageType, Frame[] inner, Variable? stream = null) : base(true)
    {
        _saga = saga;
        _messageType = messageType;
        _inner = inner;
        _stream = stream;
        uses.Add(saga);
        if (stream != null) uses.Add(stream);
    }

    public override IEnumerable<Variable> FindVariables(IMethodVariables chain)
    {
        _message = chain.FindVariable(_messageType);
        yield return _message;

        if (_stream != null) yield return _stream;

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
        writer.Write(_stream == null
            ? $"BLOCK:if ({typeof(ChildSagaLinks).FullNameInCode()}.{nameof(ChildSagaLinks.Finish)}({_saga.Usage}, {_message!.Usage}))"
            : $"BLOCK:if ({typeof(ChildSagaLinks).FullNameInCode()}.{nameof(ChildSagaLinks.FinishEventSourced)}({_stream.Usage}, {_saga.Usage}, {_message!.Usage}))");
        foreach (var frame in _inner) frame.GenerateCode(method, writer);
        writer.FinishBlock();
        Next?.GenerateCode(method, writer);
    }

    public override void GenerateFSharpCode(GeneratedMethod method, ISourceWriter writer)
    {
        writer.WriteLine("// GH-5669: a report for a child the parent is no longer waiting for is a duplicate");
        // GH-6842: an event-sourced saga appends the link event to its stream, as the C# form does
        writer.Write(_stream == null
            ? $"BLOCK:if {typeof(ChildSagaLinks).FSharpName()}.{nameof(ChildSagaLinks.Finish)}({_saga.FSharpUsage}, {_message!.Usage}) then"
            : $"BLOCK:if {typeof(ChildSagaLinks).FSharpName()}.{nameof(ChildSagaLinks.FinishEventSourced)}({_stream.FSharpUsage}, {_saga.FSharpUsage}, {_message!.Usage}) then");
        foreach (var frame in _inner) frame.GenerateFSharpCode(method, writer);
        writer.FinishBlock();
        Next?.GenerateFSharpCode(method, writer);
    }
}

/// <summary>
/// GH-6731. In an event-sourced parent or child saga's chains: one of the <see cref="ChildSagaLinks" /> methods that
/// append Wolverine's own link events to the saga's stream, and send the reports and cancellations those links call for
/// </summary>
internal class EventSourcedSagaLinksFrame : AsyncFrame
{
    private readonly string _method;
    private readonly string _comment;
    private readonly Variable _stream;
    private readonly Variable _saga;
    private readonly Variable _sagaId;
    private Variable? _context;

    private EventSourcedSagaLinksFrame(string method, string comment, Variable stream, Variable saga, Variable sagaId)
    {
        _method = method;
        _comment = comment;
        _stream = stream;
        _saga = saga;
        _sagaId = sagaId;
        uses.Add(stream);
        uses.Add(saga);
        uses.Add(sagaId);
    }

    /// <summary>A new child records the parent named on its starting message</summary>
    public static EventSourcedSagaLinksFrame CaptureParent(Variable stream, Variable saga, Variable sagaId)
        => new(nameof(ChildSagaLinks.CaptureParentAsync), "GH-6731: a child saga records the parent that started it",
            stream, saga, sagaId);

    /// <summary>A parent records the children it started and cancelled, and cancels them if it has completed</summary>
    public static EventSourcedSagaLinksFrame RecordChildren(Variable stream, Variable saga, Variable sagaId)
        => new(nameof(ChildSagaLinks.RecordChildLinksAsync),
            "GH-6731: a parent saga records the children it started or cancelled, and a completed one cancels the rest",
            stream, saga, sagaId);

    /// <summary>A completed child reports to its parent</summary>
    public static EventSourcedSagaLinksFrame ReportToParent(Variable stream, Variable saga, Variable sagaId)
        => new(nameof(ChildSagaLinks.ReportEventSourcedAsync),
            "GH-6731: a completed child saga reports to its parent, in this unit of work", stream, saga, sagaId);

    public override IEnumerable<Variable> FindVariables(IMethodVariables chain)
    {
        _context = chain.FindVariable(typeof(MessageContext));
        yield return _context;
    }

    public override void GenerateCode(GeneratedMethod method, ISourceWriter writer)
    {
        writer.WriteComment(_comment);
        writer.Write(
            $"await {typeof(ChildSagaLinks).FullNameInCode()}.{_method}<{_saga.VariableType.FullNameInCode()}>({_stream.Usage}, {_saga.Usage}, {_sagaId.Usage}, {_context!.Usage}).ConfigureAwait(false);");
        Next?.GenerateCode(method, writer);
    }

    // GH-6842
    public override void GenerateFSharpCode(GeneratedMethod method, ISourceWriter writer)
    {
        writer.WriteLine($"// {_comment}");
        writer.Write(
            $"do! {typeof(ChildSagaLinks).FSharpName()}.{_method}<{_saga.VariableType.FSharpName()}>({_stream.FSharpUsage}, {_saga.FSharpUsage}, box {_sagaId.FSharpUsage}, {_context!.FSharpUsage})");
        Next?.GenerateFSharpCode(method, writer);
    }
}
