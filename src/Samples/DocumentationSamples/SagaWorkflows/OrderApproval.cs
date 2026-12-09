using Microsoft.AspNetCore.Builder;
using Microsoft.AspNetCore.Http;
using Microsoft.AspNetCore.Routing;
using Microsoft.Extensions.Configuration;
using Microsoft.Extensions.DependencyInjection;
using Microsoft.Extensions.Hosting;
using Microsoft.Extensions.Logging;
using JasperFx;
using JasperFx.Core;
using Wolverine;
using Wolverine.Persistence.Sagas;

namespace SagaWorkflows.OrderApproval;

// Rebuilt from Dapr's .NET workflow sample (dapr/dotnet-sdk, examples/Workflow/WorkflowConsoleApp,
// OrderProcessingWorkflow): reserve stock, ask a manager to approve a big order and wait for the answer or a timeout,
// take the payment, then update the stock. The same "human in the loop with a timeout" shape is Durable Functions'
// human interaction pattern and Temporal's expense sample.

#region sample_order_approval_messages
public record PlaceOrder(Guid OrderId, string Item, int Quantity, decimal TotalCost);

public record ReserveInventory(Guid OrderId, string Item, int Quantity);
public record InventoryChecked(Guid OrderId, bool Success);

public record RequestApproval(Guid OrderId, decimal TotalCost);

// The "external event" / signal: a person answered. Comes in over HTTP (OrderEndpoints.cs). Answers are signals a person
// sends, so they can arrive after the order is closed: cancelled by the customer, timed out, or already answered. A
// TimeoutMessage for a closed saga is dropped quietly; [DiscardIfSagaMissing] gives a signal the same treatment, where it
// says so. Each signal below shows one placement of the policy.
// [DiscardIfSagaMissing] for ManagerDecision is on the saga's Handle method for it
public record ManagerDecision(Guid OrderId, bool Approved, string Manager);

// A manager's note on the order, marked on the message type itself: late notes are dropped wherever they go
[DiscardIfSagaMissing]
public record ManagerComment(Guid OrderId, string Text);

// The customer cancels. The saga has a NotFound for it, which wins over [DiscardIfSagaMissing]
public record CancelOrder(Guid OrderId);

// Nobody answered in time. The delay is part of the message type
public record ApprovalTimedOut(Guid OrderId) : TimeoutMessage(2.Days());

public record ProcessPayment(Guid OrderId, string Item, int Quantity, decimal TotalCost);
public record PaymentProcessed(Guid OrderId);

public record UpdateInventory(Guid OrderId, string Item, int Quantity);
public record InventoryUpdated(Guid OrderId);

public record NotifyCustomer(Guid OrderId, string Text);
#endregion

// Kept after it finishes so GET /orders/{id} can still answer, as a workflow tool can for a closed workflow
#region sample_discard_if_saga_missing
[RetainWhenCompleted(Days = 7)]
public class Order : CompensatingSaga, IRevisioned
{
    public const decimal ApprovalThreshold = 50_000m;

    public Guid Id { get; set; }

    public string Item { get; set; } = "";
    public int Quantity { get; set; }
    public decimal TotalCost { get; set; }

    // Dapr's SetCustomStatus(). Here it is just saga state, readable from GET /orders/{id}
    public string Stage { get; set; } = "Received";
    public bool? Processed { get; set; }
    public List<string> Comments { get; set; } = [];

    public static (Order, NotifyCustomer, ReserveInventory) Start(PlaceOrder command)
        => (new Order
            {
                Id = command.OrderId,
                Item = command.Item,
                Quantity = command.Quantity,
                TotalCost = command.TotalCost
            },
            new NotifyCustomer(command.OrderId,
                $"Received order {command.OrderId} for {command.Quantity} {command.Item} at {command.TotalCost:C}"),
            new ReserveInventory(command.OrderId, command.Item, command.Quantity));

    public OutgoingMessages Handle(InventoryChecked result)
    {
        if (!result.Success) return finish(false, $"Insufficient inventory for {Item}");

        if (TotalCost <= ApprovalThreshold) return takePayment();

        Stage = "Waiting for approval";
        return [new RequestApproval(Id, TotalCost), new ApprovalTimedOut(Id)];
    }

    // An answer for an order that is already closed is logged and dropped, not an UnknownSagaException
    [DiscardIfSagaMissing]
    public OutgoingMessages Handle(ManagerDecision decision)
    {
        // A second answer, while the payment is under way, changes nothing
        if (Stage != "Waiting for approval") return [];

        return decision.Approved ? takePayment() : finish(false, "Order was rejected by approver");
    }

    public void Handle(ManagerComment comment) => Comments.Add(comment.Text);

    [DiscardIfSagaMissing]
    public OutgoingMessages Handle(CancelOrder cancel) => finish(false, $"Order {Id} was cancelled");

    // NotFound always wins: the customer is told the order had already closed
    public static NotifyCustomer NotFound(CancelOrder cancel)
        => new(cancel.OrderId, $"Order {cancel.OrderId} had already closed");

    public OutgoingMessages Handle(ApprovalTimedOut _)
        => Stage == "Waiting for approval"
            ? finish(false, "Cancelling order because it didn't receive an approval")
            : [];

    public UpdateInventory Handle(PaymentProcessed _)
    {
        Stage = "Updating inventory";
        return new UpdateInventory(Id, Item, Quantity);
    }

    public OutgoingMessages Handle(InventoryUpdated _) => finish(true, $"Order {Id} has completed!");

    // Dapr catches WorkflowTaskFailedException around this step; this is the same thing, after the step's retries
    public OutgoingMessages Compensate(UpdateInventory failed, ExceptionInfo ex)
        => finish(false, $"Order {Id} Failed! Details: {ex.Message}");

    private OutgoingMessages takePayment()
    {
        Stage = "Processing payment";
        return [new ProcessPayment(Id, Item, Quantity, TotalCost)];
    }

    private OutgoingMessages finish(bool processed, string text)
    {
        Processed = processed;
        Stage = processed ? "Completed" : "Failed";
        MarkCompleted();
        return [new NotifyCustomer(Id, text)];
    }
}
#endregion
