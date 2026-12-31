namespace Wolverine.Actors;

/// <summary>
///     GH-6256. Where an actor is in its life
/// </summary>
public enum ActorStatus
{
    /// <summary>Kept in memory by the node that owns its slot, and loaded again when that slot starts</summary>
    Active,

    /// <summary>
    ///     Dropped from memory after sitting idle for its type's idle timeout. Still registered: a message or a
    ///     reminder loads it again
    /// </summary>
    Passivated,

    /// <summary>
    ///     Finished. Only a declared actor keeps its row once it completes, so it is never started again
    /// </summary>
    Completed,

    /// <summary>
    ///     GH-6339. Held still by <c>IActorRegistry.PauseAsync()</c>: its mailbox is not dispatched, its messages wait in
    ///     order, and its reminders wait, until <c>IActorRegistry.ResumeAsync()</c>. Recorded on the registry row, so the
    ///     slot's next owner holds it too
    /// </summary>
    Paused
}

/// <summary>
///     GH-6256. One row of the <c>wolverine_actors</c> registry, which is also the serializable snapshot of an actor
///     that <see cref="IActorRegistry" /> hands out
/// </summary>
public sealed record ActorRecord
{
    /// <summary>The actor's identity, <c>actor://{name}/{id}</c> or <c>actor://{name}/{tenant}/{id}</c></summary>
    public required string Uri { get; init; }

    /// <summary>The actor type's alias</summary>
    public required string Alias { get; init; }

    /// <summary>The actor's id, as the string in its identity</summary>
    public required string Id { get; init; }

    /// <summary>The tenant the actor belongs to, or null</summary>
    public string? TenantId { get; init; }

    public ActorStatus Status { get; init; } = ActorStatus.Active;

    /// <summary>
    ///     The hash that places the actor in a slot: of the identity, or of the tenant id under tenant placement. A
    ///     slot finds its actors with <c>placement_hash % slot_count = slot</c>, so changing the slot count moves
    ///     actors between slots without touching the table
    /// </summary>
    public long PlacementHash { get; init; }

    /// <summary>True for a well-known actor declared in the options, which keeps a Completed row when it finishes</summary>
    public bool Declared { get; init; }

    public DateTimeOffset Created { get; init; }

    public DateTimeOffset LastActivity { get; init; }

    /// <summary>
    ///     GH-5632. When a Completed row may be purged, or null to keep it. A declared actor's row is never purged
    /// </summary>
    public DateTimeOffset? KeepUntil { get; init; }

    /// <summary>
    ///     GH-6339. Why the actor was paused, while its <see cref="Status" /> is <see cref="ActorStatus.Paused" />
    /// </summary>
    public string? PausedReason { get; init; }

    /// <summary>
    ///     GH-6943. Whether the actor is parked: paused by Wolverine because it used up its failure budget, with the budget
    ///     and its last failure as the <see cref="PausedReason" />. A parked actor's <see cref="Status" /> is
    ///     <see cref="ActorStatus.Paused" />, and <c>IActorRegistry.ResumeAsync()</c> un-parks it
    /// </summary>
    public bool IsParked { get; init; }
}

/// <summary>
///     GH-6256. Which registry rows to read, a page at a time
/// </summary>
public sealed record ActorQuery
{
    public string? Alias { get; init; }
    public string? TenantId { get; init; }
    public ActorStatus? Status { get; init; }

    /// <summary>
    ///     GH-6427. Only the actors whose id (<see cref="ActorRecord.Id" />, not the whole identity) starts with this
    ///     text. Matched literally: <c>%</c> and <c>_</c> are not wildcards. Whether the match is case sensitive is up to
    ///     the database's collation
    /// </summary>
    public string? IdPrefix { get; init; }

    /// <summary>
    ///     GH-6427. The order of the page. <see cref="ActorQueryOrder.Uri" /> by default
    /// </summary>
    public ActorQueryOrder OrderBy { get; init; } = ActorQueryOrder.Uri;

    /// <summary>One-based</summary>
    public int PageNumber { get; init; } = 1;

    public int PageSize { get; init; } = 100;
}

/// <summary>
///     GH-6427. The order an <see cref="ActorQuery" /> reads registry rows in. Rows with the same
///     <see cref="ActorRecord.LastActivity" /> are ordered by their identity, so paging is stable
/// </summary>
public enum ActorQueryOrder
{
    /// <summary>By the actor's identity. The default</summary>
    Uri,

