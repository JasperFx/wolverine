using Alba;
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
}
