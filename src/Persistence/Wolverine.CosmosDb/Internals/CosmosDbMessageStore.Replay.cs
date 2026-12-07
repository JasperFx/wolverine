using System.Net;
using Microsoft.Azure.Cosmos;
using Microsoft.Extensions.Logging;
using Wolverine.Runtime.Serialization;
using Wolverine.Transports;

namespace Wolverine.CosmosDb.Internals;

public partial class CosmosDbMessageStore
{
    /// <summary>
    /// GH-6154. Moves every replayable dead letter back into the inbox, unowned, where the durability agent recovers
    /// it like any other incoming message. <see cref="ReplayMatchingAsync" /> and <see cref="EditAndReplayAsync" />
    /// only mark a dead letter replayable; until this existed nothing in Cosmos DB moved it, so a replay never ran
    /// the message. The relational stores do the same in <c>MoveReplayableErrorMessagesToIncomingOperation</c>, and
    /// RavenDB in its <c>DeadLetterQueueReplayer</c>
    /// </summary>
    /// <remarks>
    /// The inbox document and the dead letter are in different partitions, so there is no <c>TransactionalBatch</c>
    /// to make the move atomic. The inbox document is written FIRST and the dead letter deleted second: a failure in
    /// between leaves the message in both places, a duplicate, never a loss. The dead letter is only deleted if it
    /// has not changed since it was read, so a dead letter edited again or archived in the meantime is left for the
    /// next pass rather than dropped
    /// </remarks>
    /// <returns>How many dead letters were moved</returns>
    internal async Task<int> MoveReplayableDeadLettersToIncomingAsync(ILogger logger, CancellationToken token)
    {
        if (HasDisposed) return 0;

        var partition = new PartitionKey(DocumentTypes.DeadLetterPartition);

        // An archived dead letter is never replayed, as for the other stores
        var query = new QueryDefinition(
                $"SELECT * FROM c WHERE c.docType = @docType AND c.replayable = true AND {NotArchived}")
            .WithParameter("@docType", DocumentTypes.DeadLetter);

        var replayable = new List<DeadLetterMessage>();
        using (var iterator = _container.GetItemQueryIterator<DeadLetterMessage>(query,
                   requestOptions: new QueryRequestOptions { PartitionKey = partition }))
        {
            while (iterator.HasMoreResults)
            {
                var response = await iterator.ReadNextAsync(token);
                replayable.AddRange(response);
            }
        }

        var moved = 0;
        foreach (var deadLetter in replayable)
        {
            Envelope envelope;
            try
            {
                envelope = EnvelopeSerializer.Deserialize(deadLetter.Body);
            }
            catch (Exception e)
            {
                logger.LogError(e,
                    "Unable to replay dead letter {DeadLetterId} for envelope {EnvelopeId} because its stored envelope could not be read",
                    deadLetter.Id, deadLetter.EnvelopeId);
                continue;
            }

            // The same inbox row MoveReplayableErrorMessagesToIncomingOperation writes: incoming, owned by any node,
            // not scheduled, and no attempts yet
            envelope.Status = EnvelopeStatus.Incoming;
            envelope.OwnerId = TransportConstants.AnyNode;
            envelope.Attempts = 0;
            envelope.ScheduledTime = null;

            var incoming = new IncomingMessage(envelope, this);
            await _container.UpsertItemAsync(incoming, new PartitionKey(incoming.PartitionKey),
                cancellationToken: token);

            try
            {
                await _container.DeleteItemAsync<DeadLetterMessage>(deadLetter.Id, partition,
                    deadLetter.ETag == null ? null : new ItemRequestOptions { IfMatchEtag = deadLetter.ETag }, token);
            }
            catch (CosmosException e) when (e.StatusCode == HttpStatusCode.NotFound)
            {
                // Already gone
            }
            catch (CosmosException e) when (e.StatusCode == HttpStatusCode.PreconditionFailed)
            {
                // Changed since it was read. The next pass takes it from here
                continue;
            }

            moved++;
        }

        return moved;
    }
}
