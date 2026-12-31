using System.Net;
using System.Text.Json.Serialization;
using JasperFx.Core;
using Microsoft.Azure.Cosmos;
using Newtonsoft.Json;
using Wolverine.Actors;

namespace Wolverine.CosmosDb.Internals;

/// <summary>
///     GH-6951. One row of the actor registry, as a CosmosDB document. An actor and its reminders share one logical
///     partition, so completing an actor removes its reminders in the same transactional batch
/// </summary>
public class ActorDocument
{
    [JsonProperty("id")] [JsonPropertyName("id")] public string Id { get; set; } = string.Empty;
    [JsonProperty("docType")] [JsonPropertyName("docType")] public string DocType { get; set; } = DocumentTypes.Actor;
    [JsonProperty("partitionKey")] [JsonPropertyName("partitionKey")] public string PartitionKey { get; set; } = string.Empty;
    [JsonProperty("uri")] [JsonPropertyName("uri")] public string Uri { get; set; } = string.Empty;
    [JsonProperty("alias")] [JsonPropertyName("alias")] public string Alias { get; set; } = string.Empty;
    [JsonProperty("actorId")] [JsonPropertyName("actorId")] public string ActorId { get; set; } = string.Empty;
    [JsonProperty("tenantId")] [JsonPropertyName("tenantId")] public string? TenantId { get; set; }

    // A string, whatever the client's serializer does with enums, so the queries can compare it
    [JsonProperty("status")] [JsonPropertyName("status")] public string Status { get; set; } = string.Empty;
    [JsonProperty("placementHash")] [JsonPropertyName("placementHash")] public long PlacementHash { get; set; }
    [JsonProperty("declared")] [JsonPropertyName("declared")] public bool Declared { get; set; }
    [JsonProperty("created")] [JsonPropertyName("created")] public DateTimeOffset Created { get; set; }
    [JsonProperty("lastActivity")] [JsonPropertyName("lastActivity")] public DateTimeOffset LastActivity { get; set; }
    [JsonProperty("keepUntil")] [JsonPropertyName("keepUntil")] public DateTimeOffset? KeepUntil { get; set; }
    [JsonProperty("pausedReason")] [JsonPropertyName("pausedReason")] public string? PausedReason { get; set; }

    // GH-6943
    [JsonProperty("isParked")] [JsonPropertyName("isParked")] public bool IsParked { get; set; }
    [JsonProperty("_etag")] [JsonPropertyName("_etag")] public string? ETag { get; set; }

    [Newtonsoft.Json.JsonIgnore]
    [System.Text.Json.Serialization.JsonIgnore]
    internal ActorStatus ActorStatus
    {
        get => Enum.Parse<ActorStatus>(Status);
        set => Status = value.ToString();
    }

    internal static ActorDocument From(ActorRecord record) => new()
    {
        Id = CosmosDbActorStore.ActorDocumentId(record.Uri),
        PartitionKey = CosmosDbActorStore.PartitionFor(record.Uri),
        Uri = record.Uri,
        Alias = record.Alias,
        ActorId = record.Id,
        TenantId = record.TenantId,
        Status = record.Status.ToString(),
        PlacementHash = record.PlacementHash,
        Declared = record.Declared,
        Created = record.Created,
        LastActivity = record.LastActivity,
        KeepUntil = record.KeepUntil,
        PausedReason = record.PausedReason,
        IsParked = record.IsParked
    };

    internal ActorRecord ToRecord() => new()
    {
        Uri = Uri,
        Alias = Alias,
        Id = ActorId,
        TenantId = TenantId,
        Status = ActorStatus,
        PlacementHash = PlacementHash,
        Declared = Declared,
        Created = Created,
        LastActivity = LastActivity,
        KeepUntil = KeepUntil,
        PausedReason = PausedReason,
        IsParked = IsParked
    };
}

