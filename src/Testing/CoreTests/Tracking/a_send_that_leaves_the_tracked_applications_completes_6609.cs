using JasperFx.Core;
using Microsoft.Extensions.Hosting;
using Wolverine.Configuration;
using Wolverine.Runtime;
using Wolverine.Tracking;
using Wolverine.Transports;
using Wolverine.Transports.Sending;
using Wolverine.Transports.Tcp;
using Wolverine.Util;
using Xunit;

namespace CoreTests.Tracking;

// GH-6609. A tracked session that tracks external transports (IncludeExternalTransports(), Bobcat's default) waited for
// every send to a real transport to be received. A send to an outside system -- an outbound-only publish to an order
// system -- is never received by anything the session tracks, so the session timed out. Such a send is complete as soon
// as it is sent when its destination names an external system (.ExternalSystem(...)), or when no tracked host listens
// to it. A send a tracked host could receive still waits for that host to receive it
public class a_send_that_leaves_the_tracked_applications_completes_6609 : IAsyncLifetime
{
    private static readonly Uri Inbox = new("faraway://queue-inbox");
    private static readonly Uri Warehouse = new("faraway://queue-warehouse");
    private static readonly Uri OrderSystem = new("faraway://topic-orders");
    private static readonly Uri Broadcast = new("faraway://topic-broadcast");
    private static readonly Uri OtherHostsInbox = new("faraway://queue-other");

    private IHost _host = null!;
    private IHost _other = null!;
    private int _roundTripPort;
    private int _erpPort;

    public async ValueTask InitializeAsync()
    {
        _roundTripPort = PortFinder.GetAvailablePort();
        _erpPort = PortFinder.GetAvailablePort();

        _other = await Host.CreateDefaultBuilder()
            .UseWolverine(opts =>
            {
                opts.ServiceName = "other";
                opts.Discovery.DisableConventionalDiscovery();
                opts.Transports.Add(new FarawayTransport());

                // Listened to here, but never delivered
                opts.ListenForMessagesFrom(OtherHostsInbox);
            }).StartAsync();

        _host = await Host.CreateDefaultBuilder()
            .UseWolverine(opts =>
            {
                opts.Discovery.DisableConventionalDiscovery()
                    .IncludeType(typeof(FarawayHandler));

                opts.Transports.Add(new FarawayTransport());

                // The application listens on the faraway broker, so a topic of that broker could be routed back to it
                opts.ListenForMessagesFrom(Inbox);

                // Nothing tracked listens to the warehouse queue
                opts.PublishMessage<TellTheWarehouse>().To(Warehouse);

                // A topic of a broker the application listens on, declared as an outside system
                opts.PublishMessage<SubmitToTheOrderSystem>().To(OrderSystem).ExternalSystem("Order system");

                // The same, not declared as an outside system
                opts.PublishMessage<Broadcast6609>().To(Broadcast);

                // Listened to by this application and by another tracked application
                opts.PublishMessage<DropInTheInbox>().To(Inbox);
                opts.PublishMessage<DropInTheOtherInbox>().To(OtherHostsInbox);

                // An in-application round trip over a real transport
                opts.ListenAtPort(_roundTripPort);
                opts.PublishMessage<RoundTrip6609>().ToPort(_roundTripPort);

                // A listener declared as an outside system: a send to it still comes back to this application
                opts.ListenAtPort(_erpPort).ExternalSystem("Legacy ERP");
                opts.PublishMessage<FeedTheErp>().ToPort(_erpPort);
            }).StartAsync();
    }

    public async ValueTask DisposeAsync()
    {
        await _host.StopAsync();
        _host.Dispose();
        await _other.StopAsync();
        _other.Dispose();
    }

    private TrackedSessionConfiguration track()
    {
        return _host.TrackActivity().IncludeExternalTransports().Timeout(5.Seconds());
    }

    private TrackedSessionConfiguration trackExpectingATimeout()
    {
        return _host.TrackActivity().IncludeExternalTransports().Timeout(1.Seconds()).DoNotAssertOnTimeout();
    }

    [Fact]
    public async Task a_send_to_a_destination_nothing_tracked_listens_to_completes_when_sent()
    {
        var session = await track().InvokeMessageAndWaitAsync(new ShipTheParcel(1));

        session.Status.ShouldBe(TrackingStatus.Completed);

        var sent = session.Sent.RecordsInOrder().Single(x => x.Message is TellTheWarehouse);
        sent.Envelope!.Destination.ShouldBe(Warehouse);
        sent.IsComplete.ShouldBeTrue();
        sent.WasScheduled.ShouldBeFalse();

        session.Received.MessagesOf<TellTheWarehouse>().ShouldBeEmpty();
        session.Scheduled.MessagesOf<TellTheWarehouse>().ShouldBeEmpty();
    }

    [Fact]
    public async Task sending_straight_from_the_bus_to_an_unlistened_destination_completes()
    {
        var session = await track().SendMessageAndWaitAsync(new TellTheWarehouse(2));

        session.Status.ShouldBe(TrackingStatus.Completed);
        session.Sent.SingleMessage<TellTheWarehouse>().ParcelId.ShouldBe(2);
    }

    [Fact]
    public async Task a_send_to_an_external_system_completes_when_sent()
    {
        var session = await track().InvokeMessageAndWaitAsync(new SubmitTheCart(3));

        session.Status.ShouldBe(TrackingStatus.Completed);

        var sent = session.Sent.RecordsInOrder().Single(x => x.Message is SubmitToTheOrderSystem);
        sent.Envelope!.Destination.ShouldBe(OrderSystem);
        sent.IsComplete.ShouldBeTrue();

        session.Received.MessagesOf<SubmitToTheOrderSystem>().ShouldBeEmpty();
    }

