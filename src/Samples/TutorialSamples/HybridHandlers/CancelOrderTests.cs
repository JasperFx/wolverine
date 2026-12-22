using Alba;
using Marten;
using Shouldly;
using TutorialSamples;
using Wolverine;
using Wolverine.RabbitMQ;
using Wolverine.Tracking;
using Xunit;

namespace HybridHandlers.Tests;

public class HybridHost : IAsyncLifetime
{
    public IAlbaHost Host { get; private set; } = null!;

    public async ValueTask InitializeAsync()
    {
        Host = await TutorialHost.StartWithMartenAsync("tutorial_hybrid", ["HybridHandlers"],
            wolverine: opts =>
            {
                HybridHandlersProgram.ErrorHandling(opts);
                opts.Policies.AddMiddleware<MessageAuditMiddleware>();

                // The same routing as the application, without a broker
                opts.UseRabbitMq();
                opts.PublishMessage<CancellationRejected>().ToRabbitQueue("order-rejections");
                opts.StubAllExternalTransports();
            },
            http: opts => opts.AddMiddleware<RequestAuditMiddleware>());
    }

    public async ValueTask DisposeAsync() => await Host.DisposeAsync();
}

public class CancelOrderTests(HybridHost fixture) : IClassFixture<HybridHost>
{
    private readonly IAlbaHost host = fixture.Host;

    private async Task<Order> storeOrder(OrderStatus status)
    {
        var order = new Order { Id = Guid.NewGuid(), Status = status };

        await using var session = host.DocumentStore().LightweightSession();
        session.Store(order);
        await session.SaveChangesAsync();

        return order;
    }

    #region sample_hybrid_tests
    [Fact]
    public async Task shipped_order_over_http()
    {
        var order = await storeOrder(OrderStatus.Shipped);

        await host.Scenario(x =>
        {
            x.Post.Json(new CancelOrder(order.Id, "Changed my mind")).ToUrl("/orders/cancel");
            x.StatusCodeShouldBe(409);
        });
    }

    [Fact]
    public async Task shipped_order_as_a_message()
    {
        var order = await storeOrder(OrderStatus.Shipped);

        // Runs the message handler, with none of the HTTP pieces
        var session = await host.InvokeMessageAndWaitAsync(new CancelOrder(order.Id, "Out of stock"));

        session.Sent.SingleMessage<CancellationRejected>()
            .OrderId.ShouldBe(order.Id);
    }
    #endregion

    [Fact]
    public async Task cancel_over_http_and_as_a_message()
    {
        var order = await storeOrder(OrderStatus.Placed);
        RequestAuditMiddleware.Calls = MessageAuditMiddleware.Calls = 0;

        await host.Scenario(x =>
        {
            x.Post.Json(new CancelOrder(order.Id, "Changed my mind")).ToUrl("/orders/cancel");
            x.StatusCodeShouldBe(204);
        });

        (await host.LoadAsync<Order>(order.Id))!.CancelledBy.ShouldBe("anonymous");
        RequestAuditMiddleware.Calls.ShouldBe(1);
        MessageAuditMiddleware.Calls.ShouldBe(0);

        order = await storeOrder(OrderStatus.Placed);
        await host.InvokeMessageAndWaitAsync(new CancelOrder(order.Id, "Out of stock"));

        (await host.LoadAsync<Order>(order.Id))!.Status.ShouldBe(OrderStatus.Cancelled);
        RequestAuditMiddleware.Calls.ShouldBe(1);
        MessageAuditMiddleware.Calls.ShouldBeGreaterThan(0);
    }

    [Fact]
    public async Task query_handler_over_http()
    {
        var order = await storeOrder(OrderStatus.Placed);
        (await host.GetAsJson<Order>($"/orders/{order.Id}"))!.Id.ShouldBe(order.Id);
    }

    [Fact]
    public async Task query_handler_as_a_message()
    {
        var order = await storeOrder(OrderStatus.Placed);

        var found = await host.MessageBus().InvokeAsync<Order>(new GetOrder(order.Id),
            TestContext.Current.CancellationToken);

        found.Id.ShouldBe(order.Id);
    }

    [Fact]
    public async Task middleware_attribute_scoped_to_http()
    {
        RemoteAddressMiddleware.Calls = 0;

        await host.Scenario(x =>
        {
            x.Post.Json(new RefundOrder(Guid.NewGuid())).ToUrl("/orders/refund");
            x.StatusCodeShouldBe(204);
        });

        RemoteAddressMiddleware.Calls.ShouldBe(1);

        // The message handler has no HttpContext to give the middleware, and doesn't try
        await host.InvokeMessageAndWaitAsync(new RefundOrder(Guid.NewGuid()));

        RemoteAddressMiddleware.Calls.ShouldBe(1);
    }

    #region sample_hybrid_unit_test
    [Fact]
    public void cancelling_an_order()
    {
        var order = new Order { Id = Guid.NewGuid() };

        var (cancelled, update) = CancelOrderHandler.Handle(
            new CancelOrder(order.Id, "Changed my mind"), order, new CancelledBy("jane"));

        cancelled.OrderId.ShouldBe(order.Id);
        update.Entity.Status.ShouldBe(OrderStatus.Cancelled);
        update.Entity.CancelledBy.ShouldBe("jane");
    }
    #endregion
}

public class FirstVersionTests
{
    [Fact]
    public async Task validate_messages_are_a_400()
    {
        await using var host = await TutorialHost.StartWithMartenAsync("tutorial_hybrid", ["HybridHandlers.FirstVersion"]);

        var order = new Order { Id = Guid.NewGuid(), Status = OrderStatus.Shipped };
        await host.StoreAsync(order);

        await host.Scenario(x =>
        {
            x.Post.Json(new CancelOrder(order.Id, "Changed my mind")).ToUrl("/orders/cancel");
            x.StatusCodeShouldBe(400);
        });

        // Not an exception: the message is just not handled
        await host.InvokeMessageAndWaitAsync(new CancelOrder(order.Id, "Out of stock"));
        (await host.LoadAsync<Order>(order.Id))!.Status.ShouldBe(OrderStatus.Shipped);
    }
}
