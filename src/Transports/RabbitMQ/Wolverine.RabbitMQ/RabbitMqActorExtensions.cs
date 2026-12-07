using Wolverine.Actors;
using Wolverine.Configuration;
using Wolverine.RabbitMQ.Internal;
using Wolverine.Runtime.Partitioning;

namespace Wolverine.RabbitMQ;

/// <summary>
///     Actor slot topologies on Rabbit MQ queues
/// </summary>
public static class RabbitMqActorExtensions
{
    /// <summary>
    ///     The Rabbit MQ queue argument that turns on single active consumer
    /// </summary>
    public const string SingleActiveConsumerArgument = "x-single-active-consumer";

    /// <summary>
    ///     Place actors on Rabbit MQ queues named baseName1, baseName2, and so on, one queue per actor slot. Each slot is
    ///     owned by one node at a time through its actors:// agent, which is the only listener Wolverine starts on the
    ///     queue. The queues are declared with Rabbit MQ's single active consumer, so even while a slot moves between
    ///     nodes, the broker delivers the slot's messages to one consumer at a time. Messages, including the steps an
    ///     actor sends itself, are pushed to the slot's owner as soon as they are published: there is no polling.
    /// </summary>
    /// <param name="actors"></param>
    /// <param name="baseName">The prefix of the slot queues</param>
    /// <param name="numberOfSlots">How many slots the actors are spread over</param>
    /// <param name="configure">Optionally configure each slot queue, say its queue type</param>
    /// <returns></returns>
    public static ActorOptions UseShardedRabbitQueues(this ActorOptions actors, string baseName, int numberOfSlots,
        Action<IRabbitMqQueue>? configure = null)
    {
        return actors.UseShardedTopology(opts => buildTopology(opts, baseName, numberOfSlots, configure));
    }

    /// <summary>
    ///     Give one actor type slots of its own on Rabbit MQ queues named baseName1, baseName2, and so on, for example
    ///     a few slots running one heavy actor each
    /// </summary>
    /// <param name="actorType"></param>
    /// <param name="baseName">The prefix of the slot queues</param>
    /// <param name="numberOfSlots">How many slots this actor type is spread over</param>
    /// <param name="configure">Optionally configure each slot queue, say its queue type</param>
    /// <returns></returns>
    public static ActorTypeOptions UseShardedRabbitQueues(this ActorTypeOptions actorType, string baseName,
        int numberOfSlots, Action<IRabbitMqQueue>? configure = null)
    {
        return actorType.UseShardedTopology(opts => buildTopology(opts, baseName, numberOfSlots, configure));
    }

    private static PartitionedMessageTopology buildTopology(WolverineOptions opts, string baseName, int numberOfSlots,
        Action<IRabbitMqQueue>? configure)
    {
        var topology = new PartitionedMessageTopologyWithQueues(opts, PartitionSlots.Five, baseName, numberOfSlots);
        foreach (var queue in topology.Slots.OfType<RabbitMqQueue>())
        {
            queue.Arguments[SingleActiveConsumerArgument] = true;
            configure?.Invoke(queue);
        }

        return topology;
    }
}
