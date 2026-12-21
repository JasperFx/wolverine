using System.Data.Common;
using Wolverine.Actors;
using Wolverine.Persistence.Durability;
using Wolverine.Persistence.Sagas;
using Wolverine.RDBMS.Actors;
using Wolverine.Runtime;

namespace Wolverine.RDBMS;

public class DatabaseEnvelopeTransaction : IEnvelopeTransaction, ISagaHistoryTransaction, IActorReminderTransaction, IDisposable
{
    private readonly IMessageDatabase _database;
    private readonly DbTransaction _tx;
    private readonly DbConnection? _connection;

    public DatabaseEnvelopeTransaction(IMessageDatabase database, DbTransaction tx)
    {
        _tx = tx;
        _connection = tx.Connection;
        _database = database;
    }

    /// <summary>
    ///     Deliberately does NOT dispose the <see cref="DbTransaction" />: whoever began it owns it. Every caller,
    ///     the documented outbox pattern and Wolverine's own saga storage alike, finishes the transaction and
    ///     disposes it, or its connection, itself. This runs much later, when the <see cref="MessageContext" />
    ///     goes back to its pool, and Npgsql reuses one transaction object per pooled physical connection -- so
    ///     disposing it here killed the live transaction of whichever handler had rented that connection since.
    ///     Kept so that existing <c>using</c> blocks still compile. R1 in the durable compliance rig.
    /// </summary>
    public void Dispose()
    {
    }

    public Task PersistOutgoingAsync(Envelope envelope)
    {
        return PersistOutgoingAsync([envelope]);
    }

    public Task PersistOutgoingAsync(Envelope[] envelopes)
    {
        if (envelopes.Length == 0)
        {
            return Task.CompletedTask;
        }

        return _database.StoreOutgoingAsync(_tx, envelopes);
    }

    public Task PersistIncomingAsync(Envelope envelope)
    {
        return _database.StoreIncomingAsync(_tx, [envelope]);
    }

    public async Task<bool> TryMakeEagerIdempotencyCheckAsync(Envelope envelope, DurabilitySettings settings,
        CancellationToken cancellation)
    {
        var copy = Envelope.ForPersistedHandled(envelope, settings.Clock.GetUtcNow(), settings);
        try
        {
            await PersistIncomingAsync(copy);
            envelope.WasPersistedInInbox = true;
            envelope.Status = EnvelopeStatus.Handled;
            return true;
        }
        // GH-6306: only a duplicate is a duplicate. StoreIncomingAsync translates the provider's key violation into
        // this exception; anything else is a storage failure that has to fail the message with the real error,
        // where returning false reported it as a DuplicateIncomingEnvelopeException
        catch (DuplicateIncomingEnvelopeException)
        {
            return false;
        }
    }

    /// <summary>
    ///     Does nothing once the transaction is over. A failed message is rolled back again after its handler has
    ///     released the connection, and Npgsql reuses one transaction object per pooled physical connection -- so by
    ///     then this object can be the live transaction of another handler, recognizable by its connection.
    /// </summary>
    public ValueTask RollbackAsync()
    {
        return ReferenceEquals(_tx.Connection, _connection) ? new ValueTask(_tx.RollbackAsync()) : ValueTask.CompletedTask;
    }

    // GH-5665: the saga's history row goes into the saga's own transaction

    public async Task<bool> TryPersistSagaHistoryAsync(SagaHistoryRecord record, CancellationToken token)
    {
        if (_database is not ISagaHistoryDatabase history) return false;

        await history.WriteSagaHistoryAsync(_tx, record, token);
        return true;
    }

    public async Task<bool> TryDeleteSagaHistoryAsync(string sagaType, string sagaId, string? tenantId,
        CancellationToken token)
    {
        if (_database is not ISagaHistoryDatabase history) return false;

        await history.DeleteSagaHistoryAsync(_tx, sagaType, sagaId, tenantId, token);
        return true;
    }

    // GH-6257: an actor's reminder changes go into the actor's own transaction, when it is the main store's
    public async Task<bool> TryApplyActorReminderChangesAsync(IReadOnlyList<ActorReminderChange> changes,
        CancellationToken token)
    {
        if (_database.Actors is not RdbmsActorStore store || _tx.Connection == null) return false;

        await store.ApplyReminderChangesAsync(_tx.Connection, _tx, changes, token);
        return true;
    }
}