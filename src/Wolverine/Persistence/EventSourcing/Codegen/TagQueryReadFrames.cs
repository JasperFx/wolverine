using JasperFx.CodeGeneration;
using JasperFx.CodeGeneration.Frames;
using JasperFx.CodeGeneration.Model;
using JasperFx.Core.Reflection;
using JasperFx.Events;
using JasperFx.Events.Tags;

namespace Wolverine.Persistence.EventSourcing.Codegen;

// GH-6574: the read-only Dynamic Consistency Boundary reads behind [ReadDcbModel], written once for Marten, Polecat
// and Fisher the way GH-5141 wrote the aggregate frames: the generated text, "{session}.Events.AggregateByTagsAsync<T>"
// and "{session}.Events.QueryByTagsAsync", is the same in all three, and only the session type differs. Each store hands
// these back from its IEventSourcingFrameProvider. Neither reads the boundary for writing, so nothing is locked or
// recorded for a concurrency check, and no transaction is needed.
//
// GH-6729: each store's batched query has AggregateByTags and QueryByTags now (Marten 10.2, Polecat 6.2, Fisher 2.1), so
// each store subclasses these to enlist in its batched query beside the handler's other reads. Once a store has enlisted
// one, BatchItem is set and the frame only resolves the batched read into its variable.

/// <summary>
///     Reads a DCB model with <c>session.Events.AggregateByTagsAsync&lt;T&gt;(query, token)</c>, null when no event
///     matches the handler's <see cref="EventTagQuery" />.
/// </summary>
internal class AggregateByTagsFrame : AsyncFrame, IBatchedReadInputs
{
    private readonly Type _sessionType;
    protected Variable? _query;
    private Variable? _session;
    private Variable? _token;

    /// <summary>GH-6729. The store's batched read this frame resolves, once a store has enlisted it in a batch</summary>
    protected Variable? BatchItem { get; set; }

    /// <summary>GH-6729. The store's batched query, once a store has enlisted this frame in one</summary>
    protected Variable? BatchQuery { get; set; }

    IEnumerable<Variable> IBatchedReadInputs.KeyedBy => [];
    IEnumerable<Type> IBatchedReadInputs.FindsByType => [typeof(EventTagQuery)];

    /// <param name="modelType">The model the matching events are folded into</param>
    /// <param name="sessionType">The store's own document session type, which the chain resolves</param>
    public AggregateByTagsFrame(Type modelType, Type sessionType)
    {
        _sessionType = sessionType;
        Model = new Variable(modelType, this);
    }

    public Variable Model { get; }

    public override IEnumerable<Variable> FindVariables(IMethodVariables chain)
    {
        // Created by the handler's Load()/Before() method, which is woven in after the parameter attribute runs
        _query = chain.FindVariable(typeof(EventTagQuery));
        yield return _query;

        if (BatchQuery != null)
        {
            yield return BatchQuery;
            yield break;
        }

        _session = chain.FindVariable(_sessionType);
        yield return _session;

        _token = chain.FindVariable(typeof(CancellationToken));
        yield return _token;
    }

    public override void GenerateCode(GeneratedMethod method, ISourceWriter writer)
    {
        if (BatchItem != null)
        {
            writer.WriteComment("The DCB model read with AggregateByTags in the batched query: read only, no boundary and no transaction");
            writer.Write($"var {Model.Usage} = await {BatchItem.Usage}.ConfigureAwait(false);");
            Next?.GenerateCode(method, writer);
            return;
        }

        writer.WriteComment("Reading the DCB model with AggregateByTagsAsync: read only, no boundary and no transaction");
        writer.Write(
            $"var {Model.Usage} = await {_session!.Usage}.Events.{nameof(IQueryEventStore.AggregateByTagsAsync)}<{Model.VariableType.FullNameInCode()}>({_query!.Usage}, {_token!.Usage}).ConfigureAwait(false);");
        Next?.GenerateCode(method, writer);
    }

