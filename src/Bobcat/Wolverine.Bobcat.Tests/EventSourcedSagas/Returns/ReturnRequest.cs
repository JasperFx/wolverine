using Bobcat.Xunit;
using EventSourcedSagas.Fulfillment;
using JasperFx.Events;
using Wolverine;

namespace EventSourcedSagas.Returns;

// GH-5415: the same kind of saga written with one Evolve() method instead of Apply methods. Wolverine's own events --
// SagaCompleted, and the compensation events -- still reach the EventSourcedSaga base type's Apply methods
// (JasperFx/jasperfx#1241: an inherited Apply runs first, then the type's own Evolve if it names that event type).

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
