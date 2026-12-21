using Polecat;
using Wolverine.Polecat.Persistence.Operations;
using Wolverine.Actors;
using Wolverine.Persistence.Durability;
using Wolverine.Persistence.Sagas;
using Wolverine.SqlServer.Persistence;
using Wolverine.Runtime;
using MultiTenantedMessageStore = Wolverine.Persistence.Durability.MultiTenantedMessageStore;
using Wolverine.RDBMS.Actors;
using Wolverine.RDBMS.Outbox;

namespace Wolverine.Polecat;

internal class PolecatEnvelopeTransaction : IEnvelopeTransaction, ISagaHistoryTransaction, IActorReminderTransaction
{
    private readonly MessageContext _context;

    // GH-5016: owned by any node (0) under ServerlessWithOutbox, which has no node record to own them
    private readonly int _nodeId;

    public PolecatEnvelopeTransaction(IDocumentSession session, MessageContext context)
    {
        _context = context;
        // GH-5144: resolved the same way the session factory resolves it
        Store = DocumentSessionOutboxSupport.TryResolveMessageStore<SqlServerMessageStore>(context.Storage)
                ?? throw new InvalidOperationException(
                    "This Wolverine application is not using SQL Server + Polecat as the backing message persistence");
        _nodeId = Store.Durability.OutgoingOwnerId;

        Session = session;
    }

    public SqlServerMessageStore Store { get; }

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

    // GH-5665: the saga's history row joins the transaction of the session that saves the saga

    public Task<bool> TryPersistSagaHistoryAsync(SagaHistoryRecord record, CancellationToken token)
    {
        Session.AddTransactionParticipant(SagaHistoryParticipant.Insert(Store, record));
        return Task.FromResult(true);
    }

    public Task<bool> TryDeleteSagaHistoryAsync(string sagaType, string sagaId, string? tenantId,
        CancellationToken token)
    {
        Session.AddTransactionParticipant(SagaHistoryParticipant.Delete(Store, sagaType, sagaId, tenantId));
        return Task.FromResult(true);
    }

    // GH-6359: an actor's reminder changes join the transaction of the session that saves the actor, as they do on
    // Marten. A session on a tenant database cannot reach the main store's reminder table, so there they are written
    // right after the commit instead
    public Task<bool> TryApplyActorReminderChangesAsync(IReadOnlyList<ActorReminderChange> changes,
        CancellationToken token)
    {
        if (Store.Actors is not RdbmsActorStore actors || _context.Storage is MultiTenantedMessageStore)
        {
            return Task.FromResult(false);
        }

        Session.AddTransactionParticipant(new ActorReminderParticipant(actors, changes));
        return Task.FromResult(true);
    }

    public async Task<bool> TryMakeEagerIdempotencyCheckAsync(Envelope envelope, DurabilitySettings settings,
        CancellationToken cancellation)
    {
        if (envelope.WasPersistedInInbox) return true;

        // R2: a delivery this inbox already finished is refused before the handler runs, which is what Eager
        // promises a handler with side effects outside its transaction
        if (await _context.Storage.Inbox.ExistsAsync(envelope, cancellation))
        {
            return false;
        }

        // ...but the Handled row itself goes into the handler's own session rather than being committed here, so it
        // commits or rolls back with the work it records. Committed up front, a handler that then failed left a
        // record of completion behind, and the broker's redelivery of a message that was never handled was thrown
        // away as a duplicate of itself. Two deliveries racing past the check above meet at the row's primary key
        // when they commit, and the loser's work rolls back with it. MessageContext owns the envelope's flags
        var copy = Envelope.ForPersistedHandled(envelope, settings.Clock.GetUtcNow(), settings);
        await PersistIncomingAsync(copy);

        return true;
    }
}
