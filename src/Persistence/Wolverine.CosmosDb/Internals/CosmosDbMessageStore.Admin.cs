using System.Net;
using Microsoft.Azure.Cosmos;
using Wolverine.Logging;
using Wolverine.Persistence.Durability;

namespace Wolverine.CosmosDb.Internals;

public partial class CosmosDbMessageStore : IMessageStoreAdmin, IReleaseOutgoingOwnership
{
    /// <summary>
    /// GH-4509. Used to throw <c>NotSupportedException</c>, so the built-in <c>clear-handled</c> command
    /// failed outright on this provider — leaving no way to clean up after the fact, on the one store where
    /// handled envelopes were never swept in the first place.
    /// </summary>
    /// <remarks>
    /// The same query the durability agent's <c>tryDeleteExpiredHandledEnvelopes</c> runs, minus the
    /// <c>keepUntil</c> predicate: this is the deliberate "clear them all now" verb, not the timed sweep, so
    /// it is neither batched nor bounded.
    /// </remarks>
    public async Task DeleteAllHandledAsync()
    {
        var query = new QueryDefinition(
                "SELECT c.id, c.partitionKey FROM c WHERE c.docType = @docType AND c.status = @status")
            .WithParameter("@docType", DocumentTypes.Incoming)
            .WithParameter("@status", EnvelopeStatus.Handled);

        using var iterator = _container.GetItemQueryIterator<dynamic>(query);

        while (iterator.HasMoreResults)
        {
            var response = await iterator.ReadNextAsync();
            foreach (var item in response)
            {
                string id = item.id;
                string partitionKey = item.partitionKey;

                try
                {
                    await _container.DeleteItemAsync<dynamic>(id, new PartitionKey(partitionKey));
                }
                catch (CosmosException)
                {
                    // Best effort, matching DeleteByDocTypeAsync
                }
            }
        }
    }

    public async Task ClearAllAsync()
    {
        await DeleteByDocTypeAsync(DocumentTypes.Incoming);
        await DeleteByDocTypeAsync(DocumentTypes.Outgoing);
        await DeleteByDocTypeAsync(DocumentTypes.DeadLetter);
        await DeleteByDocTypeAsync(DocumentTypes.Node);
        await DeleteByDocTypeAsync(DocumentTypes.AgentAssignment);
        await DeleteByDocTypeAsync(DocumentTypes.Lock);
        await DeleteByDocTypeAsync(DocumentTypes.NodeRecord);
        await DeleteByDocTypeAsync(DocumentTypes.AgentRestriction);
        await DeleteByDocTypeAsync(DocumentTypes.NodeSequence);
        await DeleteByDocTypeAsync(DocumentTypes.IdempotencyClaim);

        // GH-6951. A surviving registry document would have a later test load, or refuse to declare, an actor of an
        // earlier one
        if (Actors.Enabled)
        {
            await DeleteByDocTypeAsync(DocumentTypes.ActorReminder);
            await DeleteByDocTypeAsync(DocumentTypes.Actor);
            await DeleteByDocTypeAsync(DocumentTypes.ActorLayout); // GH-6946
        }
    }

    public Task RebuildAsync()
    {
        return ClearAllAsync();
    }

    public async Task<PersistedCounts> FetchCountsAsync()
    {
        var counts = new PersistedCounts();

        counts.DeadLetter = await CountByQueryAsync(
            "SELECT VALUE COUNT(1) FROM c WHERE c.docType = @docType",
            DocumentTypes.DeadLetter);

        counts.Handled = await CountByQueryAsync(
            "SELECT VALUE COUNT(1) FROM c WHERE c.docType = @docType AND c.status = @status",
            DocumentTypes.Incoming, ("@status", EnvelopeStatus.Handled));

        counts.Incoming = await CountByQueryAsync(
            "SELECT VALUE COUNT(1) FROM c WHERE c.docType = @docType AND c.status = @status",
            DocumentTypes.Incoming, ("@status", EnvelopeStatus.Incoming));

        counts.Outgoing = await CountByQueryAsync(
            "SELECT VALUE COUNT(1) FROM c WHERE c.docType = @docType",
            DocumentTypes.Outgoing);

        counts.Scheduled = await CountByQueryAsync(
            "SELECT VALUE COUNT(1) FROM c WHERE c.docType = @docType AND c.status = @status",
            DocumentTypes.Incoming, ("@status", EnvelopeStatus.Scheduled));

        return counts;
    }

