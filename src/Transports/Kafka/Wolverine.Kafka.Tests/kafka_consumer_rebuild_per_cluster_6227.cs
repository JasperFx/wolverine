using System.Collections.Concurrent;
using Dekaf;
using Dekaf.Consumer;
using Dekaf.Errors;
using Dekaf.Protocol;
using Microsoft.Extensions.Logging;
using Microsoft.Extensions.Logging.Abstractions;
using NSubstitute;
using Shouldly;
using Wolverine.Configuration;
using Wolverine.Kafka.Internals;
using Wolverine.Transports;

namespace Wolverine.Kafka.Tests;

/// <summary>
/// GH-6227. The consumer rebuild from GH-6128 misbehaved in three ways. Its back-off was counted on the topic and reset
/// by the first quiet poll of any consumer of the endpoint, so a healthy cluster's consumer reset a failing tenant's;
/// a rebuild restarted the endpoint's listening agent, and with it the default cluster's consumer and every tenant's;
/// and the fetch errors Dekaf delivers for one partition and goes on after counted as a consumer that ended. The
/// back-off is now counted per cluster and reset by a delivered record or a while without the error, a tenant's
/// listener is rebuilt inside its compound alone, per-partition errors do not count, nothing is rebuilt once the
/// listener stops, and the transport reports Degraded while a listener waits for its rebuild.
/// </summary>
public class kafka_consumer_rebuild_per_cluster_6227
{
    private static readonly TimeSpan theDrainTimeout = TimeSpan.FromSeconds(1);

    private static KafkaTopic topicOn(KafkaTransport transport)
    {
        var topic = new KafkaTopic(transport, "orders", EndpointRole.Application);
        topic.EnvelopeMapper = new KafkaEnvelopeMapper(topic);
        return topic;
    }

    private static KafkaListener listenerFor(KafkaTopic topic, IKafkaConsumer<string, byte[]> consumer,
        KafkaTransport? tenantTransport = null, IReceiver? receiver = null, ILogger<KafkaListener>? logger = null)
    {
        return new KafkaListener(topic, new KafkaConsumerOptions { GroupId = "orders" }, consumer, [topic.TopicName],
            receiver ?? Substitute.For<IReceiver>(), logger ?? NullLogger<KafkaListener>.Instance, theDrainTimeout,
            tenantTransport);
    }

    private static IKafkaConsumer<string, byte[]> consumerThat(Func<ConsumeResult<string, byte[]>?> poll)
    {
        var consumer = Substitute.For<IKafkaConsumer<string, byte[]>>();
        consumer.ConsumeOneAsync(Arg.Any<TimeSpan>(), Arg.Any<CancellationToken>())
            .Returns(_ => new ValueTask<ConsumeResult<string, byte[]>?>(poll()));
        return consumer;
    }

    private static IKafkaConsumer<string, byte[]> consumerThatThrows(Exception error) => consumerThat(() => throw error);

    private static IKafkaConsumer<string, byte[]> quietConsumer() => consumerThat(() => null);

    private static int pollsOf(IKafkaConsumer<string, byte[]> consumer) =>
        consumer.ReceivedCalls().Count(x => x.GetMethodInfo().Name == nameof(IKafkaConsumer<string, byte[]>.ConsumeOneAsync));

    private static async Task waitForAsync(Func<bool> condition, string what)
    {
        var cutoff = DateTimeOffset.UtcNow.AddSeconds(30);
        while (DateTimeOffset.UtcNow < cutoff)
        {
            if (condition()) return;
            await Task.Delay(50);
        }

        throw new TimeoutException("Timed out waiting for " + what);
    }

    private static KafkaException authenticationFailure() =>
        KafkaException.FromErrorCode(ErrorCode.SaslAuthenticationFailed, "credentials revoked");

    [Theory]
    [InlineData(ErrorCode.TopicAuthorizationFailed)]
    [InlineData(ErrorCode.ClusterAuthorizationFailed)]
    [InlineData(ErrorCode.UnsupportedCompressionType)]
    [InlineData(ErrorCode.UnsupportedVersion)]
    [InlineData(ErrorCode.OffsetOutOfRange)]
    public void an_error_dekaf_delivers_for_one_partition_does_not_end_the_consumer(ErrorCode code)
    {
        KafkaListener.IsConsumerEnded(KafkaException.FromErrorCode(code, "one partition")).ShouldBeFalse();
        KafkaListener.IsConsumerEnded(new KafkaException(code, "one partition")).ShouldBeFalse();
        KafkaListener.IsConsumerEnded(new InvalidOperationException("consume failed",
            new KafkaException(code, "one partition"))).ShouldBeFalse();
    }

