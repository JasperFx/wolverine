using Dekaf.Consumer;
using Dekaf.Producer;
using Dekaf.Security.Sasl;
using IsolationLevel = Dekaf.Protocol.Messages.IsolationLevel;

namespace Wolverine.Kafka;

/// <summary>
/// Wolverine-owned, mutable connection settings shared by Kafka producers, consumers, and admin
/// clients. Names and types follow Dekaf's client options. Translated onto the Dekaf client builders
/// when clients are created; anything beyond this curated surface is reachable through the
/// ConfigureProducerBuilders / ConfigureConsumerBuilders / ConfigureAdminClientBuilders escape hatches.
/// </summary>
public abstract class KafkaClientOptions
{
    /// <summary>
    /// CSV of host:port pairs, e.g. "broker1:9092,broker2:9092"
    /// </summary>
    public string? BootstrapServers { get; set; }

    public string? ClientId { get; set; }

    /// <summary>
    /// Connect over TLS with the default certificate validation. Custom certificates and mutual TLS are
    /// configured on the client builders
    /// </summary>
    public bool? UseTls { get; set; }

    /// <summary>
    /// The SASL mechanism, authenticating with <see cref="SaslUsername" /> and <see cref="SaslPassword" />.
    /// Only <see cref="Dekaf.Security.Sasl.SaslMechanism.Plain" />, <see cref="Dekaf.Security.Sasl.SaslMechanism.ScramSha256" />
    /// and <see cref="Dekaf.Security.Sasl.SaslMechanism.ScramSha512" /> are configured from these options; the others
    /// need settings of their own on the client builders
    /// </summary>
    public SaslMechanism? SaslMechanism { get; set; }

    public string? SaslUsername { get; set; }
    public string? SaslPassword { get; set; }

    // GSSAPI, OAuth bearer and AWS MSK IAM need more than a username and password
    internal void AssertSaslSupported(string owner)
    {
        if (SaslMechanism is Dekaf.Security.Sasl.SaslMechanism.Gssapi or Dekaf.Security.Sasl.SaslMechanism.OAuthBearer
            or Dekaf.Security.Sasl.SaslMechanism.AwsMskIam)
        {
            throw new InvalidOperationException(
                $"The Kafka options for {owner} set SaslMechanism = {SaslMechanism}, which needs settings beyond a username and password. Leave SaslMechanism unset and configure it on the client builders instead, e.g. ConfigureConsumerBuilders(b => b.WithGssapi(...)), WithOAuthBearer(...) or WithAwsMskIam(...)");
        }
    }

    internal void InheritClientDefaultsFrom(KafkaClientOptions parent)
    {
        BootstrapServers ??= parent.BootstrapServers;
        ClientId ??= parent.ClientId;
        UseTls ??= parent.UseTls;
        SaslMechanism ??= parent.SaslMechanism;
        SaslUsername ??= parent.SaslUsername;
        SaslPassword ??= parent.SaslPassword;
    }

    // The cluster, TLS and credentials of another client, e.g. those of a broker-per-tenant cluster
    internal void ConnectLike(KafkaClientOptions other)
    {
        BootstrapServers = other.BootstrapServers;
        UseTls = other.UseTls;
        SaslMechanism = other.SaslMechanism;
        SaslUsername = other.SaslUsername;
        SaslPassword = other.SaslPassword;
    }
}

public class KafkaConsumerOptions : KafkaClientOptions
{
    public string? GroupId { get; set; }

    /// <summary>
    /// Static group membership id (group.instance.id)
    /// </summary>
    public string? GroupInstanceId { get; set; }

    /// <summary>
    /// Where a consumer group with no committed offset begins reading. <see cref="Dekaf.Consumer.AutoOffsetReset.ByDuration" />
    /// also needs <see cref="AutoOffsetResetDuration" />
    /// </summary>
    public AutoOffsetReset? AutoOffsetReset { get; set; }

    /// <summary>
    /// How far back a consumer group with no committed offset begins reading, when <see cref="AutoOffsetReset" />
    /// is <see cref="Dekaf.Consumer.AutoOffsetReset.ByDuration" />
    /// </summary>
    public TimeSpan? AutoOffsetResetDuration { get; set; }

    /// <summary>
    /// <see cref="Dekaf.Consumer.OffsetCommitMode.Manual" /> leaves commits to Wolverine;
    /// <see cref="Dekaf.Consumer.OffsetCommitMode.Auto" /> lets the client's background committer flush offsets on its
    /// own cadence. Unset, the listener's <see cref="CommitMode" /> chooses
    /// </summary>
    public OffsetCommitMode? OffsetCommitMode { get; set; }

    /// <summary>
    /// When false, only offsets explicitly stored after successful processing are eligible for the
    /// background committer's flush
    /// </summary>
    public bool? EnableAutoOffsetStore { get; set; }

    public TimeSpan? AutoCommitInterval { get; set; }

    /// <summary>
    /// Whether records of aborted and still open Kafka transactions are read. The transport's consumers default
    /// to <see cref="Dekaf.Protocol.Messages.IsolationLevel.ReadCommitted" />, as librdkafka's did in 6.x (GH-6098),
    /// and a topic's own options inherit the transport's value when they leave this unset
    /// </summary>
    public IsolationLevel? IsolationLevel { get; set; }

