using Alba;
using JasperFx.Core;
using Microsoft.Extensions.Hosting;
using Wolverine;
using Wolverine.Transports.Tcp;
using Shouldly;
using TutorialSamples.Modules.Orders;
using Wolverine.Tracking;

namespace TutorialSamples.Modules;

public class modular_monolith_tutorial : IAsyncLifetime
{
    private IAlbaHost _host = null!;

    public async ValueTask InitializeAsync() => _host = await TutorialHost.StartWithMartenAsync("tutorial_modules",
        ["TutorialSamples.Modules.Orders", "TutorialSamples.Modules.Shipping", "TutorialSamples.Modules.Billing"]);

    public async ValueTask DisposeAsync() => await _host.DisposeAsync();

    #region sample_modules_end_to_end_test
    [Fact]
    public async Task every_module_handles_the_event()
    {
        // Doesn't return until all the work the command caused is done
        var tracked = await _host.InvokeMessageAndWaitAsync(new PlaceOrder("111"));

        // One copy for each module's handler, on a local queue of its own
        tracked.Executed.Envelopes().Where(x => x.Message is OrderPlaced)
            .Select(x => x.Destination!.ToString()).Order()
            .ShouldBe([
                "local://tutorialsamples.modules.billing.orderplacedhandler/",
                "local://tutorialsamples.modules.shipping.orderplacedhandler/"
            ]);
    }
    #endregion

    #region sample_modules_test_one_handler
    [Fact]
    public async Task only_the_billing_module()
    {
        var billing = new Uri("local://tutorialsamples.modules.billing.orderplacedhandler");

        var tracked = await _host.TrackActivity()
            .SendMessageAndWaitAsync(billing, new OrderPlaced("111"));

        tracked.Executed.SingleEnvelope<OrderPlaced>().Destination.ShouldBe(billing);
    }
    #endregion

    [Fact]
    public async Task a_message_from_outside_goes_to_every_module()
    {
        string[] modules =
            ["TutorialSamples.Modules.Orders", "TutorialSamples.Modules.Shipping", "TutorialSamples.Modules.Billing"];

        // The application, listening for messages from another system. The TCP transport
        // stands in for a message broker here
        await using var receiver = await TutorialHost.StartWithMartenAsync("tutorial_modules_listener", modules,
            wolverine: opts => opts.ListenAtPort(5583));

        var builder = Host.CreateApplicationBuilder(["--environment=Development"]);
        builder.UseWolverine(opts =>
        {
            opts.OnlyDiscover("TutorialSamples.Modules.None");
            opts.PublishMessage<OrderPlaced>().ToPort(5583);
        });

        using var sender = builder.Build();
        await sender.StartAsync(TestContext.Current.CancellationToken);

        var tracked = await sender.TrackActivity()
            .AlsoTrack(receiver)
            .IncludeExternalTransports()
            .Timeout(30.Seconds())
            .PublishMessageAndWaitAsync(new OrderPlaced("222"));

        // One message arrived at the listener, where Wolverine handed a copy
        // to the local queue of each module's handler
        tracked.Executed.Envelopes().Where(x => x.Message is OrderPlaced)
            .Select(x => x.Destination!.ToString()).Order()
            .ShouldBe([
                "local://tutorialsamples.modules.billing.orderplacedhandler/",
                "local://tutorialsamples.modules.shipping.orderplacedhandler/",
                "tcp://localhost:5583/"
            ]);

        await sender.StopAsync(TestContext.Current.CancellationToken);
    }
}

public static class TrackingExternalBrokers
{
    #region sample_modules_tracking_external_brokers
    public static async Task run_end_to_end_with_external_transports(IHost host)
    {
        // This would be the "act" part of your arrange/act/assert
        // test structure
        var tracked = await host
            .TrackActivity()

            // Direct Wolverine to also track activity coming and going from
            // external brokers
            .IncludeExternalTransports()

            // You'll sadly need to do this sometimes
            .Timeout(30.Seconds())

            // You *might* have to do this as well to make
            // your tests more reliable in the face of async messaging
            .WaitForMessageToBeReceivedAt<OrderPlaced>(host)

            .InvokeMessageAndWaitAsync(new PlaceOrder("111"));

        // proceed to test the outcome of handling the original command *and*
        // any subsequent domain events that are published from the original
        // command handler
    }
    #endregion
}