    [Fact]
    public void a_truncated_log_under_no_offset_reset_does_not_end_the_consumer()
    {
        KafkaListener.IsConsumerEnded(new LogTruncationException([new TopicPartitionOffset("orders", 0, 10)]))
            .ShouldBeFalse();
    }

    [Fact]
    public void authentication_and_group_failures_still_end_the_consumer()
    {
        KafkaListener.IsConsumerEnded(authenticationFailure()).ShouldBeTrue();
        KafkaListener.IsConsumerEnded(KafkaException.FromErrorCode(ErrorCode.GroupAuthorizationFailed, "group"))
            .ShouldBeTrue();
    }

    [Fact]
    public void the_back_off_is_counted_per_cluster()
    {
        var topic = topicOn(new KafkaTransport());
        var tenantCluster = new KafkaTransport();

        topic.NextConsumerRebuildDelay(tenantCluster).ShouldBe(TimeSpan.FromSeconds(5));
        topic.NextConsumerRebuildDelay(tenantCluster).ShouldBe(TimeSpan.FromSeconds(10));

        // The default cluster's consumer proving healthy leaves the tenant's back-off alone
        topic.NextConsumerRebuildDelay().ShouldBe(TimeSpan.FromSeconds(5));
        topic.ConsumerProvedHealthy();

        topic.NextConsumerRebuildDelay(tenantCluster).ShouldBe(TimeSpan.FromSeconds(20));
        topic.NextConsumerRebuildDelay().ShouldBe(TimeSpan.FromSeconds(5));
    }

    [Fact]
    public async Task per_partition_errors_in_a_row_do_not_rebuild_the_listener()
    {
        var topic = topicOn(new KafkaTransport());
        var consumer = consumerThatThrows(new KafkaException(ErrorCode.TopicAuthorizationFailed, "no ACL for orders-0"));

        await using var listener = listenerFor(topic, consumer);

        await waitForAsync(() => pollsOf(consumer) >= KafkaListener.EndedConsumerFailuresBeforeRebuild + 2,
            "the failing polls");

        listener.RebuildRequested.ShouldBeFalse();
    }

    [Fact]
    public async Task authentication_failures_in_a_row_still_rebuild_the_listener()
    {
        var topic = topicOn(new KafkaTransport());
        var consumer = consumerThatThrows(authenticationFailure());

        await using var listener = listenerFor(topic, consumer);

        await waitForAsync(() => listener.RebuildRequested, "the rebuild request");
    }

    [Fact]
    public async Task a_quiet_consumer_on_one_cluster_does_not_reset_another_cluster_s_back_off()
    {
        var topic = topicOn(new KafkaTransport());
        var tenantCluster = new KafkaTransport();
        topic.NextConsumerRebuildDelay(tenantCluster);
        topic.NextConsumerRebuildDelay(tenantCluster);

        // The default cluster's listener on a quiet topic
        var consumer = quietConsumer();
        await using (listenerFor(topic, consumer))
        {
            await waitForAsync(() => pollsOf(consumer) >= 3, "the quiet polls");
        }

        topic.NextConsumerRebuildDelay(tenantCluster).ShouldBe(TimeSpan.FromSeconds(20));
    }

    [Fact]
    public async Task a_quiet_poll_proves_nothing_but_a_delivered_record_proves_the_consumer_healthy()
    {
        var topic = topicOn(new KafkaTransport());
        topic.NextConsumerRebuildDelay();
        topic.NextConsumerRebuildDelay();

        var deliver = false;
        var consumer = consumerThat(() =>
        {
            if (!Volatile.Read(ref deliver)) return null;
            Volatile.Write(ref deliver, false);
            return TestRecords.Incoming(topic.TopicName, "k", "{}"u8.ToArray(), offset: 7);
        });

        var receiver = Substitute.For<IReceiver>();
        await using var listener = listenerFor(topic, consumer, receiver: receiver);

        await waitForAsync(() => pollsOf(consumer) >= 3, "the quiet polls");
        topic.NextConsumerRebuildDelay().ShouldBe(TimeSpan.FromSeconds(20));

        Volatile.Write(ref deliver, true);
        await waitForAsync(() => receiver.ReceivedCalls().Any(), "the delivered record");

        topic.NextConsumerRebuildDelay().ShouldBe(TimeSpan.FromSeconds(5));
    }

