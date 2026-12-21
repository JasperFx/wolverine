using Microsoft.Extensions.Logging;

namespace Wolverine.Persistence.Durability;

/// <summary>
///     GH-6864. Releasing the inbox and outbox rows of an ejected node in databases other than the one that holds
///     the node rows: the tenant databases of a multi-tenanted store and every ancillary store. The main database
///     releases them in the same statement that deletes the node row (<c>INodeAgentPersistence.DeleteAsync</c>).
/// </summary>
internal static class EjectedNodeRelease
{
    /// <summary>
    ///     How many databases are released at once. Each tenant database has its own connection pool, so this
    ///     only bounds the work a single ejection puts on the leader, not on any one database.
    /// </summary>
    internal const int MaxParallelism = 8;

    /// <summary>
    ///     Best-effort and in parallel: a database that cannot be reached is logged and left to its own orphan
    ///     sweep (<c>DurabilityAgent</c>), which stays the safety net. Never throws, so one unreachable tenant
    ///     database cannot fail the ejection of the node or the rest of the leader's health check.
    /// </summary>
    internal static async Task ReleaseAsync(IEnumerable<IMessageStore> databases, int nodeNumber, ILogger logger)
    {
        var targets = databases.Distinct(ReferenceEqualityComparer.Instance).Cast<IMessageStore>().ToArray();
        if (targets.Length == 0) return;

        await Parallel.ForEachAsync(targets, new ParallelOptions { MaxDegreeOfParallelism = MaxParallelism },
            async (database, _) =>
            {
                try
                {
                    await database.Admin.ReleaseAllOwnershipAsync(nodeNumber);
                }
                catch (ObjectDisposedException)
                {
                    // The host is shutting down underneath the health check; nothing to release into
                }
                catch (Exception e)
                {
                    logger.LogWarning(e,
                        "Could not release the inbox and outbox envelopes of ejected node number {NodeNumber} in message store {Store}. That database's orphaned message sweep will release them once it can reach the database",
                        nodeNumber, database.Uri);
                }
            });
    }
}
