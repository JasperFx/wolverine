using Microsoft.Extensions.Logging;
using Shouldly;
using Wolverine.Configuration;
using Wolverine.Kafka.Internals;

namespace Wolverine.Kafka.Tests;

/// <summary>
/// GH-6109: every consumer in a group needs a group.instance.id of its own, so the transport warns at startup when
/// two or more listeners would join one group with the same id. The broker refuses all but one of them.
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
    public void two_plain_listeners_under_a_node_wide_static_membership_are_warned_about()
    {
        var transport = buildTransport("probe-a", "probe-b");
        var logger = new RecordingLogger();

        transport.WarnOnSharedGroupInstanceIds(logger);

        var warning = logger.Warnings.ShouldHaveSingleItem();
        warning.ShouldContain("probe-a");
        warning.ShouldContain("probe-b");
        warning.ShouldContain("'app'");
        warning.ShouldContain("'node-1'");
        warning.ShouldContain("UNRELEASED_INSTANCE_ID");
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