    /// <summary>
    ///     Longest since the actor was registered or last changed status first. The registry's last activity isn't moved by
    ///     every message an actor handles
    /// </summary>
    LastActivityAscending,

    /// <summary>
    ///     Most recently registered, loaded again, paused, resumed or passivated first. The registry's last activity isn't
    ///     moved by every message an actor handles
    /// </summary>
    LastActivityDescending
}

/// <summary>
///     GH-6427. How many registered actors of one actor type have one status
/// </summary>
public sealed record ActorCount(string Alias, ActorStatus Status, long Count);

/// <summary>
///     GH-6427. How many registered actors of one actor type, with one status, are placed in one slot. The store reads
///     <see cref="Alias" />, <see cref="Slot" />, <see cref="Status" /> and <see cref="Count" />; the registry adds
///     the slot's topology and the node that owns the slot
/// </summary>
public sealed record ActorSlotCount(string Alias, int Slot, ActorStatus Status, long Count)
{
    /// <summary>The name of the actor topology the slot belongs to</summary>
    public string? Topology { get; init; }

    /// <summary>
    ///     The assigned node number of the node that owns the slot, as on <c>ActorSnapshot.OwningNodeNumber</c>. Null
    ///     while the slot is not assigned to any node, or outside <see cref="DurabilityMode.Balanced" /> mode
    /// </summary>
    public int? OwningNodeNumber { get; init; }
}

/// <summary>
///     GH-6256. A page of registry rows and how many match in all
/// </summary>
public sealed record ActorPage(IReadOnlyList<ActorRecord> Actors, long TotalCount, int PageNumber, int PageSize);

/// <summary>
///     GH-6256. The <c>wolverine_actors</c> registry in the main message store, created only when actors are turned on
/// </summary>
public interface IActorStore
{
    /// <summary>False for a message store that keeps no actor registry</summary>
    bool Enabled { get; }

    /// <summary>
    ///     Record that an actor exists and is active: insert its row if absent, or mark it Active again. Called right
    ///     after the actor's first successful commit on a node, outside that commit, because the actor's state may live
    ///     in another database
    /// </summary>
    Task<bool> RegisterAsync(ActorRecord record, CancellationToken token);

    /// <summary>
    ///     Insert the row of a declared actor if it is absent. True when this call inserted it, which is the one caller
    ///     that starts the actor, however many nodes start at once
    /// </summary>
    Task<bool> DeclareAsync(ActorRecord record, CancellationToken token);

    /// <summary>
    ///     The rows of one slot, for the aliases placed on that slot's topology, with one status
    /// </summary>
    Task<IReadOnlyList<ActorRecord>> LoadSlotAsync(IReadOnlyList<string> aliases, int slot, int slotCount,
        ActorStatus status, CancellationToken token);

    /// <summary>
    ///     GH-6944. At most <paramref name="limit" /> actors of one slot with this status, the most recently active first,
    ///     for a starting slot with a limit on the actors it keeps in memory. A store that can order and limit its query
    ///     reads no more rows than that
    /// </summary>
    async Task<IReadOnlyList<ActorRecord>> LoadMostRecentInSlotAsync(IReadOnlyList<string> aliases, int slot,
        int slotCount, ActorStatus status, int limit, CancellationToken token)
    {
        var rows = await LoadSlotAsync(aliases, slot, slotCount, status, token).ConfigureAwait(false);
        return rows.OrderByDescending(x => x.LastActivity).ThenBy(x => x.Uri, StringComparer.Ordinal).Take(limit).ToArray();
    }

    Task SetStatusAsync(string uri, ActorStatus status, DateTimeOffset at, CancellationToken token);

    /// <summary>
    ///     An actor completed: delete its row, or keep a declared actor's row as Completed
    /// </summary>
    Task CompleteAsync(string uri, DateTimeOffset at, DateTimeOffset? keepUntil, CancellationToken token);

    Task<ActorRecord?> FindAsync(string uri, CancellationToken token);

    Task<ActorPage> QueryAsync(ActorQuery query, CancellationToken token);

    /// <summary>Delete every row of one tenant</summary>
    Task<int> DeleteTenantAsync(string tenantId, CancellationToken token);

    /// <summary>
    ///     GH-5632. Delete the Completed rows of one slot whose retention has run out. A declared actor's row is never
    ///     purged, because it is what stops the actor from being declared, and run, again
    /// </summary>
    Task<int> PurgeCompletedAsync(IReadOnlyList<string> aliases, int slot, int slotCount, DateTimeOffset now,
        CancellationToken token);

