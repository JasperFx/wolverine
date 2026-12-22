using System.Diagnostics.CodeAnalysis;
using JasperFx.CodeGeneration;
using JasperFx.CodeGeneration.Frames;
using JasperFx.CodeGeneration.Model;
using JasperFx.Core.Reflection;
using Microsoft.EntityFrameworkCore;
using Weasel.EntityFrameworkCore.Batching;

namespace Wolverine.EntityFrameworkCore.Codegen;

/// <summary>
/// Codegen frame that executes a Wolverine.EntityFrameworkCore
/// <see cref="IQueryPlan{TDbContext,TResult}"/> (and optionally
/// <see cref="IBatchQueryPlan{TDbContext,TResult}"/>) and produces the
/// materialized result as a new variable for downstream frames to consume.
///
/// <para>
/// When the spec type implements <see cref="IBatchQueryPlan{TDbContext,TResult}"/>
/// (including all types derived from <see cref="QueryPlan{TDbContext,TEntity}"/>
/// and <see cref="QueryListPlan{TDbContext,TEntity}"/>), this frame routes
/// through <see cref="EFCoreBatchingPolicy"/> to share a single
/// <see cref="BatchedQuery"/> with other batchable loads on the same handler.
/// </para>
/// </summary>
// AOT note (#2746): MakeGenericType over runtime spec type at codegen time.
// Same chunk M / chunk P pattern.
[UnconditionalSuppressMessage("AOT", "IL3050",
    Justification = "Spec generic closures over runtime types at codegen; AOT consumers run pre-generated frames. See AOT guide.")]
internal class FetchSpecificationFrame : AsyncFrame, IEFCoreBatchableFrame
{
    private readonly Variable _spec;
    private readonly Type _dbContextType;
    private readonly Type _resultType;

    private Variable? _dbContext;
    private Variable? _cancellation;
    private Variable? _batchQuery;
    private Variable? _batchItem;

    [UnconditionalSuppressMessage("Trimming", "IL2072",
        Justification = "Variable.VariableType returns the spec type without DAM annotation. FindInterfaceThatCloses inspects the generic-interface graph for IQueryPlan<,> / IBatchQueryPlan<,>; user spec types are statically rooted by handler discovery and preserved by their registration.")]
    public FetchSpecificationFrame(Variable specVar)
    {
        _spec = specVar ?? throw new ArgumentNullException(nameof(specVar));

        var specType = specVar.VariableType;

        // Look for IBatchQueryPlan<TDbContext, TResult> FIRST — if the spec implements
        // it, the batching path is always available and preferred by the batching policy.
        var batchPlan = specType.FindInterfaceThatCloses(typeof(IBatchQueryPlan<,>));
        var queryPlan = specType.FindInterfaceThatCloses(typeof(IQueryPlan<,>));

        var chosenInterface = batchPlan ?? queryPlan
            ?? throw new ArgumentException(
                $"Type {specType.FullName} does not implement Wolverine.EntityFrameworkCore.IQueryPlan<,> or IBatchQueryPlan<,>.",
                nameof(specVar));

        var args = chosenInterface.GetGenericArguments();
        _dbContextType = args[0];
        _resultType = args[1];
        CanBatch = batchPlan is not null;

        var resultName = $"{specVar.Usage}_result";
        Result = new Variable(_resultType, resultName, this);
    }

    /// <summary>
    /// True if the spec implements <see cref="IBatchQueryPlan{TDbContext,TResult}"/>
    /// and can participate in a shared <see cref="BatchedQuery"/>.
    /// </summary>
    public bool CanBatch { get; }

    /// <summary>
    /// The DbContext type from the spec's generic closure (e.g. <c>OrderDbContext</c>).
    /// Used by <see cref="EFCoreBatchingPolicy"/> to group specs by context — only
    /// specs against the same DbContext can share a batch.
    /// </summary>
    public Type DbContextType => _dbContextType;

    /// <summary>
    /// Materialized result variable downstream frames bind to by type.
    /// </summary>
    public Variable Result { get; }

