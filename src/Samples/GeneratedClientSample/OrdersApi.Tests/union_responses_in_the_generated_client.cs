#if NET11_0_OR_GREATER
using OrdersApi.Client;
using OrdersApi.Client.Models;

namespace GeneratedClientTests;

/// <summary>
///     GH-6282: an endpoint returning a C# union (GH-6266) describes every case as a response of its own, so the
///     generated client returns the 200 case and throws each error case as its own exception type
/// </summary>
public class union_responses_in_the_generated_client : IClassFixture<OrdersApiFixture>
{
    private readonly OrdersClient _client;

    public union_responses_in_the_generated_client(OrdersApiFixture fixture)
    {
        _client = fixture.Client;
    }

    private static CancellationToken cancellation => TestContext.Current.CancellationToken;

    [Fact]
    public async Task each_case_of_the_union_comes_out_typed()
    {
        var created = await _client.Orders.PostAsync(new PlaceOrder { Customer = "Rey", Total = 40 },
            cancellationToken: cancellation);
        var id = created!.Value!.Id!.Value;

        #region sample_generated_client_union_cases_in_the_client
        // 200: the OrderShipped case is the return value
        var shipped = await _client.Orders[id].Ship.PostAsync(cancellationToken: cancellation);
        shipped!.OrderId.ShouldBe(id);

        // 409: the OrderAlreadyShipped case is thrown as the client's OrderAlreadyShipped exception
        var conflict = await Should.ThrowAsync<OrderAlreadyShipped>(() =>
            _client.Orders[id].Ship.PostAsync(cancellationToken: cancellation));
        conflict.ResponseStatusCode.ShouldBe(409);
        conflict.Status.ShouldBe(OrderStatus.Shipped);

        // 404: the OrderNotFound case is thrown as the client's OrderNotFound exception
        var unknown = Guid.NewGuid();
        var missing = await Should.ThrowAsync<OrderNotFound>(() =>
            _client.Orders[unknown].Ship.PostAsync(cancellationToken: cancellation));
        missing.ResponseStatusCode.ShouldBe(404);
        missing.Reason.ShouldBe($"There is no order {unknown}");
        #endregion
    }

    [Fact]
    public async Task a_switch_over_the_outcome()
    {
        var created = await _client.Orders.PostAsync(new PlaceOrder { Customer = "Finn", Total = 40 },
            cancellationToken: cancellation);

        var first = await ShipOrderCalls.ShipAsync(_client, created!.Value!.Id!.Value, cancellation);
        first.ShouldStartWith("Shipped");

        var second = await ShipOrderCalls.ShipAsync(_client, created.Value.Id!.Value, cancellation);
        second.ShouldBe("Already Shipped");

        var third = await ShipOrderCalls.ShipAsync(_client, Guid.NewGuid(), cancellation);
        third.ShouldStartWith("There is no order");
    }
}

public static class ShipOrderCalls
{
    #region sample_generated_client_union_switch
    public static async Task<string> ShipAsync(OrdersClient client, Guid id, CancellationToken cancellation)
    {
        try
        {
            var shipped = await client.Orders[id].Ship.PostAsync(cancellationToken: cancellation);
            return $"Shipped at {shipped!.ShippedAt}";
        }
        catch (OrderAlreadyShipped conflict)
        {
            return $"Already {conflict.Status}";
        }
        catch (OrderNotFound missing)
        {
            return missing.Reason!;
        }
    }
    #endregion
}
#endif
