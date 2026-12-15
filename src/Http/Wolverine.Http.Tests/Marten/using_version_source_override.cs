using Marten;
using Microsoft.Extensions.DependencyInjection;
using Shouldly;
using WolverineWebApi.Marten;

namespace Wolverine.Http.Tests.Marten;

public class using_version_source_override(AppFixture fixture) : IntegrationContext(fixture)
{
    private async Task<Guid> CreateOrder()
    {
        var result = await Scenario(x =>
        {
            x.Post.Json(new StartOrder(["Socks", "Shoes", "Shirt"])).ToUrl("/orders/create");
        });

        var status = await result.ReadAsJsonAsync<OrderStatus>();
        return status.OrderId;
    }

    [Fact]
    public async Task happy_path_with_version_source_from_route_argument()
    {
        var orderId = await CreateOrder();

        // version 1 matches the stream after creation
        await Scenario(x =>
        {
            x.Post.Json(new ShipOrderWithExpectedVersion(orderId, 1))
                .ToUrl($"/orders/{orderId}/ship-with-expected-version/1");
            x.StatusCodeShouldBe(204);
        });

        await using var session = Store.LightweightSession();
        var order = await session.Events.AggregateStreamAsync<Order>(orderId, token: TestContext.Current.CancellationToken);
        order.ShouldNotBeNull();
        order.Shipped.HasValue.ShouldBeTrue();
    }

    [Fact]
    public async Task wrong_version_from_route_argument_returns_409()
    {
        var orderId = await CreateOrder();

        // version 99 does not match - should fail
        await Scenario(x =>
        {
            x.Post.Json(new ShipOrderWithExpectedVersion(orderId, 99))
                .ToUrl($"/orders/{orderId}/ship-with-expected-version/99");
            // GH-6619: a concurrency failure from any endpoint is a 409 ProblemDetails, no longer a 500
            x.StatusCodeShouldBe(409);
        });
    }

    [Fact]
    public async Task missing_stream_with_version_from_route_argument_returns_404()
    {
        var orderId = Guid.NewGuid();

        await Scenario(x =>
        {
            x.Post.Json(new ShipOrderWithExpectedVersion(orderId, 3))
                .ToUrl($"/orders/{orderId}/ship-with-expected-version/3");
            x.StatusCodeShouldBe(404);
        });
    }

    [Fact]
    public async Task missing_stream_with_version_from_request_body_returns_404()
    {
        await Scenario(x =>
        {
            x.Post.Json(new ShipOrderWithExpectedVersion(Guid.NewGuid(), 3))
                .ToUrl("/orders/ship-with-body-version");
            x.StatusCodeShouldBe(404);
        });
    }

    [Fact]
    public async Task happy_path_with_version_source_from_request_body()
    {
        var orderId = await CreateOrder();

        await Scenario(x =>
        {
            x.Post.Json(new ShipOrderWithExpectedVersion(orderId, 1))
                .ToUrl("/orders/ship-with-body-version");
            x.StatusCodeShouldBe(204);
        });

        await using var session = Store.LightweightSession();
        var order = await session.Events.AggregateStreamAsync<Order>(orderId, token: TestContext.Current.CancellationToken);
        order.ShouldNotBeNull();
        order.Shipped.HasValue.ShouldBeTrue();
    }

    [Fact]
    public async Task wrong_version_from_request_body_returns_409()
    {
        var orderId = await CreateOrder();

        await Scenario(x =>
        {
            x.Post.Json(new ShipOrderWithExpectedVersion(orderId, 99))
                .ToUrl("/orders/ship-with-body-version");
            // GH-6619: a concurrency failure from any endpoint is a 409 ProblemDetails, no longer a 500
            x.StatusCodeShouldBe(409);
        });
    }
}
