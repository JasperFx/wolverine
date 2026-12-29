using Bobcat;
using Bobcat.Xunit;
using EventSourcedSagas.Fulfillment;
using Wolverine;

namespace EventSourcedSagas.Specs;

// GH-7069. Bobcat 1.6's AnyHistory over the OrderFulfillment saga. Each generated event stands for the message that would
// have recorded it, and the fold hands that message to the saga's own handler and applies what the handler returned, so
// an event only joins a history when the saga itself would have recorded it. Completion is the handler's too: a
// SagaCompleted among its events, or MarkCompleted(). No host: the histories are folded in memory
[BobcatFeature("Any order fulfillment history")]
public class any_order_fulfillment_history
{
    private const string PaymentTimedOut = "Payment timed out";

    [BobcatSpec]
    public void a_paid_fulfillment_is_never_cancelled_by_its_payment_timeout()
        => anyHistory()
            .Always("a paid fulfillment is never cancelled by its payment timeout",
                state => !(state.Saga.IsPaid && state.Saga.CancellationReason == PaymentTimedOut));

    [BobcatSpec]
    public void a_fulfillment_completes_once_it_is_paid_reserved_and_shipped()
        => anyHistory()
            .Always("a fulfillment that is paid, reserved and shipped has completed",
                state => !(state.Saga.IsPaid && state.Saga.AreItemsReserved && state.Saga.IsShipped) || state.Completed);

    private static AnyHistoryOf<FulfillmentState> anyHistory()
        => AnyHistory.StartingWith<OrderFulfillmentStarted>()
            .Including<PaymentConfirmed>()
            .Including<ItemsReserved>()
            .Including<ShipmentConfirmed>()
            .Including<OrderFulfillmentCancelled>()
            .Each<OrderFulfillmentStarted, decimal>(x => x.TotalAmount, random => random.Next(1, 500))
            .Each<OrderFulfillmentCancelled, string>(x => x.Reason,
                random => random.Next(2) == 0 ? PaymentTimedOut : "The customer cancelled")
            .FoldedBy<FulfillmentState>(evolve)
            .Allowing((state, e) => state is null || (!state.Completed && decide(state, e).Any(x => x.GetType() == e.GetType())));

    public sealed record FulfillmentState(OrderFulfillment Saga, bool Completed);

    // What the saga records for the message behind e. A copy for every event, so no history shares an instance with another
    private static List<object> decide(FulfillmentState? state, object e)
    {
        if (e is OrderFulfillmentStarted started)
        {
            var (first, _) = OrderFulfillment.Start(
                new StartOrderFulfillment(started.OrderFulfillmentId, started.CustomerId, started.TotalAmount));
            return [first];
        }

        var saga = copy(state!.Saga);
        return e switch
        {
            // Paid in full, as the customer would pay
            PaymentConfirmed => saga.Handle(new PaymentReceived(saga.Id, saga.TotalAmount), new PaymentLedger()).ToList(),
            ItemsReserved reserved => saga.Handle(new WarehouseReservedItems(reserved.ReservationId)).ToList(),
            ShipmentConfirmed shipped => saga.Handle(new CarrierConfirmedShipment(saga.Id, shipped.TrackingNumber)).ToList(),
            OrderFulfillmentCancelled { Reason: PaymentTimedOut } => saga.Handle(new PaymentTimeout(saga.Id)).ToList(),
            OrderFulfillmentCancelled cancelled => cancelledByTheCustomer(saga, cancelled.Reason),
            _ => []
        };
    }

    // Handle(CancelOrderFulfillment) calls MarkCompleted(), and Wolverine appends the SagaCompleted after its event
    private static List<object> cancelledByTheCustomer(OrderFulfillment saga, string reason)
    {
        object cancelled = saga.Handle(new CancelOrderFulfillment(saga.Id, reason));
        return saga.IsCompleted() ? [cancelled, new SagaCompleted()] : [cancelled];
    }

    private static FulfillmentState evolve(FulfillmentState? state, object e)
    {
        var recorded = decide(state, e);
        var saga = state == null ? new OrderFulfillment() : copy(state.Saga);

        foreach (var @event in recorded)
        {
            switch (@event)
            {
                case OrderFulfillmentStarted started:
                    saga.Apply(started);
                    break;
                case PaymentConfirmed confirmed:
                    saga.Apply(confirmed);
                    break;
                case ItemsReserved reserved:
                    saga.Apply(reserved);
                    break;
                case ShipmentConfirmed shipped:
                    saga.Apply(shipped);
                    break;
                case OrderFulfillmentCancelled cancelled:
                    saga.Apply(cancelled);
                    break;
            }
        }

        return new FulfillmentState(saga, (state?.Completed ?? false) || recorded.OfType<SagaCompleted>().Any());
    }

    private static OrderFulfillment copy(OrderFulfillment saga) => new()
    {
        Id = saga.Id,
        CustomerId = saga.CustomerId,
        TotalAmount = saga.TotalAmount,
        IsPaid = saga.IsPaid,
        AreItemsReserved = saga.AreItemsReserved,
        IsShipped = saga.IsShipped,
        IsRefunded = saga.IsRefunded,
        CancellationReason = saga.CancellationReason
    };
}
