using Google.Api.Gax;
using Wolverine;
using Wolverine.AmazonSqs;
using Wolverine.Kafka;
using Wolverine.Nats;
using Wolverine.Pubsub;
using Wolverine.Pulsar;
using Wolverine.Redis;
using Wolverine.Redis.Internal;
using Wolverine.Runtime.Partitioning;

namespace ActorTests.Backends;

// GH-6938. The slot transports that had no actor test: actors in PostgreSQL, as for RabbitMqActors, with the actor
// topology's slots on another broker. Each runs the specifications that run on RabbitMQ slots (slot_transports_6938.cs),
// with a trait per transport (ActorBackends) so each transport's gate needs only its own broker and PostgreSQL. A broker's names
// belong to the broker, not to a database schema, so each specification's schema gets slots of its own, named as
// RabbitMqActors names them. GH-6983: on any database but the default, those names start with the run's tag (RunScope)

/// <summary>
///     The trait that marks a specification class whose backend needs a service CIActors does not start: another
///     broker for its slots, or another database for its message store. CIActors leaves every such class out, and the
///     CIActors target named after the value runs it
/// </summary>
public static class ActorBackends
{
    public const string Trait = "ActorBackend";

    public const string Kafka = "Kafka";
    public const string AmazonSqs = "AmazonSqs";
    public const string Nats = "Nats";
    public const string Redis = "Redis";
    public const string Pulsar = "Pulsar";
    public const string Pubsub = "Pubsub";
    public const string MySql = "MySql";
}

/// <summary>The broker-neutral part: one schema of slots per specification, named as RabbitMqActors names them</summary>
public abstract class BrokerSlotActors : PostgresqlActors
{
    protected abstract string Suffix { get; }

    public override string SchemaFor(string baseSchema) => $"{baseSchema}_{Suffix}";

    public override string SlotTopologyName(string schema, string name) =>
        RunScope.BrokerName($"actors-{schema.Replace('_', '-')}-{name}");
}

/// <summary>Actors in PostgreSQL, with their slots on Kafka topics (one topic per slot)</summary>
public class KafkaActors : BrokerSlotActors
{
    protected override string Suffix => "kafka";

    public override GlobalPartitionedMessageTopology UseSlots(WolverineOptions opts,
        GlobalPartitionedMessageTopology topology, string schema, string name, int slots)
    {
        var kafka = opts.UseKafka("localhost:9092").AutoProvision();
        if (RunScope.KafkaConsumerGroup is { } group) kafka.ConfigureConsumers(c => c.GroupId = group);
        return topology.UseShardedKafkaTopics(SlotTopologyName(schema, name), slots);
    }

    public override string ToString() => "Kafka";
}

/// <summary>Actors in PostgreSQL, with their slots on Amazon SQS queues (LocalStack)</summary>
public class AmazonSqsActors : BrokerSlotActors
{
    protected override string Suffix => "sqs";

    public override GlobalPartitionedMessageTopology UseSlots(WolverineOptions opts,
        GlobalPartitionedMessageTopology topology, string schema, string name, int slots)
    {
        opts.UseAmazonSqsTransportLocally().AutoProvision().AutoPurgeOnStartup();
        return topology.UseShardedAmazonSqsQueues(SlotTopologyName(schema, name), slots);
    }

    public override string ToString() => "Amazon SQS";
}

/// <summary>Actors in PostgreSQL, with their slots on NATS subjects (JetStream, which the sharded subjects turn on)</summary>
public class NatsActors : BrokerSlotActors
{
    protected override string Suffix => "nats";

    public override GlobalPartitionedMessageTopology UseSlots(WolverineOptions opts,
        GlobalPartitionedMessageTopology topology, string schema, string name, int slots)
    {
        opts.UseNats("nats://localhost:4222").AutoProvision().AutoPurgeOnStartup();
        return topology.UseShardedNatsSubjects(SlotTopologyName(schema, name), slots);
    }

    public override string ToString() => "NATS";
}

/// <summary>Actors in PostgreSQL, with their slots on Redis streams</summary>
public class RedisActors : BrokerSlotActors
{
    protected override string Suffix => "redis";

    public override GlobalPartitionedMessageTopology UseSlots(WolverineOptions opts,
        GlobalPartitionedMessageTopology topology, string schema, string name, int slots)
    {
        // UseRedisTransport() adds a new transport every time it is called, which would leave the slots of a second
        // topology (an actor type with slots of its own) on a transport that is never started. GH-6987
        if (!opts.Transports.OfType<RedisTransport>().Any())
        {
            opts.UseRedisTransport("localhost:6379").AutoProvision().AutoPurgeOnStartup();
        }

        return topology.UseShardedRedisStreams(SlotTopologyName(schema, name), slots);
    }

    public override string ToString() => "Redis";
}

/// <summary>Actors in PostgreSQL, with their slots on Pulsar topics</summary>
public class PulsarActors : BrokerSlotActors
{
    protected override string Suffix => "pulsar";

    public override GlobalPartitionedMessageTopology UseSlots(WolverineOptions opts,
        GlobalPartitionedMessageTopology topology, string schema, string name, int slots)
    {
        opts.UsePulsar(b => b.ServiceUrl(new Uri("pulsar://localhost:6650")));

        // The topology takes the topic's short name as its own (and its companion local queues')
        return topology.UseShardedPulsarTopics($"persistent://public/default/{SlotTopologyName(schema, name)}", slots);
    }

    public override string ToString() => "Pulsar";
}

/// <summary>Actors in PostgreSQL, with their slots on GCP Pub/Sub topics (the emulator)</summary>
public class PubsubActors : BrokerSlotActors
{
    protected override string Suffix => "pubsub";

    /// <summary>The compose emulator, as Wolverine.Pubsub.Tests finds it</summary>
    public static readonly string EmulatorHost =
        Environment.GetEnvironmentVariable("WOLVERINE_PUBSUB_EMULATOR") is { Length: > 0 } configured
            ? configured.Trim()
            : "localhost:8085";

    public override GlobalPartitionedMessageTopology UseSlots(WolverineOptions opts,
        GlobalPartitionedMessageTopology topology, string schema, string name, int slots)
    {
        Environment.SetEnvironmentVariable("PUBSUB_EMULATOR_HOST", EmulatorHost);
        Environment.SetEnvironmentVariable("PUBSUB_PROJECT_ID", "wolverine");

        opts.UsePubsub("wolverine").UseEmulatorDetection(EmulatorDetection.EmulatorOnly).AutoProvision()
            .AutoPurgeOnStartup();
        return topology.UseShardedPubsubTopics(SlotTopologyName(schema, name), slots);
    }

    public override string ToString() => "GCP Pub/Sub";
}
