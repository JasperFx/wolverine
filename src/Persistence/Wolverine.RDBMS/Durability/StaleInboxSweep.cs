using Wolverine.RDBMS.Polling;
using Wolverine.Runtime;
using Wolverine.Runtime.Agents;

namespace Wolverine.RDBMS.Durability;

/// <summary>
///     GH-6142. The stale-inbox sweep (<see cref="DurabilitySettings.InboxStaleTime" />) as the durability agent runs
///     it for one database.
/// </summary>
internal static class StaleInboxSweep
{
    /// <summary>
    ///     True when the sweep runs as its own <see cref="ReleaseStaleIncomingEnvelopesCommand" /> rather than as a
    ///     <see cref="BumpStaleIncomingEnvelopesOperation" /> in the shared recovery batch
    /// </summary>
    public static bool RunsOnItsOwn(IMessageDatabase database)
    {
        return database is IReleaseOwnershipByKey { ReleasesOwnershipByKey: true };
    }

    /// <summary>
    ///     The sweep as a command of its own, whichever form the database uses. The durability agent adds the batch
    ///     form to its recovery batch instead; this is for running the sweep alone
    /// </summary>
    public static IAgentCommand Build(IMessageDatabase database, DurabilitySettings durability)
    {
        return RunsOnItsOwn(database)
            ? new ReleaseStaleIncomingEnvelopesCommand(database, durability)
            : new DatabaseOperationBatch(database, [new BumpStaleIncomingEnvelopesOperation(database, durability)]);
    }
}

/// <summary>
///     GH-6142. <see cref="BumpStaleIncomingEnvelopesOperation" /> for the providers that release ownership by key
///     (see <see cref="IReleaseOwnershipByKey" />). Its single update range-scanned the inbox's status index, locking
///     every Incoming entry it passed before the row, which deadlocked with mark-as-handled even when, as usual,
///     no row was old enough to release. It cannot share the recovery batch's transaction, because the read and the
///     updates are separate round trips and the updates must not hold the batch's locks.
/// </summary>
internal class ReleaseStaleIncomingEnvelopesCommand : IAgentCommand
{
    private readonly IMessageDatabase _database;
    private readonly TimeSpan _staleTime;

    public ReleaseStaleIncomingEnvelopesCommand(IMessageDatabase database, DurabilitySettings durability)
    {
        _database = database;
        _staleTime = durability.InboxStaleTime!.Value;
    }

    public async Task<AgentCommands> ExecuteAsync(IWolverineRuntime runtime, CancellationToken cancellationToken)
    {
        // Same rows as BumpStaleIncomingEnvelopesOperation: GH-5022, Incoming only
        // GH-6823: on the database's clock, the clock the timestamp column is written on
        var cutoff = DatabaseClock.CutoffSql(_database, _staleTime) ?? "@stale";
        var release = new OwnershipRelease(_database.DbObjectNameFor(DatabaseConstants.IncomingTable).ToString(),
                true,
                $"{DatabaseConstants.OwnerId} != 0 and {DatabaseConstants.Status} = '{EnvelopeStatus.Incoming}' and {DatabaseConstants.Timestamp} <= {cutoff}");

        if (cutoff == "@stale")
        {
            // wall clock: a store that cannot compute the cutoff on its database's clock compares with real time
            release.With("stale", DateTimeOffset.UtcNow.Subtract(_staleTime));
        }

        await ((IReleaseOwnershipByKey)_database).ReleaseOwnershipByKeyAsync(release, cancellationToken);

        return AgentCommands.Empty;
    }

    public override string ToString()
    {
        return $"Release stale inbox messages in database {_database.Name}";
    }
}
