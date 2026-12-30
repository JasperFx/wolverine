using System.Text.Json.Nodes;
using Bobcat.Engine;
using JasperFx;
using JasperFx.Events;
using JasperFx.Events.Projections;

namespace Bobcat.CritterStack;

/// <summary>
/// GH-7084. The event store half of a soak capture, through JasperFx.Events alone, so Marten, Polecat and Fisher are read
/// the same way: how far each projection is, the streams the attempt touched, the newest events, and whether the documents
/// it touched exist.
/// </summary>
internal sealed class EventStoreCapture(IServiceProvider services, SoakAttempt? attempt, bool includeData, Func<CaptureReads> reads)
{
    private const int MostDatabases = 20;
    private const int MostEvents = 100;

    public static string? TenantOf(string? tenant) => tenant is null or StorageConstants.DefaultTenantId ? null : tenant;

    /// <summary>
    /// False when the host has no event store, and the attempt touched none of its documents either: a saga is one of
    /// those, wherever it is kept.
    /// </summary>
    public async Task<bool> WriteAsync(CaptureFile file)
    {
        var stores = services.EventStores();
        if (stores.Count == 0 && attempt?.Documents.Any(x => ReferenceEquals(x.Services, services)) != true) return false;

        var written = new JsonArray();
        file.Root["stores"] = written;

        var stopped = false;
        foreach (var store in stores)
        {
            var node = CaptureFile.Node(new { name = store.Identity.Name, type = store.Identity.Type, main = services.IsMainEventStore(store) });
            written.Add(node);

            var storeReads = reads();
            await writeStoreAsync(file, node, store, storeReads).ConfigureAwait(false);
            if (storeReads.Problems.Count > 0) node["problems"] = strings(storeReads.Problems);
            stopped |= storeReads.Stopped;
        }

        if (attempt is null)
        {
            file.LeaveOut("what the attempt touched: it ran no step of a WolverineFx.Bobcat specification, so only the newest events are here");
            return true;
        }

        if (attempt.StreamsLeftOut > 0) file.LeaveOut($"{attempt.StreamsLeftOut} more streams the attempt touched, past the first {SoakAttempt.Most}");
        if (attempt.DocumentsLeftOut > 0) file.LeaveOut($"{attempt.DocumentsLeftOut} more documents the attempt touched, past the first {SoakAttempt.Most}");

        await writeDocumentsAsync(file, stopped).ConfigureAwait(false);
        return true;
    }

    private async Task writeStoreAsync(CaptureFile file, JsonObject node, IEventStore store, CaptureReads storeReads)
    {
        var name = store.Identity.Name;
        var (answered, databases) = await storeReads.TryAsync("databases", async _ => await store.AllDatabases().ConfigureAwait(false)).ConfigureAwait(false);
        if (!answered) return;

        // Every database's highest sequence, which the newest events are counted back from
        var highest = new Dictionary<string, long>();
        var databaseNodes = new List<object>();
        node["databases"] = null;

        foreach (var database in databases!.Take(MostDatabases))
        {
            var (sequenceKnown, sequence) = await storeReads.TryAsync($"{database.Identifier}: highest event sequence",
                token => database.FetchHighestEventSequenceNumber(token)).ConfigureAwait(false);
            if (sequenceKnown) highest[database.Identifier] = sequence;

            var databaseNode = CaptureFile.Node(new
            {
                name = database.Identifier,
                uri = database.DatabaseUri,
                highestEventSequence = sequenceKnown ? sequence : (long?)null
            });
            databaseNodes.Add(databaseNode);

            var (progressKnown, progress) = await storeReads.TryAsync($"{database.Identifier}: projection progress",
                token => database.AllProjectionProgress(token)).ConfigureAwait(false);
            if (progressKnown)
            {
                file.Add(databaseNode, "projections", $"{name}: projection and subscription progress", progressRows(store, progress!, sequenceKnown ? sequence : null), 500, "in no particular order");
            }

            var (lettersKnown, letters) = await storeReads.TryAsync($"{database.Identifier}: events a projection skipped as dead letters",
                token => database.FetchDeadLetterCountsAsync(token)).ConfigureAwait(false);
            if (lettersKnown && letters!.Count > 0)
            {
                file.Add(databaseNode, "projectionDeadLetters", $"{name}: projection dead letters",
                    letters.OrderByDescending(x => x.Count).Select(x => new { projection = x.ProjectionName, shard = x.ShardKey, tenant = TenantOf(x.TenantId), count = x.Count }),
                    100, "the shards with the most");
            }
        }

        file.Add(node, "databases", $"{name}: databases", databaseNodes, MostDatabases, "the first ones", databases!.Count);

        // Before the streams: a Guid stream asked of a store keyed by strings is a failure, and three in a row end the reads
        // In the file the streams come first all the same
        if (attempt?.Streams.Count > 0) node["streams"] = null;
        await writeNewestEventsAsync(file, node, store, databases!, highest, storeReads).ConfigureAwait(false);
        await writeStreamsAsync(file, node, store, storeReads).ConfigureAwait(false);
    }