/// <summary>
///     GH-6951. One reminder of one actor, as a CosmosDB document in its actor's partition
/// </summary>
public class ActorReminderDocument
{
    [JsonProperty("id")] [JsonPropertyName("id")] public string Id { get; set; } = string.Empty;
    [JsonProperty("docType")] [JsonPropertyName("docType")] public string DocType { get; set; } = DocumentTypes.ActorReminder;
    [JsonProperty("partitionKey")] [JsonPropertyName("partitionKey")] public string PartitionKey { get; set; } = string.Empty;
    [JsonProperty("actorUri")] [JsonPropertyName("actorUri")] public string ActorUri { get; set; } = string.Empty;
    [JsonProperty("name")] [JsonPropertyName("name")] public string Name { get; set; } = string.Empty;
    [JsonProperty("alias")] [JsonPropertyName("alias")] public string Alias { get; set; } = string.Empty;
    [JsonProperty("tenantId")] [JsonPropertyName("tenantId")] public string? TenantId { get; set; }
    [JsonProperty("placementHash")] [JsonPropertyName("placementHash")] public long PlacementHash { get; set; }
    [JsonProperty("messageType")] [JsonPropertyName("messageType")] public string MessageType { get; set; } = string.Empty;
    [JsonProperty("body")] [JsonPropertyName("body")] public string Body { get; set; } = string.Empty;
    [JsonProperty("nextDue")] [JsonPropertyName("nextDue")] public DateTimeOffset NextDue { get; set; }
    [JsonProperty("intervalMs")] [JsonPropertyName("intervalMs")] public long? IntervalMilliseconds { get; set; }
    [JsonProperty("cron")] [JsonPropertyName("cron")] public string? Cron { get; set; }

    // GH-6948. The reminder's policy and firing count (ActorReminderPolicy.Write)
    [JsonProperty("policy")] [JsonPropertyName("policy")] public string? Policy { get; set; }

    internal static ActorReminderDocument From(ActorReminder reminder) => new()
    {
        Id = CosmosDbActorStore.ReminderDocumentId(reminder.ActorUri, reminder.Name),
        PartitionKey = CosmosDbActorStore.PartitionFor(reminder.ActorUri),
        ActorUri = reminder.ActorUri,
        Name = reminder.Name,
        Alias = reminder.Alias,
        TenantId = reminder.TenantId,
        PlacementHash = reminder.PlacementHash,
        MessageType = reminder.MessageType,
        Body = reminder.Body,
        NextDue = reminder.NextDue,
        IntervalMilliseconds = reminder.Interval.HasValue ? (long)reminder.Interval.Value.TotalMilliseconds : null,
        Cron = reminder.Cron,
        Policy = ActorReminderPolicy.Write(reminder.Policy, reminder.Fired)
    };

    internal ActorReminder ToReminder() => new()
    {
        ActorUri = ActorUri,
        Name = Name,
        Alias = Alias,
        TenantId = TenantId,
        PlacementHash = PlacementHash,
        MessageType = MessageType,
        Body = Body,
        NextDue = NextDue,
        Interval = IntervalMilliseconds.HasValue ? TimeSpan.FromMilliseconds(IntervalMilliseconds.Value) : null,
        Cron = Cron,
        Policy = ActorReminderPolicy.Read(Policy).Policy,
        Fired = ActorReminderPolicy.Read(Policy).Fired
    };
}

/// <summary>
///     GH-6951. The actor registry and reminders in the Wolverine container. Each actor has its own logical partition,
///     shared with its reminders. A slot's actors are found by a cross-partition query that computes the slot with
///     <c>%</c>, so nothing about the topology is stored on the documents
/// </summary>
/// <summary>
///     GH-6946. The recorded layout of one actor topology, as a CosmosDB document in a partition of its own
/// </summary>
public class ActorLayoutDocument
{
    [JsonProperty("id")] [JsonPropertyName("id")] public string Id { get; set; } = string.Empty;
    [JsonProperty("docType")] [JsonPropertyName("docType")] public string DocType { get; set; } = DocumentTypes.ActorLayout;
    [JsonProperty("partitionKey")] [JsonPropertyName("partitionKey")] public string PartitionKey { get; set; } = string.Empty;
    [JsonProperty("topology")] [JsonPropertyName("topology")] public string Topology { get; set; } = string.Empty;
    [JsonProperty("slotCount")] [JsonPropertyName("slotCount")] public int SlotCount { get; set; }
    [JsonProperty("hashing")] [JsonPropertyName("hashing")] public int Hashing { get; set; }
    [JsonProperty("placement")] [JsonPropertyName("placement")] public string Placement { get; set; } = string.Empty;
    [JsonProperty("recorded")] [JsonPropertyName("recorded")] public DateTimeOffset Recorded { get; set; }