    // GH-5671. Grouped by Cosmos DB, so only distinct type names travel back
    public async Task<IReadOnlyList<StoredMessageTypeCount>?> FetchStoredMessageTypesAsync(CancellationToken token)
    {
        var counts = new List<StoredMessageTypeCount>();

        var incoming = new QueryDefinition(
                "SELECT c.messageType AS messageType, c.status AS status, COUNT(1) AS total FROM c " +
                "WHERE c.docType = @docType GROUP BY c.messageType, c.status")
            .WithParameter("@docType", DocumentTypes.Incoming);

        foreach (var row in await readStoredMessageTypesAsync(incoming, token))
        {
            if (row.Status == EnvelopeStatus.Handled || string.IsNullOrEmpty(row.MessageType)) continue;

            counts.Add(new StoredMessageTypeCount(row.MessageType,
                row.Status == EnvelopeStatus.Scheduled ? StoredMessageLocation.Scheduled : StoredMessageLocation.Incoming,
                row.Total));
        }

        var deadLetters = new QueryDefinition(
                "SELECT c.messageType AS messageType, COUNT(1) AS total FROM c " +
                "WHERE c.docType = @docType AND (NOT IS_DEFINED(c.archivedAt) OR IS_NULL(c.archivedAt)) " +
                "GROUP BY c.messageType")
            .WithParameter("@docType", DocumentTypes.DeadLetter);

        foreach (var row in await readStoredMessageTypesAsync(deadLetters, token))
        {
            if (string.IsNullOrEmpty(row.MessageType)) continue;

            counts.Add(new StoredMessageTypeCount(row.MessageType, StoredMessageLocation.DeadLetter, row.Total));
        }

        return counts;
    }

    private async Task<List<StoredMessageTypeRow>> readStoredMessageTypesAsync(QueryDefinition query,
        CancellationToken token)
    {
        var rows = new List<StoredMessageTypeRow>();
        using var iterator = _container.GetItemQueryIterator<StoredMessageTypeRow>(query);
        while (iterator.HasMoreResults)
        {
            var response = await iterator.ReadNextAsync(token);
            rows.AddRange(response);
        }

        return rows;
    }

    internal class StoredMessageTypeRow
    {
        [Newtonsoft.Json.JsonProperty("messageType")]
        [System.Text.Json.Serialization.JsonPropertyName("messageType")]
        public string? MessageType { get; set; }

        [Newtonsoft.Json.JsonProperty("status")]
        [System.Text.Json.Serialization.JsonPropertyName("status")]
        public EnvelopeStatus Status { get; set; }

        [Newtonsoft.Json.JsonProperty("total")]
        [System.Text.Json.Serialization.JsonPropertyName("total")]
        public long Total { get; set; }
    }

    public async Task<IReadOnlyList<Envelope>> AllIncomingAsync()
    {
        var queryText = "SELECT * FROM c WHERE c.docType = @docType";
        var query = new QueryDefinition(queryText)
            .WithParameter("@docType", DocumentTypes.Incoming);

        var results = new List<Envelope>();
        using var iterator = _container.GetItemQueryIterator<IncomingMessage>(query);

        while (iterator.HasMoreResults)
        {
            var response = await iterator.ReadNextAsync();
            results.AddRange(response.Select(m => m.Read()));
        }

        return results;
    }

    public async Task<IReadOnlyList<Envelope>> AllOutgoingAsync()
    {
        var queryText = "SELECT * FROM c WHERE c.docType = @docType";
        var query = new QueryDefinition(queryText)
            .WithParameter("@docType", DocumentTypes.Outgoing);

        var results = new List<Envelope>();
        using var iterator = _container.GetItemQueryIterator<OutgoingMessage>(query);

        while (iterator.HasMoreResults)
        {
            var response = await iterator.ReadNextAsync();
            results.AddRange(response.Select(m => m.Read()));
        }

        return results;
    }

    public async Task ReleaseAllOwnershipAsync()
    {
        await ReleaseOwnershipByDocTypeAsync(DocumentTypes.Incoming);
        await ReleaseOwnershipByDocTypeAsync(DocumentTypes.Outgoing);
    }

