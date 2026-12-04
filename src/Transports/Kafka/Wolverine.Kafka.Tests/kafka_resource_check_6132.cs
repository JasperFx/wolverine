using Dekaf;
using Dekaf.Admin;
using Dekaf.Consumer;
using Dekaf.Protocol;
using Microsoft.Extensions.Logging.Abstractions;
using Shouldly;
using Wolverine.Kafka.Internals;

namespace Wolverine.Kafka.Tests;

/// <summary>
/// GH-6132. <c>resources check</c> used to produce a "ping" record into every application topic, and under
/// <c>auto.create.topics.enable</c> (Kafka's default) that created a missing topic with the broker's defaults, so a
/// later setup never gave it the partitions of its specification. The check now reads the topic's metadata.
/// </summary>
public class kafka_resource_check_6132
{
    private static KafkaTransport buildTransport()
    {
        var transport = new KafkaTransport();
        transport.ConsumerConfig.BootstrapServers = KafkaContainerFixture.ConnectionString;
        transport.ProducerConfig.BootstrapServers = KafkaContainerFixture.ConnectionString;
        transport.AdminClientConfig.BootstrapServers = KafkaContainerFixture.ConnectionString;
        return transport;
    }

    private static async Task<TopicDescription?> describeAsync(KafkaTransport transport, string topicName)
    {
        await using var admin = transport.CreateAdminClient();
        var described = await admin.DescribeTopicsAsync([topicName],
            new DescribeTopicsOptions { AllowAutoTopicCreation = false }, TestContext.Current.CancellationToken);

        return described.TryGetValue(topicName, out var description) && description.ErrorCode == ErrorCode.None
            ? description
            : null;
    }

    [Fact]
    public async Task checking_a_missing_topic_fails_and_does_not_create_it()
    {
        var transport = buildTransport();
        var topic = transport.Topics["check-" + Guid.NewGuid().ToString("N")];

        (await topic.CheckAsync()).ShouldBeFalse();

        (await describeAsync(transport, topic.TopicName)).ShouldBeNull();
    }

    [Fact]
    public async Task a_topic_set_up_after_a_check_gets_its_specification_and_no_record()
    {
        var transport = buildTransport();
        var topic = transport.Topics["check-" + Guid.NewGuid().ToString("N")];
        topic.Specification.NumPartitions = 3;

        (await topic.CheckAsync()).ShouldBeFalse();
        await topic.SetupAsync(NullLogger.Instance);

        (await topic.CheckAsync()).ShouldBeTrue();

        var description = await describeAsync(transport, topic.TopicName);
        description.ShouldNotBeNull();
        description.Partitions.Count.ShouldBe(3);

        // Nothing was written into the topic by either check
        await using var consumer = transport.CreateConsumer(new KafkaConsumerOptions
        {
            BootstrapServers = KafkaContainerFixture.ConnectionString,
            GroupId = Guid.NewGuid().ToString()
        });
        await consumer.InitializeAsync(TestContext.Current.CancellationToken);
        foreach (var partition in description.Partitions)
        {
            var offsets = await consumer.Offsets.QueryWatermarkOffsetsAsync(
                new TopicPartition(topic.TopicName, partition.PartitionIndex), TestContext.Current.CancellationToken);
            offsets.High.ShouldBe(0);
        }
    }

    [Fact]
    public async Task a_topic_group_checks_every_one_of_its_topics()
    {
        var transport = buildTransport();
        var existing = transport.Topics["check-" + Guid.NewGuid().ToString("N")];
        await existing.SetupAsync(NullLogger.Instance);
        var missing = "check-" + Guid.NewGuid().ToString("N");

        var group = new KafkaTopicGroup(transport, [existing.TopicName, missing], Wolverine.Configuration.EndpointRole.Application);

        (await group.CheckAsync()).ShouldBeFalse();
        (await describeAsync(transport, missing)).ShouldBeNull();
    }
}
