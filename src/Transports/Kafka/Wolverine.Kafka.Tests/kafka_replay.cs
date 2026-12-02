using System.Collections.Concurrent;
using System.Text;
using Confluent.Kafka;
using Confluent.Kafka.Admin;
using Microsoft.Extensions.DependencyInjection;
using Microsoft.Extensions.Hosting;
using Shouldly;
using Wolverine.ComplianceTests;
using Wolverine.Configuration;
using Wolverine.Kafka.Internals;
using Wolverine.Runtime;
using Wolverine.Runtime.Serialization;
using Wolverine.Tracking;
using Wolverine.Util;

namespace Wolverine.Kafka.Tests;

// GH-3147: bounded one-shot replay. Reuses HotTailMessage / NodeSink / HotTailHandler.
public class kafka_replay
{
    private Task<IHost> hostAsync(string topic, string liveGroup) => WolverineHost.ForAsync(opts =>
    {
        opts.UseKafka(KafkaContainerFixture.ConnectionString).AutoProvision();
        opts.PublishAllMessages().ToKafkaTopic(topic).SendInline();
        opts.ListenToKafkaTopic(topic)
            .ProcessInline()
            .ConfigureConsumer(x =>
            {
                x.GroupId = liveGroup;
                x.AutoOffsetReset = Dekaf.Consumer.AutoOffsetReset.Earliest;
            });
        opts.Services.AddSingleton<NodeSink>();
        opts.Discovery.DisableConventionalDiscovery().IncludeType<HotTailHandler>();
    });

    private static long QueryCommittedOffset(string groupId, string topic)
    {
        var config = new ConsumerConfig
        {
            BootstrapServers = KafkaContainerFixture.ConnectionString,
            GroupId = groupId
        };
        using var consumer = new ConsumerBuilder<string, byte[]>(config).Build();
        var committed = consumer.Committed([new TopicPartition(topic, new Partition(0))], TimeSpan.FromSeconds(10));
        return committed[0].Offset.Value;
    }

    [Fact]
    public async Task replay_from_offset_reprocesses_the_window_without_touching_the_live_group()
    {
        var topic = Guid.NewGuid().ToString();
        var liveGroup = Guid.NewGuid().ToString();

        using var host = await hostAsync(topic, liveGroup);
        var sink = host.Services.GetRequiredService<NodeSink>();

        // Single partition (auto-provisioned default), so offsets 0..5 == m-0..m-5.
        for (var i = 0; i < 6; i++)
        {
            await host.SendAsync(new HotTailMessage { Id = "m-" + i });
        }

        await waitForCountAsync(sink.Received, 6);
        // Let the live group commit its progress through the topic.
        await Task.Delay(2000, TestContext.Current.CancellationToken);
        var committedBefore = QueryCommittedOffset(liveGroup, topic);

        // Now replay just the tail of the window through the pipeline again.
        sink.Received.Clear();
        var result = await host.ReplayKafkaTopicAsync(new KafkaReplayRequest { Topic = topic, FromOffset = 2 }, token: TestContext.Current.CancellationToken);

        result.RecordsReplayed.ShouldBe(4);
        await waitForCountAsync(sink.Received, 4);
        sink.Received.OrderBy(x => x).ShouldBe(["m-2", "m-3", "m-4", "m-5"]);

        // The live group's committed offset must be untouched by the replay (it used a throwaway group).
        QueryCommittedOffset(liveGroup, topic).ShouldBe(committedBefore);
    }

    [Fact]
    public async Task replay_from_timestamp_reprocesses_only_records_after_it()
    {
        var topic = Guid.NewGuid().ToString();
        var liveGroup = Guid.NewGuid().ToString();

        using var host = await hostAsync(topic, liveGroup);
        var sink = host.Services.GetRequiredService<NodeSink>();

        await host.SendAsync(new HotTailMessage { Id = "old-0" });
        await host.SendAsync(new HotTailMessage { Id = "old-1" });
        await waitForCountAsync(sink.Received, 2);

        await Task.Delay(1500, TestContext.Current.CancellationToken);
        var boundary = DateTimeOffset.UtcNow;
        await Task.Delay(1500, TestContext.Current.CancellationToken);

        await host.SendAsync(new HotTailMessage { Id = "new-0" });
        await host.SendAsync(new HotTailMessage { Id = "new-1" });
        await host.SendAsync(new HotTailMessage { Id = "new-2" });
        await waitForCountAsync(sink.Received, 5);

        sink.Received.Clear();
        var result = await host.ReplayKafkaTopicAsync(new KafkaReplayRequest { Topic = topic, FromTimestamp = boundary }, token: TestContext.Current.CancellationToken);

        result.RecordsReplayed.ShouldBe(3);
        await waitForCountAsync(sink.Received, 3);
        sink.Received.OrderBy(x => x).ShouldBe(["new-0", "new-1", "new-2"]);
    }

