using System.Diagnostics.CodeAnalysis;
using JasperFx;
using JasperFx.CodeGeneration;
using JasperFx.CodeGeneration.Frames;
using JasperFx.CodeGeneration.Model;
using JasperFx.Core.Reflection;
using Microsoft.Extensions.DependencyInjection;
using Wolverine.Configuration;
using Wolverine.Persistence;
using Wolverine.Persistence.Codegen;
using Wolverine.Persistence.Sagas;
using Wolverine.RDBMS.Deduplication;
using Wolverine.Runtime;
using Wolverine.Runtime.Handlers;

namespace Wolverine.RDBMS.Transactions;

/// <summary>
/// GH-6886. Writes a message handler's logical deduplication claim (<c>[Deduplicated]</c>,
/// <c>Policies.RequireDeduplicationId()</c>) inside its SQL transaction, so the claim commits with the handler's work
/// and rolls back with it, instead of the claim-and-release pair on a connection of its own.
/// </summary>
/// <remarks>
/// Only where the claim provably lands in the database the transaction is on: a message handler (not an HTTP endpoint,
/// which keeps claim-and-release), on Wolverine's single, non-tenanted main message database whose deduplication store
/// can claim inside a caller's transaction. Everything else keeps claim-and-release, which is still correct.
/// </remarks>
internal class SqlTransactionDeduplication : ITransactionalDeduplicationSource
{
    public static readonly SqlTransactionDeduplication Instance = new();

    public bool TryBuildTransactionalDeduplication(IChain chain, Variable deduplicationId,
        DeduplicationRequirement requirement, IServiceContainer container,
        [NotNullWhen(true)] out TransactionalDeduplication? deduplication)
    {
        deduplication = null;

        if (chain is not HandlerChain || chain is SagaChain) return false;
        if (chain.AncillaryStoreType != null) return false;
        if (!chain.Middleware.OfType<BeginSqlTransaction>().Any()) return false;

        var runtime = container.Services.GetRequiredService<IWolverineRuntime>();
        if (runtime.Storage is not IMessageDatabase { Deduplication: ITransactionalDeduplicationStore }) return false;

        var claim = new ClaimDeduplicationIdInSqlTransactionFrame(deduplicationId, requirement.Window);

        deduplication = new TransactionalDeduplication
        {
            Check = claim,
            IsDuplicate = claim.Variable,
            Claim = new SqlTransactionDeduplicationClaimHeldFrame(claim.Variable, deduplicationId,
                chain.BuildDeduplicationOutcomeFrame(DeduplicatedExecutionOutcome.Claimed))
        };

        return true;
    }
}

/// <summary>
/// GH-6886. Claims the logical deduplication id in the <see cref="SqlTransactionScope" />'s transaction, producing the
/// same <c>isDuplicateMessage</c> the claim-and-release path produces. The transaction is already open, so this IS the
/// claim: a concurrent copy of the same id waits on this transaction's uncommitted row and is refused once it commits.
/// </summary>
internal class ClaimDeduplicationIdInSqlTransactionFrame : AsyncFrame, IDeduplicationClaimFrame
{
    private readonly Variable _deduplicationId;
    private readonly TimeSpan? _window;
    private Variable? _scope;
    private Variable? _cancellation;

    public ClaimDeduplicationIdInSqlTransactionFrame(Variable deduplicationId, TimeSpan? window)
    {
        _deduplicationId = deduplicationId;
        _window = window;

        // Deliberately the same variable name the non-transactional frame uses
        Variable = new Variable(typeof(bool), "isDuplicateMessage", this);
    }

    public Variable Variable { get; }

    public override void GenerateCode(GeneratedMethod method, ISourceWriter writer)
    {
        var window = _window.HasValue
            ? $"{typeof(TimeSpan).FullNameInCode()}.{nameof(TimeSpan.FromTicks)}({_window.Value.Ticks})"
            : "null";

        writer.WriteComment("GH-6886: claim the logical deduplication id inside the SQL transaction");
        writer.Write($"var {Variable.Usage} = false;");
        writer.Write($"BLOCK:if (!string.IsNullOrWhiteSpace({_deduplicationId.Usage}))");
        writer.Write(
            $"{Variable.Usage} = !(await {_scope!.Usage}.{nameof(SqlTransactionScope.TryClaimDeduplicationIdAsync)}({_deduplicationId.Usage}, {window}, {_cancellation!.Usage}).ConfigureAwait(false));");
        writer.FinishBlock();

        Next?.GenerateCode(method, writer);
    }