    /// <summary>
    ///     GH-6257. The reminders of one slot's actors, for the aliases placed on that slot's topology
    /// </summary>
    Task<IReadOnlyList<ActorReminder>> LoadRemindersAsync(IReadOnlyList<string> aliases, int slot, int slotCount,
        CancellationToken token);

    /// <summary>
    ///     GH-7121. The reminders of one slot's actors that come due at or before <paramref name="dueBy" />, overdue ones
    ///     included, for the owner of a slot that reads its reminders again. Every such reminder has to come back: the
    ///     owner takes one it holds that is due by then and does not come back as deleted, or moved later. A store may
    ///     return more than that. The default does, and is as correct as it was before: it reads all of the slot's
    ///     reminders with <see cref="LoadRemindersAsync" />
    /// </summary>
    Task<IReadOnlyList<ActorReminder>> LoadRemindersDueByAsync(IReadOnlyList<string> aliases, int slot, int slotCount,
        DateTimeOffset dueBy, CancellationToken token) =>
        LoadRemindersAsync(aliases, slot, slotCount, token);

    /// <summary>
    ///     GH-6257. The reminders of one actor
    /// </summary>
    Task<IReadOnlyList<ActorReminder>> RemindersForAsync(string actorUri, CancellationToken token);

    /// <summary>
    ///     How far the due time a reminder is read back with may be from the one that was written, for the two to be the
    ///     same occurrence. Half a millisecond, unless the store keeps times more coarsely than that
    /// </summary>
    TimeSpan ReminderDueTolerance => ActorReminderChange.DueTolerance;

    /// <summary>
    ///     GH-6257. Write reminder changes in a transaction of their own. Used when the actor's own transaction cannot
    ///     reach the reminder table. Throws a <see cref="StaleActorReminderException" /> and changes nothing when a
    ///     change's <see cref="ActorReminderChange.IfStillDueAt" /> no longer matches the stored reminder
    /// </summary>
    Task ApplyReminderChangesAsync(IReadOnlyList<ActorReminderChange> changes, CancellationToken token);

    /// <summary>
    ///     GH-6257. Insert reminders that are not there yet, leaving any existing reminder of the same name alone. Used for
    ///     the reminders declared on an actor type, when an actor is created
    /// </summary>
    Task InsertRemindersIfAbsentAsync(IReadOnlyList<ActorReminder> reminders, CancellationToken token);

    /// <summary>
    ///     GH-6339. Mark a registered actor Paused, with why. False when no actor that has not completed is registered
    ///     under <paramref name="uri" />. Default-implemented so a registry written before pausing existed still loads: the
    ///     default throws <see cref="NotSupportedException" />
    /// </summary>
    Task<bool> PauseAsync(string uri, string reason, DateTimeOffset at, CancellationToken token) =>
        throw new NotSupportedException($"{GetType().FullName} cannot pause actors");

    /// <summary>
    ///     GH-6943. Mark a registered actor parked: Paused, with the reason Wolverine wrote, and its parked flag set.
    ///     <see cref="ResumeAsync" /> un-parks it. False when no actor that has not completed is registered under
    ///     <paramref name="uri" />. Default-implemented as <see cref="PauseAsync" /> is
    /// </summary>
    Task<bool> ParkAsync(string uri, string reason, DateTimeOffset at, CancellationToken token) =>
        throw new NotSupportedException($"{GetType().FullName} cannot park actors");

    /// <summary>
    ///     GH-6339. Mark a Paused actor Active again. False when the actor is not paused. Default-implemented as
    ///     <see cref="PauseAsync" /> is. GH-6943: also clears the parked flag
    /// </summary>
    Task<bool> ResumeAsync(string uri, DateTimeOffset at, CancellationToken token) =>
        throw new NotSupportedException($"{GetType().FullName} cannot resume actors");

    /// <summary>
    ///     GH-6416. Delete one actor's row, whatever its status: a message that was running when the actor's tenant was
    ///     purged takes back the registration it wrote. Default-implemented as <see cref="PauseAsync" /> is
    /// </summary>
    Task DeleteAsync(string uri, CancellationToken token) =>
        throw new NotSupportedException($"{GetType().FullName} cannot delete one actor");

    /// <summary>
    ///     GH-6427. How many registered actors there are of each actor type and status, for one tenant or, with a null
    ///     <paramref name="tenantId" />, for every tenant summed. Combinations with no actors are left out.
    ///     Default-implemented as <see cref="PauseAsync" /> is
    /// </summary>
    Task<IReadOnlyList<ActorCount>> CountAsync(string? tenantId, CancellationToken token) =>
        throw new NotSupportedException($"{GetType().FullName} cannot count actors");