    [Fact]
    public async Task a_send_to_a_topic_of_a_broker_the_application_listens_on_still_waits()
    {
        // The broker might route the topic to the application's own listener, so the session waits for a receive
        var session = await trackExpectingATimeout().SendMessageAndWaitAsync(new Broadcast6609(4));

        session.Status.ShouldBe(TrackingStatus.TimedOut);
        session.Sent.RecordsInOrder().Single(x => x.Message is Broadcast6609).IsComplete.ShouldBeFalse();
    }

    [Fact]
    public async Task a_send_to_a_destination_the_application_listens_to_still_waits_for_the_receive()
    {
        var session = await trackExpectingATimeout().SendMessageAndWaitAsync(new DropInTheInbox(5));

        session.Status.ShouldBe(TrackingStatus.TimedOut);
        session.Sent.RecordsInOrder().Single(x => x.Message is DropInTheInbox).IsComplete.ShouldBeFalse();
    }

    [Fact]
    public async Task a_send_to_a_destination_another_tracked_application_listens_to_still_waits_for_the_receive()
    {
        var session = await trackExpectingATimeout().AlsoTrack(_other).SendMessageAndWaitAsync(new DropInTheOtherInbox(6));

        session.Status.ShouldBe(TrackingStatus.TimedOut);
        session.Sent.RecordsInOrder().Single(x => x.Message is DropInTheOtherInbox).IsComplete.ShouldBeFalse();
    }

    [Fact]
    public async Task an_in_application_round_trip_still_waits_for_the_receive()
    {
        var session = await track().SendMessageAndWaitAsync(new RoundTrip6609(7));

        session.Status.ShouldBe(TrackingStatus.Completed);
        session.Received.SingleMessage<RoundTrip6609>().Number.ShouldBe(7);
        session.Executed.SingleMessage<RoundTrip6609>().Number.ShouldBe(7);
    }

    [Fact]
    public async Task a_send_to_a_listener_declared_as_an_external_system_still_waits_for_the_receive()
    {
        var session = await track().SendMessageAndWaitAsync(new FeedTheErp(8));

        session.Status.ShouldBe(TrackingStatus.Completed);
        session.Received.SingleMessage<FeedTheErp>().Number.ShouldBe(8);
        session.Executed.SingleMessage<FeedTheErp>().Number.ShouldBe(8);
    }
}

public record ShipTheParcel(int ParcelId);
public record TellTheWarehouse(int ParcelId);
public record SubmitTheCart(int CartId);
public record SubmitToTheOrderSystem(int CartId);
public record Broadcast6609(int Number);
public record DropInTheInbox(int Number);
public record DropInTheOtherInbox(int Number);
public record RoundTrip6609(int Number);
public record FeedTheErp(int Number);

public static class FarawayHandler
{
    public static TellTheWarehouse Handle(ShipTheParcel command) => new(command.ParcelId);

    public static SubmitToTheOrderSystem Handle(SubmitTheCart command) => new(command.CartId);

    public static void Handle(RoundTrip6609 message)
    {
    }

    public static void Handle(FeedTheErp message)
    {
    }
}

// A broker the tests' applications send to and listen on, which never delivers anything. A host is "faraway://queue-*"
// for a queue and "faraway://topic-*" for a topic
internal class FarawayTransport : TransportBase<FarawayEndpoint>
{
    private readonly Dictionary<Uri, FarawayEndpoint> _endpoints = new();

    public FarawayTransport() : base("faraway", "Faraway broker", [])
    {
    }

    protected override IEnumerable<FarawayEndpoint> endpoints() => _endpoints.Values;

    protected override FarawayEndpoint findEndpointByUri(Uri uri)
    {
        if (!_endpoints.TryGetValue(uri, out var endpoint))
        {
            endpoint = new FarawayEndpoint(uri);
            _endpoints[uri] = endpoint;
        }

        return endpoint;
    }
}

internal class FarawayEndpoint : Endpoint
{
    public FarawayEndpoint(Uri uri) : base(uri, EndpointRole.Application)
    {
        EndpointName = uri.Host;
        Mode = EndpointMode.Inline;
        BrokerRole = uri.Host.StartsWith("topic") ? "topic" : "queue";
    }

    public override ValueTask<IListener> BuildListenerAsync(IWolverineRuntime runtime, IReceiver receiver)
        => ValueTask.FromResult<IListener>(new FarawayListener(Uri));

    protected override ISender CreateSender(IWolverineRuntime runtime) => new FarawaySender(Uri);
}

internal class FarawayListener(Uri address) : IListener
{
    public Uri Address { get; } = address;
    public IHandlerPipeline? Pipeline => null;
    public ValueTask CompleteAsync(Envelope envelope) => ValueTask.CompletedTask;
    public ValueTask DeferAsync(Envelope envelope) => ValueTask.CompletedTask;
    public ValueTask DisposeAsync() => ValueTask.CompletedTask;
    public ValueTask StopAsync() => ValueTask.CompletedTask;
}

internal class FarawaySender(Uri destination) : ISender
{
    public bool SupportsNativeScheduledSend => false;
    public Uri Destination { get; } = destination;
    public Task<bool> PingAsync() => Task.FromResult(true);
    public ValueTask SendAsync(Envelope envelope) => ValueTask.CompletedTask;
}
