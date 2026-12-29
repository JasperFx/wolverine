using Bobcat;
using JasperFx.Core;
using Microsoft.Extensions.Hosting;
using Shouldly;
using Wolverine.ErrorHandling;
using Wolverine.Kafka.Internals;
using Wolverine.Tracking;

namespace Wolverine.Kafka.Tests;

/// <summary>
/// GH-6225. Since GH-6169 a retry tier is bound to its source listener's sticky handler chains, and local routing sends
/// a message type to every endpoint its bound chains are bound to. So a message type whose handler is sticky to a Kafka
/// listener with retry tiers, published with no explicit rule, went to the source topic and to every
/// {topic}.retry.{delay}, and each tier ran the handler although nothing failed.
/// </summary>
public class kafka_retry_tiers_are_not_routes_6225 : IAsyncLifetime
{
    private IHost _host = null!;
    private string _topic = null!;

    public async ValueTask InitializeAsync()
    {
        TierRouteState.Reset();
        _topic = $"tier-routes-{Guid.NewGuid():N}";

        _host = await Host.CreateDefaultBuilder()
            .UseWolverine(opts =>
            {
                opts.UseKafka(KafkaContainerFixture.ConnectionString)
                    .AutoProvision()
                    .DeadLetterQueueTopicName($"tier-routes-dlq-{Guid.NewGuid():N}");

                opts.OnException<StickyRetryFailure>().MoveToKafkaRetryTopic(1.Seconds(), 2.Seconds());

                // No publishing rule for TierRouteInvoice: it is routed by the sticky handler binding alone
                opts.ListenToKafkaTopic(_topic)
                    .ProcessInline()
                    .ConfigureConsumer(x =>
                    {
                        x.GroupId = Guid.NewGuid().ToString();
                        x.AutoOffsetReset = Dekaf.Consumer.AutoOffsetReset.Earliest;
                    })
                    .AddStickyHandler(typeof(TierRouteInvoiceHandler));

                opts.Discovery.DisableConventionalDiscovery().IncludeType<TierRouteInvoiceHandler>();
            }).StartAsync();
    }

    public async ValueTask DisposeAsync()
    {
        await _host.StopAsync();
        _host.Dispose();
    }

    [Fact]
    public void a_message_type_sticky_to_a_listener_with_retry_tiers_is_routed_to_the_source_topic_only()
    {
        var transport = _host.GetRuntime().Options.Transports.GetOrCreate<KafkaTransport>();

        // The tiers exist and still run the sticky handler (GH-6169)...
        transport.Topics[KafkaRetryNaming.RetryTopicName(_topic, 1.Seconds())].RetryTierDelay.ShouldBe(1.Seconds());
        transport.Topics[KafkaRetryNaming.RetryTopicName(_topic, 2.Seconds())].RetryTierDelay.ShouldBe(2.Seconds());

        // ...but they are not routes. Was the source topic and both tiers
        var routes = _host.GetRuntime().RoutingFor(typeof(TierRouteInvoice)).Routes;
        routes.Select(x => x.Describe().Endpoint).ShouldBe([new Uri($"kafka://topic/{_topic}")]);
    }

    [Fact]
    public async Task one_publish_runs_the_sticky_handler_once()
    {
        await _host.MessageBus().PublishAsync(new TierRouteInvoice("inv-1"));

        await StickyRetryState.WaitUntilAsync(() => TierRouteState.Handled.Count >= 1, 30.Seconds());

        // Past the 2s tier's delay, so a copy sent to either tier would have run in this window. It was once from the
        // source topic and once from each tier
        var source = new Uri($"kafka://topic/{_topic}");
        (await SpecAssert.ContinuallyAsync(() => TierRouteState.Handled.SequenceEqual(new[] { source }), 5.Seconds(),
                interval: 250.Milliseconds(), cancellation: TestContext.Current.CancellationToken))
            .ShouldBeTrue($"TierRouteState.Handled stays [{source}] for 5.Seconds()");
    }
}

public record TierRouteInvoice(string Id);

public class TierRouteInvoiceHandler
{
    public void Handle(TierRouteInvoice message, Envelope envelope) => TierRouteState.Handled.Enqueue(envelope.Destination!);
}

public static class TierRouteState
{
    public static readonly System.Collections.Concurrent.ConcurrentQueue<Uri> Handled = new();

    public static void Reset() => Handled.Clear();
}
