using Raven.Client.Documents.Session;
using Raven.Client.Exceptions.Documents.Session;
using Wolverine.Persistence.Durability;
using Wolverine.Runtime;
using Wolverine.Transports;

namespace Wolverine.RavenDb.Internals;

public class RavenDbEnvelopeTransaction : IEnvelopeTransaction
{
    private readonly int _nodeId;
    private readonly RavenDbMessageStore _store;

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

        Session = session;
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
        return ValueTask.CompletedTask;
    }
}