    public override void GenerateFSharpCode(GeneratedMethod method, ISourceWriter writer)
    {
        if (BatchItem != null)
        {
            writer.WriteComment("The DCB model read with AggregateByTags in the batched query: read only, no boundary and no transaction");
            writer.WriteLine($"let! {Model.Usage} = {BatchItem.FSharpUsage}");
            Next?.GenerateFSharpCode(method, writer);
            return;
        }

        writer.WriteComment("Reading the DCB model with AggregateByTagsAsync: read only, no boundary and no transaction");
        writer.WriteLine(
            $"let! {Model.Usage} = {_session!.FSharpUsage}.Events.{nameof(IQueryEventStore.AggregateByTagsAsync)}<{Model.VariableType.FSharpName()}>({_query!.FSharpUsage}, {_token!.FSharpUsage})");
        Next?.GenerateFSharpCode(method, writer);
    }
}

/// <summary>
///     Reads the events a DCB tag query matches with <c>session.Events.QueryByTagsAsync(query, token)</c>, in global
///     sequence order. An empty list, never null, when nothing matches.
/// </summary>
internal class QueryByTagsFrame : AsyncFrame, IBatchedReadInputs
{
    private readonly Type _sessionType;
    protected Variable? _query;
    private Variable? _session;
    private Variable? _token;

    /// <summary>GH-6729. The store's batched read this frame resolves, once a store has enlisted it in a batch</summary>
    protected Variable? BatchItem { get; set; }

    /// <summary>GH-6729. The store's batched query, once a store has enlisted this frame in one</summary>
    protected Variable? BatchQuery { get; set; }

    IEnumerable<Variable> IBatchedReadInputs.KeyedBy => [];
    IEnumerable<Type> IBatchedReadInputs.FindsByType => [typeof(EventTagQuery)];

    /// <param name="sessionType">The store's own document session type, which the chain resolves</param>
    public QueryByTagsFrame(Type sessionType)
    {
        _sessionType = sessionType;
        Events = new Variable(typeof(IReadOnlyList<IEvent>), "taggedEvents", this);
    }

    public Variable Events { get; }

    public override IEnumerable<Variable> FindVariables(IMethodVariables chain)
    {
        _query = chain.FindVariable(typeof(EventTagQuery));
        yield return _query;

        if (BatchQuery != null)
        {
            yield return BatchQuery;
            yield break;
        }

        _session = chain.FindVariable(_sessionType);
        yield return _session;

        _token = chain.FindVariable(typeof(CancellationToken));
        yield return _token;
    }

    public override void GenerateCode(GeneratedMethod method, ISourceWriter writer)
    {
        if (BatchItem != null)
        {
            writer.WriteComment("The events of the DCB tag query, read with QueryByTags in the batched query: read only");
            writer.Write($"var {Events.Usage} = await {BatchItem.Usage}.ConfigureAwait(false);");
            Next?.GenerateCode(method, writer);
            return;
        }

        writer.WriteComment("Reading the events of the DCB tag query with QueryByTagsAsync: read only");
        writer.Write(
            $"var {Events.Usage} = await {_session!.Usage}.Events.{nameof(IQueryEventStore.QueryByTagsAsync)}({_query!.Usage}, {_token!.Usage}).ConfigureAwait(false);");
        Next?.GenerateCode(method, writer);
    }

    public override void GenerateFSharpCode(GeneratedMethod method, ISourceWriter writer)
    {
        if (BatchItem != null)
        {
            writer.WriteComment("The events of the DCB tag query, read with QueryByTags in the batched query: read only");
            writer.WriteLine($"let! {Events.Usage} = {BatchItem.FSharpUsage}");
            Next?.GenerateFSharpCode(method, writer);
            return;
        }

        writer.WriteComment("Reading the events of the DCB tag query with QueryByTagsAsync: read only");
        writer.WriteLine(
            $"let! {Events.Usage} = {_session!.FSharpUsage}.Events.{nameof(IQueryEventStore.QueryByTagsAsync)}({_query!.FSharpUsage}, {_token!.FSharpUsage})");
        Next?.GenerateFSharpCode(method, writer);
    }
}
