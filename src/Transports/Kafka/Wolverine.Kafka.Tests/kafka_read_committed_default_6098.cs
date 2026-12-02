using Shouldly;
using Wolverine.Configuration;
using Wolverine.Kafka.Internals;
using IsolationLevel = Dekaf.Protocol.Messages.IsolationLevel;

namespace Wolverine.Kafka.Tests;

/// <summary>
/// GH-6098: consumers read committed records by default, as 6.x's librdkafka consumers did, and a topic with
/// consumer options of its own inherits the node-wide isolation level when it leaves it unset. It does not inherit
/// the node-wide static membership id, which a second consumer in the group cannot share.
/// </summary>
public class kafka_read_committed_default_6098
{
    private static KafkaTransport buildTransport(Action<KafkaTransportExpression>? configure = null)
    {
        var transport = new KafkaTransport();
        // What tryBuildSystemEndpoints sets at startup, from the service name
        transport.ConsumerConfig.GroupId = "app";
        configure?.Invoke(new KafkaTransportExpression(transport, new WolverineOptions()));
        return transport;
    }

    private static KafkaConsumerOptions effectiveConfigOf(KafkaTransport transport, string topicName,
        Action<KafkaListenerConfiguration> configure)
    {
        var topic = transport.Topics[topicName];
        var config = new KafkaListenerConfiguration(topic);
        configure(config);
        ((IDelayedEndpointConfiguration)config).Apply();

        return topic.GetEffectiveConsumerConfig();
    }

    [Fact]
    public void consumers_read_committed_by_default()
    {
        var kafka = buildTransport();

        kafka.ConsumerConfig.IsolationLevel.ShouldBe(IsolationLevel.ReadCommitted);
        effectiveConfigOf(kafka, "plain", _ => { }).IsolationLevel.ShouldBe(IsolationLevel.ReadCommitted);
        effectiveConfigOf(kafka, "earliest", x => x.BeginAtEarliest()).IsolationLevel.ShouldBe(IsolationLevel.ReadCommitted);
        effectiveConfigOf(kafka, "configured", x => x.ConfigureConsumer(c => c.MaxPollRecords = 10))
            .IsolationLevel.ShouldBe(IsolationLevel.ReadCommitted);
    }

    [Fact]
    public void explicit_read_uncommitted_on_the_transport_reaches_a_topic_with_its_own_options()
    {
        var kafka = buildTransport(x => x.ConfigureConsumers(c => c.IsolationLevel = IsolationLevel.ReadUncommitted));

        kafka.ConsumerConfig.IsolationLevel.ShouldBe(IsolationLevel.ReadUncommitted);
        effectiveConfigOf(kafka, "earliest", x => x.BeginAtEarliest()).IsolationLevel.ShouldBe(IsolationLevel.ReadUncommitted);
    }

    [Fact]
    public void explicit_read_uncommitted_on_a_topic_is_kept()
    {
        var kafka = buildTransport(x => x.UseReadCommitted());

        effectiveConfigOf(kafka, "uncommitted", x => x.ConfigureConsumer(c => c.IsolationLevel = IsolationLevel.ReadUncommitted))
            .IsolationLevel.ShouldBe(IsolationLevel.ReadUncommitted);
    }

    [Fact]
    public void a_topic_with_its_own_options_does_not_take_the_node_wide_static_membership()
    {
        var kafka = buildTransport(x => x.UseStaticMembership("node-1"));

        effectiveConfigOf(kafka, "earliest", x => x.BeginAtEarliest()).GroupInstanceId.ShouldBeNull();
    }

    [Fact]
    public void a_topic_keeps_its_own_static_membership()
    {
        var kafka = buildTransport(x => x.UseStaticMembership("node-1"));

        effectiveConfigOf(kafka, "own-id", x => x.BeginAtEarliest().UseStaticMembership("listener-1"))
            .GroupInstanceId.ShouldBe("listener-1");
    }
}