    public override void GenerateFSharpCode(GeneratedMethod method, ISourceWriter writer)
    {
        writer.WriteComment("GH-6886: claim the logical deduplication id inside the SQL transaction");
        writer.Write(
            $"let! {Variable.Usage}Claimed = if System.String.IsNullOrWhiteSpace({_deduplicationId.FSharpUsage}) then System.Threading.Tasks.Task.FromResult(true) else {_scope!.FSharpUsage}.{nameof(SqlTransactionScope.TryClaimDeduplicationIdAsync)}({_deduplicationId.FSharpUsage}, {DeduplicationWindowRendering.FSharpWindow(_window)}, {_cancellation!.FSharpUsage})");
        writer.Write($"let {Variable.Usage} = not {Variable.Usage}Claimed");

        Next?.GenerateFSharpCode(method, writer);
    }

    public override IEnumerable<Variable> FindVariables(IMethodVariables chain)
    {
        yield return _deduplicationId;

        _scope = chain.FindVariable(typeof(SqlTransactionScope));
        yield return _scope;

        _cancellation = chain.FindVariable(typeof(CancellationToken));
        yield return _cancellation;
    }
}

/// <summary>
/// GH-6886. The claim is held by the SQL transaction, so it needs no release. Records the kept claim once the
/// transaction commits.
/// </summary>
internal class SqlTransactionDeduplicationClaimHeldFrame : SyncFrame
{
    private readonly Variable _deduplicationId;
    private readonly Frame? _recordClaimKept;
    private Variable? _scope;

    public SqlTransactionDeduplicationClaimHeldFrame(Variable isDuplicate, Variable deduplicationId,
        Frame? recordClaimKept)
    {
        _deduplicationId = deduplicationId;
        _recordClaimKept = recordClaimKept;

        // Not read; declared so the arranger emits this after the refusal
        uses.Add(isDuplicate);
    }

    public override void GenerateCode(GeneratedMethod method, ISourceWriter writer)
    {
        writer.WriteComment(
            "GH-6886: the claim is held by the SQL transaction, so it commits or rolls back with this work and needs no release");

        if (_recordClaimKept != null)
        {
            writer.Write($"BLOCK:if (!string.IsNullOrWhiteSpace({_deduplicationId.Usage}))");
            writer.Write(
                $"BLOCK:{_scope!.Usage}.{nameof(SqlTransactionScope.OnDeduplicationClaimCommitted)}(() =>");
            _recordClaimKept.GenerateEmbedded(method, writer);
            writer.FinishBlock(");");
            writer.FinishBlock();
        }

        Next?.GenerateCode(method, writer);
    }

    public override void GenerateFSharpCode(GeneratedMethod method, ISourceWriter writer)
    {
        writer.WriteComment(
            "GH-6886: the claim is held by the SQL transaction, so it commits or rolls back with this work and needs no release");

        if (_recordClaimKept != null)
        {
            writer.Write($"BLOCK:if not (System.String.IsNullOrWhiteSpace({_deduplicationId.FSharpUsage})) then");
            writer.Write("BLOCK:let deduplicationClaimKept () =");
            _recordClaimKept.GenerateFSharpEmbedded(method, writer);
            writer.FinishBlock();
            writer.Write(
                $"{_scope!.FSharpUsage}.{nameof(SqlTransactionScope.OnDeduplicationClaimCommitted)}(fun () -> deduplicationClaimKept ())");
            writer.FinishBlock();
        }

        Next?.GenerateFSharpCode(method, writer);
    }

    public override IEnumerable<Variable> FindVariables(IMethodVariables chain)
    {
        if (_recordClaimKept == null) yield break;

        yield return _deduplicationId;

        _scope = chain.FindVariable(typeof(SqlTransactionScope));
        yield return _scope;

        foreach (var variable in _recordClaimKept.FindEmbeddedVariables(chain))
        {
            yield return variable;
        }
    }
}