    internal static ActorLayoutDocument From(ActorLayout layout, string id) => new()
    {
        Id = id,
        PartitionKey = id,
        Topology = layout.Topology,
        SlotCount = layout.SlotCount,
        Hashing = layout.Hashing,
        Placement = layout.Placement,
        Recorded = layout.Recorded
    };

    internal ActorLayout ToLayout() => new()
    {
        Topology = Topology, SlotCount = SlotCount, Hashing = Hashing, Placement = Placement, Recorded = Recorded
    };
}

internal sealed class CosmosDbActorStore : IActorStore, IActorLayoutStore
{
    private const int MaxAttempts = 10;

    // A transactional batch holds at most 100 operations: the actor's own, and its reminders
    private const int MaxBatchedReminders = 99;

    private readonly Container _container;

    public CosmosDbActorStore(Container container)
    {
        _container = container;
    }

    // An actor's identity holds '/', which CosmosDB refuses in a document id, and a '%' in an id is decoded on its way
    // through the gateway, so a point read misses. '~' escapes the characters CosmosDB refuses, and itself, so two
    // identities never share an id, which replacing the characters (as CosmosSafeId does) would not promise
    internal static string Escape(string value)
    {
        if (value.IndexOfAny(['~', '/', '\\', '?', '#', '%']) < 0) return value;

        return value.Replace("~", "~7E").Replace("/", "~2F").Replace("\\", "~5C").Replace("?", "~3F")
            .Replace("#", "~23").Replace("%", "~25");
    }

    internal static string PartitionFor(string uri) => $"{DocumentTypes.Actor}|{Escape(uri)}";

    internal static string ActorDocumentId(string uri) => $"{DocumentTypes.Actor}|{Escape(uri)}";

    internal static string ReminderDocumentId(string uri, string name) =>
        $"{DocumentTypes.ActorReminder}|{Escape(uri)}|{Escape(name)}";

    public bool Enabled => true;

    private async Task<ActorDocument?> loadAsync(string uri, CancellationToken token)
    {
        try
        {
            var response = await _container.ReadItemAsync<ActorDocument>(ActorDocumentId(uri),
                new PartitionKey(PartitionFor(uri)), cancellationToken: token).ConfigureAwait(false);
            return response.Resource;
        }
        catch (CosmosException e) when (e.StatusCode == HttpStatusCode.NotFound)
        {
            return null;
        }
    }

    /// <summary>
    ///     Change one actor's document if no other writer changed it first, trying again when one did. <paramref name="change" />
    ///     returns false to leave the document alone. False when there is no document
    /// </summary>
    private async Task<bool> changeAsync(string uri, Func<ActorDocument, bool> change, CancellationToken token)
    {
        for (var attempt = 1;; attempt++)
        {
            var doc = await loadAsync(uri, token).ConfigureAwait(false);
            if (doc == null) return false;
            if (!change(doc)) return true;

            try
            {
                await _container.ReplaceItemAsync(doc, doc.Id, new PartitionKey(doc.PartitionKey),
                    new ItemRequestOptions { IfMatchEtag = doc.ETag }, token).ConfigureAwait(false);
                return true;
            }
            catch (CosmosException e) when (attempt < MaxAttempts &&
                                            e.StatusCode is HttpStatusCode.PreconditionFailed or HttpStatusCode.NotFound)
            {
            }
        }
    }

    /// <summary>Create a document only if nothing has its id. False when something does</summary>
    private async Task<bool> insertAsync<T>(T document, string partitionKey, CancellationToken token)
    {
        try
        {
            await _container.CreateItemAsync(document, new PartitionKey(partitionKey), cancellationToken: token)
                .ConfigureAwait(false);
            return true;
        }
        catch (CosmosException e) when (e.StatusCode == HttpStatusCode.Conflict)
        {
            return false;
        }
    }

    private async Task<List<T>> queryAsync<T>(QueryDefinition query, CancellationToken token,
        string? partitionKey = null)
    {
        var options = partitionKey == null ? null : new QueryRequestOptions { PartitionKey = new PartitionKey(partitionKey) };
        using var iterator = _container.GetItemQueryIterator<T>(query, requestOptions: options);

        var list = new List<T>();
        while (iterator.HasMoreResults)
        {
            var page = await iterator.ReadNextAsync(token).ConfigureAwait(false);
            list.AddRange(page);
        }

        return list;
    }

