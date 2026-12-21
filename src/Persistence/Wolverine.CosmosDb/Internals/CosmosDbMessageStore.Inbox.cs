using System.Net;
using Microsoft.Azure.Cosmos;
using Wolverine.Persistence.Durability;
using Wolverine.Runtime.Serialization;
using Wolverine.Transports;

namespace Wolverine.CosmosDb.Internals;

public partial class CosmosDbMessageStore : IMessageInbox
{
    public Task ScheduleExecutionAsync(Envelope envelope)
    {
        // GH-5312: the body is the serialized envelope, headers included. A retry changes the headers -- the
        // failed attempt's activity id (GH-4398) rides in one -- so it is rewritten with the rest
        var body = EnvelopeSerializer.Serialize(envelope);

        return updateIncomingAsync(envelope, message =>
        {
            // GH-4216: a Handled document is never resurrected by a late retry booking. It is the dedup
            // window's record that the message completed
            if (message.Status == EnvelopeStatus.Handled) return false;

            message.ExecutionTime = envelope.ScheduledTime;
            message.Status = EnvelopeStatus.Scheduled;
            message.Attempts = envelope.Attempts;
            message.OwnerId = 0;
            message.Body = body;
            return true;
        });
    }

    public Task DeleteIncomingEnvelopeAsync(Envelope envelope)
    {
        return deleteIncomingAsync(envelope);
    }

    public async Task MoveToDeadLetterStorageAsync(Envelope envelope, Exception? exception)
    {
        var dlq = new DeadLetterMessage(envelope, exception, _options.Durability.DeadLetterFingerprinter, _options.Durability.Clock)
        {
            // GH-6153. Includes the destination under MessageIdentity.IdAndDestination
            Id = DeadLetterIdFor(envelope)
        };

        if (envelope.DeliverBy.HasValue)
        {
            dlq.ExpirationTime = envelope.DeliverBy.Value;
        }
        else
        {
            dlq.ExpirationTime = _options.Durability.Clock.GetUtcNow().Add(_options.Durability.DeadLetterQueueExpiration);
        }

        await _container.UpsertItemAsync(dlq, new PartitionKey(DocumentTypes.DeadLetterPartition));

        await deleteIncomingAsync(envelope);
    }

    public Task IncrementIncomingEnvelopeAttemptsAsync(Envelope envelope)
    {
        return updateIncomingAsync(envelope, message =>
        {
            message.Attempts = envelope.Attempts;
            return true;
        });
    }

    public async Task StoreIncomingAsync(Envelope envelope)
    {
        var incoming = new IncomingMessage(envelope, this);
        try
        {
            await _container.CreateItemAsync(incoming, new PartitionKey(incoming.PartitionKey));
        }
        catch (CosmosException e) when (e.StatusCode == HttpStatusCode.Conflict)
        {
            throw new DuplicateIncomingEnvelopeException(envelope);
        }
    }

    public async Task StoreIncomingAsync(IReadOnlyList<Envelope> envelopes)
    {
        var duplicates = new List<Envelope>();
        foreach (var envelope in envelopes)
        {
            var incoming = new IncomingMessage(envelope, this);
            try
            {
                await _container.CreateItemAsync(incoming, new PartitionKey(incoming.PartitionKey));
            }
            catch (CosmosException e) when (e.StatusCode == HttpStatusCode.Conflict)
            {
                duplicates.Add(envelope);
            }
        }

        if (duplicates.Count > 0)
        {
            // GH-5123. There is no transaction across partitions, so the fresh envelopes above are already stored.
            // DurableReceiver re-runs the whole batch one envelope at a time after this exception, and storing one
            // of those a second time reads as a duplicate of itself: settled with the broker, never handled. Mark
            // what landed so that path acknowledges and handles it instead. An intra-batch copy of a fresh
            // envelope is in duplicates, so it stays unmarked and is settled as the duplicate it is.
            // By reference: Envelope equality is by id, and the copy and the original share one
            foreach (var envelope in envelopes)
            {
                if (!duplicates.Any(x => ReferenceEquals(x, envelope))) envelope.WasPersistedInInbox = true;
            }

            // Surface so DurableReceiver completes only the actual duplicates at the
            // listener and re-pipelines the fresh ones; silently swallowing would
            // route every envelope (including the duplicate) to the handler.
            throw new DuplicateIncomingEnvelopeException(duplicates);
        }
    }

    public async Task<bool> ExistsAsync(Envelope envelope, CancellationToken cancellation)
    {
        return await readIncomingAsync(envelope, cancellation) != null;
    }

    // GH-5049. Same identity as ExistsAsync, but only a document the inbox has finished with counts
    public async Task<bool> IsHandledAsync(Envelope envelope, CancellationToken cancellation)
    {
        return await readIncomingAsync(envelope, cancellation) is var (message, _) &&
               message.Status == EnvelopeStatus.Handled;
    }

    public async Task RescheduleExistingEnvelopeForRetryAsync(Envelope envelope)
    {
        envelope.Status = EnvelopeStatus.Scheduled;
        envelope.OwnerId = TransportConstants.AnyNode;

        // GH-4216. This was INSERT-only, so it threw DuplicateIncomingEnvelopeException whenever a document already
        // existed for the identity -- the normal case this method exists for (GH-2462 / GH-2823 on the relational
        // stores). Update first, insert only when nothing is there, and leave a Handled document alone: the
        // message already completed, so a retry booked after the fact is discarded
        if (await readIncomingAsync(envelope) is not var (message, _))
        {
            await StoreIncomingAsync(envelope);
            return;
        }

        if (message.Status == EnvelopeStatus.Handled)
        {
            return;
        }

        await ScheduleExecutionAsync(envelope);
    }

