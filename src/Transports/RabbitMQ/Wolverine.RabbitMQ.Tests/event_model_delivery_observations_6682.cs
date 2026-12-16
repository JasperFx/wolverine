using JasperFx.CodeGeneration;
using JasperFx.Events.EventModeling;
using Microsoft.Extensions.DependencyInjection;
using Microsoft.Extensions.Hosting;
using Shouldly;
using Wolverine.Configuration.EventModeling;
using Wolverine.Configuration.EventModeling.Scaffolding;
using Wolverine.Persistence.Durability;
using Xunit;

namespace Wolverine.RabbitMQ.Tests.Delivery6682;

public record OrderShipped(Guid OrderId);

public static class OrderShippedHandler
{
    public static void Handle(OrderShipped message)
    {
    }
}

/// <summary>A message store in every respect the Event Model reads, so a durable endpoint uses the outbox and inbox</summary>
public class DescribedMessageStore : NullMessageStore, IMessageStore;

// GH-6682 (jasperfx#1438). What a RabbitMQ sender and listener do to deliver a message, as the Event Model observes it.
// Every host here is built the way describe-event-model builds it and never started, against a port nothing listens on:
// no RabbitMQ is needed, and a test that tried to connect would fail.
public class event_model_delivery_observations_6682
{
    private const string ServiceName = "RabbitDelivery6682";
    private const string Queue = "rabbitmq://queue/shipments";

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
                    opts.Discovery.DisableConventionalDiscovery().IncludeType(typeof(OrderShippedHandler));
                    opts.UseRabbitMq(f => f.Port = 1);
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

    private static MessageDeliveryDescriptor shipped(EventModelDescriptor model)
        => model.Messages!.Single(x => x.MessageType.Name == nameof(OrderShipped));

    private static HotspotDescriptor[] disagreements(EventModelDescriptor model)
        => model.Hotspots.Where(x => x.MessageDisagreement == MessageDisagreement.Delivery).ToArray();

    private static MessageEndpointObservation listener(EventModelDescriptor model)
        => shipped(model).Observations.Single(x => x.Side == MessageEndpointSide.Listener);

    [Fact]
    public async Task at_most_once_matches_an_inline_sender_and_a_buffered_listener()
    {
        var model = await describe(opts =>
            {
                // A queue is one endpoint for both sides, so a sender and a listener in different modes use two
                opts.PublishMessage<OrderShipped>().ToRabbitQueue("outgoing-shipments").SendInline();
                opts.ListenToRabbitQueue("shipments").BufferedInMemory().DefaultIncomingMessage<OrderShipped>();
            },
            m => m.Message<OrderShipped>().Delivery(DeliveryGuarantee.AtMostOnce));

        // A buffered listener acknowledges on receipt, so RabbitMQ never hands the message over again
        listener(model).AcknowledgesAfterHandling.ShouldBeFalse();
        shipped(model).InferredGuarantee.ShouldBe(DeliveryGuarantee.AtMostOnce);
        model.Hotspots.Where(x => x.MessageDisagreement != null).ShouldBeEmpty();
    }

    // jasperfx#1442: an inline RabbitMQ listener acks only once the handler is done, and RabbitMQ requeues what a closed
    // channel left unacknowledged, so the listener is at-least-once on its side without an inbox
    [Fact]
    public async Task an_inline_rabbit_listener_acknowledges_after_handling()
    {
        var model = await describe(opts =>
            {
                opts.PublishMessage<OrderShipped>().ToRabbitQueue("shipments").SendInline();
                opts.ListenToRabbitQueue("shipments").ProcessInline();
            },
            m => m.Message<OrderShipped>().Delivery(DeliveryGuarantee.AtMostOnce).Sequential());

        shipped(model).Describe().ShouldBe([
            "OrderShipped: AtMostOnce, sequential",
            // The mixed case names both ends: one can lose it, the other can hand it over twice
            $"inferred FireAndForget, sequential (the sender on {Queue} is inline; the listener on {Queue} may handle it twice when the broker redelivers it)",
            $"observed sender {Queue}: Inline, no outbox, no redelivery",
            $"observed listener {Queue}: Inline, no inbox, acks after handling, sequential"
        ]);

        // An inline send can be lost and the broker can redeliver: the mixed case is FireAndForget, not AtMostOnce
        disagreements(model).Single().Text.ShouldStartWith(
            "Delivery of OrderShipped: declared AtMostOnce, but the configuration delivers FireAndForget");
        ScaffoldDeliveryNotices.For(model).Select(x => x.Message).ShouldContain(
            $"to deliver OrderShipped AtMostOnce, the listener on {Queue} acknowledges after handling on a broker that redelivers, so a crash hands OrderShipped over again: it needs .BufferedInMemory(), which acknowledges on receipt. The scaffold changes no configuration.");
    }

    [Fact]
    public async Task a_native_ack_rabbit_listener_acknowledges_after_handling_and_its_guard_is_not_de_duplication()
    {
        var model = await describe(opts =>
            {
                opts.Services.AddSingleton<IMessageStore>(new DescribedMessageStore());
                // A queue is one endpoint for both sides, so a sender and a listener in different modes use two
                opts.PublishMessage<OrderShipped>().ToRabbitQueue("outgoing-shipments").UseDurableOutbox();
                // A native-ack listener gets the in-memory idempotency guard by default; it keys on the envelope id
                opts.ListenToRabbitQueue("shipments").ProcessInParallelWithNativeAcks().DefaultIncomingMessage<OrderShipped>();
            },
            m => m.Message<OrderShipped>().Delivery(DeliveryGuarantee.AtLeastOnce));

        listener(model).AcknowledgesAfterHandling.ShouldBeTrue();
        listener(model).Deduplicated.ShouldBeFalse();
        shipped(model).InferredGuarantee.ShouldBe(DeliveryGuarantee.AtLeastOnce);
        disagreements(model).ShouldBeEmpty();
    }