    [Fact]
    public async Task a_tenant_s_listener_is_rebuilt_inside_the_compound_alone()
    {
        var topic = topicOn(new KafkaTransport());
        topic.ConsumerRebuildBaseDelay = TimeSpan.Zero;
        var tenantCluster = new KafkaTransport();

        var defaultConsumer = quietConsumer();
        var failingConsumer = consumerThatThrows(authenticationFailure());
        var replacementConsumer = quietConsumer();

        var compound = new CompoundListener(topic.Uri);
        var defaultListener = listenerFor(topic, defaultConsumer);
        var tenantListener = listenerFor(topic, failingConsumer, tenantCluster);
        compound.Inner.Add(defaultListener);
        compound.Inner.Add(tenantListener);

        var rebuiltDefault = 0;
        defaultListener.RebuildsWithin(compound, () =>
        {
            Interlocked.Increment(ref rebuiltDefault);
            return listenerFor(topic, quietConsumer());
        });
        tenantListener.RebuildsWithin(compound, () => listenerFor(topic, replacementConsumer, tenantCluster));

        try
        {
            await waitForAsync(() => tenantListener.PendingRebuild != null, "the rebuild request");
            await tenantListener.PendingRebuild!.WaitAsync(TimeSpan.FromSeconds(30), TestContext.Current.CancellationToken);

            // The default cluster's listener and its consumer were left alone
            compound.Inner[0].ShouldBeSameAs(defaultListener);
            rebuiltDefault.ShouldBe(0);
            await defaultConsumer.DidNotReceive().CloseAsync(Arg.Any<CancellationToken>());

            // The tenant's listener was replaced, and the failed consumer closed and disposed
            compound.Inner[1].ShouldNotBeSameAs(tenantListener);
            compound.Inner[1].ShouldBeOfType<KafkaListener>().ClusterTransport.ShouldBeSameAs(tenantCluster);
            await failingConsumer.Received().DisposeAsync();

            await waitForAsync(() => pollsOf(replacementConsumer) > 0, "the new consumer's first poll");
        }
        finally
        {
            await compound.StopAsync();
            await compound.DisposeAsync();
        }
    }

    // GH-7118
    [Fact]
    public async Task back_pressure_pauses_every_cluster_s_listener_in_place_and_a_rebuilt_one_too()
    {
        var topic = topicOn(new KafkaTransport());
        topic.Mode = EndpointMode.BufferedInMemory;
        topic.ConsumerRebuildBaseDelay = TimeSpan.FromSeconds(1);
        var tenantCluster = new KafkaTransport();

        var compound = new CompoundListener(topic.Uri);
        var defaultListener = listenerFor(topic, quietConsumer());
        var tenantListener = listenerFor(topic, consumerThatThrows(authenticationFailure()), tenantCluster);
        compound.Inner.Add(defaultListener);
        compound.Inner.Add(tenantListener);
        tenantListener.RebuildsWithin(compound, () => listenerFor(topic, quietConsumer(), tenantCluster));

        try
        {
            var pausable = (IPausesForBackPressure)compound;
            pausable.PausesForBackPressure.ShouldBeTrue();
            await pausable.PauseForBackPressureAsync();
            defaultListener.IsPausedForBackPressure.ShouldBeTrue();
            tenantListener.IsPausedForBackPressure.ShouldBeTrue();

            await waitForAsync(() => tenantListener.PendingRebuild != null, "the rebuild request");
            await tenantListener.PendingRebuild!.WaitAsync(TimeSpan.FromSeconds(30), TestContext.Current.CancellationToken);

            var replacement = compound.Inner[1].ShouldBeOfType<KafkaListener>();
            replacement.ShouldNotBeSameAs(tenantListener);
            replacement.IsPausedForBackPressure.ShouldBeTrue();

            await pausable.ResumeAfterBackPressureAsync();
            defaultListener.IsPausedForBackPressure.ShouldBeFalse();
            replacement.IsPausedForBackPressure.ShouldBeFalse();
        }
        finally
        {
            await compound.StopAsync();
            await compound.DisposeAsync();
        }
    }

    [Fact]
    public async Task nothing_is_rebuilt_once_the_listener_stops()
    {
        var topic = topicOn(new KafkaTransport());
        topic.ConsumerRebuildBaseDelay = TimeSpan.FromHours(1);
        var tenantCluster = new KafkaTransport();

        var compound = new CompoundListener(topic.Uri);
        var tenantListener = listenerFor(topic, consumerThatThrows(authenticationFailure()), tenantCluster);
        compound.Inner.Add(tenantListener);

        var rebuilt = 0;
        tenantListener.RebuildsWithin(compound, () =>
        {
            Interlocked.Increment(ref rebuilt);
            return listenerFor(topic, quietConsumer(), tenantCluster);
        });

        await waitForAsync(() => tenantListener.PendingRebuild != null, "the rebuild request");
        tenantCluster.ListenersAwaitingRebuild.ShouldBe(1);

        await compound.StopAsync();

        // The hour-long wait ends with the stop, and nothing is built
        await tenantListener.PendingRebuild!.WaitAsync(TimeSpan.FromSeconds(30), TestContext.Current.CancellationToken);
        rebuilt.ShouldBe(0);
        compound.Inner.Single().ShouldBeSameAs(tenantListener);
        tenantCluster.ListenersAwaitingRebuild.ShouldBe(0);

        await compound.DisposeAsync();
    }

