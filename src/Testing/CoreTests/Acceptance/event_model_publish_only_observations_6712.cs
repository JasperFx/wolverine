using CoreTests.Acceptance.Delivery6682;
using JasperFx.CodeGeneration;
using JasperFx.Events.EventModeling;
using Microsoft.Extensions.DependencyInjection;
using Microsoft.Extensions.Hosting;
using Wolverine.Configuration.EventModeling;
using Wolverine.Persistence.Durability;
using Wolverine.Transports.Tcp;
using Wolverine.Util;
using Xunit;

namespace CoreTests.Acceptance.Delivery6712;

// Integration contracts this application publishes and never handles
public record GuestRegisteredV1(Guid GuestId);

public record RoomBookedV1(Guid BookingId);

public record NeverRoutedV1(Guid BookingId);

public record RegisterGuest(Guid GuestId);

// GH-6712 (the HotelManagement take 2 rehearsal). The delivery observations of GH-6682 covered the messages a handler
// handles and the ones a slice visibly publishes, so an integration contract routed with
// opts.PublishMessage<T>().To...().UseDurableOutbox() and published from OutgoingMessages, with no handler in the
// application, showed "nothing observed" and its declared AtLeastOnce was never checked. Every host here is built the way
// describe-event-model builds it and never started, with no handler at all.
public class event_model_publish_only_observations_6712
{
    private const string ServiceName = "PublishOnly6712";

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
                    opts.Discovery.DisableConventionalDiscovery();
                    opts.Services.AddSingleton<IMessageStore>(new DescribedMessageStore());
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
    public async Task an_explicitly_routed_message_with_no_handler_is_observed_by_its_sender()
    {
        var port = PortFinder.GetAvailablePort();
        var model = await describe(opts => opts.PublishMessage<RoomBookedV1>().ToPort(port).UseDurableOutbox(),
            m => m.Message<RoomBookedV1>().Delivery(DeliveryGuarantee.AtLeastOnce));

        var booked = message<RoomBookedV1>(model);
        booked.Observations.ShouldHaveSingleItem().Describe()
            .ShouldBe($"sender tcp://localhost:{port}/: Durable, outbox, redelivers");
        booked.InferredGuarantee.ShouldBe(DeliveryGuarantee.AtLeastOnce);
        disagreements(model).ShouldBeEmpty();
    }

    [Fact]
    public async Task an_explicitly_routed_message_nothing_declares_is_observed_too()
    {
        var port = PortFinder.GetAvailablePort();
        var model = await describe(opts => opts.PublishMessage<RoomBookedV1>().ToPort(port).UseDurableOutbox(),
            m => m.Command<RegisterGuest>().TriggeredBy(TriggerKind.MessageHandler));

        message<RoomBookedV1>(model).Observations.ShouldHaveSingleItem().Side.ShouldBe(MessageEndpointSide.Sender);
    }

    [Fact]
    public async Task a_buffered_publish_only_sender_breaks_a_declared_at_least_once()
    {
        var port = PortFinder.GetAvailablePort();
        var model = await describe(opts => opts.PublishMessage<RoomBookedV1>().ToPort(port).BufferedInMemory(),
            m => m.Message<RoomBookedV1>().Delivery(DeliveryGuarantee.AtLeastOnce));

        disagreements(model).ShouldHaveSingleItem().Text
            .ShouldBe($"Delivery of RoomBookedV1: declared AtLeastOnce, but the configuration delivers FireAndForget: observed sender tcp://localhost:{port}/: Buffered, no outbox");
    }

    [Fact]
    public async Task a_declared_message_routed_by_a_publish_all_rule_is_observed()
    {
        var port = PortFinder.GetAvailablePort();
        var model = await describe(opts => opts.PublishAllMessages().ToPort(port).UseDurableOutbox(),
            m => m.Message<GuestRegisteredV1>().Delivery(DeliveryGuarantee.AtLeastOnce));

        message<GuestRegisteredV1>(model).Observations.ShouldHaveSingleItem().Endpoint.ShouldBe($"tcp://localhost:{port}/");
        message<GuestRegisteredV1>(model).InferredGuarantee.ShouldBe(DeliveryGuarantee.AtLeastOnce);
        disagreements(model).ShouldBeEmpty();
    }

    [Fact]
    public async Task what_a_declared_slice_publishes_is_observed_where_a_publish_all_rule_routes_it()
    {
        var port = PortFinder.GetAvailablePort();
        var model = await describe(opts => opts.PublishAllMessages().ToPort(port).UseDurableOutbox(),
            m => m.Command<RegisterGuest>().TriggeredBy(TriggerKind.MessageHandler).Publishes<GuestRegisteredV1>());

        message<GuestRegisteredV1>(model).Observations.ShouldHaveSingleItem().Side.ShouldBe(MessageEndpointSide.Sender);
    }

    [Fact]
    public async Task a_declared_message_nothing_routes_is_still_observed_nowhere()
    {
        var port = PortFinder.GetAvailablePort();
        var model = await describe(opts => opts.PublishMessage<RoomBookedV1>().ToPort(port).UseDurableOutbox(),
            m => m.Message<NeverRoutedV1>().Delivery(DeliveryGuarantee.AtLeastOnce));

        message<NeverRoutedV1>(model).Observations.ShouldBeEmpty();
        disagreements(model).ShouldBeEmpty();
    }
}
