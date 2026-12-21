using Alba;
using Shouldly;
using Wolverine.Tracking;

namespace TutorialSamples.Railway;

public class railway_tutorial : IAsyncLifetime
{
    private IAlbaHost _host = null!;
    private readonly Order _order = new() { Id = Guid.NewGuid() };
    private readonly Order _shipped = new() { Id = Guid.NewGuid(), HasShipped = true };
    private readonly Customer _customer = new() { Id = Guid.NewGuid() };

    public async ValueTask InitializeAsync()
    {
        _host = await TutorialHost.StartWithMartenAsync("tutorial_railway", ["TutorialSamples.Railway"]);
        await _host.StoreAsync(_order);
        await _host.StoreAsync(_shipped);
        await _host.StoreAsync(_customer);
    }

    public async ValueTask DisposeAsync() => await _host.DisposeAsync();

    [Fact]
    public async Task handler_continuation()
    {
        (await _host.InvokeMessageAndWaitAsync(new ShipOrder(_order.Id, _customer.Id)))
            .Executed.SingleMessage<MailOvernight>().OrderId.ShouldBe(_order.Id);

        (await _host.InvokeMessageAndWaitAsync(new ShipOrder(Guid.NewGuid(), _customer.Id)))
            .Executed.MessagesOf<MailOvernight>().ShouldBeEmpty();

        (await _host.InvokeMessageAndWaitAsync(new ShipOrder(_order.Id, Guid.NewGuid())))
            .Executed.MessagesOf<MailOvernight>().ShouldBeEmpty();
    }

    [Fact]
    public async Task entity_and_validation_messages()
    {
        (await _host.InvokeMessageAndWaitAsync(new ExpediteOrder(_order.Id, _customer.Id)))
            .Executed.SingleMessage<MailOvernight>().OrderId.ShouldBe(_order.Id);

        (await _host.InvokeMessageAndWaitAsync(new ExpediteOrder(_shipped.Id, _customer.Id)))
            .Executed.MessagesOf<MailOvernight>().ShouldBeEmpty();

        (await _host.InvokeMessageAndWaitAsync(new ExpediteOrder(Guid.NewGuid(), _customer.Id)))
            .Executed.MessagesOf<MailOvernight>().ShouldBeEmpty();
    }

    [Fact]
    public async Task iresult_as_the_filter()
    {
        await _host.Scenario(x => { x.Post.Url($"/orders/{_shipped.Id}/return"); x.StatusCodeShouldBe(200); });
        await _host.Scenario(x => { x.Post.Url($"/orders/{_order.Id}/return"); x.StatusCodeShouldBe(409); });
        await _host.Scenario(x => { x.Post.Url($"/orders/{Guid.NewGuid()}/return"); x.StatusCodeShouldBe(404); });
    }

    [Fact]
    public async Task load_then_validate_in_an_endpoint()
    {
        var cancelled = await _host.Scenario(x => { x.Post.Json(new CancelOrder(_order.Id)).ToUrl("/orders/cancel"); x.StatusCodeShouldBe(200); });
        (await cancelled.ReadAsJsonAsync<OrderCancelled>())!.OrderId.ShouldBe(_order.Id);

        // A validation message is a 400 with ProblemDetails
        var refused = await _host.Scenario(x =>
        {
            x.Post.Json(new CancelOrder(_shipped.Id)).ToUrl("/orders/cancel");
            x.StatusCodeShouldBe(400);
            x.ContentTypeShouldBe("application/problem+json");
        });
        (await refused.ReadAsTextAsync()).ShouldContain("The order has already shipped");

        // And a missing order is a 404
        await _host.Scenario(x => { x.Post.Json(new CancelOrder(Guid.NewGuid())).ToUrl("/orders/cancel"); x.StatusCodeShouldBe(404); });
    }

    #region sample_railway_unit_test
    [Fact]
    public void an_order_that_has_shipped_cannot_be_cancelled()
    {
        CancelOrderEndpoint.Validate(new Order { HasShipped = true })
            .ShouldBe(["The order has already shipped"]);

        CancelOrderEndpoint.Validate(new Order()).ShouldBeEmpty();
    }
    #endregion

    [Fact]
    public async Task problem_details_in_a_message_handler()
    {
        (await _host.InvokeMessageAndWaitAsync(new HoldOrder(_order.Id)))
            .Executed.SingleMessage<OrderHeld>().OrderId.ShouldBe(_order.Id);

        (await _host.InvokeMessageAndWaitAsync(new HoldOrder(_shipped.Id)))
            .Executed.MessagesOf<OrderHeld>().ShouldBeEmpty();
    }

    [Fact]
    public async Task problem_details_in_a_tuple()
    {
        await _host.Scenario(x => { x.Post.Json(new RefundOrder(_shipped.Id)).ToUrl("/orders/refund"); x.StatusCodeShouldBe(200); });
        await _host.Scenario(x => { x.Post.Json(new RefundOrder(Guid.NewGuid())).ToUrl("/orders/refund"); x.StatusCodeShouldBe(404); });
    }

    [Fact]
    public async Task problem_details_without_a_status_is_a_400()
    {
        await _host.Scenario(x => { x.Post.Json(new RefundOrder(_order.Id)).ToUrl("/orders/refund"); x.StatusCodeShouldBe(400); });
    }
}
