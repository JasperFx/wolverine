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
    Completed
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
}

/// <summary>
///     GH-6256. Which registry rows to read, a page at a time
/// </summary>
public sealed record ActorQuery
{
    public string? Alias { get; init; }
    public string? TenantId { get; init; }
    public ActorStatus? Status { get; init; }

    /// <summary>One-based</summary>
    public int PageNumber { get; init; } = 1;

    public int PageSize { get; init; } = 100;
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
    ///     GH-6257. The reminders of one actor
    /// </summary>
    Task<IReadOnlyList<ActorReminder>> RemindersForAsync(string actorUri, CancellationToken token);

    /// <summary>
    ///     GH-6257. Write reminder changes in a transaction of their own. Used when the actor's own transaction cannot
    ///     reach the reminder table
    /// </summary>
    Task ApplyReminderChangesAsync(IReadOnlyList<ActorReminderChange> changes, CancellationToken token);

    /// <summary>
    ///     GH-6257. Insert reminders that are not there yet, leaving any existing reminder of the same name alone. Used for
    ///     the reminders declared on an actor type, when an actor is created
    /// </summary>
    Task InsertRemindersIfAbsentAsync(IReadOnlyList<ActorReminder> reminders, CancellationToken token);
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

    public Task<IReadOnlyList<ActorReminder>> RemindersForAsync(string actorUri, CancellationToken token) =>
        Task.FromResult<IReadOnlyList<ActorReminder>>([]);

    public Task ApplyReminderChangesAsync(IReadOnlyList<ActorReminderChange> changes, CancellationToken token) =>
        Task.CompletedTask;

    public Task InsertRemindersIfAbsentAsync(IReadOnlyList<ActorReminder> reminders, CancellationToken token) =>
        Task.CompletedTask;
}
