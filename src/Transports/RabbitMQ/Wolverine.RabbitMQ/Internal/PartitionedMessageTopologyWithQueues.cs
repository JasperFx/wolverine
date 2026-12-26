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

    /// <summary>
    ///     GH-6945. Declare every sharded queue with <c>x-single-active-consumer</c>, so the broker hands a queue's
    ///     messages to one consumer at a time even when two nodes listen to it, as a node that hung and woke up after
    ///     the leader gave its queues away would. RabbitMQ applies the argument only when a queue is first declared: a
    ///     queue that already exists without it has to be deleted and declared again, while every node is stopped and
    ///     the queue is empty, or RabbitMQ refuses the declaration. Off by default
    /// </summary>
    public PartitionedMessageTopologyWithQueues SingleActiveConsumer()
    {
        ConfigureListening(x => x.ConfigureQueue(q => q.Arguments["x-single-active-consumer"] = true));
        return this;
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