    private static bool isLive(ActorDocument doc) =>
        doc.ActorStatus is not ActorStatus.Completed and not ActorStatus.Paused;

    public async Task<bool> RegisterAsync(ActorRecord record, CancellationToken token)
    {
        if (await markActiveAsync(record, token).ConfigureAwait(false)) return false;

        var doc = ActorDocument.From(record with { Status = ActorStatus.Active });
        if (await insertAsync(doc, doc.PartitionKey, token).ConfigureAwait(false)) return true;

        // Another node, or a declaration, created it in between
        await markActiveAsync(record, token).ConfigureAwait(false);
        return false;
    }

    private Task<bool> markActiveAsync(ActorRecord record, CancellationToken token)
    {
        // A completed declared actor is never brought back by a straggling message, and a message that was already
        // running when the actor was paused does not resume it. A completed document counts as present
        return changeAsync(record.Uri, doc =>
        {
            if (!isLive(doc)) return false;
            doc.ActorStatus = ActorStatus.Active;
            doc.LastActivity = record.LastActivity;
            return true;
        }, token);
    }

    public Task<bool> DeclareAsync(ActorRecord record, CancellationToken token)
    {
        var doc = ActorDocument.From(record with { Declared = true });
        return insertAsync(doc, doc.PartitionKey, token);
    }

    public async Task<IReadOnlyList<ActorRecord>> LoadSlotAsync(IReadOnlyList<string> aliases, int slot, int slotCount,
        ActorStatus status, CancellationToken token)
    {
        if (aliases.Count == 0) return [];

        var query = new QueryDefinition(
                "SELECT * FROM c WHERE c.docType = @docType AND ARRAY_CONTAINS(@aliases, c.alias) " +
                "AND c.status = @status AND c.placementHash % @count = @slot")
            .WithParameter("@docType", DocumentTypes.Actor)
            .WithParameter("@aliases", aliases.ToArray())
            .WithParameter("@status", status.ToString())
            .WithParameter("@count", slotCount)
            .WithParameter("@slot", slot);

        var docs = await queryAsync<ActorDocument>(query, token).ConfigureAwait(false);
        return docs.OrderBy(x => x.Uri, StringComparer.Ordinal).Select(x => x.ToRecord()).ToList();
    }

    public async Task SetStatusAsync(string uri, ActorStatus status, DateTimeOffset at, CancellationToken token)
    {
        // Only ResumeAsync() takes an actor out of Paused
        await changeAsync(uri, doc =>
        {
            if (!isLive(doc)) return false;
            doc.ActorStatus = status;
            doc.LastActivity = at;
            return true;
        }, token).ConfigureAwait(false);
    }

    public Task<bool> PauseAsync(string uri, string reason, DateTimeOffset at, CancellationToken token) =>
        pauseAsync(uri, reason, false, at, token);

    // GH-6943
    public Task<bool> ParkAsync(string uri, string reason, DateTimeOffset at, CancellationToken token) =>
        pauseAsync(uri, reason, true, at, token);

    private async Task<bool> pauseAsync(string uri, string reason, bool parked, DateTimeOffset at, CancellationToken token)
    {
        var paused = false;
        await changeAsync(uri, doc =>
        {
            paused = doc.ActorStatus != ActorStatus.Completed;
            if (!paused) return false;

            doc.ActorStatus = ActorStatus.Paused;
            doc.PausedReason = reason;
            doc.IsParked = parked;
            doc.LastActivity = at;
            return true;
        }, token).ConfigureAwait(false);

        return paused;
    }

    public async Task<bool> ResumeAsync(string uri, DateTimeOffset at, CancellationToken token)
    {
        var resumed = false;
        await changeAsync(uri, doc =>
        {
            resumed = doc.ActorStatus == ActorStatus.Paused;
            if (!resumed) return false;

            doc.ActorStatus = ActorStatus.Active;
            doc.PausedReason = null;
            doc.IsParked = false;
            doc.LastActivity = at;
            return true;
        }, token).ConfigureAwait(false);

        return resumed;
    }

