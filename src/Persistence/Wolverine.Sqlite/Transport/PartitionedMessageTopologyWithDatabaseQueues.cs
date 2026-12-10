using Wolverine.Configuration;
using Wolverine.Runtime.Partitioning;

namespace Wolverine.Sqlite.Transport;

/// <summary>
/// GH-6359. Global partitioning topology where each slot is a SQLite queue named "baseName1", "baseName2", and so on,
/// each backed by its own queue and scheduled table. A SQLite file has one writer, so this runs on a single node
/// (Solo durability); it is what puts the slots of Fisher actors in the Fisher file itself
/// </summary>
public class PartitionedMessageTopologyWithDatabaseQueues : PartitionedMessageTopology<SqliteListenerConfiguration, SqliteSubscriberConfiguration>
{
    public PartitionedMessageTopologyWithDatabaseQueues(WolverineOptions options, PartitionSlots? listeningSlots,
        string baseName, int numberOfEndpoints) : base(options, listeningSlots, baseName, numberOfEndpoints)
    {
        MaxDegreeOfParallelism = PartitionSlots.Five;
    }

    protected override Endpoint buildEndpoint(WolverineOptions options, string name)
    {
        var transport = options.SqliteTransport();
        return transport.Queues[transport.MaybeCorrectName(name)];
    }

    protected override SqliteListenerConfiguration buildListener(WolverineOptions options, string name)
    {
        return options.ListenToSqliteQueue(name);
    }

    protected override SqliteSubscriberConfiguration buildSubscriber(IPublishToExpression expression, string name)
    {
        return expression.ToSqliteQueue(name);
    }
}
