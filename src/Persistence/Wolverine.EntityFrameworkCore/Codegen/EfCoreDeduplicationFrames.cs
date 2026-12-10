using JasperFx.CodeGeneration;
using JasperFx.CodeGeneration.Frames;
using JasperFx.CodeGeneration.Model;
using JasperFx.Core.Reflection;
using Wolverine.EntityFrameworkCore.Internals;
using Wolverine.Persistence.Codegen;

namespace Wolverine.EntityFrameworkCore.Codegen;

/// <summary>
/// GH-5108. Claims the logical deduplication id on the DbContext's own connection and transaction, producing
/// the same <c>isDuplicateMessage</c> the claim-and-release path produces, so every chain type's refusal works
/// unchanged.
///
/// <para>
/// Unlike Marten's optimistic check, this IS the claim. EF Core already has the transaction open by now, so
/// the INSERT can run immediately: a concurrent copy of the same id blocks on this transaction's uncommitted
/// row and is refused once it commits, which leaves no commit-time race to convert. The dependency on
/// <see cref="EfCoreEnvelopeTransaction" /> is what places this after <see cref="EnrollDbContextInTransaction" />,
/// inside its try/catch, so a rollback or a crash takes the claim with it.
/// </para>
/// </summary>
internal class ClaimDeduplicationIdInEfCoreTransactionFrame : AsyncFrame, IDeduplicationClaimFrame
{
    private readonly Variable _deduplicationId;
    private readonly TimeSpan? _window;
    private Variable? _envelopeTransaction;
    private Variable? _cancellation;

    public ClaimDeduplicationIdInEfCoreTransactionFrame(Variable deduplicationId, TimeSpan? window)
    {
        _deduplicationId = deduplicationId;
        _window = window;

        // Deliberately the same variable name the non-transactional frame uses
        Variable = new Variable(typeof(bool), "isDuplicateMessage", this);
    }

    /// <summary>
    /// <see langword="true" /> when this execution must be refused as a duplicate.
    /// </summary>
    public Variable Variable { get; }

    public override void GenerateCode(GeneratedMethod method, ISourceWriter writer)
    {
        var window = _window.HasValue
            ? $"{typeof(TimeSpan).FullNameInCode()}.{nameof(TimeSpan.FromTicks)}({_window.Value.Ticks})"
            : "null";

        writer.WriteComment("GH-5108: claim the logical deduplication id inside this EF Core transaction");
        writer.Write($"var {Variable.Usage} = false;");
        writer.Write($"BLOCK:if (!string.IsNullOrWhiteSpace({_deduplicationId.Usage}))");
        writer.Write(
            $"{Variable.Usage} = !(await {_envelopeTransaction!.Usage}.{nameof(EfCoreEnvelopeTransaction.TryClaimDeduplicationIdAsync)}({_deduplicationId.Usage}, {window}, {_cancellation!.Usage}).ConfigureAwait(false));");
        writer.FinishBlock();

        Next?.GenerateCode(method, writer);
    }

    /// <summary>GH-6414. The F# form: the guarded claim as one expression, and the duplicate flag its negation</summary>
    public override void GenerateFSharpCode(GeneratedMethod method, ISourceWriter writer)
    {
        writer.WriteComment("GH-5108: claim the logical deduplication id inside this EF Core transaction");
        writer.Write(
            $"let! {Variable.Usage}Claimed = if System.String.IsNullOrWhiteSpace({_deduplicationId.FSharpUsage}) then System.Threading.Tasks.Task.FromResult(true) else {_envelopeTransaction!.FSharpUsage}.{nameof(EfCoreEnvelopeTransaction.TryClaimDeduplicationIdAsync)}({_deduplicationId.FSharpUsage}, {DeduplicationWindowRendering.FSharpWindow(_window)}, {_cancellation!.FSharpUsage})");
        writer.Write($"let {Variable.Usage} = not {Variable.Usage}Claimed");

        Next?.GenerateFSharpCode(method, writer);
    }

    public override IEnumerable<Variable> FindVariables(IMethodVariables chain)
    {
        yield return _deduplicationId;

        _envelopeTransaction = chain.FindVariable(typeof(EfCoreEnvelopeTransaction));
        yield return _envelopeTransaction;

        _cancellation = chain.FindVariable(typeof(CancellationToken));
        yield return _cancellation;
    }
}

/// <summary>
/// GH-5108. The <see cref="Wolverine.Persistence.TransactionalDeduplication.Claim" /> slot. There is nothing
/// left to enlist -- <see cref="ClaimDeduplicationIdInEfCoreTransactionFrame" /> already wrote the claim on
/// the transaction -- so this only says so, after the refusal, in the generated source.
/// </summary>
internal class EfCoreDeduplicationClaimHeldFrame : SyncFrame
{
    private readonly Variable _deduplicationId;
    private readonly Frame? _recordClaimKept;
    private Variable? _envelopeTransaction;

    public EfCoreDeduplicationClaimHeldFrame(Variable isDuplicate, Variable deduplicationId, Frame? recordClaimKept)
    {
        _deduplicationId = deduplicationId;
        _recordClaimKept = recordClaimKept;

        // Not read; declared so the arranger emits this after the refusal rather than ahead of the transaction
        uses.Add(isDuplicate);
    }

    public override void GenerateCode(GeneratedMethod method, ISourceWriter writer)
    {
        writer.WriteComment(
            "GH-5108: the claim is held by the EF Core transaction, so it commits or rolls back with this work and needs no release");

        if (_recordClaimKept != null)
        {
            writer.Write($"BLOCK:if (!string.IsNullOrWhiteSpace({_deduplicationId.Usage}))");
            writer.Write(
                $"BLOCK:{_envelopeTransaction!.Usage}.{nameof(EfCoreEnvelopeTransaction.OnDeduplicationClaimCommitted)}(() =>");
            _recordClaimKept.GenerateEmbedded(method, writer);
            writer.FinishBlock(");");
            writer.FinishBlock();
        }

        Next?.GenerateCode(method, writer);
    }

    /// <summary>
    /// GH-6414. The F# form. The claim-kept record is written into a local function, so the callback is a one-line
    /// F# lambda.
    /// </summary>
    public override void GenerateFSharpCode(GeneratedMethod method, ISourceWriter writer)
    {
        writer.WriteComment(
            "GH-5108: the claim is held by the EF Core transaction, so it commits or rolls back with this work and needs no release");

        if (_recordClaimKept != null)
        {
            writer.Write($"BLOCK:if not (System.String.IsNullOrWhiteSpace({_deduplicationId.FSharpUsage})) then");
            writer.Write("BLOCK:let deduplicationClaimKept () =");
            _recordClaimKept.GenerateFSharpEmbedded(method, writer);
            writer.FinishBlock();
            writer.Write(
                $"{_envelopeTransaction!.FSharpUsage}.{nameof(EfCoreEnvelopeTransaction.OnDeduplicationClaimCommitted)}(fun () -> deduplicationClaimKept ())");
            writer.FinishBlock();
        }

        Next?.GenerateFSharpCode(method, writer);
    }

    public override IEnumerable<Variable> FindVariables(IMethodVariables chain)
    {
        if (_recordClaimKept == null) yield break;

        yield return _deduplicationId;

        _envelopeTransaction = chain.FindVariable(typeof(EfCoreEnvelopeTransaction));
        yield return _envelopeTransaction;

        foreach (var variable in _recordClaimKept.FindEmbeddedVariables(chain))
        {
            yield return variable;
        }
    }
}