    public async Task ReleaseAllOwnershipAsync(int ownerId)
    {
        await ReleaseOwnershipByDocTypeAsync(DocumentTypes.Incoming, ownerId);
        await ReleaseOwnershipByDocTypeAsync(DocumentTypes.Outgoing, ownerId);
    }

    // GH-6863. The outgoing half of ReleaseAllOwnershipAsync(int), for a node that was ejected while it was still alive
    Task IReleaseOutgoingOwnership.ReleaseOutgoingOwnershipAsync(int ownerId)
    {
        return ReleaseOwnershipByDocTypeAsync(DocumentTypes.Outgoing, ownerId);
    }

    public async Task CheckConnectivityAsync(CancellationToken token)
    {
        var query = new QueryDefinition("SELECT VALUE COUNT(1) FROM c WHERE c.docType = @docType")
            .WithParameter("@docType", DocumentTypes.Incoming);
        using var iterator = _container.GetItemQueryIterator<int>(query);
        await iterator.ReadNextAsync(token);
    }

    public async Task MigrateAsync()
    {
        var database = _client.GetDatabase(_databaseName);

        // The store's own container rather than the default name, so that a container configured through
        // CosmosDbConfiguration.UseContainer() is the one created
        // GH-6826: time to live turned on with no default (-1), so nothing expires unless it says so. Only an Eager
        // idempotency claim does, so CosmosDB can remove a claim no copy of its message ever came back for
        var containerProperties = new ContainerProperties(_container.Id, DocumentTypes.PartitionKeyPath)
        {
            DefaultTimeToLive = -1
        };
        var response = await database.CreateContainerIfNotExistsAsync(containerProperties);

        // A container created before 7.3 has time to live off, which leaves those claims in place. Nothing depends on
        // their removal (a claim's lease is judged by its own expiry), so a container this application may not change
        // is left as it is
        if (response.StatusCode != HttpStatusCode.Created && response.Resource is { DefaultTimeToLive: null } existing)
        {
            try
            {
                existing.DefaultTimeToLive = -1;
                await response.Container.ReplaceContainerAsync(existing);
            }
            catch (CosmosException)
            {
                // Not allowed to change the container, or not supported here
            }
        }
    }

    private async Task<int> CountByQueryAsync(string queryText, string docType,
        params (string name, object value)[] extraParams)
    {
        var query = new QueryDefinition(queryText)
            .WithParameter("@docType", docType);
        foreach (var (name, value) in extraParams)
        {
            query = query.WithParameter(name, value);
        }

        using var iterator = _container.GetItemQueryIterator<int>(query);
        if (iterator.HasMoreResults)
        {
            var response = await iterator.ReadNextAsync();
            return response.FirstOrDefault();
        }

        return 0;
    }

    private async Task DeleteByDocTypeAsync(string docType)
    {
        var queryText = "SELECT c.id, c.partitionKey FROM c WHERE c.docType = @docType";
        var query = new QueryDefinition(queryText)
            .WithParameter("@docType", docType);

        using var iterator = _container.GetItemQueryIterator<dynamic>(query);

        while (iterator.HasMoreResults)
        {
            var response = await iterator.ReadNextAsync();
            foreach (var item in response)
            {
                string id = item.id;
                string pk = item.partitionKey;
                try
                {
                    await _container.DeleteItemAsync<dynamic>(id, new PartitionKey(pk));
                }
                catch (CosmosException)
                {
                    // Best effort
                }
            }
        }
    }

    private async Task ReleaseOwnershipByDocTypeAsync(string docType, int? ownerId = null)
    {
        var queryText = ownerId.HasValue
            ? "SELECT * FROM c WHERE c.docType = @docType AND c.ownerId = @ownerId"
            : "SELECT * FROM c WHERE c.docType = @docType AND c.ownerId != 0";

        var query = new QueryDefinition(queryText)
            .WithParameter("@docType", docType);

        if (ownerId.HasValue)
        {
            query = query.WithParameter("@ownerId", ownerId.Value);
        }

        using var iterator = _container.GetItemQueryIterator<dynamic>(query);

        while (iterator.HasMoreResults)
        {
            var response = await iterator.ReadNextAsync();
            foreach (var item in response)
            {
                string id = item.id;
                string pk = item.partitionKey;
                item.ownerId = 0;
                try
                {
                    await _container.ReplaceItemAsync<dynamic>(item, id, new PartitionKey(pk));
                }
                catch (CosmosException)
                {
                    // Best effort
                }
            }
        }
    }
}
