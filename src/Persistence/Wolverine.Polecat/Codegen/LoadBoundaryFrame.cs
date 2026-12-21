using JasperFx.CodeGeneration;
using JasperFx.CodeGeneration.Frames;
using JasperFx.CodeGeneration.Model;
using JasperFx.Core.Reflection;
using JasperFx.Events.Tags;
using Polecat;
using Polecat.Batching;
using Polecat.Events.Dcb;
using Wolverine.Persistence;

namespace Wolverine.Polecat.Codegen;

/// <summary>
///     Loads a DCB boundary with <c>session.Events.FetchForWritingByTags&lt;T&gt;(query, token)</c>. GH-6729: batchable,
///     so a boundary read beside the handler's other reads joins their batched query as
///     <c>batch.FetchForWritingByTags&lt;T&gt;(query)</c>.
/// </summary>
internal class LoadBoundaryFrame : AsyncFrame, IBatchableFrame, IBatchedReadInputs
{
    private Variable? _query;
    private Variable? _session;
    private Variable? _token;
    private Variable? _batchQuery;
    private Variable? _batchItem;
    private readonly Type _boundaryType;

    public LoadBoundaryFrame(Type aggregateType, Variable? query = null)
    {
        AggregateType = aggregateType;
        _query = query;
        _boundaryType = typeof(IEventBoundary<>).MakeGenericType(aggregateType);
        Boundary = new Variable(_boundaryType, this);
    }

    public Type AggregateType { get; }

    public Variable Boundary { get; }

    IEnumerable<Variable> IBatchedReadInputs.KeyedBy => _query == null ? [] : [_query];
    IEnumerable<Type> IBatchedReadInputs.FindsByType => _query == null ? [typeof(EventTagQuery)] : [];

    public void EnlistInBatchQuery(Variable batchQuery)
    {
        _batchQuery = batchQuery;
        _batchItem = new Variable(typeof(Task<>).MakeGenericType(_boundaryType), $"{Boundary.Usage}_BatchItem", this);
    }

    public void WriteCodeToEnlistInBatchQuery(GeneratedMethod method, ISourceWriter writer)
    {
        if (_batchItem == null || _batchQuery == null) return;

        writer.WriteLine(
            $"var {_batchItem.Usage} = {_batchQuery.Usage}.{nameof(IBatchedQuery.FetchForWritingByTags)}<{AggregateType.FullNameInCode()}>({_query!.Usage});");
    }

    public void WriteFSharpCodeToEnlistInBatchQuery(GeneratedMethod method, ISourceWriter writer)
    {
        if (_batchItem == null || _batchQuery == null) return;

        writer.WriteLine(
            $"let {_batchItem.Usage} = {_batchQuery.FSharpUsage}.{nameof(IBatchedQuery.FetchForWritingByTags)}<{AggregateType.FSharpName()}>({_query!.FSharpUsage})");
    }

    public override IEnumerable<Variable> FindVariables(IMethodVariables chain)
    {
        _query ??= chain.FindVariable(typeof(EventTagQuery));
        yield return _query;

        if (_batchQuery != null)
        {
            yield return _batchQuery;
            yield break;
        }

        _session = chain.FindVariable(typeof(IDocumentSession));
        yield return _session;

        _token = chain.FindVariable(typeof(CancellationToken));
        yield return _token;
    }

    public override void GenerateCode(GeneratedMethod method, ISourceWriter writer)
    {
        if (_batchItem != null)
        {
            writer.WriteComment("The DCB boundary model, read with FetchForWritingByTags in the batched query");
            writer.WriteLine($"var {Boundary.Usage} = await {_batchItem.Usage}.ConfigureAwait(false);");
        }
        else
        {
            writer.WriteComment("Loading DCB boundary model via FetchForWritingByTags");
            writer.WriteLine(
                $"var {Boundary.Usage} = await {_session!.Usage}.Events.FetchForWritingByTags<{AggregateType.FullNameInCode()}>({_query!.Usage}, {_token!.Usage});");
        }

        Next?.GenerateCode(method, writer);
    }

