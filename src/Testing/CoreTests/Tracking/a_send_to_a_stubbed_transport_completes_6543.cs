using JasperFx.Core;
using Microsoft.Extensions.Hosting;
using Wolverine.Tracking;
using Wolverine.Transports.Tcp;
using Wolverine.Util;
using Xunit;

namespace CoreTests.Tracking;

// GH-6543. With StubAllExternalTransports(), a send to a broker goes through a NullSender and is never delivered. A
// tracked session that tracks external transports (IncludeExternalTransports()) waited for it to be received, so it
// timed out. Such a send is complete as soon as it is sent: recorded as Sent, not scheduled, and not awaited
public class a_send_to_a_stubbed_transport_completes_6543 : IAsyncLifetime
{
    private IHost _host = null!;
    private Uri _carrier = null!;

    public async ValueTask InitializeAsync()
    {
        var port = PortFinder.GetAvailablePort();
        _carrier = new Uri($"tcp://localhost:{port}");

        _host = await Host.CreateDefaultBuilder()
            .UseWolverine(opts =>
            {
                opts.Discovery.DisableConventionalDiscovery()
                    .IncludeType(typeof(StubbedShipmentHandler));

                opts.PublishMessage<TellTheCarrier>().ToPort(port);
                opts.PublishMessage<RemindTheCourier>().ToPort(port);

                // Nothing listens on the port, and nothing is ever sent to it
                opts.StubAllExternalTransports();
            }).StartAsync();
    }

    public async ValueTask DisposeAsync()
    {
        await _host.StopAsync();
        _host.Dispose();
    }

    [Fact]
    public async Task the_session_completes_and_the_send_is_sent()
    {
        var session = await _host.TrackActivity()
            .IncludeExternalTransports()
            .Timeout(5.Seconds())
            .InvokeMessageAndWaitAsync(new ShipTheOrder(11));

        session.Status.ShouldBe(TrackingStatus.Completed);

        var sent = session.Sent.RecordsInOrder().Single(x => x.Message is TellTheCarrier);
        sent.Envelope!.Destination.ShouldBe(_carrier);
        sent.IsComplete.ShouldBeTrue();
        sent.WasScheduled.ShouldBeFalse();

        session.Sent.SingleMessage<TellTheCarrier>().OrderId.ShouldBe(11);
        session.Scheduled.MessagesOf<TellTheCarrier>().ShouldBeEmpty();
        session.Received.MessagesOf<TellTheCarrier>().ShouldBeEmpty();
    }

    [Fact]
    public async Task sending_straight_from_the_bus_completes()
    {
        var session = await _host.TrackActivity()
            .IncludeExternalTransports()
            .Timeout(5.Seconds())
            .SendMessageAndWaitAsync(new TellTheCarrier(12));

        session.Sent.SingleMessage<TellTheCarrier>().OrderId.ShouldBe(12);
    }

    [Fact]
    public async Task a_message_scheduled_for_the_stubbed_transport_is_still_scheduled()
    {
        var session = await _host.TrackActivity()
            .IncludeExternalTransports()
            .Timeout(5.Seconds())
            .InvokeMessageAndWaitAsync(new ArmTheCourier(13));

        session.Scheduled.SingleMessage<RemindTheCourier>().OrderId.ShouldBe(13);
        session.Sent.MessagesOf<RemindTheCourier>().ShouldBeEmpty();
    }
}

public record ShipTheOrder(int OrderId);

public record TellTheCarrier(int OrderId);

public record ArmTheCourier(int OrderId);

public record RemindTheCourier(int OrderId);

public static class StubbedShipmentHandler
{
    public static TellTheCarrier Handle(ShipTheOrder command) => new(command.OrderId);

    // A stubbed transport cannot schedule, so the local durable queue holds it until it is due
    public static DeliveryMessage<RemindTheCourier> Handle(ArmTheCourier command)
        => new RemindTheCourier(command.OrderId).DelayedFor(1.Hours());
}