    public Task MarkIncomingEnvelopeAsHandledAsync(Envelope envelope)
    {
        return updateIncomingAsync(envelope, message =>
        {
            // GH-5423 / GH-6781: a document another execution already marked keeps its KeepUntil and owner, as it
            // does on the other stores
            if (message.Status == EnvelopeStatus.Handled) return false;

            message.Status = EnvelopeStatus.Handled;

            // GH-4784: a Handled document is kept only for idempotency and nothing recovers it, so it has
            // no owner -- the same as a document inserted already Handled (Envelope.ForPersistedHandled).
            // Every CosmosDb query that reads ownerId or drives recovery/cleanup is status-filtered, so
            // releasing the owner here cannot make a retained document look recoverable.
            message.OwnerId = TransportConstants.AnyNode;
            message.KeepUntil = _options.Durability.Clock.GetUtcNow().Add(_options.Durability.KeepAfterMessageHandling);
            return true;
        });
    }

    public async Task MarkIncomingEnvelopeAsHandledAsync(IReadOnlyList<Envelope> envelopes)
    {
        foreach (var envelope in envelopes)
        {
            await MarkIncomingEnvelopeAsHandledAsync(envelope);
        }
    }

    public async Task ReleaseIncomingAsync(int ownerId, Uri receivedAt)
    {
        // GH-5059. Under IdOnly a document is partitioned by its identity, not by the address it was received at, and
        // documents written before that are still in the address's partition, so the query runs across partitions.
        // Under IdAndDestination every document for the address is in its partition. Each one is replaced in the
        // partition it is actually in
        var queryText =
            "SELECT * FROM c WHERE c.docType = @docType AND c.ownerId = @ownerId AND c.receivedAt = @receivedAt";
        var query = new QueryDefinition(queryText)
            .WithParameter("@docType", DocumentTypes.Incoming)
            .WithParameter("@ownerId", ownerId)
            .WithParameter("@receivedAt", receivedAt.ToString());

        using var iterator = _container.GetItemQueryIterator<IncomingMessage>(query,
            requestOptions: _options.Durability.MessageIdentity == MessageIdentity.IdOnly
                ? null
                : new QueryRequestOptions { PartitionKey = new PartitionKey(receivedAt.ToString()) });

        while (iterator.HasMoreResults)
        {
            var response = await iterator.ReadNextAsync();
            foreach (var message in response)
            {
                await releaseAsync(message, ownerId);
            }
        }
    }

    /// <summary>
    /// GH-6828. Release one document the query found, only as long as it is still this owner's and not Handled.
    /// A plain replace of the queried copy overwrote a mark as Handled that landed after the query, and recovery then
    /// ran the message again
    /// </summary>
    private async Task releaseAsync(IncomingMessage message, int ownerId)
    {
        const int maximumAttempts = 10;
        var partition = new PartitionKey(message.PartitionKey);
        for (var attempt = 1; ; attempt++)
        {
            if (message.OwnerId != ownerId || message.Status == EnvelopeStatus.Handled) return;

            message.OwnerId = TransportConstants.AnyNode;
            try
            {
                await _container.ReplaceItemAsync(message, message.Id, partition,
                    new ItemRequestOptions { IfMatchEtag = message.ETag });
                return;
            }
            catch (CosmosException e) when (e.StatusCode == HttpStatusCode.NotFound)
            {
                return;
            }
            catch (CosmosException e) when (e.StatusCode == HttpStatusCode.PreconditionFailed &&
                                            attempt < maximumAttempts)
            {
                try
                {
                    var response = await _container.ReadItemAsync<IncomingMessage>(message.Id, partition);
                    message = response.Resource;
                    message.ETag = response.ETag;
                }
                catch (CosmosException missing) when (missing.StatusCode == HttpStatusCode.NotFound)
                {
                    return;
                }
            }
        }
    }

    /// <summary>
    /// GH-6828. Read the envelope's inbox document, let <paramref name="apply" /> change it, and replace it only if
    /// nothing else changed it since it was read. A plain replace overwrote whatever landed in between, such as another
    /// node's mark as Handled, which put a completed message back to Scheduled or Incoming. When the document did change,
    /// it is read again and <paramref name="apply" /> decides again from what is there now. Returning false from
    /// <paramref name="apply" /> leaves the document alone
    /// </summary>
    private async Task updateIncomingAsync(Envelope envelope, Func<IncomingMessage, bool> apply)
    {
        const int maximumAttempts = 10;
        for (var attempt = 1; ; attempt++)
        {
            if (await readIncomingAsync(envelope) is not var (message, partitionKey))
            {
                // Already gone
                return;
            }

            if (!apply(message)) return;

            try
            {
                await _container.ReplaceItemAsync(message, message.Id, new PartitionKey(partitionKey),
                    new ItemRequestOptions { IfMatchEtag = message.ETag });
                return;
            }
            catch (CosmosException e) when (e.StatusCode == HttpStatusCode.NotFound)
            {
                // Deleted since it was read. Already gone
                return;
            }
            catch (CosmosException e) when (e.StatusCode == HttpStatusCode.PreconditionFailed &&
                                            attempt < maximumAttempts)
            {
                // Changed since it was read, so read it again
            }
        }
    }
}
