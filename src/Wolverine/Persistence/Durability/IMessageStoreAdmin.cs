using JasperFx;
using Wolverine.Logging;
using Wolverine.Persistence.Durability.EnvelopeManagement;

namespace Wolverine.Persistence.Durability;

public interface IMessageStoreAdmin
{
    Task DeleteAllHandledAsync();
    
    /// <summary>
    ///     Clears out all persisted envelopes
    /// </summary>
    /// <returns></returns>
    Task ClearAllAsync();

    /// <summary>
    ///     Rebuilds the envelope storage and clears out any
    ///     persisted state
    /// </summary>
    /// <returns></returns>
    Task RebuildAsync();

    /// <summary>
    ///     Access the current count of persisted envelopes
    /// </summary>
    /// <returns></returns>
    Task<PersistedCounts> FetchCountsAsync();

    /// <summary>
    ///     GH-5671. Count the stored messages by message type name and where they sit: incoming and scheduled
    ///     envelopes (not handled ones), dead letters that are not archived, and actor reminders. One cheap query that
    ///     returns distinct type names with counts, never rows. Null, the default, means the store cannot tell
    /// </summary>
    Task<IReadOnlyList<StoredMessageTypeCount>?> FetchStoredMessageTypesAsync(CancellationToken token) =>
        Task.FromResult<IReadOnlyList<StoredMessageTypeCount>?>(null);

    /// <summary>
    ///     What waits in the outbox: the rows counted by destination and owner, with the oldest and newest stored
    ///     timestamp of each group. One grouped read that never reads a message body, never claims or locks a row and
    ///     never changes an owner, so any process may call it, whichever node holds the rows. A multi-tenanted store
    ///     answers for every database it serves
    /// </summary>
    /// <exception cref="NotSupportedException">The message store cannot list its outbox</exception>
    Task<IReadOnlyList<OutgoingEnvelopeGroup>> SummarizeOutgoingAsync(CancellationToken token)
    {
        throw new NotSupportedException($"{GetType().FullName} does not support {nameof(SummarizeOutgoingAsync)}()");
    }

    /// <summary>
    ///     One page of the outbox rows that match the query, oldest stored timestamp first, read from their columns
    ///     alone. Read-only and body-free like <see cref="SummarizeOutgoingAsync" />, and a page is never larger than
    ///     <see cref="StoredEnvelopeQuery.MaxPageSize" />
    /// </summary>
    /// <exception cref="NotSupportedException">The message store cannot list its outbox</exception>
    Task<OutgoingEnvelopeResults> QueryOutgoingAsync(OutgoingEnvelopeQuery query, CancellationToken token)
    {
        throw new NotSupportedException($"{GetType().FullName} does not support {nameof(QueryOutgoingAsync)}()");
    }

    /// <summary>
    ///     What waits in the inbox: the <see cref="EnvelopeStatus.Incoming" /> and <see cref="EnvelopeStatus.Scheduled" />
    ///     rows counted by listener address, owner and status, with the oldest and newest stored timestamp of each group.
    ///     Read-only and body-free like <see cref="SummarizeOutgoingAsync" />. A multi-tenanted store answers for every
    ///     database it serves
    /// </summary>
    /// <exception cref="NotSupportedException">The message store cannot list its inbox</exception>
    Task<IReadOnlyList<IncomingEnvelopeGroup>> SummarizeIncomingAsync(CancellationToken token)
    {
        throw new NotSupportedException($"{GetType().FullName} does not support {nameof(SummarizeIncomingAsync)}()");
    }

    /// <summary>
    ///     One page of the inbox rows that match the query, oldest stored timestamp first, read from their columns
    ///     alone. Read-only and body-free like <see cref="SummarizeOutgoingAsync" />, and a page is never larger than
    ///     <see cref="StoredEnvelopeQuery.MaxPageSize" />
    /// </summary>
    /// <exception cref="NotSupportedException">The message store cannot list its inbox</exception>
    Task<IncomingEnvelopeResults> QueryIncomingAsync(IncomingEnvelopeQuery query, CancellationToken token)
    {
        throw new NotSupportedException($"{GetType().FullName} does not support {nameof(QueryIncomingAsync)}()");
    }

