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

    // GH-6827: every document this unit of work wrote before its commit, by id and partition key
    private readonly List<(string Id, string PartitionKey)> _written = new();
    private readonly object _writtenLock = new();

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
        var copy = Envelope.ForPersistedHandled(envelope, DateTimeOffset.UtcNow, settings);
        try
        {
            // GH-6316: a create, not an upsert. An upsert overwrites a document that is already there and never
            // raises the 409 Conflict this check relies on, so a redelivered message was handled again
            var incoming = new IncomingMessage(copy, _store);
            await Container.CreateItemAsync(incoming, new PartitionKey(incoming.PartitionKey),
                cancellationToken: cancellation);
            track(incoming.Id, incoming.PartitionKey);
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
        track(outgoing.Id, outgoing.PartitionKey);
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
        track(incoming.Id, incoming.PartitionKey);
    }

    private void track(string id, string partitionKey)
    {
        lock (_writtenLock)
        {
            _written.Add((id, partitionKey));
        }
    }

    /// <summary>
    /// GH-6827. The unit of work reached its commit: the handler's writes are done and its outgoing messages
    /// are about to be flushed, so what it wrote is kept
    /// </summary>
    internal void Committed()
    {
        lock (_writtenLock)
        {
            _written.Clear();
        }
    }

    /// <summary>
    /// GH-6827. Cosmos DB has no transaction around a handler, so each document was written as soon as
    /// Wolverine had it. When the attempt fails before its commit, they are deleted here, as a rolled back transaction
    /// takes them out on PostgreSQL: the Handled document of the Eager idempotency check, which otherwise made the
    /// retry of this very message a duplicate of itself, and the outbox and scheduled documents, which recovery would
    /// otherwise have sent for a handler that never finished. A process that dies before this runs still leaves them
    /// behind; see the CosmosDB durability guarantees in the documentation
    /// </summary>
    public async ValueTask RollbackAsync()
    {
        (string Id, string PartitionKey)[] written;
        lock (_writtenLock)
        {
            written = _written.ToArray();
            _written.Clear();
        }

        foreach (var (id, partitionKey) in written)
        {
            try
            {
                await Container.DeleteItemAsync<object>(id, new PartitionKey(partitionKey));
            }
            catch (CosmosException e) when (e.StatusCode == HttpStatusCode.NotFound)
            {
                // Already gone
            }
        }
    }
}
