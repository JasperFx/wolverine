using Microsoft.AspNetCore.Http;
using Microsoft.AspNetCore.Mvc;
using Wolverine.Http;
using Wolverine.Persistence;

namespace HybridHandlers;

#region sample_hybrid_get_order
public record GetOrder([FromRoute] Guid OrderId);

public static class GetOrderHandler
{
    [WolverineGet("/orders/{orderId}")]
    public static Order Handle([AsParameters] GetOrder query, [Entity] Order order) => order;
}
#endregion
