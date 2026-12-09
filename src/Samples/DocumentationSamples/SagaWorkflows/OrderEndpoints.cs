using Microsoft.AspNetCore.Builder;
using Microsoft.AspNetCore.Http;
using Microsoft.AspNetCore.Routing;
using Microsoft.Extensions.Configuration;
using Microsoft.Extensions.DependencyInjection;
using Microsoft.Extensions.Hosting;
using Microsoft.Extensions.Logging;
using Wolverine.Http;
using Wolverine.Persistence;

namespace SagaWorkflows.OrderApproval;

public record ApprovalAnswer(bool Approved, string Manager);

public record Note(string Text);

public record OrderStatus(Guid OrderId, string Stage, bool? Processed, bool Finished);

#region sample_order_approval_endpoints
public static class OrderEndpoints
{
    // Start the workflow. The PlaceOrder goes out through the outbox when the request commits
    [WolverinePost("/orders")]
    public static (AcceptResponse, PlaceOrder) Post(PlaceOrder command)
        => (new AcceptResponse($"/orders/{command.OrderId}"), command);

    // Signal the running workflow
    [WolverinePost("/orders/{orderId}/approval")]
    public static (AcceptResponse, ManagerDecision) Approve(Guid orderId, ApprovalAnswer answer)
        => (new AcceptResponse($"/orders/{orderId}"), new ManagerDecision(orderId, answer.Approved, answer.Manager));

    // Two more signals: a manager's note, and the customer cancelling
    [WolverinePost("/orders/{orderId}/comments")]
    public static (AcceptResponse, ManagerComment) Comment(Guid orderId, Note note)
        => (new AcceptResponse($"/orders/{orderId}"), new ManagerComment(orderId, note.Text));

    [WolverinePost("/orders/{orderId}/cancel")]
    public static (AcceptResponse, CancelOrder) Cancel(Guid orderId)
        => (new AcceptResponse($"/orders/{orderId}"), new CancelOrder(orderId));

    // Query it: the saga is a document, so this is a load by id
    [WolverineGet("/orders/{id}")]
    public static OrderStatus Get([Entity] Order order)
        => new(order.Id, order.Stage, order.Processed, order.IsCompleted());
}
#endregion
