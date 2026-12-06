using Microsoft.AspNetCore.Builder;
using Microsoft.AspNetCore.Http;
using Microsoft.AspNetCore.Routing;
using Microsoft.Extensions.Configuration;
using Microsoft.Extensions.DependencyInjection;
using Microsoft.Extensions.Hosting;
using Microsoft.Extensions.Logging;
using JasperFx.Core;
using Wolverine;
using Wolverine.ErrorHandling;

namespace EventSourcedSagas.Fulfillment;

// The OrderFulfillment process of Wolverine's "Process Manager via Handlers" docs page, as an event-sourced saga

// ---- messages the saga receives ----------------------------------------------------------------------------------------

public record StartOrderFulfillment(Guid OrderFulfillmentId, Guid CustomerId, decimal TotalAmount);

// The storefront's own announcement of the same order. It may arrive before or after StartOrderFulfillment
public record OrderPlaced(Guid OrderFulfillmentId, Guid CustomerId, decimal TotalAmount);

public record PaymentReceived(Guid OrderFulfillmentId, decimal Amount);

// The warehouse's reply carries no saga id member: it is tied to the OrderFulfillment by the saga-id header
public record WarehouseReservedItems(Guid ReservationId);

public record CarrierConfirmedShipment(Guid OrderFulfillmentId, string TrackingNumber);

public record CancelOrderFulfillment(Guid OrderFulfillmentId, string Reason);

public record PaymentTimeout(Guid OrderFulfillmentId) : TimeoutMessage(15.Minutes());

// ---- the saga's events, appended to its own stream ----------------------------------------------------------------------

public record OrderFulfillmentStarted(Guid OrderFulfillmentId, Guid CustomerId, decimal TotalAmount);

public record PaymentConfirmed(decimal Amount);

public record ItemsReserved(Guid ReservationId);

public record ShipmentConfirmed(string TrackingNumber);

public record RefundIssued(decimal Amount);

// Cancelling ends the fulfillment, but completion itself is Wolverine's SagaCompleted event
public record OrderFulfillmentCancelled(string Reason);

// ---- messages the saga sends ------------------------------------------------------------------------------------------

public record RefundPayment(Guid OrderFulfillmentId, decimal Amount);

public record ShipmentForClosedOrder(Guid OrderFulfillmentId, string TrackingNumber);

// ---- the payment ledger, and how a payment fails ------------------------------------------------------------------------

/// <summary>A stand-in for the payment ledger. A payment it cannot record is retried, and then compensated</summary>
public class PaymentLedger
{
    public bool Available { get; set; } = true;

    public void Record(Guid id, decimal amount)
    {
        if (!Available) throw new LedgerUnavailableException();
    }
}

public class LedgerUnavailableException() : Exception("The payment ledger is unavailable");

// Retrying cannot make a wrong amount right: compensated at once
[TerminalFailure]
public class PaymentAmountMismatchException(decimal expected, decimal received)
    : Exception($"Expected a payment of {expected}, but received {received}");

public class RefundAlreadyIssuedException(Guid orderFulfillmentId)
    : Exception($"Order fulfillment {orderFulfillmentId} has already been refunded");

// Where the messages the saga sends end up. In a real system, the payment provider and the carrier
public static class PaymentsHandler
{
    public static void Handle(RefundPayment refund, ILogger<PaymentLedger> logger)
        => logger.LogInformation("Refunding {Amount} for order fulfillment {Id}", refund.Amount, refund.OrderFulfillmentId);

    public static void Handle(ShipmentForClosedOrder shipment, ILogger<PaymentLedger> logger)
        => logger.LogInformation("Shipment {TrackingNumber} arrived for closed order fulfillment {Id}",
            shipment.TrackingNumber, shipment.OrderFulfillmentId);
}
