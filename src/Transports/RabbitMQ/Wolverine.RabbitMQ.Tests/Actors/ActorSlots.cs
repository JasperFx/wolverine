using Wolverine;
using Wolverine.RabbitMQ;
using Wolverine.Runtime.Partitioning;

namespace Wolverine.RabbitMQ.Tests.Actors
{
    // The actor tests of PostgresqlTests and MartenTests are compiled into this assembly too (see the csproj), with
    // their slots on Rabbit MQ queues instead of PostgreSQL queues. Actor state, the registry and reminders still live in
    // PostgreSQL. Rabbit MQ queue names belong to the broker and vhost, not to a database schema, so each test schema
    // gets slot queues of its own
    internal static class RabbitActorSlots
    {
        public static GlobalPartitionedMessageTopology Use(WolverineOptions opts, GlobalPartitionedMessageTopology topology,
            string schema, string name, int slots)
        {
            opts.UseRabbitMq().AutoProvision().AutoPurgeOnStartup();
            return topology.UseShardedRabbitQueues(NameOf(schema, name), slots);
        }

        public static string NameOf(string schema, string name) => $"actors-{schema.Replace('_', '-')}-{name}";
    }
}

namespace PostgresqlTests.Actors
{
    internal static class ActorSlots
    {
        public static GlobalPartitionedMessageTopology Use(WolverineOptions opts, GlobalPartitionedMessageTopology topology,
            string schema, string name, int slots) =>
            Wolverine.RabbitMQ.Tests.Actors.RabbitActorSlots.Use(opts, topology, schema, name, slots);

        public static string NameOf(string schema, string name) =>
            Wolverine.RabbitMQ.Tests.Actors.RabbitActorSlots.NameOf(schema, name);
    }
}

namespace MartenTests.Actors
{
    internal static class ActorSlots
    {
        public static GlobalPartitionedMessageTopology Use(WolverineOptions opts, GlobalPartitionedMessageTopology topology,
            string schema, string name, int slots) =>
            Wolverine.RabbitMQ.Tests.Actors.RabbitActorSlots.Use(opts, topology, schema, name, slots);
    }
}
