using System.Net;
using Microsoft.Azure.Cosmos;
using Wolverine.Persistence.Durability.ScheduledMessageManagement;
using Wolverine.Runtime.Serialization;

namespace Wolverine.CosmosDb.Internals;

/// <summary>
/// GH-6205. Scheduled messages still waiting, unsent, in the outbox, for cancelling and rescheduling them before the
/// sending agent hands them to a broker that schedules natively. A change is written against the ETag the owner was
/// read with, and only while the expected node still owns the document, so a claim in between fails it
/// </summary>
public partial class CosmosDbMessageStore : IOutboxScheduledMessages
{
    public async Task<IReadOnlyList<Envelope>> LoadOutgoingForScheduledChangesAsync(ScheduledMessageQuery query,
        CancellationToken token)
    {
        // Across every destination partition: the outbox is partitioned by destination, and the query names none
        var conditions = new List<string> { "c.docType = @docType" };

        if (query.MessageIds.Length > 0)
        {
            conditions.Add("ARRAY_CONTAINS(@ids, c.id)");
        }

        if (query.MessageType != null)
        {
            conditions.Add("c.messageType = @messageType");
        }

        var definition = new QueryDefinition($"SELECT * FROM c WHERE {string.Join(" AND ", conditions)}")
            .WithParameter("@docType", DocumentTypes.Outgoing);

        if (query.MessageIds.Length > 0)
        {
            definition = definition.WithParameter("@ids", query.MessageIds.Select(outgoingId).ToArray());
        }

        if (query.MessageType != null)
        {
            definition = definition.WithParameter("@messageType", query.MessageType);
        }

        var outgoing = await queryOutgoingAsync(definition, null, token);
        return outgoing.Select(x => x.Read()).ToList();
    }

    public async Task<bool> TryDeleteOutgoingAsync(Guid envelopeId, int ownerId, CancellationToken token)
    {
        var document = await findOutgoingAsync(envelopeId, null, token);
        if (document == null || document.OwnerId != ownerId) return false;

        try
        {
            await _container.DeleteItemAsync<OutgoingMessage>(document.Id, new PartitionKey(document.PartitionKey),
                new ItemRequestOptions { IfMatchEtag = document.ETag }, token);
            return true;
        }
        catch (CosmosException e) when (e.StatusCode is HttpStatusCode.PreconditionFailed or HttpStatusCode.NotFound)
        {
            // Claimed, changed or deleted since it was read
            return false;
        }
    }

    public async Task<bool> TryReplaceOutgoingAsync(Envelope envelope, int ownerId, CancellationToken token)
    {
        var document = await findOutgoingAsync(envelope.Id, envelope.Destination, token);
        if (document == null || document.OwnerId != ownerId) return false;

        document.Body = EnvelopeSerializer.Serialize(envelope);

        try
        {
            await _container.ReplaceItemAsync(document, document.Id, new PartitionKey(document.PartitionKey),
                new ItemRequestOptions { IfMatchEtag = document.ETag }, token);
            return true;
        }
        catch (CosmosException e) when (e.StatusCode is HttpStatusCode.PreconditionFailed or HttpStatusCode.NotFound)
        {
            // Claimed, changed or deleted since it was read
            return false;
        }
    }

    public async Task<IReadOnlyList<Envelope>> LoadClaimedOutgoingAsync(Envelope[] claimed, int ownerId)
    {
        if (claimed.Length == 0) return claimed;

        var token = _options.Durability.Cancellation;
        var results = new List<Envelope>(claimed.Length);

        // The recovery claims a page for one destination, so this is one query against one partition in practice
        foreach (var partition in claimed.GroupBy(x => x.Destination?.ToString() ?? DocumentTypes.SystemPartition))
        {
            var definition = new QueryDefinition(
                    "SELECT * FROM c WHERE c.docType = @docType AND c.ownerId = @ownerId AND ARRAY_CONTAINS(@ids, c.id)")
                .WithParameter("@docType", DocumentTypes.Outgoing)
                .WithParameter("@ownerId", ownerId)
                .WithParameter("@ids", partition.Select(x => outgoingId(x.Id)).ToArray());

            var outgoing = await queryOutgoingAsync(definition, partition.Key, token);
            results.AddRange(outgoing.Select(x => x.Read()));
        }

        return results;
    }

    private static string outgoingId(Guid envelopeId) => $"outgoing|{envelopeId}";

    /// <summary>
    /// The outgoing document of this envelope id, with the ETag it was read at. A point read when the destination, and
    /// so the partition, is known, else a query across partitions
    /// </summary>
    private async Task<OutgoingMessage?> findOutgoingAsync(Guid envelopeId, Uri? destination, CancellationToken token)
    {
        var id = outgoingId(envelopeId);

        if (destination != null)
        {
            try
            {
                var response = await _container.ReadItemAsync<OutgoingMessage>(id,
                    new PartitionKey(destination.ToString()), cancellationToken: token);
                return response.Resource;
            }
            catch (CosmosException e) when (e.StatusCode == HttpStatusCode.NotFound)
            {
                return null;
            }
        }

        var definition = new QueryDefinition("SELECT * FROM c WHERE c.docType = @docType AND c.id = @id")
            .WithParameter("@docType", DocumentTypes.Outgoing)
            .WithParameter("@id", id);

        var found = await queryOutgoingAsync(definition, null, token);
        return found.FirstOrDefault();
    }

    private async Task<List<OutgoingMessage>> queryOutgoingAsync(QueryDefinition definition, string? partitionKey,
        CancellationToken token)
    {
        var requestOptions = partitionKey == null
            ? null
            : new QueryRequestOptions { PartitionKey = new PartitionKey(partitionKey) };

        var results = new List<OutgoingMessage>();
        using var iterator = _container.GetItemQueryIterator<OutgoingMessage>(definition, requestOptions: requestOptions);
        while (iterator.HasMoreResults)
        {
            var response = await iterator.ReadNextAsync(token);
            results.AddRange(response);
        }

        return results;
    }
}
