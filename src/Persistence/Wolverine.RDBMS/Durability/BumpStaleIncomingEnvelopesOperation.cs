using System.Data.Common;
using Weasel.Core;
using Wolverine.RDBMS.Polling;
using Wolverine.Runtime.Agents;
using DbCommandBuilder = Weasel.Core.DbCommandBuilder;

namespace Wolverine.RDBMS.Durability;

internal class BumpStaleIncomingEnvelopesOperation : IDatabaseOperation, IDoNotReturnData
{
    private readonly IMessageDatabase _database;
    private readonly DbObjectName _incomingTable;
    private readonly TimeSpan _staleTime;

    // GH-6823: the cutoff is computed in SQL on the database's clock, the clock the timestamp column is written on
    public BumpStaleIncomingEnvelopesOperation(IMessageDatabase database, DurabilitySettings durability)
    {
        _database = database;
        _incomingTable = database.DbObjectNameFor(DatabaseConstants.IncomingTable);
        _staleTime = durability.InboxStaleTime!.Value;
    }

    public string Description => "Bump stale or stuck inbox messages to be picked up by other nodes";

    public void ConfigureCommand(DbCommandBuilder builder)
    {
        // GH-5022: Incoming rows only. A row waiting to run is the only kind that can be stuck; a Scheduled row
        // is not due yet, and the scheduled-job poll claims it -- restarting its clock -- when it is.
        builder.Append(
            $"update {_incomingTable} set {DatabaseConstants.OwnerId} = 0 where {DatabaseConstants.OwnerId} != 0 and {DatabaseConstants.Status} = '{EnvelopeStatus.Incoming}' and {DatabaseConstants.Timestamp} <= ");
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