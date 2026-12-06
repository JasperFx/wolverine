using Dekaf;
using Microsoft.Extensions.Logging.Abstractions;
using NSubstitute;
using Shouldly;
using Wolverine.Kafka.Internals;
using Wolverine.Transports.Sending;

namespace Wolverine.Kafka.Tests;

/// <summary>
/// GH-6229. When a Kafka sender was latched after an outage, the sending circuit's resume probe produced a raw "ping"
/// record (body 01 02 03 04, header message-type: wolverine-ping) into the application's topic, where any consumer
/// that is not Wolverine's got a record it could not read. The batched sender also answered "resumed" whether or not
/// the broker took the record. Both senders now read the topic's metadata instead, and answer true only when the
/// cluster was reached.
/// </summary>
public class kafka_sender_resume_probe_6229
{
    private static KafkaTransport transportAt(string servers)
    {
        var transport = new KafkaTransport();
        transport.ConsumerConfig.BootstrapServers = servers;
        transport.ProducerConfig.BootstrapServers = servers;
        transport.AdminClientConfig.BootstrapServers = servers;
        return transport;
    }

    private static async Task<KafkaTopic> existingTopicAsync(KafkaTransport transport)
    {
        var topic = transport.Topics["probe-" + Guid.NewGuid().ToString("N")];
        topic.EnvelopeMapper = new KafkaEnvelopeMapper(topic);
        await topic.SetupAsync(NullLogger.Instance);
        return topic;
    }

    private static BatchedSender batchedSenderFor(KafkaTopic topic, KafkaTransport transport)
    {
        var sender = new BatchedSender(topic, new KafkaSenderProtocol(topic, transport), CancellationToken.None,
            NullLogger.Instance);
        sender.RegisterCallback(Substitute.For<ISenderCallback>());
        return sender;
    }

    private static async Task<long> recordsInAsync(KafkaTransport transport, KafkaTopic topic)
    {
        await using var consumer = transport.CreateConsumer(new KafkaConsumerOptions
        {
            BootstrapServers = KafkaContainerFixture.ConnectionString,
            GroupId = Guid.NewGuid().ToString()
        });
        await consumer.InitializeAsync(TestContext.Current.CancellationToken);
        var offsets = await consumer.Offsets.QueryWatermarkOffsetsAsync(new TopicPartition(topic.TopicName, 0),
            TestContext.Current.CancellationToken);
        return offsets.High;
    }

    [Fact]
    public async Task the_batched_sender_s_probe_writes_nothing_into_the_topic()
    {
        var transport = transportAt(KafkaContainerFixture.ConnectionString);
        var topic = await existingTopicAsync(transport);

        (await batchedSenderFor(topic, transport).PingAsync()).ShouldBeTrue();

        (await recordsInAsync(transport, topic)).ShouldBe(0);
    }

    [Fact]
    public async Task the_inline_sender_s_probe_writes_nothing_into_the_topic()
    {
        var transport = transportAt(KafkaContainerFixture.ConnectionString);
        var topic = await existingTopicAsync(transport);

        (await new InlineKafkaSender(topic, transport).PingAsync()).ShouldBeTrue();

        (await recordsInAsync(transport, topic)).ShouldBe(0);
    }

    [Fact]
    public async Task the_batched_sender_is_not_resumed_while_the_cluster_cannot_be_reached()
    {
        // Nothing listens on port 1
        var transport = transportAt("127.0.0.1:1");
        var topic = transport.Topics["probe-unreachable"];
        topic.EnvelopeMapper = new KafkaEnvelopeMapper(topic);

        (await batchedSenderFor(topic, transport).PingAsync()).ShouldBeFalse();
    }

    [Fact]
    public async Task the_inline_sender_is_not_resumed_while_the_cluster_cannot_be_reached()
    {
        var transport = transportAt("127.0.0.1:1");
        var topic = transport.Topics["probe-unreachable"];
        topic.EnvelopeMapper = new KafkaEnvelopeMapper(topic);

        (await new InlineKafkaSender(topic, transport).PingAsync()).ShouldBeFalse();
    }

    [Fact]
    public async Task a_missing_topic_still_counts_as_reached_and_is_not_created()
    {
        var transport = transportAt(KafkaContainerFixture.ConnectionString);
        var topic = transport.Topics["probe-missing-" + Guid.NewGuid().ToString("N")];
        topic.EnvelopeMapper = new KafkaEnvelopeMapper(topic);

        (await new InlineKafkaSender(topic, transport).PingAsync()).ShouldBeTrue();

        (await transport.TopicsExistAsync([topic.TopicName])).ShouldBeFalse();
    }
}