    /// <summary>
    ///     Fetch all persisted incoming envelopes
    /// </summary>
    /// <returns></returns>
    Task<IReadOnlyList<Envelope>> AllIncomingAsync();

    /// <summary>
    ///     Fetch all persisted, outgoing envelopes
    /// </summary>
    /// <returns></returns>
    Task<IReadOnlyList<Envelope>> AllOutgoingAsync();

    /// <summary>
    ///     Release the node specific ownership of all persisted envelopes so they
    ///     may be claimed by other nodes
    /// </summary>
    /// <returns></returns>
    Task ReleaseAllOwnershipAsync();
    
    /// <summary>
    ///     Release the node specific ownership of all persisted envelopes for a specific node so they
    ///     may be claimed by other nodes
    /// </summary>
    /// <returns></returns>
    Task ReleaseAllOwnershipAsync(int ownerId);

    /// <summary>
    ///     Merely checks whether or not the system can connect to the durable envelope storage as an
    ///     environment check
    /// </summary>
    /// <param name="token"></param>
    /// <returns></returns>
    public Task CheckConnectivityAsync(CancellationToken token);

    /// <summary>
    ///     Verify that the durable envelope storage objects (schema/tables) actually exist and match the
    ///     configured schema, throwing when they do not. Used by <c>resources check</c> so a missing or
    ///     un-provisioned schema is reported as unhealthy rather than passing on connectivity alone.
    ///     The default is a no-op for stores that don't support schema introspection.
    /// </summary>
    Task AssertStorageExistsAsync(CancellationToken token) => Task.CompletedTask;

    /// <summary>
    ///     Verify that the durable envelope storage has been provisioned at all, throwing when it has not.
    ///     Deliberately weaker AND far cheaper than <see cref="AssertStorageExistsAsync" />: it asks only
    ///     whether the storage exists, not whether it matches the configured schema exactly.
    /// </summary>
    /// <remarks>
    ///     This is the startup-path check for <c>AutoBuildMessageStorageOnStartup = AutoCreate.None</c>
    ///     (GH-4166). Startup used to call <see cref="AssertStorageExistsAsync" />, whose RDBMS
    ///     implementation runs the same full Weasel schema diff as the migration itself -- 14 schema
    ///     objects including five stored procedures on SQL Server, measured at ~80ms against a warm local
    ///     database and enough to blow the 30s command timeout on a small Azure SQL tier. That is exactly
    ///     the work <c>None</c> is set to avoid.
    ///
    ///     It is also deliberately tolerant of drift. <c>None</c> is a claim that something else owns the
    ///     schema, so failing startup because a column differs from what this Wolverine version would have
    ///     built punishes the controlled-migration and rolling-deploy cases that set it. Absent storage is
    ///     the failure worth catching early, and it is the one this catches.
    ///
    ///     The default is a no-op for stores that cannot introspect their own storage.
    /// </remarks>
    Task AssertStorageProvisionedAsync(CancellationToken token) => Task.CompletedTask;

    /// <summary>
    ///     Apply any necessary database migrations to bring the underlying envelope
    ///     storage to the configured requirements of the Wolverine system
    /// </summary>
    /// <returns></returns>
    Task MigrateAsync();

    /// <summary>
    ///     Apply any necessary database migrations to bring the underlying envelope storage to the
    ///     configured requirements of the Wolverine system, overriding the store's configured
    ///     AutoCreate rules. This is the path used by explicit setup operations like
    ///     "resources setup" or IHost.SetupResources() where a configured AutoCreate of None
    ///     should not suppress the storage provisioning. The default implementation ignores the
    ///     override and delegates to <see cref="MigrateAsync()"/> for stores whose migrations
    ///     are not gated by AutoCreate rules.
    /// </summary>
    /// <param name="overrideAutoCreate">When not null, use this AutoCreate rule in place of the store's configured value</param>
    Task MigrateAsync(AutoCreate? overrideAutoCreate) => MigrateAsync();
}