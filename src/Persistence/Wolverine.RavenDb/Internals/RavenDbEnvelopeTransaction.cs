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
        var copy = Envelope.ForPersistedHandled(envelope, DateTimeOffset.UtcNow, settings);
        try
        {
            await PersistIncomingAsync(copy);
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