using JasperFx.CodeGeneration;
using JasperFx.Events.EventModeling;
using Microsoft.Extensions.DependencyInjection;
using Microsoft.Extensions.Hosting;
using Shouldly;
using Wolverine.Configuration.EventModeling;
using Wolverine.ErrorHandling;

namespace Wolverine.Kafka.Tests.Delivery6682;

public record BasketPriced(Guid BasketId, Guid ShopperId);

public static class BasketPricedHandler
{
    public static void Handle(BasketPriced message)
    {
    }
}

// GH-6682 (jasperfx#1438). A Kafka topic keys each record by the envelope's group id, so the order a Kafka sender keeps is
// what the message partitioning rules group the message by. Every host here is built the way describe-event-model builds
// it and never started, against a broker address nothing listens on: no Kafka is needed.
public class event_model_delivery_observations_6682
{
    private const string ServiceName = "KafkaDelivery6682";

    private static async Task<EventModelDescriptor> describe(Action<WolverineOptions> configure,
        Action<EventModelBuilder> declare)
    {
        DynamicCodeBuilder.WithinCodegenCommand = true;
        try
        {
            using var host = Host.CreateDefaultBuilder()
                .ConfigureServices(services => services.AddEventModel(ServiceName, declare))
                .UseWolverine(opts =>
                {
                    opts.ServiceName = ServiceName;
                    opts.Discovery.DisableConventionalDiscovery().IncludeType(typeof(BasketPricedHandler));
                    opts.UseKafka("localhost:1");
                    configure(opts);
                })
                .Build();

            _ = host.Services.GetServices<ICodeFileCollection>().ToArray();

            return await WolverineEventModelExport.AssembleAsync(host.Services, token: TestContext.Current.CancellationToken);
        }
        finally
        {
            DynamicCodeBuilder.WithinCodegenCommand = false;
        }
    }

    private static void inline(WolverineOptions opts)
    {
        opts.PublishMessage<BasketPriced>().ToKafkaTopic("baskets").SendInline();
        opts.ListenToKafkaTopic("baskets").ProcessInline();
    }

    private static MessageDeliveryDescriptor basket(EventModelDescriptor model)
        => model.Messages!.Single(x => x.MessageType.Name == nameof(BasketPriced));

    private static HotspotDescriptor[] disagreements(EventModelDescriptor model, MessageDisagreement kind)
        => model.Hotspots.Where(x => x.MessageDisagreement == kind).ToArray();

    [Fact]
    public async Task at_most_once_matches_an_inline_sender_and_listener_with_no_retries()
    {
        var model = await describe(inline, m => m.Message<BasketPriced>().Delivery(DeliveryGuarantee.AtMostOnce));

        var observations = basket(model).Observations;
        observations.Single(x => x.Side == MessageEndpointSide.Sender).Describe()
            .ShouldBe("sender kafka://topic/baskets: Inline, no outbox, no redelivery, unordered");
        observations.Single(x => x.Side == MessageEndpointSide.Listener).Describe()
            .ShouldBe("listener kafka://topic/baskets: Inline, no inbox, sequential");

        basket(model).InferredGuarantee.ShouldBe(DeliveryGuarantee.AtMostOnce);
        disagreements(model, MessageDisagreement.Delivery).ShouldBeEmpty();
    }

    [Fact]
    public async Task at_most_once_does_not_match_a_listener_that_retries()
    {
        var model = await describe(opts =>
            {
                inline(opts);
                opts.Policies.OnException<Exception>().RetryTimes(2);
            },
            m => m.Message<BasketPriced>().Delivery(DeliveryGuarantee.AtMostOnce));

        disagreements(model, MessageDisagreement.Delivery).Single().Text.ShouldBe(
            "Delivery of BasketPriced: declared AtMostOnce, but the configuration delivers FireAndForget: the listener on kafka://topic/baskets is inline and retries");
    }

    [Fact]
    public async Task a_kafka_sender_keyed_by_the_partitioning_rule_keeps_order_per_key()
    {
        var model = await describe(opts =>
            {
                inline(opts);
                opts.MessagePartitioning.ByPropertyNamed(nameof(BasketPriced.BasketId));
            },
            m => m.Message<BasketPriced>().OrderedBy(x => x.BasketId));

        var sender = basket(model).Observations.Single(x => x.Side == MessageEndpointSide.Sender);
        sender.Ordering.ShouldBe(MessageOrdering.OrderedBy);
        sender.OrderingKey.ShouldBe("BasketId");

        basket(model).InferredOrdering.ShouldBe(MessageOrdering.OrderedBy);
        basket(model).InferredOrderingKey.ShouldBe("BasketId");
        disagreements(model, MessageDisagreement.Ordering).ShouldBeEmpty();
    }

    [Fact]
    public async Task a_kafka_sender_without_a_group_id_spreads_records_over_partitions()
    {
        var model = await describe(inline, m => m.Message<BasketPriced>().OrderedBy(x => x.BasketId));

        disagreements(model, MessageDisagreement.Ordering).Single().Text.ShouldBe(
            "Ordering of BasketPriced: declared ordered by BasketId, but the configuration is unordered: the sender on kafka://topic/baskets processes in parallel");
    }

    [Fact]
    public async Task a_kafka_sender_keyed_by_another_member_does_not_keep_the_declared_order()
    {
        var model = await describe(opts =>
            {
                inline(opts);
                opts.MessagePartitioning.ByPropertyNamed(nameof(BasketPriced.ShopperId));
            },
            m => m.Message<BasketPriced>().OrderedBy(x => x.BasketId));

        disagreements(model, MessageDisagreement.Ordering).Single().Text
            .ShouldStartWith("Ordering of BasketPriced: declared ordered by BasketId, but the configuration is ordered by ShopperId");
    }
}
