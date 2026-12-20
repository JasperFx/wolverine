using System.Net;
using Microsoft.Azure.Cosmos;
using Wolverine.Persistence.Durability;
using Wolverine.Runtime;

namespace Wolverine.CosmosDb.Internals;

public class CosmosDbEnvelopeTransaction : IEnvelopeTransaction
{
    private readonly int _nodeId;
    private readonly CosmosDbMessageStore _store;

    // GH-5016: owned by any node (0) under ServerlessWithOutbox, which has no node record to own them
    private readonly int _outgoingOwnerId;

    public CosmosDbEnvelopeTransaction(Container container, MessageContext context)
    {
        if (context.Storage is CosmosDbMessageStore store)
        {
            _store = store;
            _nodeId = context.Runtime.Options.Durability.AssignedNodeNumber;
            _outgoingOwnerId = context.Runtime.Options.Durability.OutgoingOwnerId;
        }
        else
        {
            throw new InvalidOperationException(
                "This Wolverine application is not using CosmosDb as the backing message persistence");
        }

        Container = container;
    }

    public Container Container { get; }

    public async Task<bool> TryMakeEagerIdempotencyCheckAsync(Envelope envelope, DurabilitySettings settings,
        CancellationToken cancellation)
    {
        var copy = Envelope.ForPersistedHandled(envelope, settings.Clock.GetUtcNow(), settings);
        try
        {
            // GH-6316: a create, not an upsert. An upsert overwrites a document that is already there and never
            // raises the 409 Conflict this check relies on, so a redelivered message was handled again
            var incoming = new IncomingMessage(copy, _store);
            await Container.CreateItemAsync(incoming, new PartitionKey(incoming.PartitionKey),
                cancellationToken: cancellation);
            envelope.WasPersistedInInbox = true;
            envelope.Status = EnvelopeStatus.Handled;
            return true;
        }
        // GH-6306: only a duplicate is a duplicate (409 Conflict). Any other failure -- throttling, a lost connection,
        // a bad document -- propagates as itself rather than being reported as a DuplicateIncomingEnvelopeException
        catch (CosmosException e) when (e.StatusCode == HttpStatusCode.Conflict)
        {
            return false;
        }
    }

    public async Task PersistOutgoingAsync(Envelope envelope)
    {
        var outgoing = new OutgoingMessage(envelope)
        {
            OwnerId = _outgoingOwnerId
        };
        await Container.UpsertItemAsync(outgoing, new PartitionKey(outgoing.PartitionKey));
    }

    public async Task PersistOutgoingAsync(Envelope[] envelopes)
    {
        foreach (var envelope in envelopes)
        {
            await PersistOutgoingAsync(envelope);
        }
    }

    public async Task PersistIncomingAsync(Envelope envelope)
    {
        var incoming = new IncomingMessage(envelope, _store);
        await Container.UpsertItemAsync(incoming, new PartitionKey(incoming.PartitionKey));
    }

    public ValueTask RollbackAsync()
    {
        return ValueTask.CompletedTask;
    }
}
