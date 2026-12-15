using JasperFx.Core;
using Microsoft.Extensions.Hosting;
using Shouldly;
using Wolverine.Tracking;
using Xunit;

namespace Wolverine.RabbitMQ.Tests.Bugs;

/// <summary>
/// GH-6609. With IncludeExternalTransports() (Bobcat's default), a tracked session waited for every send to RabbitMQ to
/// be received, so an outbound-only publish -- to a queue or an exchange read by an outside system -- timed out. Such a
/// send is complete when it is sent if no tracked host listens to it, or if it is declared as an external system. A
/// round trip through a queue the application listens to still waits for the receive
/// </summary>
public class Bug_6609_outbound_only_publish_with_external_transports_tracked : IAsyncLifetime
{
    private readonly string _inbound = "gh6609-inbound-" + Guid.NewGuid().ToString("N")[..8];
    private readonly string _outbound = "gh6609-outbound-" + Guid.NewGuid().ToString("N")[..8];
    private readonly string _orders = "gh6609-orders-" + Guid.NewGuid().ToString("N")[..8];
    private IHost _host = null!;

    public async ValueTask InitializeAsync()
    {
        _host = await Host.CreateDefaultBuilder()
            .UseWolverine(opts =>
            {
                opts.UseRabbitMq().AutoProvision().AutoPurgeOnStartup();

                opts.Discovery.DisableConventionalDiscovery().IncludeType(typeof(Cart6609Handler));
                opts.Policies.DisableConventionalLocalRouting();

                // An in-application round trip through the broker
                opts.ListenToRabbitQueue(_inbound);
                opts.PublishMessage<CheckTheCart6609>().ToRabbitQueue(_inbound);

                // Read by an outside system only
                opts.PublishMessage<CartSubmitted6609>().ToRabbitQueue(_outbound);

                // An exchange read by an outside system, declared as one
                opts.PublishMessage<CartPublished6609>().ToRabbitExchange(_orders).ExternalSystem("Order system");
            }).StartAsync();
    }

    public async ValueTask DisposeAsync()
    {
        await _host.StopAsync();
        _host.Dispose();
    }

    [Fact]
    public async Task an_outbound_only_publish_to_a_queue_completes_when_sent()
    {
        var session = await _host.TrackActivity()
            .IncludeExternalTransports()
            .Timeout(15.Seconds())
            .InvokeMessageAndWaitAsync(new SubmitCart6609(1));

        session.Status.ShouldBe(TrackingStatus.Completed);

        var sent = session.Sent.RecordsInOrder().Single(x => x.Message is CartSubmitted6609);
        sent.IsComplete.ShouldBeTrue();
        sent.Envelope!.Destination!.ToString().ShouldContain(_outbound);
        session.Received.MessagesOf<CartSubmitted6609>().ShouldBeEmpty();
    }

    [Fact]
    public async Task an_outbound_only_publish_to_an_external_system_completes_when_sent()
    {
        var session = await _host.TrackActivity()
            .IncludeExternalTransports()
            .Timeout(15.Seconds())
            .InvokeMessageAndWaitAsync(new PublishCart6609(2));

        session.Status.ShouldBe(TrackingStatus.Completed);
        session.Sent.SingleMessage<CartPublished6609>().CartId.ShouldBe(2);
        session.Received.MessagesOf<CartPublished6609>().ShouldBeEmpty();
    }

    [Fact]
    public async Task a_round_trip_through_a_queue_the_application_listens_to_still_waits_for_the_receive()
    {
        var session = await _host.TrackActivity()
            .IncludeExternalTransports()
            .Timeout(15.Seconds())
            .SendMessageAndWaitAsync(new CheckTheCart6609(3));

        session.Status.ShouldBe(TrackingStatus.Completed);
        session.Received.SingleMessage<CheckTheCart6609>().CartId.ShouldBe(3);
        session.Executed.SingleMessage<CheckTheCart6609>().CartId.ShouldBe(3);
    }
}

public record SubmitCart6609(int CartId);

public record CartSubmitted6609(int CartId);

public record PublishCart6609(int CartId);

public record CartPublished6609(int CartId);

public record CheckTheCart6609(int CartId);

public static class Cart6609Handler
{
    public static CartSubmitted6609 Handle(SubmitCart6609 command) => new(command.CartId);

    public static CartPublished6609 Handle(PublishCart6609 command) => new(command.CartId);

    public static void Handle(CheckTheCart6609 message)
    {
    }
}