    private Task<List<ActorReminderDocument>> remindersInPartitionAsync(string uri, CancellationToken token)
    {
        var query = new QueryDefinition("SELECT * FROM c WHERE c.docType = @docType")
            .WithParameter("@docType", DocumentTypes.ActorReminder);
        return queryAsync<ActorReminderDocument>(query, token, PartitionFor(uri));
    }

    public async Task CompleteAsync(string uri, DateTimeOffset at, DateTimeOffset? keepUntil, CancellationToken token)
    {
        for (var attempt = 1;; attempt++)
        {
            var doc = await loadAsync(uri, token).ConfigureAwait(false);
            var reminders = await remindersInPartitionAsync(uri, token).ConfigureAwait(false);

            if (reminders.Count > MaxBatchedReminders)
            {
                // Too many for one batch: the reminders go first, so a failure leaves a live actor, never orphans
                foreach (var reminder in reminders)
                {
                    await deleteIfPresentAsync(reminder.Id, reminder.PartitionKey, token).ConfigureAwait(false);
                }

                reminders.Clear();
            }

            var batch = _container.CreateTransactionalBatch(new PartitionKey(PartitionFor(uri)));
            var operations = 0;

            // A declared actor keeps its document, so it is never declared, and started, again. Any other completed
            // actor keeps its document only while retention says so (GH-5632)
            if (doc != null)
            {
                var options = new TransactionalBatchItemRequestOptions { IfMatchEtag = doc.ETag };
                if (keepUntil.HasValue || doc.Declared)
                {
                    doc.ActorStatus = ActorStatus.Completed;
                    doc.LastActivity = at;
                    doc.KeepUntil = keepUntil;
                    doc.PausedReason = null;
                    doc.IsParked = false;
                    batch.ReplaceItem(doc.Id, doc, options);
                }
                else
                {
                    batch.DeleteItem(doc.Id, options);
                }

                operations++;
            }

            foreach (var reminder in reminders)
            {
                batch.DeleteItem(reminder.Id);
                operations++;
            }

            if (operations == 0) return;

            using var response = await batch.ExecuteAsync(token).ConfigureAwait(false);
            if (response.IsSuccessStatusCode) return;

            // A reminder deleted, or the actor changed, by someone else in between: look again
            if (attempt >= MaxAttempts)
            {
                throw new InvalidOperationException(
                    $"Unable to complete actor {uri} after {MaxAttempts} attempts, the last ending in {response.StatusCode}");
            }
        }
    }

    private async Task deleteIfPresentAsync(string id, string partitionKey, CancellationToken token)
    {
        try
        {
            await _container.DeleteItemAsync<object>(id, new PartitionKey(partitionKey), cancellationToken: token)
                .ConfigureAwait(false);
        }
        catch (CosmosException e) when (e.StatusCode == HttpStatusCode.NotFound)
        {
        }
    }

    // GH-6946. One document per topology, in a partition of its own
    internal static string LayoutDocumentId(string topology) => $"{DocumentTypes.ActorLayout}|{Escape(topology)}";

    public async Task<ActorLayout?> LoadLayoutAsync(string topology, CancellationToken token)
    {
        var id = LayoutDocumentId(topology);
        try
        {
            var response = await _container.ReadItemAsync<ActorLayoutDocument>(id, new PartitionKey(id),
                cancellationToken: token).ConfigureAwait(false);
            return response.Resource.ToLayout();
        }
        catch (CosmosException e) when (e.StatusCode == HttpStatusCode.NotFound)
        {
            return null;
        }
    }

    public async Task SaveLayoutAsync(ActorLayout layout, CancellationToken token)
    {
        var doc = ActorLayoutDocument.From(layout, LayoutDocumentId(layout.Topology));
        await _container.UpsertItemAsync(doc, new PartitionKey(doc.PartitionKey), cancellationToken: token)
            .ConfigureAwait(false);
    }

    public async Task<ActorRecord?> FindAsync(string uri, CancellationToken token)
    {
        var doc = await loadAsync(uri, token).ConfigureAwait(false);
        return doc?.ToRecord();
    }

