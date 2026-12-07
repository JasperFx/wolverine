using Wolverine;
using Wolverine.Postgresql;
using Wolverine.Runtime.Partitioning;

namespace PostgresqlTests.Actors;

// The transport the actor tests put their slots on. The test files in this folder are also compiled into
// Wolverine.RabbitMQ.Tests, which has its own ActorSlots that puts the same slots on Rabbit MQ queues
internal static class ActorSlots
{
    public static GlobalPartitionedMessageTopology Use(WolverineOptions opts, GlobalPartitionedMessageTopology topology,
        string schema, string name, int slots)
    {
        // The slot queues live in the test's own transport schema, so the name needs no prefix
        return topology.UseShardedPostgresqlQueues(name, slots);
    }

    public static string NameOf(string schema, string name) => name;
}
