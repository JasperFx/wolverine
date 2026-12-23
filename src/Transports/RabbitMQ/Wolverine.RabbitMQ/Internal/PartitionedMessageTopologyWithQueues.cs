using Wolverine.Configuration;
using Wolverine.Runtime.Partitioning;

namespace Wolverine.RabbitMQ.Internal;

public class PartitionedMessageTopologyWithQueues : PartitionedMessageTopology<RabbitMqListenerConfiguration, RabbitMqSubscriberConfiguration>
{
    public PartitionedMessageTopologyWithQueues(WolverineOptions options, PartitionSlots? listeningSlots, string baseName, int numberOfEndpoints) : base(options, listeningSlots, baseName, numberOfEndpoints)
    {
        MaxDegreeOfParallelism = PartitionSlots.Five;
    }

    /// <summary>
    /// Build the sharded queues against a named broker registered through
    /// <c>AddNamedRabbitMqBroker()</c> rather than the default, unnamed transport.
    /// </summary>
    public PartitionedMessageTopologyWithQueues(WolverineOptions options, PartitionSlots? listeningSlots, string baseName, int numberOfEndpoints, BrokerName? brokerName) : base(options, listeningSlots, baseName, numberOfEndpoints, brokerName)
    {
        MaxDegreeOfParallelism = PartitionSlots.Five;
    }

    protected override Endpoint buildEndpoint(WolverineOptions options, string name)
    {
        var transport = options.RabbitMqTransport(_brokerName);
        return transport.Queues[transport.MaybeCorrectName(name)];
    }

    protected override RabbitMqListenerConfiguration buildListener(WolverineOptions options, string name)
    {
        return _brokerName is null
            ? options.ListenToRabbitQueue(name)
            : options.ListenToRabbitQueueOnNamedBroker(_brokerName, name);
    }

    protected override RabbitMqSubscriberConfiguration buildSubscriber(IPublishToExpression expression, string name)
    {
        return _brokerName is null
            ? expression.ToRabbitQueue(name)
            : expression.ToRabbitQueueOnNamedBroker(_brokerName, name);
    }
}