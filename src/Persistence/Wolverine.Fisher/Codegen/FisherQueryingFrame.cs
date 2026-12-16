using JasperFx;
using JasperFx.CodeGeneration;
using JasperFx.CodeGeneration.Frames;
using JasperFx.CodeGeneration.Model;
using JasperFx.Core.Reflection;
using Fisher;
using Fisher.Batching;
using Wolverine.Persistence;

namespace Wolverine.Fisher.Codegen;

internal interface IBatchableFrame
{
    void WriteCodeToEnlistInBatchQuery(GeneratedMethod method, ISourceWriter writer);
    void EnlistInBatchQuery(Variable batchQuery);

    /// <summary>
    ///     GH-6404. The F# form of <see cref="WriteCodeToEnlistInBatchQuery" />: <c>let item = batch...</c>. A read
    ///     with no F# rendering of its own has none here either, and says so the way JasperFx's frames do.
    /// </summary>
    void WriteFSharpCodeToEnlistInBatchQuery(GeneratedMethod method, ISourceWriter writer)
        => throw new NotSupportedException(
            $"F# code generation is not supported for the batched read '{GetType().FullNameInCode()}'.");
}

internal class FisherBatchingPolicy : IMethodPreCompilationPolicy
{
    public void Apply(IGeneratedMethod method)
    {
        var (_, candidates) = SortThroughFrames(method);
        if (candidates.Count <= 1) return;

        // GH-6729: a read keyed by what another read in the batch returns stays out of it, standalone after the batch
        var frames = BatchedReadDependencies.WithoutDependentReads(method, candidates);
        if (frames.Count <= 1) return;

        var batchFrame = new FisherBatchFrame();
        method.Frames.Insert(indexOfFirst(method, frames), batchFrame);

        foreach (var frame in frames)
        {
            batchFrame.Enlist(frame);
        }
    }

    // GH-6729: a document load joins a batch only when Fisher's batched Load<T> takes its id
    private static bool isBatchable(IBatchableFrame frame)
        => frame is not Wolverine.Fisher.Persistence.Sagas.LoadDocumentFrame load || load.CanBatch;

    // The batch goes where the first read it enlists was
    private static int indexOfFirst(IGeneratedMethod method, IReadOnlyList<IBatchableFrame> frames)
    {
        for (var i = 0; i < method.Frames.Count; i++)
        {
            var frame = method.Frames[i];
            if (frame is LoadEntityFrameBlock block && block.Creator is IBatchableFrame b && frames.Contains(b)) return i;
            if (frame is IBatchableFrame batchable && frames.Contains(batchable)) return i;
        }

        return 0;
    }

    internal static (int, IReadOnlyList<IBatchableFrame> frames) SortThroughFrames(IGeneratedMethod method)
    {
        var list = new List<IBatchableFrame>();

        var index = -1;
        for (int i = 0; i < method.Frames.Count; i++)
        {
            var frame = method.Frames[i];
            // GH-6399: an aggregate load is both a LoadEntityFrameBlock's creator and a frame of its own, so count it
            // once, or a lone aggregate load would make a batch of one
            if (frame is LoadEntityFrameBlock block && block.Creator is IBatchableFrame b && isBatchable(b))
            {
                if (list.Contains(b)) continue;
                list.Add(b);
                if (index == -1)
                {
                    index = i;
                }
            }
            else if (frame is IBatchableFrame batchable && isBatchable(batchable))
            {
                if (list.Contains(batchable)) continue;
                list.Add(batchable);
                if (index == -1)
                {
                    index = i;
                }
            }
        }

        return (index, list);
    }
}

internal class FisherBatchFrame : AsyncFrame
{
    private Variable _session = null!;
    private Variable _cancellation = null!;

    private List<IBatchableFrame> _operations = new();

    public FisherBatchFrame()
    {
        BatchQuery = new Variable(typeof(IBatchedQuery), this);
    }

    public override void GenerateCode(GeneratedMethod method, ISourceWriter writer)
    {
        writer.WriteLine(
            // Fisher hangs CreateBatchQuery() off the session's event operations rather than the
            // session itself, so the emitted source says session.Events.CreateBatchQuery().
            $"var {BatchQuery.Usage} = {_session.Usage}.Events.CreateBatchQuery();");
        foreach (var op in _operations)
        {
            writer.BlankLine();
            op.WriteCodeToEnlistInBatchQuery(method, writer);
        }

        writer.BlankLine();

        writer.WriteLine(
            $"await {BatchQuery.Usage}.{nameof(IBatchedQuery.Execute)}({_cancellation.Usage});");

        writer.BlankLine();

        // GH-6399: declare each batched aggregate load's stream right after the batch executes, before any guard
        // frame between the batch and the load refers to it, as Marten's batch frame does
        foreach (var op in _operations)
        {
            if (op is LoadAggregateFrame loadFrame)
            {
                loadFrame.GenerateCodeForBatchResolution(method, writer);
            }
        }

        writer.BlankLine();

        Next?.GenerateCode(method, writer);
    }

    /// <summary>
    ///     GH-6404. The same batch in F#: <c>let batchedQuery = ...</c>, each read's <c>let item = ...</c>,
    ///     <c>do! batchedQuery.Execute(...)</c>, then each batched aggregate load's <c>let! stream = item</c>.
    /// </summary>
    public override void GenerateFSharpCode(GeneratedMethod method, ISourceWriter writer)
    {
        writer.WriteLine($"let {BatchQuery.Usage} = {_session.FSharpUsage}.Events.CreateBatchQuery()");
        foreach (var op in _operations)
        {
            writer.BlankLine();
            op.WriteFSharpCodeToEnlistInBatchQuery(method, writer);
        }

        writer.BlankLine();

        writer.WriteLine($"do! {BatchQuery.Usage}.{nameof(IBatchedQuery.Execute)}({_cancellation.FSharpUsage})");

        writer.BlankLine();

        foreach (var op in _operations)
        {
            if (op is LoadAggregateFrame loadFrame)
            {
                loadFrame.GenerateFSharpCodeForBatchResolution(method, writer);
            }
        }

        writer.BlankLine();

        Next?.GenerateFSharpCode(method, writer);
    }

    public Variable BatchQuery { get; }

    public void Enlist(IBatchableFrame frame)
    {
        if (_operations.Contains(frame)) return;

        frame.EnlistInBatchQuery(BatchQuery);
        _operations.Add(frame);
    }

    public override IEnumerable<Variable> FindVariables(IMethodVariables chain)
    {
        _session = chain.FindVariable(typeof(IDocumentSession));
        yield return _session;

        _cancellation = chain.FindVariable(typeof(CancellationToken));
        yield return _cancellation;

        // This ensures those variables are declared before we try to use them in the batch enlistment code
        foreach (var op in _operations)
        {
            if (op is Frame frame)
            {
                foreach (var variable in frame.FindVariables(chain))
                {
                    yield return variable;
                }
            }
        }
    }
}
