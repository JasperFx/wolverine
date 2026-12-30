using Marten;
using Npgsql;
using Wolverine.RDBMS;
using Wolverine.Marten.Persistence.Operations;
using Wolverine.Persistence.Durability;
using Wolverine.Persistence.Sagas;
using Wolverine.Postgresql;
using Wolverine.RDBMS.MultiTenancy;
using Wolverine.Runtime;
using MultiTenantedMessageStore = Wolverine.Persistence.Durability.MultiTenantedMessageStore;
using Wolverine.RDBMS.Outbox;

namespace Wolverine.Marten;

internal class MartenEnvelopeTransaction : IEnvelopeTransaction, ISagaHistoryTransaction, Wolverine.Actors.IActorReminderTransaction
{
    private readonly MessageContext _context;

    // GH-5016: owned by any node (0) under ServerlessWithOutbox, which has no node record to own them
    private readonly int _nodeId;

    public MartenEnvelopeTransaction(IDocumentSession session, MessageContext context)
    {
        _context = context;
        // GH-5144: resolved the same way the session factory resolves it
        Store = DocumentSessionOutboxSupport.TryResolveMessageStore<PostgresqlMessageStore>(context.Storage)
                ?? throw new InvalidOperationException(
                    "This Wolverine application is not using Postgresql + Marten as the backing message persistence");
        _nodeId = Store.Durability.OutgoingOwnerId;

        Session = session;
    }

    public PostgresqlMessageStore Store { get; }

    public IDocumentSession Session { get; }

    public Task PersistOutgoingAsync(Envelope envelope)
    {
        Session.StoreOutgoing(Store, envelope, _nodeId);
        return Task.CompletedTask;
    }

    public Task PersistOutgoingAsync(Envelope[] envelopes)
    {
        foreach (var envelope in envelopes) Session.StoreOutgoing(Store, envelope, _nodeId);

        return Task.CompletedTask;
    }

    public Task PersistIncomingAsync(Envelope envelope)
    {
        Session.StoreIncoming(Store, envelope);
        return Task.CompletedTask;
    }

    public ValueTask RollbackAsync()
    {
        return ValueTask.CompletedTask;
    }

    // GH-5665: the saga's history row is queued in the session that saves the saga

    public Task<bool> TryPersistSagaHistoryAsync(SagaHistoryRecord record, CancellationToken token)
    {
        Session.QueueOperation(new StoreSagaHistory(Store, record));
        return Task.FromResult(true);
    }

    public Task<bool> TryDeleteSagaHistoryAsync(string sagaType, string sagaId, string? tenantId,
        CancellationToken token)
    {
        Session.QueueOperation(new StoreSagaHistory(Store, sagaType, sagaId, tenantId));
        return Task.FromResult(true);
    }

    // GH-6257: an actor's reminder changes are queued in the session that saves the actor, when that session writes to
    // the main message store, which is where the reminder table is
    public Task<bool> TryApplyActorReminderChangesAsync(IReadOnlyList<Wolverine.Actors.ActorReminderChange> changes,
        CancellationToken token)
    {
        if (!Store.Actors.Enabled || !sessionIsOnTheMainStore()) return Task.FromResult(false);

        // A change that depends on the stored reminder is an operation of its own, because its result has to be read
        foreach (var claim in changes.Where(x => x.IfStillDueAt.HasValue))
        {
            Session.QueueOperation(new ClaimActorReminder(Store, claim));
        }

        var others = changes.Where(x => !x.IfStillDueAt.HasValue).ToArray();
        if (others.Length > 0) Session.QueueOperation(new ApplyActorReminderChanges(Store, others));

        return Task.FromResult(true);
    }

    // GH-6361: with a database per tenant, Store is the main store but the session may be on a tenant's database, which
    // has no actor tables. Only a session on the main store's own data source can write the reminders in its
    // transaction; anywhere else they are written right after the commit instead
    private bool sessionIsOnTheMainStore()
    {
        if (_context.Storage is not MultiTenantedMessageStore) return true;

        return Session.Database is Weasel.Postgresql.PostgresqlDatabase database
               && ReferenceEquals(database.DataSource, Store.NpgsqlDataSource);
    }

    public async Task<bool> TryMakeEagerIdempotencyCheckAsync(Envelope envelope, DurabilitySettings settings,
        CancellationToken cancellation)
    {
        if (envelope.WasPersistedInInbox) return true;

        // R2: the Handled row goes into the handler's own transaction rather than being committed here, so it commits
        // or rolls back with the work it records. Committed up front, a handler that then failed left a record of
        // completion behind, and the broker's redelivery of a message that was never handled was thrown away as a
        // duplicate of itself.
        //
        // The transaction is opened now and the row written into it now, not queued for SaveChangesAsync: a
        // delivery the inbox already finished is refused by the primary key before the handler runs, which is what
        // Eager promises a handler with side effects outside its transaction, and a duplicate delivered alongside
        // the original waits on the original's uncommitted row instead of running the handler at the same time.
        // MessageContext owns the envelope's flags, and puts them back if this rolls back
        await Session.BeginTransactionAsync(cancellation);

        var copy = Envelope.ForPersistedHandled(envelope, settings.Clock.GetUtcNow(), settings);
        var builder = Store.ToCommandBuilder();
        DatabasePersistence.BuildIncomingStorageCommand(Store, builder, copy);

        // Npgsql runs a command in its connection's open transaction, which is the session's
        await using var command = builder.Compile();
        command.Connection = await Session.GetConnectionAsync(cancellation);

        try
        {
            await command.ExecuteNonQueryAsync(cancellation);
        }
        catch (PostgresException e) when (e.SqlState == PostgresErrorCodes.UniqueViolation)
        {
            return false;
        }

        // SaveChangesAsync skips a session with nothing queued, and would then leave the transaction holding the
        // Handled row uncommitted -- a handler that saves nothing still has to leave its record of completion.
        // It reads its own answer, so the handler's operations still read theirs
        Session.QueueOperation(new CommitSessionTransaction());

        return true;
    }
}