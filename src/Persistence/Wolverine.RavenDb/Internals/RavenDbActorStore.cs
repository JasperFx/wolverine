using JasperFx.Core;
using Raven.Client.Documents;
using Raven.Client.Documents.Linq;
using Raven.Client.Documents.Session;
using Raven.Client.Exceptions;
using Wolverine.Actors;

namespace Wolverine.RavenDb.Internals;

/// <summary>
///     GH-6952. One row of the actor registry, as a RavenDB document
/// </summary>
public class WolverineActorDocument
{
    public string Id { get; set; } = string.Empty;
    public string Uri { get; set; } = string.Empty;
    public string Alias { get; set; } = string.Empty;
    public string ActorId { get; set; } = string.Empty;
    public string? TenantId { get; set; }
    public ActorStatus Status { get; set; }
    public long PlacementHash { get; set; }
    public bool Declared { get; set; }
    public DateTimeOffset Created { get; set; }
    public DateTimeOffset LastActivity { get; set; }
    public DateTimeOffset? KeepUntil { get; set; }
    public string? PausedReason { get; set; }

    // GH-6943
    public bool IsParked { get; set; }

    internal static WolverineActorDocument From(ActorRecord record) => new()
    {
        Id = RavenDbActorStore.ActorDocumentId(record.Uri),
        Uri = record.Uri,
        Alias = record.Alias,
        ActorId = record.Id,
        TenantId = record.TenantId,
        Status = record.Status,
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
        Status = Status,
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
///     GH-6952. One reminder of one actor, as a RavenDB document
/// </summary>
public class WolverineActorReminderDocument
{
    public string Id { get; set; } = string.Empty;
    public string ActorUri { get; set; } = string.Empty;
    public string Name { get; set; } = string.Empty;
    public string Alias { get; set; } = string.Empty;
    public string? TenantId { get; set; }
    public long PlacementHash { get; set; }
    public string MessageType { get; set; } = string.Empty;
    public string Body { get; set; } = string.Empty;
    public DateTimeOffset NextDue { get; set; }
    public long? IntervalMilliseconds { get; set; }
    public string? Cron { get; set; }

    // GH-6948. The reminder's policy and firing count (ActorReminderPolicy.Write)
    public string? Policy { get; set; }

    internal static WolverineActorReminderDocument From(ActorReminder reminder) => new()
    {
        Id = RavenDbActorStore.ReminderDocumentId(reminder.ActorUri, reminder.Name),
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
///     GH-6952. The actor registry and reminders in RavenDB. A slot's actors are the documents of its aliases whose
///     placement hash falls in the slot. RQL cannot compute a modulo, and the slot count is deliberately not stored, so
///     the documents of the slot's aliases with the wanted status are read through an index and the slot is picked out
///     here. That reads a topology's actors of one status once per slot start, not once per message
/// </summary>
/// <summary>
///     GH-6946. The recorded layout of one actor topology, as a RavenDB document
/// </summary>
public class WolverineActorLayoutDocument
{
    public string Id { get; set; } = string.Empty;
    public string Topology { get; set; } = string.Empty;
    public int SlotCount { get; set; }
    public int Hashing { get; set; }
    public string Placement { get; set; } = string.Empty;
    public DateTimeOffset Recorded { get; set; }

    internal static WolverineActorLayoutDocument From(ActorLayout layout) => new()
    {
        Id = RavenDbActorStore.LayoutPrefix + layout.Topology,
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

internal sealed class RavenDbActorStore : IActorStore, IActorLayoutStore
{
    internal const string ActorPrefix = "wolverine-actors/";
    internal const string ReminderPrefix = "wolverine-actor-reminders/";
    internal const string LayoutPrefix = "wolverine-actor-layouts/";

    private const int MaxAttempts = 10;

    private readonly IDocumentStore _store;

    public RavenDbActorStore(IDocumentStore store)
    {
        _store = store;
    }

    internal static string ActorDocumentId(string uri) => ActorPrefix + uri;

    internal static string ReminderDocumentId(string uri, string name) => $"{ReminderPrefix}{uri}|{name}";

    public bool Enabled => true;

    private IAsyncDocumentSession openSession(bool optimistic = false)
    {
        var session = _store.OpenAsyncSession();
        session.Advanced.UseOptimisticConcurrency = optimistic;
        return session;
    }

    private static IRavenQueryable<T> fresh<T>(IAsyncDocumentSession session) =>
        session.Query<T>().Customize(x => x.WaitForNonStaleResults());

    /// <summary>
    ///     Change one actor's document under optimistic concurrency, trying again when another writer got there first.
    ///     <paramref name="change" /> returns false to leave the document alone. False when there is no document
    /// </summary>
    private async Task<bool> changeAsync(string uri, Func<WolverineActorDocument, bool> change, CancellationToken token)
    {
        for (var attempt = 1;; attempt++)
        {
            using var session = openSession(optimistic: true);
            var doc = await session.LoadAsync<WolverineActorDocument>(ActorDocumentId(uri), token).ConfigureAwait(false);
            if (doc == null) return false;
            if (!change(doc)) return true;

            try
            {
                await session.SaveChangesAsync(token).ConfigureAwait(false);
                return true;
            }
            catch (ConcurrencyException) when (attempt < MaxAttempts)
            {
            }
        }
    }

    /// <summary>Insert a document only if nothing has its id. False when something does</summary>
    private async Task<bool> insertAsync(object document, string id, CancellationToken token)
    {
        using var session = openSession(optimistic: true);

        // An empty change vector means "only if no document has this id"
        await session.StoreAsync(document, string.Empty, id, token).ConfigureAwait(false);
        try
        {
            await session.SaveChangesAsync(token).ConfigureAwait(false);
            return true;
        }
        catch (ConcurrencyException)
        {
            return false;
        }
    }

    private static bool isLive(WolverineActorDocument doc) =>
        doc.Status is not ActorStatus.Completed and not ActorStatus.Paused;

    public async Task<bool> RegisterAsync(ActorRecord record, CancellationToken token)
    {
        if (await markActiveAsync(record, token).ConfigureAwait(false)) return false;

        if (await insertAsync(WolverineActorDocument.From(record with { Status = ActorStatus.Active }),
                ActorDocumentId(record.Uri), token).ConfigureAwait(false))
        {
            return true;
        }

        // Another node, or a declaration, inserted it in between
        await markActiveAsync(record, token).ConfigureAwait(false);
        return false;
    }

    private Task<bool> markActiveAsync(ActorRecord record, CancellationToken token)
    {
        // A completed declared actor is never brought back by a straggling message, and a message that was already
        // running when the actor was paused does not resume it. A completed row counts as present
        return changeAsync(record.Uri, doc =>
        {
            if (!isLive(doc)) return false;
            doc.Status = ActorStatus.Active;
            doc.LastActivity = record.LastActivity;
            return true;
        }, token);
    }

    public Task<bool> DeclareAsync(ActorRecord record, CancellationToken token) =>
        insertAsync(WolverineActorDocument.From(record with { Declared = true }), ActorDocumentId(record.Uri), token);

    public async Task<IReadOnlyList<ActorRecord>> LoadSlotAsync(IReadOnlyList<string> aliases, int slot, int slotCount,
        ActorStatus status, CancellationToken token)
    {
        if (aliases.Count == 0) return [];

        using var session = openSession();
        var docs = await fresh<WolverineActorDocument>(session)
            .Where(x => x.Alias.In(aliases) && x.Status == status)
            .ToListAsync(token).ConfigureAwait(false);

        return docs.Where(x => x.PlacementHash % slotCount == slot)
            .OrderBy(x => x.Uri, StringComparer.Ordinal)
            .Select(x => x.ToRecord()).ToList();
    }

    public async Task SetStatusAsync(string uri, ActorStatus status, DateTimeOffset at, CancellationToken token)
    {
        // Only ResumeAsync() takes an actor out of Paused
        await changeAsync(uri, doc =>
        {
            if (!isLive(doc)) return false;
            doc.Status = status;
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
            paused = doc.Status != ActorStatus.Completed;
            if (!paused) return false;

            doc.Status = ActorStatus.Paused;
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
            resumed = doc.Status == ActorStatus.Paused;
            if (!resumed) return false;

            doc.Status = ActorStatus.Active;
            doc.PausedReason = null;
            doc.IsParked = false;
            doc.LastActivity = at;
            return true;
        }, token).ConfigureAwait(false);

        return resumed;
    }

    public async Task CompleteAsync(string uri, DateTimeOffset at, DateTimeOffset? keepUntil, CancellationToken token)
    {
        for (var attempt = 1;; attempt++)
        {
            using var session = openSession(optimistic: true);
            var doc = await session.LoadAsync<WolverineActorDocument>(ActorDocumentId(uri), token).ConfigureAwait(false);

            // A declared actor keeps its row, so it is never declared, and started, again. Any other completed actor
            // keeps its row only while retention says so (GH-5632)
            if (doc != null)
            {
                if (keepUntil.HasValue || doc.Declared)
                {
                    doc.Status = ActorStatus.Completed;
                    doc.LastActivity = at;
                    doc.KeepUntil = keepUntil;
                    doc.PausedReason = null;
                    doc.IsParked = false;
                }
                else
                {
                    session.Delete(doc);
                }
            }

            await deleteRemindersOfAsync(session, uri, token).ConfigureAwait(false);

            try
            {
                await session.SaveChangesAsync(token).ConfigureAwait(false);
                return;
            }
            catch (ConcurrencyException) when (attempt < MaxAttempts)
            {
            }
        }
    }

    private static async Task deleteRemindersOfAsync(IAsyncDocumentSession session, string uri, CancellationToken token)
    {
        var ids = await fresh<WolverineActorReminderDocument>(session)
            .Where(x => x.ActorUri == uri)
            .Select(x => x.Id)
            .ToListAsync(token).ConfigureAwait(false);

        foreach (var id in ids) session.Delete(id);
    }

    // GH-6946
    public async Task<ActorLayout?> LoadLayoutAsync(string topology, CancellationToken token)
    {
        using var session = openSession();
        var doc = await session.LoadAsync<WolverineActorLayoutDocument>(LayoutPrefix + topology, token).ConfigureAwait(false);
        return doc?.ToLayout();
    }

    // GH-6946
    public async Task SaveLayoutAsync(ActorLayout layout, CancellationToken token)
    {
        using var session = openSession();
        await session.StoreAsync(WolverineActorLayoutDocument.From(layout), LayoutPrefix + layout.Topology, token)
            .ConfigureAwait(false);
        await session.SaveChangesAsync(token).ConfigureAwait(false);
    }

    public async Task<ActorRecord?> FindAsync(string uri, CancellationToken token)
    {
        using var session = openSession();
        var doc = await session.LoadAsync<WolverineActorDocument>(ActorDocumentId(uri), token).ConfigureAwait(false);
        return doc?.ToRecord();
    }

    public async Task<ActorPage> QueryAsync(ActorQuery query, CancellationToken token)
    {
        var pageNumber = Math.Max(1, query.PageNumber);
        var pageSize = Math.Clamp(query.PageSize, 1, 1000);

        using var session = openSession();
        var queryable = fresh<WolverineActorDocument>(session);

        if (query.Alias.IsNotEmpty()) queryable = queryable.Where(x => x.Alias == query.Alias);
        if (query.TenantId.IsNotEmpty()) queryable = queryable.Where(x => x.TenantId == query.TenantId);
        if (query.Status.HasValue) queryable = queryable.Where(x => x.Status == query.Status.Value);

        // A literal prefix: StartsWith() has no wildcards. RavenDB compares it without regard to case
        if (query.IdPrefix.IsNotEmpty()) queryable = queryable.Where(x => x.ActorId.StartsWith(query.IdPrefix!));

        // The registry is read whole for the filter and ordered here, so the identity can break ties exactly as the
        // relational stores do, by ordinal comparison
        var all = await queryable.ToListAsync(token).ConfigureAwait(false);
        IEnumerable<WolverineActorDocument> ordered = query.OrderBy switch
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

    public async Task<int> DeleteTenantAsync(string tenantId, CancellationToken token)
    {
        using var session = openSession();
        var actorIds = await fresh<WolverineActorDocument>(session)
            .Where(x => x.TenantId == tenantId).Select(x => x.Id).ToListAsync(token).ConfigureAwait(false);
        var reminderIds = await fresh<WolverineActorReminderDocument>(session)
            .Where(x => x.TenantId == tenantId).Select(x => x.Id).ToListAsync(token).ConfigureAwait(false);

        foreach (var id in actorIds.Concat(reminderIds)) session.Delete(id);

        await session.SaveChangesAsync(token).ConfigureAwait(false);
        return actorIds.Count;
    }

    public async Task<int> PurgeCompletedAsync(IReadOnlyList<string> aliases, int slot, int slotCount,
        DateTimeOffset now, CancellationToken token)
    {
        if (aliases.Count == 0) return 0;

        using var session = openSession();
        var expired = await fresh<WolverineActorDocument>(session)
            .Where(x => x.Alias.In(aliases) && x.Status == ActorStatus.Completed && x.Declared == false &&
                        x.KeepUntil != null && x.KeepUntil <= now)
            .ToListAsync(token).ConfigureAwait(false);

        var purged = expired.Where(x => x.PlacementHash % slotCount == slot).ToList();
        if (purged.Count == 0) return 0;

        foreach (var doc in purged) session.Delete(doc);
        await session.SaveChangesAsync(token).ConfigureAwait(false);
        return purged.Count;
    }

    public async Task<IReadOnlyList<ActorReminder>> LoadRemindersAsync(IReadOnlyList<string> aliases, int slot,
        int slotCount, CancellationToken token)
    {
        if (aliases.Count == 0) return [];

        using var session = openSession();
        var docs = await fresh<WolverineActorReminderDocument>(session)
            .Where(x => x.Alias.In(aliases))
            .ToListAsync(token).ConfigureAwait(false);

        return docs.Where(x => x.PlacementHash % slotCount == slot).Select(x => x.ToReminder()).ToList();
    }

    /// <summary>
    ///     GH-7121. The window goes into the indexed query, so the documents of the topology's other slots that come back
    ///     are only the ones due as soon, and the slot is picked out here as <see cref="LoadRemindersAsync" /> does
    /// </summary>
    public async Task<IReadOnlyList<ActorReminder>> LoadRemindersDueByAsync(IReadOnlyList<string> aliases, int slot,
        int slotCount, DateTimeOffset dueBy, CancellationToken token)
    {
        if (aliases.Count == 0) return [];

        using var session = openSession();
        var docs = await fresh<WolverineActorReminderDocument>(session)
            .Where(x => x.Alias.In(aliases) && x.NextDue <= dueBy)
            .ToListAsync(token).ConfigureAwait(false);

        return docs.Where(x => x.PlacementHash % slotCount == slot).Select(x => x.ToReminder()).ToList();
    }

    public async Task<IReadOnlyList<ActorReminder>> RemindersForAsync(string actorUri, CancellationToken token)
    {
        using var session = openSession();
        var docs = await fresh<WolverineActorReminderDocument>(session)
            .Where(x => x.ActorUri == actorUri)
            .ToListAsync(token).ConfigureAwait(false);

        return docs.OrderBy(x => x.Name, StringComparer.Ordinal).Select(x => x.ToReminder()).ToList();
    }

    public async Task ApplyReminderChangesAsync(IReadOnlyList<ActorReminderChange> changes, CancellationToken token)
    {
        if (changes.Count == 0) return;

        using var session = openSession();
        await ApplyReminderChangesAsync(session, changes, token).ConfigureAwait(false);

        try
        {
            await session.SaveChangesAsync(token).ConfigureAwait(false);
        }
        catch (ConcurrencyException) when (changes.FirstOrDefault(x => x.IfStillDueAt.HasValue) is { } claim)
        {
            // Changed by someone else since it was loaded a moment ago
            throw new StaleActorReminderException(claim);
        }
    }

    /// <summary>
    ///     Queue reminder changes in a session, which may be the one that saves the actor, so they commit with it. A change
    ///     with <see cref="ActorReminderChange.IfStillDueAt" /> is checked against the stored reminder now, and saved with
    ///     its change vector, so the save is refused if another node changes the reminder in between
    /// </summary>
    internal static async Task ApplyReminderChangesAsync(IAsyncDocumentSession session,
        IReadOnlyList<ActorReminderChange> changes, CancellationToken token)
    {
        foreach (var change in changes)
        {
            var id = ReminderDocumentId(change.ActorUri, change.Name);

            if (change.IfStillDueAt.HasValue)
            {
                var stored = await session.LoadAsync<WolverineActorReminderDocument>(id, token).ConfigureAwait(false);
                if (!change.AppliesTo(stored?.NextDue)) throw new StaleActorReminderException(change);

                var claimedAt = session.Advanced.GetChangeVectorFor(stored);
                if (change.IsDelete)
                {
                    session.Delete(id, claimedAt);
                    continue;
                }

                await session.StoreAsync(stored, claimedAt, id, token).ConfigureAwait(false);
            }

            if (change.Upsert is { } reminder)
            {
                // Storing a new entity under an id the session already tracks would throw, so update in place
                var existing = await session.LoadAsync<WolverineActorReminderDocument>(id, token).ConfigureAwait(false);
                var updated = WolverineActorReminderDocument.From(reminder);
                if (existing == null)
                {
                    await session.StoreAsync(updated, id, token).ConfigureAwait(false);
                }
                else
                {
                    existing.Alias = updated.Alias;
                    existing.TenantId = updated.TenantId;
                    existing.PlacementHash = updated.PlacementHash;
                    existing.MessageType = updated.MessageType;
                    existing.Body = updated.Body;
                    existing.NextDue = updated.NextDue;
                    existing.IntervalMilliseconds = updated.IntervalMilliseconds;
                    existing.Cron = updated.Cron;
                    existing.Policy = updated.Policy;
                }
            }
            else
            {
                session.Delete(id);
            }
        }
    }

    public async Task InsertRemindersIfAbsentAsync(IReadOnlyList<ActorReminder> reminders, CancellationToken token)
    {
        foreach (var reminder in reminders)
        {
            // Already there: leave it alone
            await insertAsync(WolverineActorReminderDocument.From(reminder),
                ReminderDocumentId(reminder.ActorUri, reminder.Name), token).ConfigureAwait(false);
        }
    }

    public async Task DeleteAsync(string uri, CancellationToken token)
    {
        using var session = openSession();
        session.Delete(ActorDocumentId(uri));
        await session.SaveChangesAsync(token).ConfigureAwait(false);
    }

    public async Task<IReadOnlyList<ActorCount>> CountAsync(string? tenantId, CancellationToken token)
    {
        using var session = openSession();
        var queryable = fresh<WolverineActorDocument>(session);
        if (tenantId.IsNotEmpty()) queryable = queryable.Where(x => x.TenantId == tenantId);

        var docs = await queryable.Select(x => new { x.Alias, x.Status }).ToListAsync(token).ConfigureAwait(false);
        return docs.GroupBy(x => (x.Alias, x.Status))
            .OrderBy(x => x.Key.Alias, StringComparer.Ordinal).ThenBy(x => x.Key.Status.ToString(), StringComparer.Ordinal)
            .Select(x => new ActorCount(x.Key.Alias, x.Key.Status, x.LongCount()))
            .ToList();
    }

    public async Task<IReadOnlyList<ActorSlotCount>> CountBySlotAsync(IReadOnlyList<string> aliases, int slotCount,
        string? tenantId, CancellationToken token)
    {
        if (aliases.Count == 0 || slotCount <= 0) return [];

        using var session = openSession();
        var queryable = fresh<WolverineActorDocument>(session).Where(x => x.Alias.In(aliases));
        if (tenantId.IsNotEmpty()) queryable = queryable.Where(x => x.TenantId == tenantId);

        var docs = await queryable.Select(x => new { x.Alias, x.Status, x.PlacementHash })
            .ToListAsync(token).ConfigureAwait(false);

        return docs.GroupBy(x => (x.Alias, Slot: (int)(x.PlacementHash % slotCount), x.Status))
            .OrderBy(x => x.Key.Alias, StringComparer.Ordinal).ThenBy(x => x.Key.Slot)
            .ThenBy(x => x.Key.Status.ToString(), StringComparer.Ordinal)
            .Select(x => new ActorSlotCount(x.Key.Alias, x.Key.Slot, x.Key.Status, x.LongCount()))
            .ToList();
    }
}