    /// <summary>GH-6753. [DcbModel] / [BoundaryModel] in an F# handler</summary>
    public override void GenerateFSharpCode(GeneratedMethod method, ISourceWriter writer)
    {
        if (_batchItem != null)
        {
            writer.WriteComment("The DCB boundary model, read with FetchForWritingByTags in the batched query");
            writer.WriteLine($"let! {Boundary.Usage} = {_batchItem.FSharpUsage}");
        }
        else
        {
            writer.WriteComment("Loading DCB boundary model via FetchForWritingByTags");
            writer.WriteLine(
                $"let! {Boundary.Usage} = {_session!.FSharpUsage}.Events.FetchForWritingByTags<{AggregateType.FSharpName()}>({_query!.FSharpUsage}, {_token!.FSharpUsage})");
        }

        Next?.GenerateFSharpCode(method, writer);
    }
}

/// <summary>
///     GH-6729. Polecat's batchable <c>[ReadDcbModel]</c> read: <c>batch.AggregateByTags&lt;T&gt;(query)</c> inside a
///     batch, core's <c>AggregateByTagsAsync</c> outside one.
/// </summary>
internal class PolecatAggregateByTagsFrame : Wolverine.Persistence.EventSourcing.Codegen.AggregateByTagsFrame, IBatchableFrame
{
    public PolecatAggregateByTagsFrame(Type modelType) : base(modelType, typeof(IDocumentSession))
    {
    }

    public void EnlistInBatchQuery(Variable batchQuery)
    {
        BatchQuery = batchQuery;
        BatchItem = new Variable(typeof(Task<>).MakeGenericType(Model.VariableType), $"{Model.Usage}_BatchItem", this);
    }

    public void WriteCodeToEnlistInBatchQuery(GeneratedMethod method, ISourceWriter writer)
    {
        if (BatchItem == null || BatchQuery == null) return;

        writer.WriteLine(
            $"var {BatchItem.Usage} = {BatchQuery.Usage}.{nameof(IBatchedQuery.AggregateByTags)}<{Model.VariableType.FullNameInCode()}>({_query!.Usage});");
    }

    public void WriteFSharpCodeToEnlistInBatchQuery(GeneratedMethod method, ISourceWriter writer)
    {
        if (BatchItem == null || BatchQuery == null) return;

        writer.WriteLine(
            $"let {BatchItem.Usage} = {BatchQuery.FSharpUsage}.{nameof(IBatchedQuery.AggregateByTags)}<{Model.VariableType.FSharpName()}>({_query!.FSharpUsage})");
    }
}

/// <summary>
///     GH-6729. Polecat's batchable <c>[ReadDcbModel]</c> event read: <c>batch.QueryByTags(query)</c> inside a batch,
///     core's <c>QueryByTagsAsync</c> outside one.
/// </summary>
internal class PolecatQueryByTagsFrame : Wolverine.Persistence.EventSourcing.Codegen.QueryByTagsFrame, IBatchableFrame
{
    public PolecatQueryByTagsFrame() : base(typeof(IDocumentSession))
    {
    }

    public void EnlistInBatchQuery(Variable batchQuery)
    {
        BatchQuery = batchQuery;
        BatchItem = new Variable(typeof(Task<>).MakeGenericType(Events.VariableType), $"{Events.Usage}_BatchItem", this);
    }

    public void WriteCodeToEnlistInBatchQuery(GeneratedMethod method, ISourceWriter writer)
    {
        if (BatchItem == null || BatchQuery == null) return;

        writer.WriteLine(
            $"var {BatchItem.Usage} = {BatchQuery.Usage}.{nameof(IBatchedQuery.QueryByTags)}({_query!.Usage});");
    }

    public void WriteFSharpCodeToEnlistInBatchQuery(GeneratedMethod method, ISourceWriter writer)
    {
        if (BatchItem == null || BatchQuery == null) return;

        writer.WriteLine(
            $"let {BatchItem.Usage} = {BatchQuery.FSharpUsage}.{nameof(IBatchedQuery.QueryByTags)}({_query!.FSharpUsage})");
    }
}