    public async Task<ActorPage> QueryAsync(ActorQuery query, CancellationToken token)
    {
        var pageNumber = Math.Max(1, query.PageNumber);
        var pageSize = Math.Clamp(query.PageSize, 1, 1000);

        var sql = "SELECT * FROM c WHERE c.docType = @docType";
        var parameters = new List<(string, object)> { ("@docType", DocumentTypes.Actor) };

        if (query.Alias.IsNotEmpty())
        {
            sql += " AND c.alias = @alias";
            parameters.Add(("@alias", query.Alias!));
        }

        if (query.TenantId.IsNotEmpty())
        {
            sql += " AND c.tenantId = @tenant";
            parameters.Add(("@tenant", query.TenantId!));
        }

        if (query.Status.HasValue)
        {
            sql += " AND c.status = @status";
            parameters.Add(("@status", query.Status.Value.ToString()));
        }

        // A literal prefix: STARTSWITH has no wildcards
        if (query.IdPrefix.IsNotEmpty())
        {
            sql += " AND STARTSWITH(c.actorId, @prefix)";
            parameters.Add(("@prefix", query.IdPrefix!));
        }

        var definition = new QueryDefinition(sql);
        foreach (var (name, value) in parameters) definition = definition.WithParameter(name, value);

        // Ordering by the last activity and then the identity would need a composite index on a container this store
        // does not create, so the filtered registry is ordered here, exactly as the relational stores order it
        var all = await queryAsync<ActorDocument>(definition, token).ConfigureAwait(false);
        IEnumerable<ActorDocument> ordered = query.OrderBy switch
        {
            ActorQueryOrder.LastActivityAscending => all.OrderBy(x => x.LastActivity)
                .ThenBy(x => x.Uri, StringComparer.Ordinal),
            ActorQueryOrder.LastActivityDescending => all.OrderByDescending(x => x.LastActivity)
                .ThenBy(x => x.Uri, StringComparer.Ordinal),
            _ => all.OrderBy(x => x.Uri, StringComparer.Ordinal)
        };

        var page = ordered.Skip((pageNumber - 1) * pageSize).Take(pageSize).Select(x => x.ToRecord()).ToList();
        return new ActorPage(page, all.Count, pageNumber, pageSize);
    }

    private sealed class DocumentKey
    {
        [JsonProperty("id")] [JsonPropertyName("id")] public string Id { get; set; } = string.Empty;
        [JsonProperty("partitionKey")] [JsonPropertyName("partitionKey")] public string PartitionKey { get; set; } = string.Empty;
        [JsonProperty("docType")] [JsonPropertyName("docType")] public string DocType { get; set; } = string.Empty;
    }

    public async Task<int> DeleteTenantAsync(string tenantId, CancellationToken token)
    {
        var query = new QueryDefinition(
                "SELECT c.id, c.partitionKey, c.docType FROM c WHERE (c.docType = @actor OR c.docType = @reminder) " +
                "AND c.tenantId = @tenant")
            .WithParameter("@actor", DocumentTypes.Actor)
            .WithParameter("@reminder", DocumentTypes.ActorReminder)
            .WithParameter("@tenant", tenantId);

        var keys = await queryAsync<DocumentKey>(query, token).ConfigureAwait(false);
        foreach (var key in keys)
        {
            await deleteIfPresentAsync(key.Id, key.PartitionKey, token).ConfigureAwait(false);
        }

        return keys.Count(x => x.DocType == DocumentTypes.Actor);
    }

    public async Task<int> PurgeCompletedAsync(IReadOnlyList<string> aliases, int slot, int slotCount,
        DateTimeOffset now, CancellationToken token)
    {
        if (aliases.Count == 0) return 0;

        var query = new QueryDefinition(
                "SELECT * FROM c WHERE c.docType = @docType AND ARRAY_CONTAINS(@aliases, c.alias) " +
                "AND c.status = @status AND c.declared = false AND IS_DEFINED(c.keepUntil) AND NOT IS_NULL(c.keepUntil) " +
                "AND c.placementHash % @count = @slot")
            .WithParameter("@docType", DocumentTypes.Actor)
            .WithParameter("@aliases", aliases.ToArray())
            .WithParameter("@status", nameof(ActorStatus.Completed))
            .WithParameter("@count", slotCount)
            .WithParameter("@slot", slot);

        // The retention time is compared here: a stored time keeps the offset it was written with, so comparing the
        // text in the query would not compare the instants
        var docs = await queryAsync<ActorDocument>(query, token).ConfigureAwait(false);
        var expired = docs.Where(x => x.KeepUntil <= now).ToList();

        foreach (var doc in expired)
        {
            await deleteIfPresentAsync(doc.Id, doc.PartitionKey, token).ConfigureAwait(false);
        }

        return expired.Count;
    }

