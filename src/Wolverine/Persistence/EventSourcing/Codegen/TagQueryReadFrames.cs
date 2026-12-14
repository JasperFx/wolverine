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
// Neither is batchable: no store's batched query (Marten's or Polecat's IBatchEvents, Fisher's IBatchedQuery) has an
// AggregateByTags or QueryByTags today, only FetchForWritingByTags, which is a write.

/// <summary>
///     Reads a DCB model with <c>session.Events.AggregateByTagsAsync&lt;T&gt;(query, token)</c>, null when no event
///     matches the handler's <see cref="EventTagQuery" />.
/// </summary>
internal class AggregateByTagsFrame : AsyncFrame
{
    private readonly Type _sessionType;
    private Variable? _query;
    private Variable? _session;
    private Variable? _token;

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

        _session = chain.FindVariable(_sessionType);
        yield return _session;

        _token = chain.FindVariable(typeof(CancellationToken));
        yield return _token;
    }

    public override void GenerateCode(GeneratedMethod method, ISourceWriter writer)
    {
        writer.WriteComment("Reading the DCB model with AggregateByTagsAsync: read only, no boundary and no transaction");
        writer.Write(
            $"var {Model.Usage} = await {_session!.Usage}.Events.{nameof(IQueryEventStore.AggregateByTagsAsync)}<{Model.VariableType.FullNameInCode()}>({_query!.Usage}, {_token!.Usage}).ConfigureAwait(false);");
        Next?.GenerateCode(method, writer);
    }

    public override void GenerateFSharpCode(GeneratedMethod method, ISourceWriter writer)
    {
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
internal class QueryByTagsFrame : AsyncFrame
{
    private readonly Type _sessionType;
    private Variable? _query;
    private Variable? _session;
    private Variable? _token;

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

        _session = chain.FindVariable(_sessionType);
        yield return _session;

        _token = chain.FindVariable(typeof(CancellationToken));
        yield return _token;
    }

    public override void GenerateCode(GeneratedMethod method, ISourceWriter writer)
    {
        writer.WriteComment("Reading the events of the DCB tag query with QueryByTagsAsync: read only");
        writer.Write(
            $"var {Events.Usage} = await {_session!.Usage}.Events.{nameof(IQueryEventStore.QueryByTagsAsync)}({_query!.Usage}, {_token!.Usage}).ConfigureAwait(false);");
        Next?.GenerateCode(method, writer);
    }

    public override void GenerateFSharpCode(GeneratedMethod method, ISourceWriter writer)
    {
        writer.WriteComment("Reading the events of the DCB tag query with QueryByTagsAsync: read only");
        writer.WriteLine(
            $"let! {Events.Usage} = {_session!.FSharpUsage}.Events.{nameof(IQueryEventStore.QueryByTagsAsync)}({_query!.FSharpUsage}, {_token!.FSharpUsage})");
        Next?.GenerateFSharpCode(method, writer);
    }
}
