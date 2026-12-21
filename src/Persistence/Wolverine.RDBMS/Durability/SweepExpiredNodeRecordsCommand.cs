using Microsoft.Extensions.Logging;
using Wolverine.Runtime;
using Wolverine.Runtime.Agents;

namespace Wolverine.RDBMS.Durability;

/// <summary>
/// GH-5498: implemented by a store's <see cref="Wolverine.Persistence.Durability.INodeAgentPersistence"/> when
/// the generic age sweep (<see cref="DeleteOldNodeEventRecords"/>, one <c>delete ... where timestamp &lt; @cutoff</c>
/// inside a <c>DatabaseOperationBatch</c> transaction) is not safe on that engine and the store runs its own.
///
/// MySQL is the reason: under InnoDB's default <c>REPEATABLE READ</c> the one-statement sweep locks rows in an
/// order that deadlocks against the row trim and the node-record inserts, and the safe form needs two statements,
/// a plain non-locking read of the upper id bound and then a primary-key range delete.
/// </summary>
public interface ISweepExpiredNodeRecords
{
    /// <summary>
    /// Delete every node record older than <paramref name="cutoff"/>
    /// </summary>
    Task DeleteExpiredNodeRecordsAsync(DateTimeOffset cutoff, CancellationToken token);

    /// <summary>
    /// GH-6823. Delete every node record more than <paramref name="age"/> old by the database's own clock, the clock
    /// <c>wolverine_node_records.timestamp</c> is written on. An implementation that does not override this falls
    /// back to a wall-clock cutoff
    /// </summary>
    Task DeleteNodeRecordsOlderThanAsync(TimeSpan age, CancellationToken token)
    {
        // wall clock: the fallback for an implementation that cannot compute the cutoff on its database's clock
        return DeleteExpiredNodeRecordsAsync(DateTimeOffset.UtcNow.Subtract(age), token);
    }
}

/// <summary>
/// GH-5498: the age sweep for a store that implements <see cref="ISweepExpiredNodeRecords"/>. Mirrors
/// <see cref="TrimNodeRecordsCommand"/>: housekeeping logs its failures and never faults the durability agent.
/// </summary>
internal class SweepExpiredNodeRecordsCommand : IAgentCommand
{
    private readonly IMessageDatabase _database;
    private readonly ISweepExpiredNodeRecords _sweep;
    private readonly DurabilitySettings _settings;
    private readonly ILogger _logger;

    public SweepExpiredNodeRecordsCommand(IMessageDatabase database, ISweepExpiredNodeRecords sweep,
        DurabilitySettings settings, ILogger logger)
    {
        _database = database;
        _sweep = sweep;
        _settings = settings;
        _logger = logger;
    }

    public async Task<AgentCommands> ExecuteAsync(IWolverineRuntime runtime, CancellationToken cancellationToken)
    {
        // GH-6823: by the database's clock, which writes wolverine_node_records.timestamp (the column default)
        var age = _settings.NodeEventRecordExpirationTime;

        try
        {
            await _sweep.DeleteNodeRecordsOlderThanAsync(age, cancellationToken);
        }
        catch (Exception e) when (_database.IsCancelledBy(e, cancellationToken))
        {
            // Orderly shutdown
        }
        catch (Exception e)
        {
            _logger.LogError(e, "Error trying to delete node records older than {Age} in database {Database}",
                age, _database.Name);
        }

        return AgentCommands.Empty;
    }
}
