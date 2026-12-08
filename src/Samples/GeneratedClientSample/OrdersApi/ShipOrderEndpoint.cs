#if NET11_0_OR_GREATER
using Microsoft.AspNetCore.Mvc;
using Wolverine.Http;
using Wolverine.Persistence;

namespace OrdersApi;

#region sample_generated_client_union_cases
// 200, as nothing says otherwise
public record OrderShipped(Guid OrderId, DateTimeOffset ShippedAt);

[ProducesResponseType(404)]
public record OrderNotFound(Guid OrderId, string Reason);

[ProducesResponseType(409)]
public record OrderAlreadyShipped(Guid OrderId, OrderStatus Status);

public union ShipOutcome(OrderShipped, OrderNotFound, OrderAlreadyShipped);
#endregion

public static class ShipOrderEndpoint
{
    #region sample_generated_client_union_endpoint
    /// <summary>Ships an order</summary>
    [WolverinePost("/orders/{id}/ship")]
    public static (ShipOutcome, IStorageAction<Order>) Post(Guid id, [Entity(Required = false)] Order? order)
    {
        if (order == null)
        {
            return (new OrderNotFound(id, $"There is no order {id}"), Storage.Nothing<Order>());
        }

        if (order.Status != OrderStatus.Pending)
        {
            return (new OrderAlreadyShipped(id, order.Status), Storage.Nothing<Order>());
        }

        order.Status = OrderStatus.Shipped;
        order.Version++;
        return (new OrderShipped(id, DateTimeOffset.UtcNow), Storage.Update(order));
    }
    #endregion
}
#endif
