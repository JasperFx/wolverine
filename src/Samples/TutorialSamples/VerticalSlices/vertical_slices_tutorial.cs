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
            wolverine: opts => opts.UseFluentValidation(),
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
            x.Post.Json(new PlaceOrder("2", "222", 100)).ToUrl("/api/orders/place");
            x.StatusCodeShouldBe(204);
        });
        (await _host.LoadAsync<Order>("2"))!.Amount.ShouldBe(100);

        await _host.Scenario(x =>
        {
            x.Post.Json(new PlaceOrder("3", "222", 0)).ToUrl("/api/orders/place");
            x.StatusCodeShouldBe(400);
        });
    }

    [Fact]
    public async Task cancel_an_order_over_http()
    {
        await _host.StoreAsync(new Order { Id = "open", CustomerId = "222" });
        await _host.StoreAsync(new Order { Id = "shipped", CustomerId = "222", HasShipped = true });

        var tracked = await _host.ExecuteAndWaitAsync(() => _host.Scenario(x =>
        {
            x.Post.Url("/api/orders/cancel/open");
            x.StatusCodeShouldBe(204);
        }));

        tracked.Executed.SingleMessage<OrderCancelled>().OrderId.ShouldBe("open");
        (await _host.LoadAsync<Order>("open")).ShouldBeNull();

        await _host.Scenario(x => { x.Post.Url("/api/orders/cancel/shipped"); x.StatusCodeShouldBe(400); });
        await _host.Scenario(x => { x.Post.Url("/api/orders/cancel/nope"); x.StatusCodeShouldBe(404); });
    }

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
