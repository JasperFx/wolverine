using Microsoft.Extensions.Logging;
using Shouldly;
using Wolverine.Configuration;
using Wolverine.Kafka.Internals;

namespace Wolverine.Kafka.Tests;

/// <summary>
/// GH-6109: every consumer in a group needs a group.instance.id of its own, or the broker refuses all but one of them.
/// A listener without consumer options of its own derives one from the node-wide UseStaticMembership(...) id, and the
/// transport warns at startup when two or more listeners would still join one group with the same id.
/// </summary>
public class kafka_shared_static_membership_warning_6109
{
    private static KafkaTransport buildTransport(params string[] listeners)
    {
        var transport = new KafkaTransport();
        // What tryBuildSystemEndpoints sets at startup, from the service name
        transport.ConsumerConfig.GroupId = "app";
        new KafkaTransportExpression(transport, new WolverineOptions()).UseStaticMembership("node-1");

        foreach (var listener in listeners)
        {
            transport.Topics[listener].IsListener = true;
        }

        return transport;
    }

    [Fact]
    public void each_plain_listener_derives_an_id_of_its_own_from_the_node_wide_one()
    {
        var transport = buildTransport("probe-a", "probe-b");

        transport.Topics["probe-a"].GetListenerConsumerConfig().GroupInstanceId.ShouldBe("node-1-probe-a");
        transport.Topics["probe-b"].GetListenerConsumerConfig().GroupInstanceId.ShouldBe("node-1-probe-b");

        // Both still join the transport's group, and the transport keeps the node-wide id to derive from
        transport.Topics["probe-a"].GetListenerConsumerConfig().GroupId.ShouldBe("app");
        transport.ConsumerConfig.GroupInstanceId.ShouldBe("node-1");
    }

    [Fact]
    public void two_plain_listeners_under_a_node_wide_static_membership_are_not_warned_about()
    {
        var transport = buildTransport("probe-a", "probe-b");
        var logger = new RecordingLogger();

        transport.WarnOnSharedGroupInstanceIds(logger);

        logger.Warnings.ShouldBeEmpty();
    }

    [Fact]
    public void two_listeners_given_the_same_id_in_one_group_are_warned_about()
    {
        var transport = buildTransport("probe-a", "probe-b");
        foreach (var name in new[] { "probe-a", "probe-b" })
        {
            var config = new KafkaListenerConfiguration(transport.Topics[name]);
            config.UseStaticMembership("shared");
            ((IDelayedEndpointConfiguration)config).Apply();
        }

        var logger = new RecordingLogger();

        transport.WarnOnSharedGroupInstanceIds(logger);

        var warning = logger.Warnings.ShouldHaveSingleItem();
        warning.ShouldContain("probe-a");
        warning.ShouldContain("probe-b");
        warning.ShouldContain("'app'");
        warning.ShouldContain("'shared'");
        warning.ShouldContain("UNRELEASED_INSTANCE_ID");
    }

    [Fact]
    public void a_topic_group_derives_its_id_from_its_endpoint_name()
    {
        var transport = buildTransport();
        var group = new KafkaTopicGroup(transport, ["orders", "invoices"], EndpointRole.Application);

        group.GetListenerConsumerConfig().GroupInstanceId.ShouldBe("node-1-orders_invoices");
    }

    [Fact]
    public void a_derived_id_keeps_to_the_characters_and_length_kafka_accepts()
    {
        var transport = buildTransport();
        var topic = transport.Topics["orders"];

        topic.ListenerGroupInstanceId("node 1/blue").ShouldBe("node_1_blue-orders");

        var longId = topic.ListenerGroupInstanceId(new string('n', 300));
        longId.Length.ShouldBe(KafkaTopic.MaximumGroupInstanceIdLength);
        longId.ShouldMatch("^[a-zA-Z0-9._-]+$");

        // Stable, so the node keeps its static membership across restarts
        topic.ListenerGroupInstanceId(new string('n', 300)).ShouldBe(longId);
        topic.ListenerGroupInstanceId(new string('m', 300)).ShouldNotBe(longId);
    }

    [Fact]
    public void one_listener_under_a_node_wide_static_membership_is_not_warned_about()
    {
        var transport = buildTransport("probe-a");
        // A topic that is only published to builds no consumer
        transport.Topics["published-only"].IsListener = false;
        var logger = new RecordingLogger();

        transport.WarnOnSharedGroupInstanceIds(logger);

        logger.Warnings.ShouldBeEmpty();
    }

    [Fact]
    public void listeners_with_ids_of_their_own_are_not_warned_about()
    {
        var transport = buildTransport("probe-a", "probe-b");
        foreach (var name in new[] { "probe-a", "probe-b" })
        {
            var config = new KafkaListenerConfiguration(transport.Topics[name]);
            config.UseStaticMembership($"node-1-{name}");
            ((IDelayedEndpointConfiguration)config).Apply();
        }

        var logger = new RecordingLogger();

        transport.WarnOnSharedGroupInstanceIds(logger);

        logger.Warnings.ShouldBeEmpty();
    }

