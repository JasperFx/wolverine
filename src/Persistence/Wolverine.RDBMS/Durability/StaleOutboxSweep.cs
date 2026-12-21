using Wolverine.RDBMS.Polling;
using Wolverine.Runtime;
using Wolverine.Runtime.Agents;

namespace Wolverine.RDBMS.Durability;

/// <summary>
///     GH-6151. The outbox stale sweep (<see cref="DurabilitySettings.OutboxStaleTime" />) as the durability agent runs
///     it for one database. The outbox twin of <see cref="StaleInboxSweep" />.
/// </summary>
internal static class StaleOutboxSweep
{
    /// <summary>
    ///     True when the sweep runs as its own <see cref="ReleaseStaleOutgoingEnvelopesCommand" /> rather than as a
    ///     <see cref="BumpStaleOutgoingEnvelopesOperation" /> in the shared recovery batch
    /// </summary>
    public static bool RunsOnItsOwn(IMessageDatabase database)
    {
        return StaleInboxSweep.RunsOnItsOwn(database);
    }

    /// <summary>
    ///     The sweep as a command of its own, whichever form the database uses. The durability agent adds the batch
    ///     form to its recovery batch instead; this is for running the sweep alone
    /// </summary>
    public static IAgentCommand Build(IMessageDatabase database, DurabilitySettings durability)
    {
        return RunsOnItsOwn(database)
            ? new ReleaseStaleOutgoingEnvelopesCommand(database, durability)
            : new DatabaseOperationBatch(database, [new BumpStaleOutgoingEnvelopesOperation(database, durability)]);
    }
}

/// <summary>
///     GH-6151. <see cref="BumpStaleOutgoingEnvelopesOperation" /> for the providers that release ownership by key
///     (see <see cref="IReleaseOwnershipByKey" />). Its single update reached the outbox rows through the owner index,
///     locking each entry before its row, while a sender deletes a row it has just sent by primary key, locking the row
///     first. On MySQL the two deadlocked, and a sweep chosen as the victim rolled back the whole recovery batch it rode
///     in.
/// </summary>
internal class ReleaseStaleOutgoingEnvelopesCommand : IAgentCommand
{
    private readonly IMessageDatabase _database;
    private readonly TimeSpan _staleTime;

    public ReleaseStaleOutgoingEnvelopesCommand(IMessageDatabase database, DurabilitySettings durability)
    {
        _database = database;
        _staleTime = durability.OutboxStaleTime!.Value;
    }

    public async Task<AgentCommands> ExecuteAsync(IWolverineRuntime runtime, CancellationToken cancellationToken)
    {
        // Same rows as BumpStaleOutgoingEnvelopesOperation
        // GH-6823: on the database's clock, the clock the timestamp column is written on
        var cutoff = DatabaseClock.CutoffSql(_database, _staleTime) ?? "@stale";
        var release = new OwnershipRelease(_database.DbObjectNameFor(DatabaseConstants.OutgoingTable).ToString(),
                false,
                $"{DatabaseConstants.OwnerId} != 0 and {DatabaseConstants.Timestamp} <= {cutoff}");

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
        return $"Release stale outbox messages in database {_database.Name}";
    }
}