    // GH-6102: describing the topic used to ask the broker to auto-create it, and the replay added an endpoint
    // for whatever name it was given.
    [Fact]
    public async Task replaying_a_missing_topic_fails_without_creating_the_topic_or_an_endpoint()
    {
        var topic = "missing-" + Guid.NewGuid();

        using var host = await WolverineHost.ForAsync(opts =>
        {
            opts.UseKafka(KafkaContainerFixture.ConnectionString);
            opts.Discovery.DisableConventionalDiscovery();
        });

        var ex = await Should.ThrowAsync<InvalidOperationException>(() =>
            host.ReplayKafkaTopicAsync(new KafkaReplayRequest { Topic = topic },
                token: TestContext.Current.CancellationToken));
        ex.Message.ShouldContain("UnknownTopicOrPartition");

        host.GetRuntime().Options.Transports.GetOrCreate<KafkaTransport>().Topics
            .TryFind(topic, out _).ShouldBeFalse();

        // The broker creates an auto-created topic in the background, so keep looking for a few seconds.
        for (var i = 0; i < 6; i++)
        {
            listAllTopics().ShouldNotContain(topic);
            await Task.Delay(500, TestContext.Current.CancellationToken);
        }
    }

    // GH-6102: a topic that exists but that the application does not configure is replayed through a transient
    // endpoint, which must still get the serializers the endpoint policies give a topic.
    [Fact]
    public async Task replaying_an_unconfigured_topic_uses_the_serializers_of_its_endpoint_policies()
    {
        var topic = "unconfigured-" + Guid.NewGuid();
        using (var admin = new AdminClientBuilder(
                   new AdminClientConfig { BootstrapServers = KafkaContainerFixture.ConnectionString }).Build())
        {
            await admin.CreateTopicsAsync([new TopicSpecification { Name = topic, NumPartitions = 1, ReplicationFactor = 1 }]);
        }

        using (var producer = new ProducerBuilder<string, byte[]>(
                   new ProducerConfig { BootstrapServers = KafkaContainerFixture.ConnectionString }).Build())
        {
            await producer.ProduceAsync(topic, new Message<string, byte[]>
            {
                Key = "k",
                Value = Encoding.UTF8.GetBytes("from-the-policy-serializer"),
                Headers = new Headers
                {
                    { EnvelopeConstants.ContentTypeKey, Encoding.UTF8.GetBytes(PolicyTextSerializer.TextContentType) },
                    { EnvelopeConstants.MessageTypeKey, Encoding.UTF8.GetBytes(typeof(PolicyTextMessage).ToMessageTypeName()) }
                }
            }, TestContext.Current.CancellationToken);
        }

        using var host = await WolverineHost.ForAsync(opts =>
        {
            opts.UseKafka(KafkaContainerFixture.ConnectionString);
            opts.Policies.Add(new PolicyTextSerializerPolicy());
            opts.Services.AddSingleton<PolicyTextSink>();
            opts.Discovery.DisableConventionalDiscovery().IncludeType<PolicyTextHandler>();
        });

        var result = await host.ReplayKafkaTopicAsync(new KafkaReplayRequest { Topic = topic },
            token: TestContext.Current.CancellationToken);

        result.RecordsReplayed.ShouldBe(1);
        host.Services.GetRequiredService<PolicyTextSink>().Received.ShouldBe(["from-the-policy-serializer"]);
    }

    // A full-cluster metadata request, which never auto-creates a topic.
    private static string[] listAllTopics()
    {
        using var admin = new AdminClientBuilder(
            new AdminClientConfig { BootstrapServers = KafkaContainerFixture.ConnectionString }).Build();
        return admin.GetMetadata(TimeSpan.FromSeconds(10)).Topics.Select(x => x.Topic).ToArray();
    }

    private static async Task waitForCountAsync(ConcurrentBag<string> bag, int count, int timeoutMs = 30000)
    {
        var cutoff = DateTimeOffset.UtcNow.AddMilliseconds(timeoutMs);
        while (DateTimeOffset.UtcNow < cutoff)
        {
            if (bag.Count >= count) return;
            await Task.Delay(100);
        }

        throw new TimeoutException($"Only received {bag.Count} of {count} expected messages within {timeoutMs}ms");
    }
}

public record PolicyTextMessage(string Text);

public class PolicyTextSink
{
    public ConcurrentQueue<string> Received { get; } = new();
}

public class PolicyTextHandler
{
    public void Handle(PolicyTextMessage message, PolicyTextSink sink) => sink.Received.Enqueue(message.Text);
}

// Reads a record's raw bytes as the text of a PolicyTextMessage. Registered on Kafka topics by an endpoint
// policy only, so nothing else can read a record with its content type.
public class PolicyTextSerializer : IMessageSerializer
{
    public const string TextContentType = "text/x-policy-text";

    public string ContentType => TextContentType;

    public byte[] Write(Envelope envelope) => WriteMessage(envelope.Message!);

    public object ReadFromData(Type messageType, Envelope envelope) => ReadFromData(envelope.Data!);

    public object ReadFromData(byte[] data) => new PolicyTextMessage(Encoding.UTF8.GetString(data));

    public byte[] WriteMessage(object message) => Encoding.UTF8.GetBytes(((PolicyTextMessage)message).Text);
}

public class PolicyTextSerializerPolicy : IEndpointPolicy
{
    public void Apply(Endpoint endpoint, IWolverineRuntime runtime)
    {
        if (endpoint is KafkaTopic) endpoint.RegisterSerializer(new PolicyTextSerializer());
    }
}
