using JasperFx.CodeGeneration;
using JasperFx.CodeGeneration.Frames;
using JasperFx.CodeGeneration.Model;
using JasperFx.Core.Reflection;
using Fisher;
using Fisher.Batching;
using Fisher.Linq;

namespace Wolverine.Fisher.Codegen;

/// <summary>
///     Emits <c>await session.Query&lt;T&gt;().FirstOrDefaultAsync(token)</c> for a
///     <see cref="Wolverine.Persistence.FirstOrDefaultAttribute" /> parameter.
/// </summary>
/// <remarks>
///     <para>
///         The extension class and method are referenced through <c>typeof</c> / <c>nameof</c> rather than as literal
///         strings so that a rename in Fisher breaks this build instead of shipping a codegen failure that only
///         surfaces the first time an endpoint using the attribute is compiled at runtime.
///     </para>
///     <para>
///         GH-6729. Implements <see cref="IBatchableFrame" />, so a <c>[FirstOrDefault]</c> read beside the handler's
///         other batchable reads joins their batched query, as <c>batch.Query&lt;T&gt;(q =&gt; q.Query&lt;T&gt;().Take(1))</c>, Fisher's batched query having no FirstOrDefault of its own. A lone read stays standalone.
///     </para>
/// </remarks>
internal class FirstOrDefaultFrame : AsyncFrame, IBatchableFrame
{
    private readonly Type _entityType;
    private Variable? _session;
    private Variable? _cancellation;
    private Variable? _batchQuery;
    private Variable? _batchItem;

    public FirstOrDefaultFrame(Type entityType)
    {
        _entityType = entityType;
        Result = new Variable(entityType, $"firstOrDefault_{entityType.Name}", this);
    }

    public Variable Result { get; }

    public void EnlistInBatchQuery(Variable batchQuery)
    {
        _batchQuery = batchQuery;
        _batchItem = new Variable(typeof(Task<>).MakeGenericType(typeof(IReadOnlyList<>).MakeGenericType(_entityType)), $"{Result.Usage}_BatchItem", this);
    }

    public void WriteCodeToEnlistInBatchQuery(GeneratedMethod method, ISourceWriter writer)
    {
        if (_batchItem == null || _batchQuery == null) return;

        writer.WriteLine(
            $"var {_batchItem.Usage} = {_batchQuery.Usage}.{nameof(IBatchedQuery.Query)}<{_entityType.FullNameInCode()}>(q => System.Linq.Queryable.Take(q.Query<{_entityType.FullNameInCode()}>(), 1));");
    }

    public void WriteFSharpCodeToEnlistInBatchQuery(GeneratedMethod method, ISourceWriter writer)
    {
        if (_batchItem == null || _batchQuery == null) return;

        writer.WriteLine(
            $"let {_batchItem.Usage} = {_batchQuery.FSharpUsage}.{nameof(IBatchedQuery.Query)}<{_entityType.FSharpName()}>(fun q -> System.Linq.Queryable.Take(q.Query<{_entityType.FSharpName()}>(), 1))");
    }

    public override void GenerateCode(GeneratedMethod method, ISourceWriter writer)
    {
        if (_batchItem != null)
        {
            writer.WriteComment($"The first {_entityType.NameInCode()} in the database, if any, from the batched query");
            writer.Write($"var {Result.Usage} = System.Linq.Enumerable.FirstOrDefault(await {_batchItem.Usage}.ConfigureAwait(false));");
        }
        else
        {
            writer.WriteComment($"Read the first {_entityType.NameInCode()} in the database, if any");
            writer.Write(
                $"var {Result.Usage} = await {typeof(QueryableExtensions).FullNameInCode()}.{nameof(QueryableExtensions.FirstOrDefaultAsync)}({_session!.Usage}.{nameof(IQuerySession.Query)}<{_entityType.FullNameInCode()}>(), {_cancellation!.Usage}).ConfigureAwait(false);");
        }

        Next?.GenerateCode(method, writer);
    }

    public override void GenerateFSharpCode(GeneratedMethod method, ISourceWriter writer)
    {
        if (_batchItem != null)
        {
            writer.WriteComment($"The first {_entityType.NameInCode()} in the database, if any, from the batched query");
            writer.WriteLine($"let! {Result.Usage}_list = {_batchItem.FSharpUsage}");
            writer.WriteLine($"let {Result.Usage} = System.Linq.Enumerable.FirstOrDefault({Result.Usage}_list)");
        }
        else
        {
            writer.WriteComment($"Read the first {_entityType.NameInCode()} in the database, if any");
            writer.WriteLine(
                $"let! {Result.Usage} = {typeof(QueryableExtensions).FSharpName()}.{nameof(QueryableExtensions.FirstOrDefaultAsync)}({_session!.FSharpUsage}.{nameof(IQuerySession.Query)}<{_entityType.FSharpName()}>(), {_cancellation!.FSharpUsage})");
        }

        Next?.GenerateFSharpCode(method, writer);
    }

    public override IEnumerable<Variable> FindVariables(IMethodVariables chain)
    {
        if (_batchQuery != null)
        {
            yield return _batchQuery;
            yield break;
        }

        _session = chain.FindVariable(typeof(IDocumentSession));
        yield return _session;

        _cancellation = chain.FindVariable(typeof(CancellationToken));
        yield return _cancellation;
    }
}