    public Task<IReadOnlyList<ActorReminder>> LoadRemindersAsync(IReadOnlyList<string> aliases, int slot,
        int slotCount, CancellationToken token) => loadSlotRemindersAsync(aliases, slot, slotCount, null, token);

    /// <summary>
    ///     GH-7121. Still a cross-partition query, because each actor has a partition of its own, but one that returns, and
    ///     is charged for, only the slot's reminders that are due soon. The due time is compared as a timestamp, not as a
    ///     string, for the reason given on <c>CosmosDbDurabilityAgent.tryDeleteExpiredHandledEnvelopes</c>: a stored
    ///     due time keeps the offset it was written with. One the function cannot read counts as due
    /// </summary>
    public Task<IReadOnlyList<ActorReminder>> LoadRemindersDueByAsync(IReadOnlyList<string> aliases, int slot,
        int slotCount, DateTimeOffset dueBy, CancellationToken token) =>
        loadSlotRemindersAsync(aliases, slot, slotCount, dueBy, token);

    private async Task<IReadOnlyList<ActorReminder>> loadSlotRemindersAsync(IReadOnlyList<string> aliases, int slot,
        int slotCount, DateTimeOffset? dueBy, CancellationToken token)
    {
        if (aliases.Count == 0) return [];

        var query = new QueryDefinition(
                "SELECT * FROM c WHERE c.docType = @docType AND ARRAY_CONTAINS(@aliases, c.alias) " +
                "AND c.placementHash % @count = @slot" +
                (dueBy == null
                    ? string.Empty
                    : " AND (DateTimeToTimestamp(c.nextDue) <= @dueBy OR NOT IS_NUMBER(DateTimeToTimestamp(c.nextDue)))"))
            .WithParameter("@docType", DocumentTypes.ActorReminder)
            .WithParameter("@aliases", aliases.ToArray())
            .WithParameter("@count", slotCount)
            .WithParameter("@slot", slot);

        // Rounded up to the millisecond: one more reminder is harmless, one fewer is not
        if (dueBy is { } time)
        {
            query = query.WithParameter("@dueBy", time.AddTicks(TimeSpan.TicksPerMillisecond - 1).ToUnixTimeMilliseconds());
        }

        var docs = await queryAsync<ActorReminderDocument>(query, token).ConfigureAwait(false);
        return docs.Select(x => x.ToReminder()).ToList();
    }

    public async Task<IReadOnlyList<ActorReminder>> RemindersForAsync(string actorUri, CancellationToken token)
    {
        var docs = await remindersInPartitionAsync(actorUri, token).ConfigureAwait(false);
        return docs.OrderBy(x => x.Name, StringComparer.Ordinal).Select(x => x.ToReminder()).ToList();
    }

    public async Task ApplyReminderChangesAsync(IReadOnlyList<ActorReminderChange> changes, CancellationToken token)
    {
        // First, so a stale one leaves the others unwritten too: these writes are not one transaction
        foreach (var claim in changes.Where(x => x.IfStillDueAt.HasValue))
        {
            await claimReminderAsync(claim, token).ConfigureAwait(false);
        }

        foreach (var change in changes.Where(x => !x.IfStillDueAt.HasValue))
        {
            if (change.Upsert is { } reminder)
            {
                var doc = ActorReminderDocument.From(reminder);
                await _container.UpsertItemAsync(doc, new PartitionKey(doc.PartitionKey), cancellationToken: token)
                    .ConfigureAwait(false);
            }
            else
            {
                await deleteIfPresentAsync(ReminderDocumentId(change.ActorUri, change.Name),
                    PartitionFor(change.ActorUri), token).ConfigureAwait(false);
            }
        }
    }