    [Fact]
    public async Task at_least_once_matches_the_outbox_and_an_inline_rabbit_listener_without_an_inbox()
    {
        var model = await describe(opts =>
            {
                opts.Services.AddSingleton<IMessageStore>(new DescribedMessageStore());
                // A queue is one endpoint for both sides, so a sender and a listener in different modes use two
                opts.PublishMessage<OrderShipped>().ToRabbitQueue("outgoing-shipments").UseDurableOutbox();
                opts.ListenToRabbitQueue("shipments").ProcessInline().DefaultIncomingMessage<OrderShipped>();
            },
            m => m.Message<OrderShipped>().Delivery(DeliveryGuarantee.AtLeastOnce));

        shipped(model).InferredGuarantee.ShouldBe(DeliveryGuarantee.AtLeastOnce);
        disagreements(model).ShouldBeEmpty();
        ScaffoldDeliveryNotices.For(model).ShouldBeEmpty();
    }

    [Fact]
    public async Task effectively_once_matches_an_acking_listener_under_require_deduplication_id()
    {
        var model = await describe(opts =>
            {
                opts.Services.AddSingleton<IMessageStore>(new DescribedMessageStore());
                // A queue is one endpoint for both sides, so a sender and a listener in different modes use two
                opts.PublishMessage<OrderShipped>().ToRabbitQueue("outgoing-shipments").UseDurableOutbox();
                opts.ListenToRabbitQueue("shipments").ProcessInline().DefaultIncomingMessage<OrderShipped>();
                opts.Policies.RequireDeduplicationId(chain => chain.MessageType == typeof(OrderShipped));
            },
            m => m.Message<OrderShipped>().Delivery(DeliveryGuarantee.EffectivelyOnce));

        listener(model).Deduplicated.ShouldBeTrue();
        shipped(model).InferredGuarantee.ShouldBe(DeliveryGuarantee.EffectivelyOnce);
        disagreements(model).ShouldBeEmpty();
    }

    [Fact]
    public async Task an_inline_sender_into_the_inbox_is_fire_and_forget()
    {
        var model = await describe(opts =>
            {
                opts.Services.AddSingleton<IMessageStore>(new DescribedMessageStore());
                // A queue is one endpoint for both sides, so a sender and a listener in different modes use two
                opts.PublishMessage<OrderShipped>().ToRabbitQueue("outgoing-shipments").SendInline();
                opts.ListenToRabbitQueue("shipments").UseDurableInbox().DefaultIncomingMessage<OrderShipped>();
            },
            m => m.Message<OrderShipped>().Delivery(DeliveryGuarantee.AtMostOnce));

        // The inline send can be lost and the inbox can hand it over twice: neither AtMostOnce nor AtLeastOnce
        shipped(model).InferredGuarantee.ShouldBe(DeliveryGuarantee.FireAndForget);
        disagreements(model).Single().Text.ShouldStartWith(
            "Delivery of OrderShipped: declared AtMostOnce, but the configuration delivers FireAndForget");
    }

    [Fact]
    public async Task at_least_once_matches_the_durable_outbox_and_inbox()
    {
        var model = await describe(opts =>
            {
                opts.Services.AddSingleton<IMessageStore>(new DescribedMessageStore());
                opts.PublishMessage<OrderShipped>().ToRabbitQueue("shipments").UseDurableOutbox();
                opts.ListenToRabbitQueue("shipments").UseDurableInbox();
            },
            m => m.Message<OrderShipped>().Delivery(DeliveryGuarantee.AtLeastOnce));

        shipped(model).InferredGuarantee.ShouldBe(DeliveryGuarantee.AtLeastOnce);
        disagreements(model).ShouldBeEmpty();
        ScaffoldDeliveryNotices.For(model).ShouldBeEmpty();
    }

    [Fact]
    public async Task at_least_once_does_not_match_a_buffered_rabbit_endpoint_and_the_scaffold_names_the_outbox()
    {
        var model = await describe(opts =>
            {
                opts.PublishMessage<OrderShipped>().ToRabbitQueue("shipments").BufferedInMemory();
                opts.ListenToRabbitQueue("shipments").BufferedInMemory();
            },
            m => m.Message<OrderShipped>().Delivery(DeliveryGuarantee.AtLeastOnce));

        disagreements(model).Single().Text.ShouldStartWith(
            "Delivery of OrderShipped: declared AtLeastOnce, but the configuration delivers FireAndForget");

        ScaffoldDeliveryNotices.For(model).Select(x => x.Message).ShouldBe([
            $"to deliver OrderShipped AtLeastOnce, the sender needs .UseDurableOutbox() on the subscriber rule that sends it to {Queue}, or opts.Policies.UseDurableOutboxOnAllSendingEndpoints(); the durable outbox is a choice to make with your team, not a default. The scaffold changes no configuration.",
            $"to deliver OrderShipped AtLeastOnce, the listener needs .UseDurableInbox() on the listener {Queue}, or opts.Policies.UseDurableInboxOnAllListeners(); on a broker that redelivers what is not acknowledged, .ProcessInline() also keeps it, since it acknowledges only after handling. Either is a choice to make with your team, not a default. The scaffold changes no configuration."
        ]);
    }
}
