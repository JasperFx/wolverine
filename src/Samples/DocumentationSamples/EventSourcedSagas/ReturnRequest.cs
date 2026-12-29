using Microsoft.AspNetCore.Builder;
using Microsoft.AspNetCore.Http;
using Microsoft.AspNetCore.Routing;
using Microsoft.Extensions.Configuration;
using Microsoft.Extensions.DependencyInjection;
using Microsoft.Extensions.Hosting;
using Microsoft.Extensions.Logging;
using EventSourcedSagas.Fulfillment;
using JasperFx.Events;
using Wolverine;
using Wolverine.Http;

namespace EventSourcedSagas.Returns;

// The same kind of saga written with one Evolve() method instead of Apply methods. Wolverine's own events --
// SagaCompleted, and the compensation events -- still reach the EventSourcedSaga base type's Apply methods: an inherited
// Apply runs first, then the type's own Evolve if it names that event type.

public record RequestReturn(Guid ReturnRequestId, Guid OrderFulfillmentId, decimal Amount);

public record ReceiveReturnedItems(Guid ReturnRequestId);

public record RefundReturn(Guid ReturnRequestId);

public record ReturnRequested(Guid OrderFulfillmentId, decimal Amount);

public record ReturnedItemsReceived;

public record ReturnRefunded(decimal Amount);

public record ReturnRefundAbandoned(string Reason);

// Retrying cannot make the items arrive: refused at once
[Wolverine.ErrorHandling.TerminalFailure]
public class ReturnedItemsNotReceivedException(Guid returnRequestId)
    : Exception($"Return request {returnRequestId} cannot be refunded before its items have arrived");

#region sample_event_sourced_saga_with_evolve
public class ReturnRequest : EventSourcedSaga
{
    public Guid Id { get; set; }
    public Guid OrderFulfillmentId { get; set; }
    public decimal Amount { get; set; }
    public bool ItemsReceived { get; set; }
    public bool IsRefunded { get; set; }
    public string? AbandonedBecause { get; set; }

    public static ReturnRequested Start(RequestReturn request) => new(request.OrderFulfillmentId, request.Amount);

    public ReturnedItemsReceived Handle(ReceiveReturnedItems received) => new();

    // Refunding the return ends it. A refund is refused until the items have arrived
    public IEnumerable<object> Handle(RefundReturn refund, PaymentLedger ledger)
    {
        if (!ItemsReceived) throw new ReturnedItemsNotReceivedException(Id);

        ledger.Record(Id, Amount);
        return [new ReturnRefunded(Amount), new SagaCompleted()];
    }

    public ReturnRefundAbandoned Compensate(RefundReturn failed, LedgerUnavailableException ex)
        => new("The payment ledger was unavailable");

    public void Evolve(IEvent e)
    {
        switch (e.Data)
        {
            case ReturnRequested requested:
                Id = e.StreamId;
                OrderFulfillmentId = requested.OrderFulfillmentId;
                Amount = requested.Amount;
                break;
            case ReturnedItemsReceived:
                ItemsReceived = true;
                break;
            case ReturnRefunded:
                IsRefunded = true;
                break;
            case ReturnRefundAbandoned abandoned:
                AbandonedBecause = abandoned.Reason;
                break;
        }
    }
}
#endregion

public static class ReturnEndpoints
{
    [WolverinePost("/returns")]
    public static (AcceptResponse, RequestReturn) Request(RequestReturn command)
        => (new AcceptResponse($"/returns/{command.ReturnRequestId}"), command);

    [WolverinePost("/returns/{id}/received")]
    public static (AcceptResponse, ReceiveReturnedItems) Received(Guid id)
        => (new AcceptResponse($"/returns/{id}"), new ReceiveReturnedItems(id));

    [WolverinePost("/returns/{id}/refund")]
    public static (AcceptResponse, RefundReturn) Refund(Guid id)
        => (new AcceptResponse($"/returns/{id}"), new RefundReturn(id));
}
