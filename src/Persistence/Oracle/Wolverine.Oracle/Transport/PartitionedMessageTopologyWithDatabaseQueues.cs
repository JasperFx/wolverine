using Wolverine.Configuration;
using Wolverine.Runtime.Partitioning;

namespace Wolverine.Oracle.Transport;

/// <summary>
/// GH-7056. Global partitioning topology where each slot is an Oracle queue named "baseName1", "baseName2", and so on
/// (upper-cased, as every Oracle queue name is). Each slot queue is backed by its own WOLVERINE_QUEUE_{NAME} /
/// WOLVERINE_QUEUE_{NAME}_SCHEDULED table pair. With <c>DurabilitySettings.FenceExclusiveDatabaseQueueListeners</c> on,
/// and for an actor slot in Balanced mode by default, each slot's listener holds a <c>DBMS_LOCK</c> lock for its queue
/// while it reads it (GH-6340), which needs EXECUTE on SYS.DBMS_LOCK.
/// </summary>
public class PartitionedMessageTopologyWithDatabaseQueues : PartitionedMessageTopology<OracleListenerConfiguration, OracleSubscriberConfiguration>
{
    public PartitionedMessageTopologyWithDatabaseQueues(WolverineOptions options, PartitionSlots? listeningSlots,
        string baseName, int numberOfEndpoints) : base(options, listeningSlots, baseName, numberOfEndpoints)
    {
        MaxDegreeOfParallelism = PartitionSlots.Five;
    }

    protected override Endpoint buildEndpoint(WolverineOptions options, string name)
    {
        var transport = options.OracleTransport();
        return transport.Queues[transport.MaybeCorrectName(name)];
    }

    protected override OracleListenerConfiguration buildListener(WolverineOptions options, string name)
    {
        return options.ListenToOracleQueue(name);
    }

    protected override OracleSubscriberConfiguration buildSubscriber(IPublishToExpression expression, string name)
    {
        return expression.ToOracleQueue(name);
    }
}
