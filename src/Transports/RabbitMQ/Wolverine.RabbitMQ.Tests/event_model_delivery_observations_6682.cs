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

    [Fact]
    public async Task at_most_once_matches_an_inline_sender_and_listener()
    {
        var model = await describe(opts =>
            {
                opts.PublishMessage<OrderShipped>().ToRabbitQueue("shipments").SendInline();
                opts.ListenToRabbitQueue("shipments").ProcessInline();
            },
            m => m.Message<OrderShipped>().Delivery(DeliveryGuarantee.AtMostOnce).Sequential());

        shipped(model).Describe().ShouldBe([
            "OrderShipped: AtMostOnce, sequential",
            "inferred AtMostOnce, sequential",
            $"observed sender {Queue}: Inline, no outbox, no redelivery",
            $"observed listener {Queue}: Inline, no inbox, sequential"
        ]);
        model.Hotspots.Where(x => x.MessageDisagreement != null).ShouldBeEmpty();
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
            $"to deliver OrderShipped AtLeastOnce, the listener needs .UseDurableInbox() on the listener {Queue}, or opts.Policies.UseDurableInboxOnAllListeners(); the durable inbox is a choice to make with your team, not a default. The scaffold changes no configuration."
        ]);
    }
}
