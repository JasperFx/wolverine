using Dekaf;
using Dekaf.Admin;
using Dekaf.Consumer;
using Dekaf.Security.Sasl;
using JasperFx.Core;

namespace Wolverine.Kafka.Internals;

/// <summary>
/// Translates Wolverine's curated Kafka option POCOs onto Dekaf's fluent client builders.
/// </summary>
internal static class KafkaOptionsMapper
{
    public static ConsumerBuilder<string, byte[]> ApplyOptions(this ConsumerBuilder<string, byte[]> builder,
        KafkaConsumerOptions options)
    {
        assertBootstrapServers(options);
        builder.WithBootstrapServers(options.BootstrapServers!);

        // Since Dekaf 1.32 a consumer's metadata requests name the topics it subscribes to, and Dekaf consumers ask
        // the broker to auto-create missing topics by default, as Java's do. On a broker with auto.create.topics.enable
        // that created an ExternallyOwned() listener's topic. Topics are AutoProvision()'s to create, and librdkafka's
        // consumers in 6.x did not ask either. ConfigureConsumerBuilders() can turn it back on. Dekaf releases after
        // 1.32.1 make consumer auto-creation opt-in (thomhurst/Dekaf#4390), so this call can go with that upgrade
        builder.WithAllowAutoCreateTopics(false);

        if (options.GroupId.IsNotEmpty())
        {
            builder.WithGroupId(options.GroupId);
        }

        if (options.GroupInstanceId.IsNotEmpty())
        {
            builder.WithGroupInstanceId(options.GroupInstanceId);
        }

        if (options.ClientId.IsNotEmpty())
        {
            builder.WithClientId(options.ClientId);
        }

        if (options.AutoOffsetReset == AutoOffsetReset.ByDuration)
        {
            builder.WithAutoOffsetResetByDuration(options.AutoOffsetResetDuration ?? throw new InvalidOperationException(
                "AutoOffsetReset.ByDuration needs AutoOffsetResetDuration to say how far back to begin reading"));
        }
        else if (options.AutoOffsetReset.HasValue)
        {
            builder.WithAutoOffsetReset(options.AutoOffsetReset.Value);
        }

        if (options.IsolationLevel.HasValue)
        {
            builder.WithIsolationLevel(options.IsolationLevel.Value);
        }

        if (options.MaxPollRecords.HasValue)
        {
            builder.WithMaxPollRecords(options.MaxPollRecords.Value);
        }

        if (options.FetchMaxBytes.HasValue)
        {
            builder.WithFetchMaxBytes(options.FetchMaxBytes.Value);
        }

        if (options.MaxPartitionFetchBytes.HasValue)
        {
            builder.WithMaxPartitionFetchBytes(options.MaxPartitionFetchBytes.Value);
        }

        if (options.SessionTimeout.HasValue)
        {
            builder.WithSessionTimeout(options.SessionTimeout.Value);
        }

        if (options.HeartbeatInterval.HasValue)
        {
            builder.WithHeartbeatInterval(options.HeartbeatInterval.Value);
        }

        if (options.MaxPollInterval.HasValue)
        {
            builder.WithMaxPollInterval(options.MaxPollInterval.Value);
        }

        // Commit knobs. OffsetCommitMode.Manual means Wolverine commits offsets itself; anything else
        // leaves the background committer on (the Kafka client default). EnableAutoOffsetStore=false
        // limits the background committer to explicitly stored offsets. When storage is hands-off,
        // OffsetStoreTiming.AfterProcessing makes an offset committable only once the listener asks for
        // the next record. Inline listeners, and durable listeners receiving one record at a time, wait for
        // the handler or the inbox before that, so a crash redelivers their in-flight record instead of
        // losing it. A durable micro-batch asks for its later records before the batch reaches the inbox.
        if (options.OffsetCommitMode.HasValue)
        {
            builder.WithOffsetCommitMode(options.OffsetCommitMode.Value);
        }

        if (options.EnableAutoOffsetStore == false)
        {
            builder.WithAutoOffsetStore(false);
        }
        else
        {
            builder.WithOffsetStoreTiming(OffsetStoreTiming.AfterProcessing);
        }

        if (options.AutoCommitInterval.HasValue)
        {
            builder.WithAutoCommitInterval(options.AutoCommitInterval.Value);
        }

        applySecurity(options, () => builder.UseTls(),
            (u, p) => builder.WithSaslPlain(u, p),
            (u, p) => builder.WithSaslScramSha256(u, p),
            (u, p) => builder.WithSaslScramSha512(u, p));

        return builder;
    }

    public static ProducerBuilder<string, byte[]> ApplyOptions(this ProducerBuilder<string, byte[]> builder,
        KafkaProducerOptions options)
    {
        assertBootstrapServers(options);
        builder.WithBootstrapServers(options.BootstrapServers!);

        if (options.ClientId.IsNotEmpty())
        {
            builder.WithClientId(options.ClientId);
        }

        if (options.EnableIdempotence.HasValue)
        {
            builder.WithIdempotence(options.EnableIdempotence.Value);
        }

        if (options.Acks.HasValue)
        {
            builder.WithAcks(options.Acks.Value);
        }

        if (options.Linger.HasValue)
        {
            builder.WithLinger(options.Linger.Value);
        }

        if (options.BatchSize.HasValue)
        {
            builder.WithBatchSize(options.BatchSize.Value);
        }

        if (options.Partitioner.HasValue)
        {
            builder.WithPartitioner(options.Partitioner.Value);
        }

        applySecurity(options, () => builder.UseTls(),
            (u, p) => builder.WithSaslPlain(u, p),
            (u, p) => builder.WithSaslScramSha256(u, p),
            (u, p) => builder.WithSaslScramSha512(u, p));

        return builder;
    }

    public static AdminClientBuilder ApplyOptions(this AdminClientBuilder builder, KafkaAdminClientOptions options)
    {
        assertBootstrapServers(options);
        builder.WithBootstrapServers(options.BootstrapServers!);

        if (options.ClientId.IsNotEmpty())
        {
            builder.WithClientId(options.ClientId);
        }

        applySecurity(options, () => builder.UseTls(),
            (u, p) => builder.WithSaslPlain(u, p),
            (u, p) => builder.WithSaslScramSha256(u, p),
            (u, p) => builder.WithSaslScramSha512(u, p));

        return builder;
    }

    private static void assertBootstrapServers(KafkaClientOptions options)
    {
        if (options.BootstrapServers.IsEmpty())
        {
            throw new InvalidOperationException(
                "No Kafka bootstrap servers are configured. Supply them through UseKafka(bootstrapServers) or a named connection.");
        }
    }

    private static void applySecurity(KafkaClientOptions options, Action useTls,
        Action<string, string> saslPlain, Action<string, string> saslScram256, Action<string, string> saslScram512)
    {
        if (options.UseTls == true)
        {
            useTls();
        }

        if (options.SaslMechanism is null or SaslMechanism.None)
        {
            return;
        }

        options.AssertSaslSupported("this Kafka client");

        var username = options.SaslUsername ?? string.Empty;
        var password = options.SaslPassword ?? string.Empty;

        switch (options.SaslMechanism)
        {
            case SaslMechanism.Plain:
                saslPlain(username, password);
                break;
            case SaslMechanism.ScramSha256:
                saslScram256(username, password);
                break;
            case SaslMechanism.ScramSha512:
                saslScram512(username, password);
                break;
        }
    }
}
