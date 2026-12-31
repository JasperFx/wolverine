using System.Data.Common;
using Wolverine.Persistence.Sagas;
using Wolverine.RDBMS.Transactions;
using Wolverine.Runtime;

namespace Wolverine.RDBMS.Sagas;

public class DatabaseSagaStorage<TId, TSaga> : ISagaStorage<TId, TSaga>, IDatabaseSagaStorage where TSaga : Saga
{
    private readonly DbConnection _connection;
    private readonly IDatabaseSagaSchema<TId, TSaga> _schema;
    private DbTransaction? _tx;

    // GH-7115. The saga's writes, sent with the inbox "handled" mark in one batch when the storage commits
    private readonly List<BatchedWrite> _pending = [];
    private bool _inboxMarked;

    public DatabaseSagaStorage(DbConnection connection, DbTransaction tx, IDatabaseSagaSchema<TId, TSaga> schema)
    {
        _connection = connection;
        _tx = tx;
        _schema = schema;
    }

    // GH-6886. What a saga handler's [SqlTransaction] joins: the saga's own connection and transaction
    DbConnection IDatabaseSagaStorage.Connection => _connection;

    DbTransaction IDatabaseSagaStorage.Transaction => _tx ?? throw new InvalidOperationException(
        $"The saga storage for {typeof(TSaga).FullName} has already committed its transaction");

    IMessageDatabase? IDatabaseSagaStorage.Database => Database;

    /// <summary>
    /// GH-6886. The message database this storage's transaction is open on
    /// </summary>
    internal IMessageDatabase? Database { get; init; }

    /// <summary>
    /// GH-7115. The message being handled. Its inbox row is marked handled in this storage's transaction, so the saga's
    /// state and the mark commit together, in the same batch where the provider can send one
    /// </summary>
    internal MessageContext? Context { get; init; }

    private Action? _afterCommit;

    void IDatabaseSagaStorage.AfterCommit(Action action) => _afterCommit += action;

    void IDatabaseSagaStorage.InboxMarked() => _inboxMarked = true;

    public async Task InsertAsync(TSaga saga, CancellationToken cancellationToken)
    {
        if (_schema is IBatchedSagaSchema<TSaga> batched && Context != null)
        {
            _pending.Add(await batched.BuildInsertAsync(saga, _tx!, cancellationToken).ConfigureAwait(false));
            return;
        }

        await _schema.InsertAsync(saga, _tx!, cancellationToken).ConfigureAwait(false);
    }

    public async Task UpdateAsync(TSaga saga, CancellationToken cancellationToken)
    {
        if (_schema is IBatchedSagaSchema<TSaga> batched && Context != null)
        {
            _pending.Add(await batched.BuildUpdateAsync(saga, _tx!, cancellationToken).ConfigureAwait(false));
            return;
        }

        await _schema.UpdateAsync(saga, _tx!, cancellationToken).ConfigureAwait(false);
    }

    public async Task DeleteAsync(TSaga saga, CancellationToken cancellationToken)
    {
        if (_schema is IBatchedSagaSchema<TSaga> batched && Context != null)
        {
            _pending.Add(await batched.BuildDeleteAsync(saga, _tx!, cancellationToken).ConfigureAwait(false));
            return;
        }

        await _schema.DeleteAsync(saga, _tx!, cancellationToken).ConfigureAwait(false);
    }

    public async Task SaveChangesAsync(CancellationToken cancellationToken)
    {
        try
        {
            IReadOnlyList<Envelope> marked = [];

            // GH-7115. The inbox row is marked handled in the saga's own transaction, after the saga's writes, so a
            // stale write the version check refuses rolls the mark back with it. Unless the handler's [SqlTransaction]
            // already marked it
            if (!_inboxMarked && Context != null && Database != null)
            {
                marked = SqlTransactionScope.EnvelopesToMarkInTransaction(Context, Database);
                if (marked.Count > 0)
                {
                    var keepUntil = SqlTransactionScope.KeepHandledUntil(Context);
                    if (Database is IBatchesInboxMarks batches)
                    {
                        foreach (var envelope in marked)
                        {
                            _pending.AddRange(batches.BuildMarkAsHandledInTransaction(_connection, _tx!, envelope, keepUntil));
                        }
                    }
                    else
                    {
                        await flushAsync(cancellationToken).ConfigureAwait(false);
                        foreach (var envelope in marked)
                        {
                            await Database.MarkIncomingEnvelopeAsHandledInTransactionAsync(_connection, _tx, envelope,
                                keepUntil, cancellationToken).ConfigureAwait(false);
                        }
                    }
                }
            }

            await flushAsync(cancellationToken).ConfigureAwait(false);

            await _tx!.CommitAsync(cancellationToken);
            _tx = null;

            foreach (var envelope in marked) envelope.Status = EnvelopeStatus.Handled;

            _afterCommit?.Invoke();
        }
        finally
        {
            await _connection.CloseAsync();
        }
    }

    public ValueTask DisposeAsync()
    {
        if (_connection != null)
        {
            return _connection.DisposeAsync();
        }

        return new ValueTask();
    }

    public async Task<TSaga?> LoadAsync(TId id, CancellationToken cancellationToken)
    {
        // Something this message wrote has to be read back as it wrote it
        await flushAsync(cancellationToken).ConfigureAwait(false);
        return await _schema.LoadAsync(id, _tx!, cancellationToken).ConfigureAwait(false);
    }

    private async Task flushAsync(CancellationToken cancellationToken)
    {
        if (_pending.Count == 0) return;

        var writes = _pending.ToArray();
        _pending.Clear();
        await SagaWriteBatch.ExecuteAsync(_connection, _tx!, writes,
            Database is IBatchesInboxMarks { BatchesCommands: true }, cancellationToken).ConfigureAwait(false);
    }
}

/// <summary>
/// GH-6886. The connection and transaction behind the lightweight saga storage, so a saga handler that takes a
/// <see cref="DbConnection" /> or <see cref="DbTransaction" /> under <c>[SqlTransaction]</c> or
/// <c>AutoApplySqlTransactions()</c> writes in the saga's own transaction
/// </summary>
internal interface IDatabaseSagaStorage
{
    DbConnection Connection { get; }
    DbTransaction Transaction { get; }
    IMessageDatabase? Database { get; }
    void AfterCommit(Action action);

    /// <summary>
    /// GH-7115. The handler's [SqlTransaction] marked the inbox row handled in this transaction already
    /// </summary>
    void InboxMarked();
}
