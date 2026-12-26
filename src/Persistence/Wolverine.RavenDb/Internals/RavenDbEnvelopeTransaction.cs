using Raven.Client.Documents.Session;
using Raven.Client.Exceptions.Documents.Session;
using Wolverine.Persistence.Durability;
using Wolverine.Runtime;
using Wolverine.Transports;

namespace Wolverine.RavenDb.Internals;

public class RavenDbEnvelopeTransaction : IEnvelopeTransaction, Wolverine.Actors.IActorReminderTransaction
{
    private readonly int _nodeId;
    private readonly RavenDbMessageStore _store;
    private readonly MessageContext _context;

    // GH-5016: owned by any node (0) under ServerlessWithOutbox, which has no node record to own them. GH-5038:
    // otherwise this node, like every other store, rather than whatever the envelope was stamped with
    private readonly int _outgoingOwnerId;

    public RavenDbEnvelopeTransaction(IAsyncDocumentSession session, MessageContext context)
    {
        if (context.Storage is RavenDbMessageStore store)
        {
            _store = store;
            _nodeId = context.Runtime.Options.Durability.AssignedNodeNumber;
            _outgoingOwnerId = context.Runtime.Options.Durability.OutgoingOwnerId;
        }
        else
        {
            throw new InvalidOperationException(
                "This Wolverine application is not using RavenDb as the backing message persistence");
        }

        _context = context;
        Session = session;
        Session.Advanced.OnBeforeStore += startOwnershipClock;
    }

    private void startOwnershipClock(object? sender, BeforeStoreEventArgs args)
    {
        // A handler can stage a child long before it saves. Once saved, the document has a
        // change vector and subsequent edits must leave the receiver's clock alone.
        if (args.Entity is IncomingMessage { LastOwnershipAt: not null } child &&
            Session.Advanced.GetChangeVectorFor(child) == null)
        {
            child.LastOwnershipAt = _store.Clock.GetUtcNow();
        }
    }

    /// <summary>
    /// GH-6824. True once the incoming envelope's mark as Handled was put into <see cref="Session" />
    /// </summary>
    internal bool InboxMarkQueued { get; private set; }

    /// <summary>
    /// GH-6824. Put the mark of the incoming envelope as Handled into <see cref="Session" />, so the next
    /// <c>SaveChangesAsync()</c> commits it in the same batch as the handler's own work, as PostgreSQL commits it in the
    /// handler's transaction. Saved on its own afterwards, a process that died in between left the work committed and
    /// the envelope Incoming, and recovery ran the handler again. The same rules as the relational stores decide when
    /// the handler's commit carries the mark
    /// </summary>
    internal void QueueInboxMark()
    {
        if (InboxMarkQueued) return;

        var envelope = _context.Envelope;

        // No envelope is an HTTP request, and no destination is nothing a listener received
        if (envelope?.Destination == null) return;

        // Only a durable endpoint has an inbox document to mark
        if (!envelope.WasPersistedInInbox) return;

        // The eager idempotency check stored this execution's document already Handled, in this session
        if (envelope.Status == EnvelopeStatus.Handled) return;

        // F13: a handler that rescheduled its envelope handed the document back as Scheduled
        if (_context.HasRescheduledEnvelope) return;

        // GH-5045: only when this store holds the document
        if (!envelope.InboxRowIsIn(_store, _context.Runtime.Storage)) return;

        Session.Advanced.Defer(_store.BuildMarkAsHandledCommand(envelope));
        InboxMarkQueued = true;
    }

    /// <summary>
    /// GH-6824. Called once the session that carried the mark is saved: the envelope is Handled, so
    /// DurableReceiver does not mark it a second time
    /// </summary>
    internal void AfterCommit()
    {
        if (!InboxMarkQueued || _context.Envelope == null) return;
        _context.Envelope.Status = EnvelopeStatus.Handled;
    }
    
    public async Task<bool> TryMakeEagerIdempotencyCheckAsync(Envelope envelope, DurabilitySettings settings,
        CancellationToken cancellation)
    {
        var copy = Envelope.ForPersistedHandled(envelope, settings.Clock.GetUtcNow(), settings);
        try
        {
            // GH-6316: StoreAsync replaces a document that is already there, so the write alone never failed for
            // an envelope that was handled before. Look for it first, then store the Handled document as one that
            // must not exist yet, so a concurrent attempt that got past the look fails at SaveChangesAsync with a
            // ConcurrencyException instead of overwriting the first one's document
            if (await Session.Advanced.ExistsAsync(_store.IdentityFor(copy), cancellation))
            {
                return false;
            }

            await _store.StoreIncomingAsync(Session, copy, mustNotExist: true);
            envelope.WasPersistedInInbox = true;
            envelope.Status = EnvelopeStatus.Handled;
            return true;
        }
        // GH-6306: only a duplicate is a duplicate. The session refuses a second document with the same id; any other
        // failure propagates as itself rather than being reported as a DuplicateIncomingEnvelopeException
        catch (NonUniqueObjectException)
        {
            return false;
        }
    }

    public IAsyncDocumentSession Session { get; }

    /// <summary>
    ///     GH-6952. Queue an actor's reminder changes in the session that saves the actor, so both commit in one save. Only
    ///     when that session writes to the message store's own database: otherwise the actor runtime writes them right
    ///     after the commit
    /// </summary>
    public async Task<bool> TryApplyActorReminderChangesAsync(IReadOnlyList<Wolverine.Actors.ActorReminderChange> changes,
        CancellationToken token)
    {
        if (!_store.Actors.Enabled || !_store.SharesDatabaseWith(Session)) return false;

        await RavenDbActorStore.ApplyReminderChangesAsync(Session, changes, token).ConfigureAwait(false);
        return true;
    }

    public Task PersistOutgoingAsync(Envelope envelope)
    {
        return Session.StoreAsync(buildOutgoing(envelope));
    }

    public async Task PersistOutgoingAsync(Envelope[] envelopes)
    {
        foreach (var envelope in envelopes)
        {
            await Session.StoreAsync(buildOutgoing(envelope));
        }
    }

    private OutgoingMessage buildOutgoing(Envelope envelope)
    {
        return new OutgoingMessage(envelope) { OwnerId = _outgoingOwnerId };
    }

    public Task PersistIncomingAsync(Envelope envelope)
    {
        return _store.StoreIncomingAsync(Session, envelope);
    }

    public ValueTask RollbackAsync()
    {
        Session.Advanced.OnBeforeStore -= startOwnershipClock;
        return ValueTask.CompletedTask;
    }
}
