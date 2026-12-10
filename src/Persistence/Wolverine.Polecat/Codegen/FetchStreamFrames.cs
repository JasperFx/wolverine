using JasperFx.CodeGeneration;
using JasperFx.CodeGeneration.Frames;
using JasperFx.CodeGeneration.Model;
using JasperFx.Events;
using Polecat;
using Polecat.Batching;

namespace Wolverine.Polecat.Codegen;

// GH-6399. Polecat's batchable spellings of [StreamState] and [StreamEvents], the twins of Marten's (GH-3627): the
// standalone read, in C# and F#, is Wolverine core's; this adds the enlistment in a Polecat batched query, through
// Polecat's IBatchEvents.FetchStreamState and FetchStream, when the handler has another batchable load.
internal abstract class FetchStreamFrameBase : Wolverine.Persistence.EventSourcing.Codegen.FetchStreamFrameBase,
    IBatchableFrame
{
    protected Variable? _batchQuery;
    protected Variable? _batchQueryItem;

    protected FetchStreamFrameBase(Variable identity, Type readType)
        : base(identity, readType, typeof(IDocumentSession))
    {
    }

    protected abstract string BatchCall { get; }

    public void WriteCodeToEnlistInBatchQuery(GeneratedMethod method, ISourceWriter writer)
    {
        if (_batchQueryItem == null)
            throw new InvalidOperationException("This frame has not been enlisted in a PolecatBatchFrame");

        writer.Write($"var {_batchQueryItem.Usage} = {_batchQuery!.Usage}.Events.{BatchCall}({_identity.Usage});");
    }

    /// <summary>GH-6404. The F# form of <see cref="WriteCodeToEnlistInBatchQuery" /></summary>
    public void WriteFSharpCodeToEnlistInBatchQuery(GeneratedMethod method, ISourceWriter writer)
    {
        if (_batchQueryItem == null)
            throw new InvalidOperationException("This frame has not been enlisted in a batch query");

        writer.WriteLine($"let {_batchQueryItem.Usage} = {_batchQuery!.FSharpUsage}.Events.{BatchCall}({_identity.FSharpUsage})");
    }

    public void EnlistInBatchQuery(Variable batchQuery)
    {
        _batchQueryItem = new Variable(typeof(Task<>).MakeGenericType(Read.VariableType),
            Read.Usage + "_BatchItem", this);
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

        writer.Write($"var {Read.Usage} = await {_batchQueryItem.Usage}.ConfigureAwait(false);");
        Next?.GenerateCode(method, writer);
    }

    public override void GenerateFSharpCode(GeneratedMethod method, ISourceWriter writer)
    {
        if (_batchQueryItem == null)
        {
            base.GenerateFSharpCode(method, writer);
            return;
        }

        writer.WriteLine($"let! {Read.Usage} = {_batchQueryItem.FSharpUsage}");
        Next?.GenerateFSharpCode(method, writer);
    }
}

internal class FetchStreamStateFrame : FetchStreamFrameBase
{
    public FetchStreamStateFrame(Variable identity) : base(identity, typeof(StreamState))
    {
    }

    protected override string BatchCall => nameof(IBatchEvents.FetchStreamState);

    protected override string StandaloneCall => nameof(IQueryEventStore.FetchStreamStateAsync);
}

internal class FetchStreamFrame : FetchStreamFrameBase
{
    public FetchStreamFrame(Variable identity) : base(identity, typeof(IReadOnlyList<IEvent>))
    {
    }

    protected override string BatchCall => nameof(IBatchEvents.FetchStream);

    protected override string StandaloneCall => nameof(IQueryEventStore.FetchStreamAsync);
}
