using Wolverine.Configuration;
using Wolverine.Runtime.Partitioning;

namespace Wolverine.MySql.Transport;

/// <summary>
/// GH-7046. Global partitioning topology where each slot is a MySQL queue named "baseName1", "baseName2", and so on.
/// Each slot queue is backed by its own wolverine_queue_{name} / wolverine_queue_{name}_scheduled table pair. With
/// <c>DurabilitySettings.FenceExclusiveDatabaseQueueListeners</c> on, each slot's listener holds a <c>GET_LOCK</c> for
/// its queue while it reads it (GH-6340).
/// </summary>
public class PartitionedMessageTopologyWithDatabaseQueues : PartitionedMessageTopology<MySqlListenerConfiguration, MySqlSubscriberConfiguration>
{
    public PartitionedMessageTopologyWithDatabaseQueues(WolverineOptions options, PartitionSlots? listeningSlots,
        string baseName, int numberOfEndpoints) : base(options, listeningSlots, baseName, numberOfEndpoints)
    {
        MaxDegreeOfParallelism = PartitionSlots.Five;
    }

    protected override Endpoint buildEndpoint(WolverineOptions options, string name)
    {
        var transport = options.MySqlTransport();
        return transport.Queues[transport.MaybeCorrectName(name)];
    }

    protected override MySqlListenerConfiguration buildListener(WolverineOptions options, string name)
    {
        return options.ListenToMySqlQueue(name);
    }

    protected override MySqlSubscriberConfiguration buildSubscriber(IPublishToExpression expression, string name)
    {
        return expression.ToMySqlQueue(name);
    }
}