    // Make a change only if the stored reminder is still at the occurrence that was delivered, and nobody changes it
    // between the read and the write
    private async Task claimReminderAsync(ActorReminderChange change, CancellationToken token)
    {
        var id = ReminderDocumentId(change.ActorUri, change.Name);
        var partition = new PartitionKey(PartitionFor(change.ActorUri));

        try
        {
            var stored = await _container.ReadItemAsync<ActorReminderDocument>(id, partition, cancellationToken: token)
                .ConfigureAwait(false);
            if (!change.AppliesTo(stored.Resource.NextDue)) throw new StaleActorReminderException(change);

            var unchanged = new ItemRequestOptions { IfMatchEtag = stored.ETag };
            if (change.Upsert is { } reminder)
            {
                await _container.ReplaceItemAsync(ActorReminderDocument.From(reminder), id, partition, unchanged, token)
                    .ConfigureAwait(false);
            }
            else
            {
                await _container.DeleteItemAsync<object>(id, partition, unchanged, token).ConfigureAwait(false);
            }
        }
        catch (CosmosException e) when (e.StatusCode is HttpStatusCode.NotFound or HttpStatusCode.PreconditionFailed)
        {
            throw new StaleActorReminderException(change);
        }
    }

    public async Task InsertRemindersIfAbsentAsync(IReadOnlyList<ActorReminder> reminders, CancellationToken token)
    {
        foreach (var reminder in reminders)
        {
            // Already there: leave it alone
            var doc = ActorReminderDocument.From(reminder);
            await insertAsync(doc, doc.PartitionKey, token).ConfigureAwait(false);
        }
    }

    public Task DeleteAsync(string uri, CancellationToken token) =>
        deleteIfPresentAsync(ActorDocumentId(uri), PartitionFor(uri), token);

    private sealed class CountRow
    {
        [JsonProperty("alias")] [JsonPropertyName("alias")] public string Alias { get; set; } = string.Empty;
        [JsonProperty("status")] [JsonPropertyName("status")] public string Status { get; set; } = string.Empty;
        [JsonProperty("placementHash")] [JsonPropertyName("placementHash")] public long PlacementHash { get; set; }
    }

    private Task<List<CountRow>> countRowsAsync(IReadOnlyList<string>? aliases, string? tenantId,
        CancellationToken token)
    {
        var sql = "SELECT c.alias, c.status, c.placementHash FROM c WHERE c.docType = @docType";
        if (aliases != null) sql += " AND ARRAY_CONTAINS(@aliases, c.alias)";
        if (tenantId.IsNotEmpty()) sql += " AND c.tenantId = @tenant";

        var query = new QueryDefinition(sql).WithParameter("@docType", DocumentTypes.Actor);
        if (aliases != null) query = query.WithParameter("@aliases", aliases.ToArray());
        if (tenantId.IsNotEmpty()) query = query.WithParameter("@tenant", tenantId);

        return queryAsync<CountRow>(query, token);
    }

    public async Task<IReadOnlyList<ActorCount>> CountAsync(string? tenantId, CancellationToken token)
    {
        var rows = await countRowsAsync(null, tenantId, token).ConfigureAwait(false);
        return rows.GroupBy(x => (x.Alias, x.Status))
            .OrderBy(x => x.Key.Alias, StringComparer.Ordinal).ThenBy(x => x.Key.Status, StringComparer.Ordinal)
            .Select(x => new ActorCount(x.Key.Alias, Enum.Parse<ActorStatus>(x.Key.Status), x.LongCount()))
            .ToList();
    }

    public async Task<IReadOnlyList<ActorSlotCount>> CountBySlotAsync(IReadOnlyList<string> aliases, int slotCount,
        string? tenantId, CancellationToken token)
    {
        if (aliases.Count == 0 || slotCount <= 0) return [];

        var rows = await countRowsAsync(aliases, tenantId, token).ConfigureAwait(false);
        return rows.GroupBy(x => (x.Alias, Slot: (int)(x.PlacementHash % slotCount), x.Status))
            .OrderBy(x => x.Key.Alias, StringComparer.Ordinal).ThenBy(x => x.Key.Slot)
            .ThenBy(x => x.Key.Status, StringComparer.Ordinal)
            .Select(x => new ActorSlotCount(x.Key.Alias, x.Key.Slot, Enum.Parse<ActorStatus>(x.Key.Status), x.LongCount()))
            .ToList();
    }
}
