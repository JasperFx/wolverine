using Wolverine.Http;
using Wolverine.Persistence;

namespace HybridHandlers.FirstVersion;

#region sample_hybrid_first_version
public static class CancelOrderHandler
{
    public static IEnumerable<string> Validate(Order order)
    {
        if (order.Status == OrderStatus.Shipped)
        {
            yield return "This order has already shipped";
        }
    }

    // Both an HTTP endpoint and a message handler
    [WolverinePost("/orders/cancel"), EmptyResponse]
    public static (OrderCancelled, Update<Order>) Handle(CancelOrder command, [Entity] Order order)
    {
        order.Status = OrderStatus.Cancelled;

        return (new OrderCancelled(order.Id, command.Reason), Storage.Update(order));
    }
}
#endregion
