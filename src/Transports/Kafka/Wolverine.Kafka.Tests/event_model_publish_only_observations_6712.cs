using JasperFx.CodeGeneration;
using JasperFx.Events.EventModeling;
using Microsoft.Extensions.DependencyInjection;
using Microsoft.Extensions.Hosting;
using Shouldly;
using Wolverine.Configuration.EventModeling;
using Wolverine.Kafka.Tests.Delivery6682;
using Wolverine.Persistence.Durability;

namespace Wolverine.Kafka.Tests.Delivery6712;

// Integration contracts the application publishes as raw JSON and never handles
public record RoomBookedV1(Guid BookingId, int RoomNumber);

public record GuestRegisteredV1(Guid GuestId);

public record RegisterGuest(Guid GuestId);

// GH-6712 (the HotelManagement take 2 rehearsal). Five integration contracts were routed with
// opts.PublishMessage<T>().ToKafkaTopic(...).PublishRawJson().UseDurableOutbox(), published from OutgoingMessages and
// handled nowhere in the application. describe-routing showed them Durable with the outbox; describe-event-model showed
// "nothing observed", so their declared AtLeastOnce was never checked. Every host here is built the way
// describe-event-model builds it and never started, with no handler, against a broker address nothing listens on.
public class event_model_publish_only_observations_6712
{
    private const string ServiceName = "KafkaPublishOnly6712";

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

    private static MessageDeliveryDescriptor message<T>(EventModelDescriptor model)
        => model.Messages!.Single(x => x.MessageType.Name == typeof(T).Name);

    private static HotspotDescriptor[] disagreements(EventModelDescriptor model)
        => model.Hotspots.Where(x => x.MessageDisagreement != null).ToArray();

    // The rehearsal's shape: raw JSON to a topic through the outbox, keyed by the booking
    private static void roomBooked(WolverineOptions opts)
    {
        opts.PublishMessage<RoomBookedV1>().ToKafkaTopic("room-booked").PublishRawJson().UseDurableOutbox();
        opts.MessagePartitioning.ByPropertyNamed(nameof(RoomBookedV1.BookingId));
    }

    [Fact]
    public async Task a_raw_json_topic_through_the_outbox_is_observed_with_no_handler()
    {
        var model = await describe(roomBooked,
            m => m.Message<RoomBookedV1>().Delivery(DeliveryGuarantee.AtLeastOnce).OrderedBy(x => x.BookingId));

        var booked = message<RoomBookedV1>(model);
        var sender = booked.Observations.ShouldHaveSingleItem();
        sender.Side.ShouldBe(MessageEndpointSide.Sender);
        sender.Endpoint.ShouldBe("kafka://topic/room-booked");
        sender.Describe().ShouldBe("sender kafka://topic/room-booked: Durable, outbox, redelivers, ordered by BookingId");

        // A durable sender with no listener observed infers from its sending end alone
        booked.InferredGuarantee.ShouldBe(DeliveryGuarantee.AtLeastOnce);
        booked.InferredOrdering.ShouldBe(MessageOrdering.OrderedBy);
        booked.InferredOrderingKey.ShouldBe("BookingId");
        disagreements(model).ShouldBeEmpty();
    }

    [Fact]
    public async Task a_topic_keyed_by_a_function_is_observed_ordered_by_a_key_it_cannot_name()
    {
        // HotelManagement's exact configuration: ByMessage<T>(x => ...) is a function, so the member it reads has no name
        var model = await describe(opts =>
            {
                opts.PublishMessage<RoomBookedV1>().ToKafkaTopic("room-booked").PublishRawJson().UseDurableOutbox();
                opts.MessagePartitioning.ByMessage<RoomBookedV1>(x => x.BookingId.ToString());
            },
            m => m.Message<RoomBookedV1>().Delivery(DeliveryGuarantee.AtLeastOnce).OrderedBy(x => x.BookingId));

        var booked = message<RoomBookedV1>(model);
        booked.Observations.ShouldHaveSingleItem().Describe()
            .ShouldBe("sender kafka://topic/room-booked: Durable, outbox, redelivers, ordered by key");
        booked.InferredGuarantee.ShouldBe(DeliveryGuarantee.AtLeastOnce);
        disagreements(model).Select(x => x.Text).ShouldBeEmpty();
    }

    [Fact]
    public async Task a_raw_json_topic_sent_inline_breaks_a_declared_at_least_once()
    {
        var model = await describe(
            opts => opts.PublishMessage<RoomBookedV1>().ToKafkaTopic("room-booked").PublishRawJson().SendInline(),
            m => m.Message<RoomBookedV1>().Delivery(DeliveryGuarantee.AtLeastOnce));

        // An inline send that is never retried can be lost and is never sent twice: AtMostOnce, from the sender alone
        disagreements(model).ShouldHaveSingleItem().Text.ShouldBe(
            "Delivery of RoomBookedV1: declared AtLeastOnce, but the configuration delivers AtMostOnce: observed sender kafka://topic/room-booked: Inline, no outbox, no redelivery, unordered");
    }

    [Fact]
    public async Task a_declared_message_routed_by_publish_all_messages_is_observed()
    {
        var model = await describe(opts => opts.PublishAllMessages().ToKafkaTopic("integration").UseDurableOutbox(),
            m => m.Message<GuestRegisteredV1>().Delivery(DeliveryGuarantee.AtLeastOnce));

        message<GuestRegisteredV1>(model).Observations.ShouldHaveSingleItem().Endpoint.ShouldBe("kafka://topic/integration");
        message<GuestRegisteredV1>(model).InferredGuarantee.ShouldBe(DeliveryGuarantee.AtLeastOnce);
        disagreements(model).ShouldBeEmpty();
    }

    [Fact]
    public async Task what_a_declared_slice_publishes_is_observed_with_no_handler()
    {
        var model = await describe(opts => opts.PublishAllMessages().ToKafkaTopic("integration").UseDurableOutbox(),
            m => m.Command<RegisterGuest>().TriggeredBy(TriggerKind.MessageHandler).Publishes<GuestRegisteredV1>());

        message<GuestRegisteredV1>(model).Observations.ShouldHaveSingleItem().Side.ShouldBe(MessageEndpointSide.Sender);
    }
}
