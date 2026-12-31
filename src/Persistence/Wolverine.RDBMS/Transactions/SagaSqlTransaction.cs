using System.ComponentModel;
using System.Data.Common;
using JasperFx.CodeGeneration;
using JasperFx.CodeGeneration.Frames;
using JasperFx.CodeGeneration.Model;
using JasperFx.Core.Reflection;
using Wolverine.Configuration;
using Wolverine.Persistence.Sagas;
using Wolverine.RDBMS.Sagas;
using Wolverine.Runtime;

namespace Wolverine.RDBMS.Transactions;

/// <summary>
/// GH-6886. What generated code calls for a saga handler that takes a <see cref="DbConnection" /> or
/// <see cref="DbTransaction" /> under <c>[SqlTransaction]</c> or <c>AutoApplySqlTransactions()</c>: the connection and
/// transaction of the saga's lightweight storage, so the handler's SQL, the saga state, the inbox "handled" mark and
/// the outgoing messages all commit together.
/// </summary>
/// <remarks>
/// Public only because the generated handler code calls it. Application code does not use it directly.
/// </remarks>
[EditorBrowsable(EditorBrowsableState.Never)]
public static class SagaSqlTransaction
{
    /// <summary>
    /// The saga storage's connection as the type the handler asked for
    /// </summary>
    public static T ConnectionAs<T>(object sagaStorage) where T : DbConnection
    {
        var connection = storageOf(sagaStorage).Connection;
        return connection as T ?? throw new InvalidOperationException(
            $"The saga handler asks for a {typeof(T).FullName}, but Wolverine's message database uses {connection.GetType().FullName}");
    }

    /// <summary>
    /// The saga storage's transaction as the type the handler asked for
    /// </summary>
    public static T TransactionAs<T>(object sagaStorage) where T : DbTransaction
    {
        var transaction = storageOf(sagaStorage).Transaction;
        return transaction as T ?? throw new InvalidOperationException(
            $"The saga handler asks for a {typeof(T).FullName}, but Wolverine's message database uses {transaction.GetType().FullName}");
    }

    /// <summary>
    /// Marks the incoming envelope handled in the saga's transaction, and its status once that commits
    /// </summary>
    public static async Task MarkHandledAsync(MessageContext context, object sagaStorage,
        CancellationToken cancellation)
    {
        var storage = storageOf(sagaStorage);
        if (storage.Database == null) return;

        var marked = await SqlTransactionScope.MarkHandledInTransactionAsync(context, storage.Database,
            storage.Connection, storage.Transaction, cancellation).ConfigureAwait(false);

        // GH-7115. The storage marks it itself when it commits, unless this did
        storage.InboxMarked();

        if (marked.Count > 0)
        {
            storage.AfterCommit(() =>
            {
                foreach (var envelope in marked) envelope.Status = EnvelopeStatus.Handled;
            });
        }
    }

    private static IDatabaseSagaStorage storageOf(object sagaStorage)
    {
        return sagaStorage as IDatabaseSagaStorage ?? throw new InvalidOperationException(
            $"A saga handler that takes a {nameof(DbConnection)} or {nameof(DbTransaction)} needs the lightweight saga storage in Wolverine's relational message database, but the saga storage is {sagaStorage.GetType().FullName}");
    }
}

/// <summary>
/// GH-6886. Hands a saga handler the connection and transaction of its lightweight saga storage
/// </summary>
internal class UseSagaSqlTransaction : SyncFrame
{
    private readonly SagaChain _chain;
    private readonly List<Variable> _typed = [];
    private Variable _storage = null!;

    public UseSagaSqlTransaction(SagaChain chain)
    {
        _chain = chain;
    }

    public override IEnumerable<Variable> Creates
    {
        get
        {
            SqlTransactions.AddRequestedVariables(_chain, this, _typed);
            return base.Creates.ToArray();
        }
    }

    public override void GenerateCode(GeneratedMethod method, ISourceWriter writer)
    {
        writer.WriteComment("GH-6886: the handler's SQL joins the saga storage's transaction");
        foreach (var variable in _typed)
        {
            writer.Write(
                $"var {variable.Usage} = {typeof(SagaSqlTransaction).FullNameInCode()}.{SqlTransactions.AccessorFor(variable)}<{variable.VariableType.FullNameInCode()}>({_storage.Usage});");
        }

        Next?.GenerateCode(method, writer);
    }

    public override void GenerateFSharpCode(GeneratedMethod method, ISourceWriter writer)
    {
        writer.WriteComment("GH-6886: the handler's SQL joins the saga storage's transaction");
        foreach (var variable in _typed)
        {
            writer.Write(
                $"let {variable.Usage} = {typeof(SagaSqlTransaction).FSharpName()}.{SqlTransactions.AccessorFor(variable)}<{variable.VariableType.FSharpName()}>({_storage.FSharpUsage})");
        }

        Next?.GenerateFSharpCode(method, writer);
    }

    public override IEnumerable<Variable> FindVariables(IMethodVariables chain)
    {
        _storage = SqlTransactions.SagaStorageVariable(_chain);
        yield return _storage;
    }
}

/// <summary>
/// GH-6886. Marks the incoming envelope handled in the saga storage's transaction, before the storage commits it
/// </summary>
internal class MarkHandledInSagaTransaction : AsyncFrame
{
    private readonly SagaChain _chain;
    private Variable _storage = null!;
    private Variable _context = null!;
    private Variable _cancellation = null!;

    public MarkHandledInSagaTransaction(SagaChain chain)
    {
        _chain = chain;
    }

    public override void GenerateCode(GeneratedMethod method, ISourceWriter writer)
    {
        writer.Write(
            $"await {typeof(SagaSqlTransaction).FullNameInCode()}.{nameof(SagaSqlTransaction.MarkHandledAsync)}({_context.Usage}, {_storage.Usage}, {_cancellation.Usage}).ConfigureAwait(false);");
        Next?.GenerateCode(method, writer);
    }

    public override void GenerateFSharpCode(GeneratedMethod method, ISourceWriter writer)
    {
        writer.Write(
            $"do! {typeof(SagaSqlTransaction).FSharpName()}.{nameof(SagaSqlTransaction.MarkHandledAsync)}({_context.FSharpUsage}, {_storage.FSharpUsage}, {_cancellation.FSharpUsage})");
        Next?.GenerateFSharpCode(method, writer);
    }

    public override IEnumerable<Variable> FindVariables(IMethodVariables chain)
    {
        _storage = SqlTransactions.SagaStorageVariable(_chain);
        yield return _storage;

        _context = chain.FindVariable(typeof(MessageContext));
        yield return _context;

        _cancellation = chain.FindVariable(typeof(CancellationToken));
        yield return _cancellation;
    }
}
