using JasperFx.CodeGeneration;
using JasperFx.CodeGeneration.Frames;
using JasperFx.CodeGeneration.Model;
using JasperFx.Core.Reflection;
using Polecat;
using Polecat.Batching;

namespace Wolverine.Polecat.Codegen;

/// <summary>
///     GH-6399. Polecat's batchable variant of Wolverine core's <c>[ReadAggregate]</c> / <c>[ReadModel]</c> read, the
///     twin of Marten's: <c>batch.Events.FetchLatest&lt;T&gt;(id)</c>, or <c>FetchLatest&lt;T, TKey&gt;(key)</c> by
///     natural key, when <see cref="PolecatBatchingPolicy" /> batches it with the handler's other loads.
/// </summary>
internal class FetchLatestAggregateFrame : Wolverine.Persistence.EventSourcing.Codegen.FetchLatestAggregateFrame,
    IBatchableFrame
{
    private Variable? _batchQuery;
    private Variable? _batchQueryItem;

    /// <param name="isNaturalKey">
    ///     The identity is one of the aggregate's natural keys, fetched as is with <c>FetchLatest&lt;T, TKey&gt;</c>.
    /// </param>
    public FetchLatestAggregateFrame(Type aggregateType, Variable identity, bool isNaturalKey)
        : base(aggregateType, identity, typeof(IDocumentSession), isNaturalKey)
    {
    }

    public void WriteCodeToEnlistInBatchQuery(GeneratedMethod method, ISourceWriter writer)
    {
        if (_batchQueryItem == null)
            throw new InvalidOperationException("This frame has not been enlisted in a PolecatBatchFrame");

        // A null natural key finds nothing, without a query, as it does outside a batch
        var fetch = $"{_batchQuery!.Usage}.Events.{nameof(IBatchEvents.FetchLatest)}<{_typeArguments}>({argumentUsage})";
        writer.Write(_naturalKey is { CanBeNull: true }
            ? $"var {_batchQueryItem.Usage} = {_naturalKey.IsNullCheck} ? System.Threading.Tasks.Task.FromResult<{Aggregate.VariableType.FullNameInCode()}>(null) : {fetch};"
            : $"var {_batchQueryItem.Usage} = {fetch};");
    }

    /// <summary>GH-6404. The F# form of <see cref="WriteCodeToEnlistInBatchQuery" /></summary>
    public void WriteFSharpCodeToEnlistInBatchQuery(GeneratedMethod method, ISourceWriter writer)
    {
        var fetch = $"{_batchQuery!.FSharpUsage}.Events.FetchLatest<{fsharpTypeArguments}>({fsharpArgumentUsage})";

        // An aggregate defined in F# has no null literal, so the null key's result is Unchecked.defaultof
        var aggregateType = Aggregate.VariableType.FSharpName();
        writer.WriteLine(_naturalKey is { CanBeNull: true }
            ? $"let {_batchQueryItem!.Usage} = if {_naturalKey.FSharpIsNullCheck} then System.Threading.Tasks.Task.FromResult<{aggregateType}>(Unchecked.defaultof<{aggregateType}>) else {fetch}"
            : $"let {_batchQueryItem!.Usage} = {fetch}");
    }

    public void EnlistInBatchQuery(Variable batchQuery)
    {
        _batchQueryItem = new Variable(typeof(Task<>).MakeGenericType(Aggregate.VariableType),
            Aggregate.Usage + "_BatchItem", this);
        _batchQuery = batchQuery;
    }

    public override IEnumerable<Variable> FindVariables(IMethodVariables chain)
    {
        foreach (var variable in base.FindVariables(chain))
        {
            yield return variable;
        }

        if (_batchQuery != null)
        {
            yield return _batchQuery;
        }
    }

    public override void GenerateCode(GeneratedMethod method, ISourceWriter writer)
    {
        if (_batchQueryItem == null)
        {
            base.GenerateCode(method, writer);
            return;
        }

        writer.Write($"var {Aggregate.Usage} = await {_batchQueryItem.Usage}.ConfigureAwait(false);");
        Next?.GenerateCode(method, writer);
    }

    public override void GenerateFSharpCode(GeneratedMethod method, ISourceWriter writer)
    {
        if (_batchQueryItem == null)
        {
            base.GenerateFSharpCode(method, writer);
            return;
        }

        writer.WriteLine($"let! {Aggregate.Usage} = {_batchQueryItem.FSharpUsage}");
        Next?.GenerateFSharpCode(method, writer);
    }
}