    public int? MaxPollRecords { get; set; }
    public int? FetchMaxBytes { get; set; }
    public int? MaxPartitionFetchBytes { get; set; }

    /// <summary>
    /// How long the client tolerates failing heartbeats before it rejoins its group. Under the KIP-848 consumer
    /// protocol it is not sent to the broker, whose <c>group.consumer.session.timeout.ms</c> decides when a member is
    /// evicted
    /// </summary>
    public TimeSpan? SessionTimeout { get; set; }

    /// <summary>
    /// The heartbeat interval used only until the broker sends its <c>group.consumer.heartbeat.interval.ms</c>, which
    /// sets the cadence under the KIP-848 consumer protocol
    /// </summary>
    public TimeSpan? HeartbeatInterval { get; set; }

    /// <summary>
    /// The longest time between polls, Kafka's <c>max.poll.interval.ms</c>; Dekaf's default is 5 minutes. A member
    /// that does not poll within it leaves its group, and its partitions go to another member. Inline listeners and
    /// the retry-tier listeners run the handler on the consume loop, so raise it when a handler can run longer. The
    /// client enforces it, and does not send it to the broker. A topic with consumer options of its own inherits the
    /// transport's value when it leaves this unset
    /// </summary>
    public TimeSpan? MaxPollInterval { get; set; }

    public KafkaConsumerOptions Clone()
    {
        return (KafkaConsumerOptions)MemberwiseClone();
    }

    internal void InheritDefaultsFrom(KafkaConsumerOptions parent)
    {
        InheritClientDefaultsFrom(parent);
        GroupId ??= parent.GroupId;
        GroupInstanceId ??= parent.GroupInstanceId;
        AutoOffsetReset ??= parent.AutoOffsetReset;
        AutoOffsetResetDuration ??= parent.AutoOffsetResetDuration;
        OffsetCommitMode ??= parent.OffsetCommitMode;
        EnableAutoOffsetStore ??= parent.EnableAutoOffsetStore;
        AutoCommitInterval ??= parent.AutoCommitInterval;
        IsolationLevel ??= parent.IsolationLevel;
        MaxPollRecords ??= parent.MaxPollRecords;
        FetchMaxBytes ??= parent.FetchMaxBytes;
        MaxPartitionFetchBytes ??= parent.MaxPartitionFetchBytes;
        SessionTimeout ??= parent.SessionTimeout;
        HeartbeatInterval ??= parent.HeartbeatInterval;
        MaxPollInterval ??= parent.MaxPollInterval;
    }
}

public class KafkaProducerOptions : KafkaClientOptions
{
    /// <summary>
    /// The idempotent producer (implies acks=all and bounded in-flight requests) keeps producer-side
    /// retries from writing duplicates to the broker. Unset leaves Dekaf's default, which is enabled, the
    /// Wolverine 7.0 default (GH-5201). <see cref="WolverineOptions.RestoreV6Defaults" /> turns it off where it
    /// is unset, as Confluent.Kafka producers were in 6.x
    /// </summary>
    public bool? EnableIdempotence { get; set; }

    /// <summary>
    /// Anything other than <see cref="Dekaf.Producer.Acks.All" /> needs <see cref="EnableIdempotence" /> set to false,
    /// since an idempotent producer waits for every in-sync replica
    /// </summary>
    public Acks? Acks { get; set; }

    // Dekaf refuses to build an idempotent producer with Acks.None and quietly raises other acks to All. Producers
    // are built on first send, so this fails at startup rather than on every send
    internal void AssertAcksAllowed(string owner)
    {
        if (Acks is { } acks && acks != Dekaf.Producer.Acks.All && EnableIdempotence != false)
        {
            throw new InvalidOperationException(
                $"The Kafka producer options for {owner} set Acks = {acks}, which an idempotent producer cannot use. Kafka producers are idempotent by default since Wolverine 7.0, so opt out with DisableIdempotentProducer() (or set EnableIdempotence = false on the producer options), or use Acks.All");
        }
    }

    public TimeSpan? Linger { get; set; }
    public int? BatchSize { get; set; }

    /// <summary>
    /// How a keyed record picks its partition. Unset leaves Dekaf's default, which hashes the key with murmur2 as
    /// the Java client does. 6.x produced through librdkafka, whose default is
    /// <see cref="PartitionerType.ConsistentRandom" /> (CRC32 of the key), so most keys go to a different partition
    /// after the upgrade. Set <see cref="PartitionerType.ConsistentRandom" /> to keep every key on the partition 6.x
    /// put it on; <see cref="WolverineOptions.RestoreV6Defaults" /> does that wherever it is unset (GH-6000)
    /// </summary>
    public PartitionerType? Partitioner { get; set; }

    public KafkaProducerOptions Clone()
    {
        return (KafkaProducerOptions)MemberwiseClone();
    }
}

public class KafkaAdminClientOptions : KafkaClientOptions
{
    public KafkaAdminClientOptions Clone()
    {
        return (KafkaAdminClientOptions)MemberwiseClone();
    }
}
