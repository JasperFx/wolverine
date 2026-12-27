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
    /// GH-6992 / GH-6945. Declare every sharded queue with <c>x-single-active-consumer: true</c>, so RabbitMQ delivers each
    /// slot's messages to one consumer at a time. A node that keeps reading a slot after the leader moved it (a long
    /// GC pause, a node cut off from the leader but not from the broker) then waits as a standby instead of reading
    /// beside the new owner. Off by default.
    /// <para>
    /// Set it the same way on every node that uses the topology, publishers included, because any node that declares
    /// the queues declares their arguments. RabbitMQ can't add the argument to a queue that already exists: stop
    /// the nodes, let the queues drain, delete them, then start the nodes with this option.
    /// </para>
    /// </summary>
    public PartitionedMessageTopologyWithQueues SingleActiveConsumer()
    {
        // On the queues themselves rather than through ConfigureListening, so a node that only publishes to the
        // topology declares the queues with the same arguments as the nodes that listen to them
        foreach (var queue in Slots.OfType<RabbitMqQueue>())
        {
            queue.SingleActiveConsumer = true;
        }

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