    /// <summary>
    ///     GH-6427. How many registered actors of the given aliases, all placed on one topology of
    ///     <paramref name="slotCount" /> slots, there are in each slot, by actor type and status. For one tenant or, with a
    ///     null <paramref name="tenantId" />, for every tenant summed. Slots with no actors are left out.
    ///     Default-implemented as <see cref="PauseAsync" /> is
    /// </summary>
    Task<IReadOnlyList<ActorSlotCount>> CountBySlotAsync(IReadOnlyList<string> aliases, int slotCount, string? tenantId,
        CancellationToken token) =>
        throw new NotSupportedException($"{GetType().FullName} cannot count actors by slot");
}

/// <summary>
///     The registry of a message store that keeps none
/// </summary>
public sealed class NullActorStore : IActorStore
{
    public static readonly NullActorStore Instance = new();

    private NullActorStore()
    {
    }

    public bool Enabled => false;

    public Task<bool> RegisterAsync(ActorRecord record, CancellationToken token) => Task.FromResult(false);

    public Task<bool> DeclareAsync(ActorRecord record, CancellationToken token) => Task.FromResult(false);

    public Task<IReadOnlyList<ActorRecord>> LoadSlotAsync(IReadOnlyList<string> aliases, int slot, int slotCount,
        ActorStatus status, CancellationToken token) =>
        Task.FromResult<IReadOnlyList<ActorRecord>>([]);

    public Task SetStatusAsync(string uri, ActorStatus status, DateTimeOffset at, CancellationToken token) =>
        Task.CompletedTask;

    public Task CompleteAsync(string uri, DateTimeOffset at, DateTimeOffset? keepUntil, CancellationToken token) =>
        Task.CompletedTask;

    public Task<ActorRecord?> FindAsync(string uri, CancellationToken token) => Task.FromResult<ActorRecord?>(null);

    public Task<ActorPage> QueryAsync(ActorQuery query, CancellationToken token) =>
        Task.FromResult(new ActorPage([], 0, query.PageNumber, query.PageSize));

    public Task<int> DeleteTenantAsync(string tenantId, CancellationToken token) => Task.FromResult(0);

    public Task<int> PurgeCompletedAsync(IReadOnlyList<string> aliases, int slot, int slotCount, DateTimeOffset now,
        CancellationToken token) => Task.FromResult(0);

    public Task<IReadOnlyList<ActorReminder>> LoadRemindersAsync(IReadOnlyList<string> aliases, int slot, int slotCount,
        CancellationToken token) => Task.FromResult<IReadOnlyList<ActorReminder>>([]);

    public Task<IReadOnlyList<ActorReminder>> LoadRemindersDueByAsync(IReadOnlyList<string> aliases, int slot,
        int slotCount, DateTimeOffset dueBy, CancellationToken token) =>
        Task.FromResult<IReadOnlyList<ActorReminder>>([]);

    public Task<IReadOnlyList<ActorReminder>> RemindersForAsync(string actorUri, CancellationToken token) =>
        Task.FromResult<IReadOnlyList<ActorReminder>>([]);

    public Task ApplyReminderChangesAsync(IReadOnlyList<ActorReminderChange> changes, CancellationToken token) =>
        Task.CompletedTask;

    public Task InsertRemindersIfAbsentAsync(IReadOnlyList<ActorReminder> reminders, CancellationToken token) =>
        Task.CompletedTask;

    public Task<bool> PauseAsync(string uri, string reason, DateTimeOffset at, CancellationToken token) =>
        Task.FromResult(false);

    public Task<bool> ParkAsync(string uri, string reason, DateTimeOffset at, CancellationToken token) =>
        Task.FromResult(false);

    public Task<bool> ResumeAsync(string uri, DateTimeOffset at, CancellationToken token) => Task.FromResult(false);

    public Task DeleteAsync(string uri, CancellationToken token) => Task.CompletedTask;

    public Task<IReadOnlyList<ActorCount>> CountAsync(string? tenantId, CancellationToken token) =>
        Task.FromResult<IReadOnlyList<ActorCount>>([]);

    public Task<IReadOnlyList<ActorSlotCount>> CountBySlotAsync(IReadOnlyList<string> aliases, int slotCount,
        string? tenantId, CancellationToken token) =>
        Task.FromResult<IReadOnlyList<ActorSlotCount>>([]);
}