    private static IEnumerable<object> progressRows(IEventStore store, IReadOnlyList<ShardState> progress, long? highest)
    {
        foreach (var state in progress)
        {
            yield return new
            {
                shard = state.ShardName,
                tenant = TenantOf(state.TenantId),
                sequence = state.Sequence,
                behind = highest is { } target && state.Sequence < target ? target - state.Sequence : (long?)null,
                status = state.AgentStatus,
                runningOnNode = state.RunningOnNode,
                lastAdvanced = state.LastAdvanced,
                lastHeartbeat = state.LastHeartbeat,
                skippedEvents = state.SkippedEventsCount,
                // The type alone: the failure's text, and the pause reason, may quote an event
                failedWith = state.Failure?.ExceptionType
            };
        }

        // A shard with no row has never run, which is worth as much as one that is behind
        foreach (var shard in EventStoreShards.TryNames(store) ?? [])
        {
            if (!progress.Any(x => x.ShardName.Equals(shard, StringComparison.OrdinalIgnoreCase)))
            {
                yield return new { shard, sequence = 0, behind = highest, status = "no progress recorded" };
            }
        }
    }

    // The default tenant's newest events, and those of each tenant the attempt touched. A store with a database per tenant
    // has no default view, so there it is the touched tenants alone
    private async Task writeNewestEventsAsync(CaptureFile file, JsonObject node, IEventStore store,
        IReadOnlyList<IEventDatabase> databases, IReadOnlyDictionary<string, long> highest, CaptureReads storeReads)
    {
        var tenants = (attempt?.Streams.Select(x => x.Tenant) ?? []).Concat(attempt?.Documents.Select(x => x.Tenant) ?? [])
            .Where(x => x is not null).Distinct().Take(10).ToList();
        if (databases.Count == 1) tenants.Insert(0, null);
        else if (tenants.Count == 0)
        {
            file.LeaveOut($"{store.Identity.Name}: the newest events. The store has {databases.Count} databases, and the attempt named no tenant");
            return;
        }

        var events = new List<IEvent>();
        foreach (var tenant in tenants)
        {
            var (answered, page) = await storeReads.TryAsync<IReadOnlyList<IEvent>>(tenant is null ? "newest events" : $"newest events of tenant {tenant}", async token =>
            {
                var database = databases.Count == 1 ? databases[0] : await EventStores.TenantDatabaseAsync(store, tenant!, token).ConfigureAwait(false);
                if (database is null || !highest.TryGetValue(database.Identifier, out var sequence)) return [];

                return await readAsync(store, tenant, async reader =>
                {
                    var found = await reader.QueryEventsAsync(new EventQuery
                    {
                        SequenceFloor = Math.Max(0, sequence - MostEvents), PageSize = MostEvents + 1, IncludeTags = true
                    }, token).ConfigureAwait(false);
                    return found.Events;
                }).ConfigureAwait(false);
            }).ConfigureAwait(false);

            if (answered) events.AddRange(page!);
        }

        file.Add(node, "newestEvents", $"{store.Identity.Name}: newest events", events
            .DistinctBy(x => (x.Id, x.Sequence, x.TenantId)).OrderByDescending(x => x.Sequence).Select(row), MostEvents);
    }

