using Dekaf.Consumer;
using JasperFx.Core;
using Shouldly;
using Wolverine.Configuration;
using Wolverine.Kafka.Internals;

namespace Wolverine.Kafka.Tests;

/// <summary>
/// GH-6101: 6.x's MaxPollIntervalMs is KafkaConsumerOptions.MaxPollInterval, mapped onto Dekaf's
/// WithMaxPollInterval. A handler on the consume loop that runs longer than it makes the consumer leave its group.
/// It reaches every listener the transport's other consumer options reach, and also a topic with consumer options of
/// its own and a retry tier, as IsolationLevel does
/// </summary>
public class kafka_max_poll_interval_6101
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
    public void max_poll_interval_reaches_the_consumer_builder()
    {
        // Dekaf refuses an interval under a millisecond, so its refusal shows the value reached WithMaxPollInterval
        var options = new KafkaConsumerOptions { BootstrapServers = "localhost:9092", MaxPollInterval = TimeSpan.Zero };

        Should.Throw<ArgumentOutOfRangeException>(() => Dekaf.Kafka.CreateConsumer<string, byte[]>().ApplyOptions(options));

        options.MaxPollInterval = 10.Minutes();
        Dekaf.Kafka.CreateConsumer<string, byte[]>().ApplyOptions(options);
    }

    [Fact]
    public void every_listener_inherits_the_transport_max_poll_interval()
    {
        var kafka = buildTransport(x => x.ConfigureConsumers(c => c.MaxPollInterval = 10.Minutes()));

        effectiveConfigOf(kafka, "plain", _ => { }).MaxPollInterval.ShouldBe(10.Minutes());
        effectiveConfigOf(kafka, "earliest", x => x.BeginAtEarliest()).MaxPollInterval.ShouldBe(10.Minutes());
        effectiveConfigOf(kafka, "configured", x => x.ConfigureConsumer(c => c.MaxPollRecords = 10))
            .MaxPollInterval.ShouldBe(10.Minutes());
        effectiveConfigOf(kafka, "extended", x => x.ExtendConsumerConfiguration(c => c.MaxPollRecords = 10))
            .MaxPollInterval.ShouldBe(10.Minutes());
    }

    [Fact]
    public void a_topic_keeps_its_own_max_poll_interval()
    {
        var kafka = buildTransport(x => x.ConfigureConsumers(c => c.MaxPollInterval = 10.Minutes()));

        effectiveConfigOf(kafka, "long-running", x => x.ConfigureConsumer(c => c.MaxPollInterval = 30.Minutes()))
            .MaxPollInterval.ShouldBe(30.Minutes());
    }

    [Fact]
    public void a_retry_tier_inherits_the_transport_max_poll_interval()
    {
        var kafka = buildTransport(x => x.ConfigureConsumers(c => c.MaxPollInterval = 10.Minutes()));

        // As KafkaTransport registers a retry tier
        var tier = kafka.Topics["orders.retry.1s"];
        tier.RetryTierDelay = 1.Seconds();
        tier.ConsumerConfig = new KafkaConsumerOptions { GroupId = "app-retry", AutoOffsetReset = AutoOffsetReset.Earliest };

        tier.GetEffectiveConsumerConfig().MaxPollInterval.ShouldBe(10.Minutes());
    }

    [Fact]
    public void a_tenant_listener_takes_the_tenant_max_poll_interval()
    {
        var options = new WolverineOptions();
        var kafka = options.UseKafka("shared:9092");
        kafka.ConfigureConsumers(c => c.MaxPollInterval = 10.Minutes());
        kafka.AddTenant("tenantB", t => t.ConfigureConsumers(c => c.MaxPollInterval = 20.Minutes()));
        kafka.AddTenant("tenantC", "tenant-c:9092");

        var transport = kafka.Transport;
        foreach (var tenant in transport.Tenants) tenant.Compile(transport, options);

        var topic = transport.Topics["orders"];
        topic.GetTenantConsumerConfig(transport.Tenants["tenantB"]).MaxPollInterval.ShouldBe(20.Minutes());
        topic.GetTenantConsumerConfig(transport.Tenants["tenantC"]).MaxPollInterval.ShouldBe(10.Minutes());
    }
}
