using JasperFx.CodeGeneration;
using JasperFx.CodeGeneration.Frames;
using JasperFx.CodeGeneration.Model;
using JasperFx.Core.Reflection;
using Fisher;
using Fisher.Batching;
using Wolverine.Persistence.EventSourcing;
using CoreConcurrencyStyle = Wolverine.Persistence.EventSourcing.ModelConcurrencyStyle;

namespace Wolverine.Fisher.Codegen;

/// <summary>
///     GH-6399. Fisher's batchable variant of Wolverine core's aggregate load, the twin of Marten's. The standalone
///     path, in C# and F#, is core's; this adds the enlistment in a Fisher batched query that
///     <see cref="FisherBatchingPolicy" /> performs when the handler has another batchable load. Fisher 2.0's
///     <see cref="IBatchEvents" /> has <c>FetchForWriting</c> and <c>FetchForExclusiveWriting</c> by stream id and by
///     natural key, so every kind of aggregate load is one more read in the same batch. On an embedded SQLite file
///     there is no round trip to save, so this is parity with Marten and Polecat rather than speed.
/// </summary>
internal class LoadAggregateFrame : Wolverine.Persistence.EventSourcing.Codegen.LoadAggregateFrame, IBatchableFrame
{
    private Variable? _batchQuery;
    private Variable? _batchQueryItem;

    public LoadAggregateFrame(AggregateLoadRequest att) : base(att, typeof(IDocumentSession), "Fisher")
    {
    }

    public void WriteCodeToEnlistInBatchQuery(GeneratedMethod method, ISourceWriter writer)
    {
        if (_att.IsNaturalKey)
        {
            writeNullKeyCheck(writer);
            writer.WriteLine($"var {_batchQueryItem!.Usage} = {naturalKeyFetchForWriting(_batchQuery!.Usage)};");
            return;
        }

        var aggregateType = _att.AggregateType.FullNameInCode();
        if (_att.LoadStyle == CoreConcurrencyStyle.Exclusive)
        {
            writer.WriteLine($"var {_batchQueryItem!.Usage} = {_batchQuery!.Usage}.Events.{nameof(IBatchEvents.FetchForExclusiveWriting)}<{aggregateType}>({_rawIdentity.Usage});");
        }
        else if (_version == null)
        {
            writer.WriteLine($"var {_batchQueryItem!.Usage} = {_batchQuery!.Usage}.Events.{nameof(IBatchEvents.FetchForWriting)}<{aggregateType}>({_rawIdentity.Usage});");
        }
        else
        {
            writer.WriteLine($"var {_batchQueryItem!.Usage} = {_batchQuery!.Usage}.Events.{nameof(IBatchEvents.FetchForWriting)}<{aggregateType}>({_rawIdentity.Usage}, {_version.Usage});");
        }
    }

    /// <summary>GH-6404. The F# form of <see cref="WriteCodeToEnlistInBatchQuery" /></summary>
    public void WriteFSharpCodeToEnlistInBatchQuery(GeneratedMethod method, ISourceWriter writer)
    {
        if (_att.IsNaturalKey) writeFSharpNullKeyCheck(writer);
        writer.WriteLine($"let {_batchQueryItem!.Usage} = {fsharpFetchForWriting(_batchQuery!.FSharpUsage)}");
    }

    public void EnlistInBatchQuery(Variable batchQuery)
    {
        _batchQueryItem = new Variable(typeof(Task<>).MakeGenericType(_eventStreamType), Stream.Usage + "_BatchItem",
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

    /// <summary>
    ///     Set once <see cref="GenerateCodeForBatchResolution" /> has written the stream variable, so
    ///     <see cref="GenerateCode" /> doesn't declare it a second time.
    /// </summary>
    internal bool BatchResolutionGenerated { get; private set; }

    /// <summary>
    ///     Called by <see cref="FisherBatchFrame" /> right after the batch executes, so the stream variable is
    ///     declared before any guard frame between the batch and this frame refers to it.
    /// </summary>
    public void GenerateCodeForBatchResolution(GeneratedMethod method, ISourceWriter writer)
    {
        if (_batchQueryItem == null) return;

        writer.WriteComment(Comment);
        writer.Write($"var {Stream.Usage} = await {_batchQueryItem.Usage}.ConfigureAwait(false);");
        writeConsistency(writer);

        BatchResolutionGenerated = true;
    }

    /// <summary>GH-6404. The F# form of <see cref="GenerateCodeForBatchResolution" /></summary>
    public void GenerateFSharpCodeForBatchResolution(GeneratedMethod method, ISourceWriter writer)
    {
        if (_batchQueryItem == null) return;

        writer.WriteComment(Comment);
        writer.WriteLine($"let! {Stream.Usage} = {_batchQueryItem.FSharpUsage}");
        writeFSharpConsistency(writer);

        BatchResolutionGenerated = true;
    }

    public override void GenerateCode(GeneratedMethod method, ISourceWriter writer)
    {
        if (BatchResolutionGenerated)
        {
            Next?.GenerateCode(method, writer);
            return;
        }

        if (_batchQueryItem == null)
        {
            base.GenerateCode(method, writer);
            return;
        }

        writer.WriteComment(Comment);
        writer.Write($"var {Stream.Usage} = await {_batchQueryItem.Usage}.ConfigureAwait(false);");
        writeConsistency(writer);

        Next?.GenerateCode(method, writer);
    }

    public override void GenerateFSharpCode(GeneratedMethod method, ISourceWriter writer)
    {
        if (BatchResolutionGenerated)
        {
            Next?.GenerateFSharpCode(method, writer);
            return;
        }

        if (_batchQueryItem == null)
        {
            base.GenerateFSharpCode(method, writer);
            return;
        }

        writer.WriteComment(Comment);
        writer.WriteLine($"let! {Stream.Usage} = {_batchQueryItem.FSharpUsage}");
        writeFSharpConsistency(writer);

        Next?.GenerateFSharpCode(method, writer);
    }
}
