using Alba;
using Shouldly;
using Wolverine.FluentValidation;
using Wolverine.Http.FluentValidation;
using Wolverine.Tracking;

namespace TutorialSamples.VerticalSlices;

public class vertical_slices_tutorial : IAsyncLifetime
{
    private IAlbaHost _host = null!;

    public async ValueTask InitializeAsync()
    {
        _host = await TutorialHost.StartWithMartenAsync("tutorial_slices", ["TutorialSamples.VerticalSlices"],
            wolverine: opts =>
            {
                opts.UseFluentValidation();
                VerticalSlicesConfiguration.Wolverine(opts);
            },
            http: opts => opts.UseFluentValidationProblemDetailMiddleware());
    }

    public async ValueTask DisposeAsync() => await _host.DisposeAsync();

    #region sample_vsa_unit_test
    [Fact]
    public void handling_place_order_creates_new_order()
    {
        // Look Ma, no mocks anywhere in sight!
        var command = new PlaceOrder("111", "222", 100.23M);
        var action = PlaceOrderHandler.Handle(command);

        action.Entity.Id.ShouldBe(command.OrderId);
        action.Entity.CustomerId.ShouldBe(command.CustomerId);
        action.Entity.Amount.ShouldBe(command.Amount);
    }
    #endregion

    [Fact]
    public async Task place_an_order()
    {
        await _host.InvokeMessageAndWaitAsync(new PlaceOrder("1", "222", 100));
        (await _host.LoadAsync<Order>("1"))!.Amount.ShouldBe(100);

        await _host.Scenario(x =>
        {
            x.Post.Json(new PlaceOrder("2", "222", 100)).ToUrl("/api/orders");
            x.StatusCodeShouldBe(204);
        });
        (await _host.LoadAsync<Order>("2"))!.Amount.ShouldBe(100);

        await _host.Scenario(x =>
        {
            x.Post.Json(new PlaceOrder("3", "222", 0)).ToUrl("/api/orders");
            x.StatusCodeShouldBe(400);
        });
    }

    #region sample_vsa_integration_test
    [Fact]
    public async Task cancel_an_order_over_http()
    {
        await _host.StoreAsync(new Order { Id = "open", CustomerId = "222" });
        await _host.StoreAsync(new Order { Id = "shipped", CustomerId = "222", HasShipped = true });

        // Alba makes the HTTP request, and Wolverine's tracked session waits
        // for every message that the request causes to be handled
        var tracked = await _host.ExecuteAndWaitAsync(() => _host.Scenario(x =>
        {
            x.Post.Url("/api/orders/open/cancel");
            x.StatusCodeShouldBe(204);
        }));

        // The order is gone, and the event went out
        (await _host.LoadAsync<Order>("open")).ShouldBeNull();
        tracked.Executed.SingleMessage<OrderCancelled>().OrderId.ShouldBe("open");

        // Validate() said no
        await _host.Scenario(x => { x.Post.Url("/api/orders/shipped/cancel"); x.StatusCodeShouldBe(400); });

        // [Entity] found no such order
        await _host.Scenario(x => { x.Post.Url("/api/orders/nope/cancel"); x.StatusCodeShouldBe(404); });
    }
    #endregion

    [Fact]
    public async Task transaction_scripts()
    {
        await using var host = await TutorialHost.StartWithMartenAsync("tutorial_slices_scripts",
            ["TutorialSamples.VerticalSlices.TransactionScripts"]);

        await host.InvokeMessageAndWaitAsync(new PlaceOrder("1", "222", 100));
        (await host.LoadAsync<Order>("1")).ShouldNotBeNull();

        await host.InvokeMessageAndWaitAsync(new CancelOrder("1"));
        (await host.LoadAsync<Order>("1")).ShouldBeNull();
    }
}
