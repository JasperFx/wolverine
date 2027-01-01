using System.Data.Common;
using Wolverine.Actors;
using Wolverine.Persistence.Durability;
using Wolverine.Persistence.Sagas;
using Wolverine.RDBMS.Actors;
using Wolverine.RDBMS.Transactions;
using Wolverine.Runtime;

namespace Wolverine.RDBMS.Sagas;

/// <summary>
///     GH-7117. The saga storage of an actor in a database with a single writer (SQLite). The write transaction of
///     <see cref="DatabaseSagaStorage{TId,TSaga}" /> begins before the handler, and on SQLite it holds the file's only
///     write lock until the actor is saved, so nothing else could be sent, received or saved while an actor's handler
///     ran. This one keeps what the message has to write in memory, and begins the write transaction in
///     <see cref="SaveChangesAsync" />: the actor's state, its reminders, the outgoing envelopes and the saga history are
///     still written in one transaction, and nothing is written when the handler fails.
/// </summary>
/// <remarks>
///     <para>
///         An actor's state is in its slot's memory, so its handler reads nothing under the lock that the save depends on,
///         and the save's version check refuses a stale copy. An ordinary saga is read for every message and keeps the
///         transaction around its handler.
///     </para>
///     <para>
///         A new transaction, rather than a read transaction that is upgraded by its first write: SQLite refuses an
///         upgrade at once, without waiting for the busy timeout, when another writer committed since the read.
///     </para>
///     <para>
///         A handler that asks for the connection or the transaction itself (<c>[SqlTransaction]</c>) needs both before it
///         runs, so for that handler the write transaction begins when it is asked for, as it always did.
///     </para>
/// </remarks>
internal sealed class LateWriteSagaStorage<TId, TSaga> : ISagaStorage<TId, TSaga>, IDatabaseSagaStorage,
    IEnvelopeTransaction, ISagaHistoryTransaction, IActorReminderTransaction where TSaga : Saga
{
    private readonly IMessageDatabase _database;
    private readonly DbConnection _connection;
    private readonly IDatabaseSagaSchema<TId, TSaga> _schema;
    private readonly Func<DbConnection, IDatabaseSagaSchema, CancellationToken, ValueTask<DbTransaction>> _beginLoading;

    // A handler may send from several tasks at once
    private readonly object _lock = new();
    private List<Func<DatabaseEnvelopeTransaction, DbTransaction, CancellationToken, Task>> _writes = [];

    private DbTransaction? _tx;
    private DatabaseEnvelopeTransaction? _envelopes;
    private Action? _afterCommit;
    private bool _finished;

    /// <param name="connection">Not open yet. Opened when the actor is loaded, or by the save</param>
    /// <param name="beginLoading">Begins the short transaction an actor that is not in memory is loaded in</param>
    public LateWriteSagaStorage(IMessageDatabase database, DbConnection connection,
        IDatabaseSagaSchema<TId, TSaga> schema,
        Func<DbConnection, IDatabaseSagaSchema, CancellationToken, ValueTask<DbTransaction>> beginLoading)
    {
        _database = database;
        _connection = connection;
        _schema = schema;
        _beginLoading = beginLoading;
    }

    DbConnection IDatabaseSagaStorage.Connection
    {
        get
        {
            beginWriting();
            return _connection;
        }
    }

    DbTransaction IDatabaseSagaStorage.Transaction
    {
        get
        {
            beginWriting();
            return _tx!;
        }
    }

    IMessageDatabase? IDatabaseSagaStorage.Database => _database;

    void IDatabaseSagaStorage.AfterCommit(Action action) => _afterCommit += action;

    void IDatabaseSagaStorage.InboxMarked() => _inboxMarked = true;

    private bool _inboxMarked;

    /// <summary>
    ///     GH-7115. The message being handled. Its inbox row is marked handled in the write transaction, so the actor's
    ///     state and the mark commit together
    /// </summary>
    internal MessageContext? Context { get; init; }

    public async Task<TSaga?> LoadAsync(TId id, CancellationToken cancellationToken)
    {
        assertNotFinished();

        // Something in this message has been written, or wants to be, so read what it wrote
        if (_tx != null || hasWrites())
        {
            await beginWritingAsync(cancellationToken).ConfigureAwait(false);
            await writeAsync(cancellationToken).ConfigureAwait(false);
            return await _schema.LoadAsync(id, _tx!, cancellationToken).ConfigureAwait(false);
        }

        if (_connection.State != System.Data.ConnectionState.Open)
        {
            await _connection.OpenAsync(cancellationToken).ConfigureAwait(false);
        }

        // Over before the handler runs
        await using var tx = await _beginLoading(_connection, _schema, cancellationToken).ConfigureAwait(false);
        var saga = await _schema.LoadAsync(id, tx, cancellationToken).ConfigureAwait(false);
        await tx.CommitAsync(cancellationToken).ConfigureAwait(false);
        return saga;
    }

    public Task InsertAsync(TSaga saga, CancellationToken cancellationToken) =>
        enqueueAsync((_, tx, token) => _schema.InsertAsync(saga, tx, token), cancellationToken);

    public Task UpdateAsync(TSaga saga, CancellationToken cancellationToken) =>
        enqueueAsync((_, tx, token) => _schema.UpdateAsync(saga, tx, token), cancellationToken);

    public Task DeleteAsync(TSaga saga, CancellationToken cancellationToken) =>
        enqueueAsync((_, tx, token) => _schema.DeleteAsync(saga, tx, token), cancellationToken);

    public async Task SaveChangesAsync(CancellationToken cancellationToken)
    {
        try
        {
            assertNotFinished();

            IReadOnlyList<Envelope> marked = [];
            if (_tx != null || hasWrites())
            {
                await beginWritingAsync(cancellationToken).ConfigureAwait(false);
                await writeAsync(cancellationToken).ConfigureAwait(false);

                // GH-7115. After the writes, so a stale write the version check refuses rolls the mark back with it
                if (!_inboxMarked && Context != null)
                {
                    marked = await SqlTransactionScope.MarkHandledInTransactionAsync(Context, _database, _connection,
                        _tx!, cancellationToken).ConfigureAwait(false);
                }

                await _tx!.CommitAsync(cancellationToken).ConfigureAwait(false);
            }

            _finished = true;
            _tx = null;

            foreach (var envelope in marked) envelope.Status = EnvelopeStatus.Handled;

            _afterCommit?.Invoke();
        }
        finally
        {
            // Rolls back whatever was not committed
            _finished = true;
            await _connection.CloseAsync().ConfigureAwait(false);
        }
    }

    public ValueTask DisposeAsync()
    {
        _finished = true;
        return _connection.DisposeAsync();
    }

    // The outbox of the message being handled

    public async Task PersistOutgoingAsync(Envelope envelope) => await PersistOutgoingAsync([envelope]).ConfigureAwait(false);

    public async Task PersistOutgoingAsync(Envelope[] envelopes)
    {
        if (envelopes.Length == 0) return;

        // As the message is now, not as the handler may leave it
        foreach (var envelope in envelopes) await envelope.EnsureDataAsync().ConfigureAwait(false);

        await enqueueAsync((outbox, _, _) => outbox.PersistOutgoingAsync(envelopes), CancellationToken.None)
            .ConfigureAwait(false);
    }

    public async Task PersistIncomingAsync(Envelope envelope)
    {
        await envelope.EnsureDataAsync().ConfigureAwait(false);
        await enqueueAsync((outbox, _, _) => outbox.PersistIncomingAsync(envelope), CancellationToken.None)
            .ConfigureAwait(false);
    }

    /// <summary>
    ///     The check is an insert that has to be made before the handler runs, so it takes the write lock there. Wolverine's
    ///     own checks for a saga or an actor run outside its transaction and never come here
    /// </summary>
    public async Task<bool> TryMakeEagerIdempotencyCheckAsync(Envelope envelope, DurabilitySettings settings,
        CancellationToken cancellation)
    {
        assertNotFinished();
        await beginWritingAsync(cancellation).ConfigureAwait(false);
        return await _envelopes!.TryMakeEagerIdempotencyCheckAsync(envelope, settings, cancellation).ConfigureAwait(false);
    }

    public ValueTask RollbackAsync()
    {
        lock (_lock)
        {
            _writes = [];
        }

        // A handler that was given up on, and is still running, can save nothing after this
        _finished = true;

        var envelopes = _envelopes;
        var isOpen = _tx != null;
        _tx = null;

        return isOpen ? envelopes!.RollbackAsync() : ValueTask.CompletedTask;
    }

    public async Task<bool> TryPersistSagaHistoryAsync(SagaHistoryRecord record, CancellationToken token)
    {
        if (_database is not ISagaHistoryDatabase) return false;

        await enqueueAsync((outbox, _, t) => outbox.TryPersistSagaHistoryAsync(record, t), token).ConfigureAwait(false);
        return true;
    }

    public async Task<bool> TryDeleteSagaHistoryAsync(string sagaType, string sagaId, string? tenantId,
        CancellationToken token)
    {
        if (_database is not ISagaHistoryDatabase) return false;

        await enqueueAsync((outbox, _, t) => outbox.TryDeleteSagaHistoryAsync(sagaType, sagaId, tenantId, t), token)
            .ConfigureAwait(false);
        return true;
    }

    public async Task<bool> TryApplyActorReminderChangesAsync(IReadOnlyList<ActorReminderChange> changes,
        CancellationToken token)
    {
        if (_finished || _database.Actors is not RdbmsActorStore) return false;

        await enqueueAsync((outbox, _, t) => outbox.TryApplyActorReminderChangesAsync(changes, t), token)
            .ConfigureAwait(false);
        return true;
    }

    private Task enqueueAsync(Func<DatabaseEnvelopeTransaction, DbTransaction, CancellationToken, Task> write,
        CancellationToken token)
    {
        assertNotFinished();

        // Already open for a handler that asked for it
        if (_tx is { } tx) return write(_envelopes!, tx, token);

        lock (_lock)
        {
            _writes.Add(write);
        }

        return Task.CompletedTask;
    }

    private bool hasWrites()
    {
        lock (_lock)
        {
            return _writes.Count > 0;
        }
    }

    private async Task writeAsync(CancellationToken token)
    {
        List<Func<DatabaseEnvelopeTransaction, DbTransaction, CancellationToken, Task>> writes;
        lock (_lock)
        {
            writes = _writes;
            _writes = [];
        }

        foreach (var write in writes) await write(_envelopes!, _tx!, token).ConfigureAwait(false);
    }

    private async Task beginWritingAsync(CancellationToken token)
    {
        if (_tx != null) return;

        if (_connection.State != System.Data.ConnectionState.Open)
        {
            await _connection.OpenAsync(token).ConfigureAwait(false);
        }

        use(await _connection.BeginTransactionAsync(token).ConfigureAwait(false));
    }

    // Generated code reads the connection and transaction from properties
    private void beginWriting()
    {
        assertNotFinished();
        if (_tx != null) return;

        if (_connection.State != System.Data.ConnectionState.Open) _connection.Open();
        use(_connection.BeginTransaction());
    }

    private void use(DbTransaction tx)
    {
        _tx = tx;
        _envelopes = new DatabaseEnvelopeTransaction(_database, tx);
    }

    private void assertNotFinished()
    {
        if (_finished)
        {
            throw new InvalidOperationException(
                $"The saga storage for {typeof(TSaga).FullName} has already committed or rolled back its transaction");
        }
    }
}
