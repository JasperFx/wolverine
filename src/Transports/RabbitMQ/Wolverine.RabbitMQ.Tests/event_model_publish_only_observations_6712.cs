using JasperFx.CodeGeneration;
using JasperFx.Events.EventModeling;
using Microsoft.Extensions.DependencyInjection;
using Microsoft.Extensions.Hosting;
using Shouldly;
using Wolverine.Configuration.EventModeling;
using Wolverine.Persistence.Durability;
using Wolverine.RabbitMQ.Tests.Delivery6682;
using Xunit;

namespace Wolverine.RabbitMQ.Tests.Delivery6712;

// Integration contracts the application publishes and never handles
public record GuestCheckedInV1(Guid BookingId);

public record GuestCheckedOutV1(Guid BookingId);

// GH-6712 (the HotelManagement take 2 rehearsal). A message the application only publishes -- routed with
// opts.PublishMessage<T>().To...().UseDurableOutbox(), or by a routing convention, and handled nowhere here -- showed
// "nothing observed", so its declared delivery guarantee was never checked. Every host here is built the way
// describe-event-model builds it and never started, with no handler, against a port nothing listens on: no RabbitMQ is
// needed, and a test that tried to connect would fail.
public class event_model_publish_only_observations_6712
{
    private const string ServiceName = "RabbitPublishOnly6712";

    private static async Task<EventModelDescriptor> describe(Action<WolverineOptions> configure,
        Action<EventModelBuilder> declare, bool conventionalRouting = false)
    {
        DynamicCodeBuilder.WithinCodegenCommand = true;
        try
        {
            using var host = Host.CreateDefaultBuilder()
                .ConfigureServices(services => services.AddEventModel(ServiceName, declare))
                .UseWolverine(opts =>
                {
                    opts.ServiceName = ServiceName;
                    opts.Discovery.DisableConventionalDiscovery();
                    opts.Services.AddSingleton<IMessageStore>(new DescribedMessageStore());

                    var rabbit = opts.UseRabbitMq(f => f.Port = 1);
                    if (conventionalRouting) rabbit.UseConventionalRouting();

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

    private static MessageDeliveryDescriptor message<T>(EventModelDescriptor model)
        => model.Messages!.Single(x => x.MessageType.Name == typeof(T).Name);

    private static HotspotDescriptor[] disagreements(EventModelDescriptor model)
        => model.Hotspots.Where(x => x.MessageDisagreement != null).ToArray();

    [Fact]
    public async Task an_exchange_through_the_outbox_is_observed_with_no_handler()
    {
        var model = await describe(
            opts => opts.PublishMessage<GuestCheckedInV1>().ToRabbitExchange("guest-checked-in").UseDurableOutbox(),
            m => m.Message<GuestCheckedInV1>().Delivery(DeliveryGuarantee.AtLeastOnce));

        var checkedIn = message<GuestCheckedInV1>(model);
        var sender = checkedIn.Observations.ShouldHaveSingleItem();
        sender.Side.ShouldBe(MessageEndpointSide.Sender);
        sender.Endpoint.ShouldBe("rabbitmq://exchange/guest-checked-in");
        sender.Describe().ShouldStartWith("sender rabbitmq://exchange/guest-checked-in: Durable, outbox, redelivers");

        checkedIn.InferredGuarantee.ShouldBe(DeliveryGuarantee.AtLeastOnce);
        disagreements(model).ShouldBeEmpty();
    }

    [Fact]
    public async Task a_buffered_queue_breaks_a_declared_at_least_once_with_no_handler()
    {
        var model = await describe(
            opts => opts.PublishMessage<GuestCheckedInV1>().ToRabbitQueue("guest-checked-in").BufferedInMemory(),
            m => m.Message<GuestCheckedInV1>().Delivery(DeliveryGuarantee.AtLeastOnce));

        disagreements(model).ShouldHaveSingleItem().Text
            .ShouldBe("Delivery of GuestCheckedInV1: declared AtLeastOnce, but the configuration delivers FireAndForget: observed sender rabbitmq://queue/guest-checked-in: Buffered, no outbox");
    }

    [Fact]
    public async Task a_declared_message_the_routing_convention_routes_is_observed_with_no_handler()
    {
        var model = await describe(
            opts => opts.Policies.UseDurableOutboxOnAllSendingEndpoints(),
            m => m.Message<GuestCheckedOutV1>().Delivery(DeliveryGuarantee.AtLeastOnce),
            conventionalRouting: true);

        var sender = message<GuestCheckedOutV1>(model).Observations.ShouldHaveSingleItem();
        sender.Side.ShouldBe(MessageEndpointSide.Sender);
        sender.Endpoint.ShouldStartWith("rabbitmq://exchange/");
        message<GuestCheckedOutV1>(model).InferredGuarantee.ShouldBe(DeliveryGuarantee.AtLeastOnce);
        disagreements(model).ShouldBeEmpty();
    }
}