    private async Task writeStreamsAsync(CaptureFile file, JsonObject node, IEventStore store, CaptureReads storeReads)
    {
        if (attempt is null || attempt.Streams.Count == 0) return;

        var streams = new List<object>();
        foreach (var (id, tenant) in attempt.Streams)
        {
            var what = $"stream {IdText(id)}";
            var (answered, state) = await storeReads.TryAsync(what, token => readAsync(store, tenant, reader => id is Guid guid
                ? reader.FetchStreamStateAsync(guid, token)
                : reader.FetchStreamStateAsync((string)id, token))).ConfigureAwait(false);
            if (!answered) continue;

            var stream = CaptureFile.Node(new
            {
                id = IdText(id),
                tenant,
                found = state is not null,
                version = state?.Version,
                aggregate = state?.AggregateType?.Name,
                created = state?.Created,
                lastEventAt = state?.LastTimestamp,
                archived = state?.IsArchived == true ? true : (bool?)null
            });
            streams.Add(stream);
            if (state is null) continue;

            var from = Math.Max(0, state.Version - MostEvents + 1);
            var (eventsKnown, events) = await storeReads.TryAsync($"{what}: events", token => readAsync(store, tenant, reader => id is Guid guid
                ? reader.FetchStreamAsync(guid, fromVersion: from, token: token)
                : reader.FetchStreamAsync((string)id, fromVersion: from, token: token))).ConfigureAwait(false);
            if (eventsKnown)
            {
                file.Add(stream, "events", $"{what}: events", events!.OrderByDescending(x => x.Version).Select(row), MostEvents, total: from > 0 ? state.Version : null);
            }
        }

        file.Add(node, "streams", $"{store.Identity.Name}: streams the attempt touched", streams, SoakAttempt.Most, "the first it touched");
    }

    private async Task writeDocumentsAsync(CaptureFile file, bool storeStopped)
    {
        var documents = attempt!.Documents.Where(x => ReferenceEquals(x.Services, services)).ToList();
        if (documents.Count == 0) return;

        if (storeStopped)
        {
            file.LeaveOut($"{documents.Count} documents the attempt touched: an event store did not answer");
            return;
        }

        var documentReads = reads();
        var rows = new List<object>();
        foreach (var document in documents)
        {
            var (answered, value) = await documentReads.TryAsync($"{document.Type.Name} {IdText(document.Id)}", document.Load).ConfigureAwait(false);
            if (!answered) continue;

            rows.Add(new
            {
                type = document.Type.Name,
                id = IdText(document.Id),
                tenant = document.Tenant,
                found = value is not null,
                data = includeData ? CaptureData.Node(value) : null
            });
        }

        file.Add(file.Root, "documents", "documents the attempt touched", rows, SoakAttempt.Most, "the first it touched");
        if (documentReads.Problems.Count > 0) file.Root["documentProblems"] = strings(documentReads.Problems);
    }

    private object row(IEvent e) => new
    {
        sequence = e.Sequence,
        version = e.Version,
        type = e.EventTypeName,
        stream = e.StreamKey ?? e.StreamId.ToString(),
        tenant = TenantOf(e.TenantId),
        timestamp = e.Timestamp,
        correlationId = e.CorrelationId,
        causationId = e.CausationId,
        archived = e.IsArchived ? true : (bool?)null,
        // Names alone, here and for an envelope: a header may carry a token or a person
        headers = e.Headers is { Count: > 0 } headers ? headers.Keys.ToArray() : null,
        tags = e.Tags is { Count: > 0 } tags
            ? tags.Select(x => includeData ? $"{x.TagType.Name} {IdText(x.Value)}" : x.TagType.Name).ToArray()
            : null,
        data = includeData ? CaptureData.Node(e.Data) : null
    };

    public static string IdText(object id) => (StrongTypedIds.TryUnwrap(id, out var inner) ? inner : id)?.ToString() ?? "";

    private static JsonArray strings(IEnumerable<string> lines) => new(lines.Select(x => (JsonNode?)JsonValue.Create(x)).ToArray());

    private static async Task<T> readAsync<T>(IEventStore store, string? tenant, Func<IReadOnlyEventStore, Task<T>> read)
    {
        var reader = tenant is null ? store.OpenReadOnlyEventStore() : store.OpenReadOnlyEventStore(tenant);
        try
        {
            return await read(reader).ConfigureAwait(false);
        }
        finally
        {
            if (reader is IAsyncDisposable asyncDisposable) await asyncDisposable.DisposeAsync().ConfigureAwait(false);
            else if (reader is IDisposable disposable) disposable.Dispose();
        }
    }
}