    // ── IEFCoreBatchableFrame ──────────────────────────────────────────

    public void EnlistInBatchQuery(Variable batchQuery)
    {
        _batchQuery = batchQuery;
        _batchItem = new Variable(
            typeof(Task<>).MakeGenericType(_resultType),
            $"{_spec.Usage}_BatchItem",
            this);
    }

    public void WriteCodeToEnlistInBatchQuery(GeneratedMethod method, ISourceWriter writer)
    {
        if (_batchItem == null || _batchQuery == null || _dbContext == null) return;

        // spec.FetchAsync(batch, dbContext)  — delegates to plan's IBatchQueryPlan impl,
        // which in turn calls batch.QuerySingle / batch.Query on the plan's IQueryable.
        writer.WriteLine(
            $"var {_batchItem.Usage} = " +
            $"(({typeof(IBatchQueryPlan<,>).MakeGenericType(_dbContextType, _resultType).FullNameInCode()}){_spec.Usage})" +
            $".{nameof(IBatchQueryPlan<DbContext, object>.FetchAsync)}({_batchQuery.Usage}, {_dbContext.Usage});");
    }

    /// <summary>
    ///     GH-6753. The F# form of <see cref="WriteCodeToEnlistInBatchQuery" />. F# upcasts explicitly where C#
    ///     casts, which also reaches a plan written in F# that implements the interface explicitly
    /// </summary>
    public void WriteFSharpCodeToEnlistInBatchQuery(GeneratedMethod method, ISourceWriter writer)
    {
        if (_batchItem == null || _batchQuery == null || _dbContext == null) return;

        var batchPlanType = typeof(IBatchQueryPlan<,>).MakeGenericType(_dbContextType, _resultType).FSharpName();
        writer.WriteLine(
            $"let {_batchItem.Usage} = ({_spec.FSharpUsage} :> {batchPlanType})" +
            $".{nameof(IBatchQueryPlan<DbContext, object>.FetchAsync)}({_batchQuery.FSharpUsage}, {_dbContext.FSharpUsage})");
    }

    // ── Frame ─────────────────────────────────────────────────────────

    public override void GenerateCode(GeneratedMethod method, ISourceWriter writer)
    {
        if (_batchItem != null)
        {
            // Batched path — batch.ExecuteAsync has already run by the time we reach here.
            writer.WriteLine($"var {Result.Usage} = await {_batchItem.Usage}.ConfigureAwait(false);");
        }
        else
        {
            // Standalone — direct IQueryPlan.FetchAsync call
            writer.WriteLine(
                $"var {Result.Usage} = await {_spec.Usage}" +
                $".{nameof(IQueryPlan<DbContext, object>.FetchAsync)}({_dbContext!.Usage}, {_cancellation!.Usage}).ConfigureAwait(false);");
        }

        Next?.GenerateCode(method, writer);
    }

    /// <summary>GH-6753. The F# form of <see cref="GenerateCode" /></summary>
    public override void GenerateFSharpCode(GeneratedMethod method, ISourceWriter writer)
    {
        if (_batchItem != null)
        {
            writer.WriteLine($"let! {Result.Usage} = {_batchItem.FSharpUsage}");
        }
        else
        {
            var planType = typeof(IQueryPlan<,>).MakeGenericType(_dbContextType, _resultType).FSharpName();
            writer.WriteLine(
                $"let! {Result.Usage} = ({_spec.FSharpUsage} :> {planType})" +
                $".{nameof(IQueryPlan<DbContext, object>.FetchAsync)}({_dbContext!.FSharpUsage}, {_cancellation!.FSharpUsage})");
        }

        Next?.GenerateFSharpCode(method, writer);
    }

    public override IEnumerable<Variable> FindVariables(IMethodVariables chain)
    {
        yield return _spec;

        _dbContext = chain.FindVariable(_dbContextType);
        yield return _dbContext;

        if (_batchQuery != null)
        {
            yield return _batchQuery;
        }
        else
        {
            _cancellation = chain.FindVariable(typeof(CancellationToken));
            yield return _cancellation;
        }
    }
}