    [Fact]
    public void listeners_on_different_clusters_are_not_warned_about()
    {
        var transport = buildTransport("probe-a", "probe-b");
        transport.ConsumerConfig.BootstrapServers = "cluster-one:9092";

        // Same group and the node's id, but its own cluster, where that is another group
        var config = new KafkaListenerConfiguration(transport.Topics["probe-b"]);
        config.ConfigureConsumer(c =>
        {
            c.BootstrapServers = "cluster-two:9092";
            c.GroupInstanceId = "node-1";
        });
        ((IDelayedEndpointConfiguration)config).Apply();

        var logger = new RecordingLogger();

        transport.WarnOnSharedGroupInstanceIds(logger);

        logger.Warnings.ShouldBeEmpty();
    }

    private static KafkaTenant addTenant(KafkaTransport transport)
    {
        transport.ConsumerConfig.BootstrapServers = "127.0.0.1:1";
        var tenant = new KafkaTenant("tenant-b") { BootstrapServers = "127.0.0.1:2" };
        transport.Tenants[tenant.TenantId] = tenant;
        // What ConnectAsync does for each tenant before the listeners are built
        tenant.Compile(transport, new WolverineOptions());
        return tenant;
    }

    // What registerRetryTopicListeners gives each tier topic
    private static void addRetryTier(KafkaTransport transport, string name)
    {
        var tier = transport.Topics[name];
        tier.IsListener = true;
        tier.RetryTierDelay = TimeSpan.FromSeconds(5);
        tier.ConsumerConfig = new KafkaConsumerOptions { GroupId = "app-retry", AutoOffsetReset = Dekaf.Consumer.AutoOffsetReset.Earliest };
    }

    [Fact]
    public void on_a_tenant_cluster_only_a_plain_listener_derives_an_id_from_the_node_wide_static_membership()
    {
        var transport = buildTransport("orders", "payments");
        var payments = new KafkaListenerConfiguration(transport.Topics["payments"]);
        payments.BeginAtEarliest();
        ((IDelayedEndpointConfiguration)payments).Apply();

        string[] tiers = ["orders.retry.5s", "orders.retry.30s", "payments.retry.5s", "payments.retry.30s"];
        foreach (var tier in tiers) addRetryTier(transport, tier);

        var tenant = addTenant(transport);

        transport.Topics["orders"].GetTenantConsumerConfig(tenant).GroupInstanceId.ShouldBe("node-1-orders");
        transport.Topics["payments"].GetTenantConsumerConfig(tenant).GroupInstanceId.ShouldBeNull();
        foreach (var tier in tiers)
        {
            transport.Topics[tier].GetTenantConsumerConfig(tenant).GroupInstanceId.ShouldBeNull();
        }

        // Twelve consumers, six on each cluster, and only orders carries an id derived from node-1 on either
        var logger = new RecordingLogger();
        transport.WarnOnSharedGroupInstanceIds(logger);
        logger.Warnings.ShouldBeEmpty();
    }

    [Fact]
    public void a_topic_keeps_its_own_static_membership_on_a_tenant_cluster()
    {
        var transport = buildTransport("orders");
        var orders = new KafkaListenerConfiguration(transport.Topics["orders"]);
        orders.BeginAtEarliest().UseStaticMembership("orders-1");
        ((IDelayedEndpointConfiguration)orders).Apply();

        var tenant = addTenant(transport);

        transport.Topics["orders"].GetTenantConsumerConfig(tenant).GroupInstanceId.ShouldBe("orders-1");
    }

    [Fact]
    public void two_plain_listeners_get_ids_of_their_own_on_each_cluster()
    {
        var transport = buildTransport("orders", "invoices");
        var tenant = addTenant(transport);

        transport.Topics["orders"].GetTenantConsumerConfig(tenant).GroupInstanceId.ShouldBe("node-1-orders");
        transport.Topics["invoices"].GetTenantConsumerConfig(tenant).GroupInstanceId.ShouldBe("node-1-invoices");

        var logger = new RecordingLogger();
        transport.WarnOnSharedGroupInstanceIds(logger);
        logger.Warnings.ShouldBeEmpty();
    }

    [Fact]
    public void two_listeners_given_the_same_id_are_warned_about_on_each_cluster()
    {
        var transport = buildTransport("orders", "invoices");
        foreach (var name in new[] { "orders", "invoices" })
        {
            var config = new KafkaListenerConfiguration(transport.Topics[name]);
            config.UseStaticMembership("shared");
            ((IDelayedEndpointConfiguration)config).Apply();
        }

        addTenant(transport);
        var logger = new RecordingLogger();

        transport.WarnOnSharedGroupInstanceIds(logger);

        logger.Warnings.Count.ShouldBe(2);
        logger.Warnings.ShouldContain(x => x.Contains("orders") && x.Contains("invoices") && !x.Contains("tenant-b"));
        logger.Warnings.ShouldContain(x => x.Contains("orders (tenant 'tenant-b')") && x.Contains("invoices (tenant 'tenant-b')"));
    }

    private sealed class RecordingLogger : ILogger
    {
        public List<string> Warnings { get; } = [];

        public IDisposable? BeginScope<TState>(TState state) where TState : notnull => null;

        public bool IsEnabled(LogLevel logLevel) => true;

        public void Log<TState>(LogLevel logLevel, EventId eventId, TState state, Exception? exception,
            Func<TState, Exception?, string> formatter)
        {
            if (logLevel == LogLevel.Warning) Warnings.Add(formatter(state, exception));
        }
    }
}
