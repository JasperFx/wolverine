using System.Data.Common;
using Weasel.Core;
using Wolverine.RDBMS.Polling;
using Wolverine.Runtime.Agents;
using DbCommandBuilder = Weasel.Core.DbCommandBuilder;

namespace Wolverine.RDBMS.Durability;

internal class BumpStaleOutgoingEnvelopesOperation : IDatabaseOperation, IDoNotReturnData
{
    private readonly IMessageDatabase _database;
    private readonly DbObjectName _outgoingTable;
    private readonly TimeSpan _staleTime;

    // GH-6823: the cutoff is computed in SQL on the database's clock, the clock the timestamp column is written on
    public BumpStaleOutgoingEnvelopesOperation(IMessageDatabase database, DurabilitySettings durability)
    {
        _database = database;
        _outgoingTable = database.DbObjectNameFor(DatabaseConstants.OutgoingTable);
        _staleTime = durability.OutboxStaleTime!.Value;
    }

    public string Description => "Bump stale or stuck outbox messages to be picked up by other nodes";

    public void ConfigureCommand(DbCommandBuilder builder)
    {
        builder.Append(
            $"update {_outgoingTable} set {DatabaseConstants.OwnerId} = 0 where {DatabaseConstants.OwnerId} != 0 and {DatabaseConstants.Timestamp} <= ");
        builder.AppendCutoff(_database, _staleTime);
        builder.Append(';');
    }

    public Task ReadResultsAsync(DbDataReader reader, IList<Exception> exceptions, CancellationToken token)
    {
        return Task.CompletedTask;
    }

    public IEnumerable<IAgentCommand> PostProcessingCommands()
    {
        yield break;
    }
}