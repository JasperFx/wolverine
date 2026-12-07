using System.Net;
using Microsoft.Azure.Cosmos;
using Wolverine.Persistence.Durability;
using Wolverine.Transports;

namespace Wolverine.CosmosDb.Internals;

public partial class CosmosDbMessageStore : IMessageOutbox
{
    public async Task<IReadOnlyList<Envelope>> LoadOutgoingAsync(Uri destination)
    {
        // GH-6204. Only the rows no node owns, a page at a time, as the relational stores do. A row a live node owns is
        // that node's to send: its durable sending agent may be holding it while the broker is down, or sending it
        // right now, and recovering it here as well sent the message twice
        var partitionKey = destination.ToString();
        var queryText =
            $"SELECT TOP {_options.Durability.RecoveryBatchSize} * FROM c WHERE c.docType = @docType AND c.destination = @destination AND c.ownerId = @anyNode";
        var query = new QueryDefinition(queryText)
            .WithParameter("@docType", DocumentTypes.Outgoing)
            .WithParameter("@destination", destination.ToString())
            .WithParameter("@anyNode", TransportConstants.AnyNode);

        var results = new List<Envelope>();
        using var iterator = _container.GetItemQueryIterator<OutgoingMessage>(query,
            requestOptions: new QueryRequestOptions
            {
                PartitionKey = new PartitionKey(partitionKey)
            });

        while (iterator.HasMoreResults)
        {
            var response = await iterator.ReadNextAsync();
            results.AddRange(response.Select(x => x.Read()));
        }

        return results;
    }

    public async Task StoreOutgoingAsync(Envelope envelope, int ownerId)
    {
        var outgoing = new OutgoingMessage(envelope)
        {
            OwnerId = ownerId
        };

        await _container.UpsertItemAsync(outgoing, new PartitionKey(outgoing.PartitionKey));

        // GH-4371. Nothing on Cosmos DB reads this today -- there is no Cosmos queue transport -- but
        // the flag means "this envelope is in the outbox", and a store that has written the row and
        // reports otherwise is wrong. Oracle carried exactly that lie until its queue sender's move
        // branch turned out to have been unreachable for its whole life.
        envelope.WasPersistedInOutbox = true;
    }

    // Azure Cosmos DB's own limits on a TransactionalBatch: at most 100 operations, and 2MB of
    // payload. The operation cap is not the binding one here -- an Envelope body can be 100KB, so a
    // full batch of 100 would be 10MB. The byte budget is deliberately under the documented 2MB to
    // leave room for the JSON envelope around each body.
    private const int MaximumBatchOperations = 100;
    private const int MaximumBatchBytes = 1_500_000;

    /// <summary>
    /// GH-4369. A TransactionalBatch is ONE request to Cosmos instead of one per envelope, which is
    /// the round trip that costs most on this store -- every upsert is a network call with its own RU
    /// charge.
    ///
    /// <para>
    /// A transactional batch must be single-partition, so this groups by partition key rather than
    /// assuming one. In practice a coalesced batch comes from a single <c>DurableSendingAgent</c> and
    /// therefore a single destination, which IS the partition key -- but "in practice" is not a
    /// constraint the storage layer gets to rely on.
    /// </para>
    ///
    /// <para>
    /// Both Cosmos batch limits are enforced up front rather than discovered as a 413 at runtime. A
    /// batch that fails for any other reason surfaces to the caller, whose coalescer retries each
    /// envelope on its own -- and an upsert is idempotent, so a partially-observed failure cannot
    /// double-write.
    /// </para>
    /// </summary>
    public async Task StoreOutgoingAsync(IReadOnlyList<Envelope> envelopes, int ownerId)
    {
        if (envelopes.Count == 0) return;

        if (envelopes.Count == 1)
        {
            await StoreOutgoingAsync(envelopes[0], ownerId);
            return;
        }

        var messages = new List<OutgoingMessage>(envelopes.Count);
        foreach (var envelope in envelopes)
        {
            messages.Add(new OutgoingMessage(envelope) { OwnerId = ownerId });
        }

        foreach (var partition in messages.GroupBy(x => x.PartitionKey))
        {
            foreach (var chunk in chunkForBatching(partition))
            {
                if (chunk.Count == 1)
                {
                    await _container.UpsertItemAsync(chunk[0], new PartitionKey(chunk[0].PartitionKey));
                    continue;
                }

                var batch = _container.CreateTransactionalBatch(new PartitionKey(partition.Key));
                foreach (var message in chunk)
                {
                    batch.UpsertItem(message);
                }

                using var response = await batch.ExecuteAsync();
                if (!response.IsSuccessStatusCode)
                {
                    throw new CosmosException(
                        $"Failed to store a batch of {chunk.Count} outgoing envelopes at partition {partition.Key}",
                        response.StatusCode, 0, response.ActivityId, response.RequestCharge);
                }
            }
        }

        foreach (var envelope in envelopes)
        {
            envelope.WasPersistedInOutbox = true;
        }
    }

