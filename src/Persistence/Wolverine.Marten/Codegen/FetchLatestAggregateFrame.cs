using JasperFx.CodeGeneration;
using JasperFx.CodeGeneration.Frames;
using JasperFx.CodeGeneration.Model;
using JasperFx.Core.Reflection;
using Marten;
using Marten.Services.BatchQuerying;

namespace Wolverine.Marten.Codegen;

// GH-3907: reached through IEventSourcingFrameProvider.BuildFetchLatestFrame, which is what keeps the batch-query
// enlistment below on Marten's side of the seam. GH-5141: the standalone read, in C# and F#, is Wolverine core's.
internal class FetchLatestAggregateFrame : Wolverine.Persistence.EventSourcing.Codegen.FetchLatestAggregateFrame,
    IBatchableFrame
{
    private Variable? _batchQuery;
    private Variable? _batchQueryItem;

    public FetchLatestAggregateFrame(Type aggregateType, Variable identity)
        : this(aggregateType, identity, false)
    {
    }

    /// <param name="isNaturalKey">
    /// The identity is one of the aggregate's natural keys, fetched as is with <c>FetchLatest&lt;T, TKey&gt;</c>.
    /// </param>
    public FetchLatestAggregateFrame(Type aggregateType, Variable identity, bool isNaturalKey)
        : base(aggregateType, identity, typeof(IDocumentSession), isNaturalKey)
    {
    }

    public void WriteCodeToEnlistInBatchQuery(GeneratedMethod method, ISourceWriter writer)
    {
        if (_batchQueryItem == null)
            throw new InvalidOperationException("This frame has not been enlisted in a MartenBatchFrame");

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
        _batchQueryItem = new Variable(typeof(Task<>).MakeGenericType(Aggregate.VariableType), Aggregate.Usage + "_BatchItem",
            this);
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

        writer.Write(
            $"var {Aggregate.Usage} = await {_batchQueryItem.Usage}.ConfigureAwait(false);");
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
