using System.Security.Claims;
using Microsoft.AspNetCore.Mvc;
using Wolverine;
using Wolverine.Attributes;
using Wolverine.Http;
using Wolverine.Persistence;

namespace HybridHandlers;

#region sample_hybrid_supporting_records
// Who asked for the cancellation
public record CancelledBy(string Name);

// Tells the sender of a message that we couldn't cancel the order
public record CancellationRejected(Guid OrderId, string Explanation);
#endregion

#region sample_hybrid_cancel_order_handler
public static class CancelOrderHandler
{
    // HTTP only: the signed in user
    [WolverineBefore(MiddlewareScoping.HttpEndpoints)]
    public static CancelledBy FindUser(ClaimsPrincipal user)
        => new(user.Identity?.Name ?? "anonymous");

    // Messages only: the application that sent the message
    [WolverineBefore(MiddlewareScoping.MessageHandlers)]
    public static CancelledBy FindSender(Envelope envelope)
        => new(envelope.Source ?? "unknown");

    // HTTP only: the client is waiting, so answer with a 409
    [WolverineBefore(MiddlewareScoping.HttpEndpoints)]
    public static ProblemDetails CheckForHttp(Order order)
    {
        return order.Status == OrderStatus.Shipped
            ? new ProblemDetails { Status = 409, Detail = "This order has already shipped" }
            : WolverineContinue.NoProblems;
    }

    // Messages only: nobody is waiting, so publish the bad news instead
    [WolverineBefore(MiddlewareScoping.MessageHandlers)]
    public static (HandlerContinuation, OutgoingMessages) CheckForMessages(Order order)
    {
        return order.Status == OrderStatus.Shipped
            ? (HandlerContinuation.Stop, [new CancellationRejected(order.Id, "This order has already shipped")])
            : (HandlerContinuation.Continue, []);
    }

    // The one implementation, with no idea how the command got here
    [WolverinePost("/orders/cancel"), EmptyResponse]
    public static (OrderCancelled, Update<Order>) Handle(
        CancelOrder command,
        [Entity] Order order,
        CancelledBy cancelledBy)
    {
        order.Status = OrderStatus.Cancelled;
        order.CancelledBy = cancelledBy.Name;

        return (new OrderCancelled(order.Id, command.Reason), Storage.Update(order));
    }
}
#endregion