    /// <summary>
    /// Split one partition's messages into batches that respect BOTH Cosmos limits. A single message
    /// larger than the byte budget goes out on its own and is left to the upsert path, which has no
    /// batch limit to breach.
    /// </summary>
    private static IEnumerable<List<OutgoingMessage>> chunkForBatching(IEnumerable<OutgoingMessage> messages)
    {
        var current = new List<OutgoingMessage>();
        var bytes = 0L;

        foreach (var message in messages)
        {
            var size = message.Body?.Length ?? 0;

            if (current.Count > 0 && (current.Count == MaximumBatchOperations || bytes + size > MaximumBatchBytes))
            {
                yield return current;
                current = new List<OutgoingMessage>();
                bytes = 0;
            }

            current.Add(message);
            bytes += size;
        }

        if (current.Count > 0)
        {
            yield return current;
        }
    }

    /// <summary>
    /// GH-5016. One TransactionalBatch per destination partition rather than one request per envelope, for
    /// the batched delete after an inline send or a durability pass. A batch fails as a whole when any one
    /// document is already gone, so that partition falls back to deleting each document on its own
    /// </summary>
    public async Task DeleteOutgoingAsync(Envelope[] envelopes)
    {
        if (envelopes.Length == 1)
        {
            await DeleteOutgoingAsync(envelopes[0]);
            return;
        }

        foreach (var partition in envelopes.GroupBy(x => x.Destination?.ToString() ?? DocumentTypes.SystemPartition))
        {
            foreach (var chunk in partition.Chunk(MaximumBatchOperations))
            {
                if (chunk.Length > 1)
                {
                    var batch = _container.CreateTransactionalBatch(new PartitionKey(partition.Key));
                    foreach (var envelope in chunk)
                    {
                        batch.DeleteItem($"outgoing|{envelope.Id}");
                    }

                    using var response = await batch.ExecuteAsync();
                    if (response.IsSuccessStatusCode) continue;
                }

                foreach (var envelope in chunk)
                {
                    await DeleteOutgoingAsync(envelope);
                }
            }
        }
    }

    public async Task DeleteOutgoingAsync(Envelope envelope)
    {
        var id = $"outgoing|{envelope.Id}";
        var partitionKey = envelope.Destination?.ToString() ?? DocumentTypes.SystemPartition;
        try
        {
            await _container.DeleteItemAsync<OutgoingMessage>(id, new PartitionKey(partitionKey));
        }
        catch (CosmosException e) when (e.StatusCode == HttpStatusCode.NotFound)
        {
            // Already gone
        }
    }

    public async Task DiscardAndReassignOutgoingAsync(Envelope[] discards, Envelope[] reassigned, int nodeId)
    {
        foreach (var discard in discards)
        {
            await DeleteOutgoingAsync(discard);
        }

        foreach (var envelope in reassigned)
        {
            var id = $"outgoing|{envelope.Id}";
            var partitionKey = envelope.Destination?.ToString() ?? DocumentTypes.SystemPartition;
            try
            {
                var response =
                    await _container.ReadItemAsync<OutgoingMessage>(id, new PartitionKey(partitionKey));
                var message = response.Resource;

                // Releasing rows back to any node (a sending agent letting go of what it holds, or a recovery that
                // stopped part way) is unconditional, as it always was
                if (nodeId == TransportConstants.AnyNode)
                {
                    message.OwnerId = nodeId;
                    await _container.ReplaceItemAsync(message, id, new PartitionKey(partitionKey));
                    continue;
                }

                // GH-6204. The outbox recovery claiming a row it read as unowned takes it only while it is still
                // unowned, and writes the claim against the ETag it read the owner with. Two nodes recovering the same
                // destination at once both read the same unowned rows, and an unconditional replace let the second take
                // the row from the first after the first had read its claim back and started sending, so both sent.
                // The recovery reads back what this node actually owns, and sends only that
                if (message.OwnerId != TransportConstants.AnyNode) continue;

                message.OwnerId = nodeId;
                await _container.ReplaceItemAsync(message, id, new PartitionKey(partitionKey),
                    new ItemRequestOptions { IfMatchEtag = message.ETag });
            }
            catch (CosmosException e) when (e.StatusCode is HttpStatusCode.NotFound or HttpStatusCode.PreconditionFailed)
            {
                // Already gone, or claimed, cancelled or rescheduled since it was read
            }
        }
    }
}