    [Fact]
    public async Task the_transport_is_degraded_while_a_listener_waits_for_its_rebuild()
    {
        var transport = new KafkaTransport();
        transport.ConsumerConfig.BootstrapServers = KafkaContainerFixture.ConnectionString;
        transport.ProducerConfig.BootstrapServers = KafkaContainerFixture.ConnectionString;
        transport.AdminClientConfig.BootstrapServers = KafkaContainerFixture.ConnectionString;

        var topic = topicOn(transport);
        topic.ConsumerRebuildBaseDelay = TimeSpan.FromHours(1);
        var health = new KafkaHealthCheck(transport);

        var compound = new CompoundListener(topic.Uri);
        var listener = listenerFor(topic, consumerThatThrows(authenticationFailure()));
        compound.Inner.Add(listener);
        listener.RebuildsWithin(compound, () => listenerFor(topic, quietConsumer()));

        await waitForAsync(() => listener.PendingRebuild != null, "the rebuild request");

        var degraded = await health.CheckHealthAsync(TestContext.Current.CancellationToken);
        degraded.Status.ShouldBe(TransportHealthStatus.Degraded);
        degraded.Data!["ListenersAwaitingRebuild"].ShouldBe(1);

        await compound.StopAsync();
        await listener.PendingRebuild!.WaitAsync(TimeSpan.FromSeconds(30), TestContext.Current.CancellationToken);
        await compound.DisposeAsync();

        (await health.CheckHealthAsync(TestContext.Current.CancellationToken)).Status
            .ShouldBe(TransportHealthStatus.Healthy);
    }

    [Fact]
    public async Task an_out_of_range_position_under_no_offset_reset_does_not_rebuild_a_quiet_listener()
    {
        // The issue's repro: the group's committed offset is past the end of an empty topic, and the consumer may
        // not reset it. Dekaf 1.32 delivers the error for that partition and goes on
        var transport = new KafkaTransport();
        transport.ConsumerConfig.BootstrapServers = KafkaContainerFixture.ConnectionString;
        transport.AdminClientConfig.BootstrapServers = KafkaContainerFixture.ConnectionString;

        var topic = new KafkaTopic(transport, "rb1-" + Guid.NewGuid().ToString("N"), EndpointRole.Application);
        topic.EnvelopeMapper = new KafkaEnvelopeMapper(topic);
        await topic.SetupAsync(NullLogger.Instance);

        var groupId = "rb1-group-" + Guid.NewGuid().ToString("N");
        using (var committer = new Confluent.Kafka.ConsumerBuilder<Confluent.Kafka.Ignore, Confluent.Kafka.Ignore>(
                   new Confluent.Kafka.ConsumerConfig
                   {
                       BootstrapServers = KafkaContainerFixture.ConnectionString,
                       GroupId = groupId,
                       EnableAutoCommit = false
                   }).Build())
        {
            committer.Commit([new Confluent.Kafka.TopicPartitionOffset(topic.TopicName, 0, 1000)]);
            committer.Close();
        }

        var config = new KafkaConsumerOptions
        {
            BootstrapServers = KafkaContainerFixture.ConnectionString,
            GroupId = groupId,
            AutoOffsetReset = AutoOffsetReset.None
        };

        var logger = new CapturingLogger();
        var rebalance = new KafkaRebalanceRelay();
        await using var listener = new KafkaListener(topic, config, transport.CreateConsumer(config, rebalance),
            [topic.TopicName], Substitute.For<IReceiver>(), logger, theDrainTimeout, null, rebalance);

        // More consecutive failures than it took to rebuild before
        await waitForAsync(() => logger.Errors.Count >= KafkaListener.EndedConsumerFailuresBeforeRebuild + 2,
            "the out-of-range errors");

        logger.Errors.ShouldAllBe(x => x.ToString().Contains("out of range", StringComparison.OrdinalIgnoreCase),
            customMessage: string.Join(Environment.NewLine, logger.Errors.Take(3)));
        listener.RebuildRequested.ShouldBeFalse();
    }

    private class CapturingLogger : ILogger<KafkaListener>
    {
        public ConcurrentQueue<Exception> Errors { get; } = new();

        public IDisposable? BeginScope<TState>(TState state) where TState : notnull => null;

        public bool IsEnabled(LogLevel logLevel) => true;

        public void Log<TState>(LogLevel logLevel, EventId eventId, TState state, Exception? exception,
            Func<TState, Exception?, string> formatter)
        {
            if (logLevel >= LogLevel.Error && exception != null) Errors.Enqueue(exception);
        }
    }
}
