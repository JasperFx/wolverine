using JasperFx.Core;
using Microsoft.Extensions.Hosting;
using Wolverine.Tracking;
using Wolverine.Transports;
using Wolverine.Transports.Tcp;
using Wolverine.Util;
using Xunit;

namespace CoreTests.Tracking;

// GH-6517. A tracked session that does not track external transports -- no IncludeExternalTransports(), no other
// host -- does not wait for a message sent to an external transport. It used to record that send as scheduled as
// well, so it was listed under Scheduled, and PlayScheduledMessagesAsync sent it again. It is a send: complete at
// once, listed under Sent only. A message scheduled for that transport is still scheduled
public class a_send_to_an_external_transport_is_not_scheduled : IAsyncLifetime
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
                    .IncludeType(typeof(ShipmentHandler));

                opts.PublishMessage<NotifyTheCarrier>().ToPort(port);
                opts.PublishMessage<RemindTheCarrier>().ToPort(port);

                // Nothing listens on the port: the session must not wait for the carrier
                opts.StubAllExternalTransports();
            }).StartAsync();
    }

    public async ValueTask DisposeAsync()
    {
        await _host.StopAsync();
        _host.Dispose();
    }

    [Fact]
    public async Task the_send_is_complete_and_is_not_scheduled()
    {
        var session = await _host.InvokeMessageAndWaitAsync(new DispatchShipment(7));

        session.Status.ShouldBe(TrackingStatus.Completed);

        var sent = session.Sent.RecordsInOrder().Single(x => x.Message is NotifyTheCarrier);
        sent.Envelope!.Destination.ShouldBe(_carrier);
        sent.IsComplete.ShouldBeTrue();
        sent.WasScheduled.ShouldBeFalse();

        session.Sent.SingleMessage<NotifyTheCarrier>().ShipmentId.ShouldBe(7);
        session.Scheduled.MessagesOf<NotifyTheCarrier>().ShouldBeEmpty();
    }

    [Fact]
    public async Task playing_the_scheduled_messages_does_not_send_it_again()
    {
        var session = await _host.InvokeMessageAndWaitAsync(new DispatchShipment(8));

        // Only the follow-up the handler scheduled locally is due
        var replayed = await session.PlayScheduledMessagesAsync(10.Seconds());

        replayed.Executed.SingleMessage<ChaseTheShipment>().ShipmentId.ShouldBe(8);
        replayed.Sent.MessagesOf<NotifyTheCarrier>().ShouldBeEmpty();
    }

    [Fact]
    public async Task advancing_time_does_not_send_it_again()
    {
        var session = await _host.InvokeMessageAndWaitAsync(new DispatchShipment(9));

        // Up to 7.1.1 this never returned: each replay of the send was recorded as a new scheduled message, due at once.
        // It looped without yielding, so it runs on its own thread, and a regression fails the test instead of hanging
        var cancellation = TestContext.Current.CancellationToken;
        var advanced = await Task.Run(() => session.PlayScheduledMessagesAsync(advanceBy: 2.Hours()), cancellation)
            .WaitAsync(30.Seconds(), cancellation);

        advanced.Executed.SingleMessage<ChaseTheShipment>().ShipmentId.ShouldBe(9);
        advanced.Sent.MessagesOf<NotifyTheCarrier>().ShouldBeEmpty();
    }

    [Fact]
    public async Task a_message_scheduled_for_the_external_transport_is_still_scheduled()
    {
        var session = await _host.InvokeMessageAndWaitAsync(new ArrangeReminder(10));

        // TCP cannot schedule, so the local durable queue holds the message in a wrapper until it is due
        var wrapper = session.Scheduled.SingleEnvelope<Envelope>();
        wrapper.MessageType.ShouldBe(TransportConstants.ScheduledEnvelope);

        var inner = (Envelope)wrapper.Message!;
        inner.Message.ShouldBeOfType<RemindTheCarrier>().ShipmentId.ShouldBe(10);
        inner.Destination.ShouldBe(_carrier);
    }
}

public record DispatchShipment(int ShipmentId);

public record NotifyTheCarrier(int ShipmentId);

public record ChaseTheShipment(int ShipmentId);

public record ArrangeReminder(int ShipmentId);

public record RemindTheCarrier(int ShipmentId);

public static class ShipmentHandler
{
    // Sent to the carrier at once, and a local follow-up scheduled for an hour from now
    public static (NotifyTheCarrier, DeliveryMessage<ChaseTheShipment>) Handle(DispatchShipment command)
        => (new NotifyTheCarrier(command.ShipmentId), new ChaseTheShipment(command.ShipmentId).DelayedFor(1.Hours()));

    public static void Handle(ChaseTheShipment message)
    {
    }

    public static DeliveryMessage<RemindTheCarrier> Handle(ArrangeReminder command)
        => new RemindTheCarrier(command.ShipmentId).DelayedFor(1.Hours());
}
