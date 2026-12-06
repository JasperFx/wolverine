using Microsoft.AspNetCore.Builder;
using Microsoft.AspNetCore.Http;
using Microsoft.AspNetCore.Routing;
using Microsoft.Extensions.Configuration;
using Microsoft.Extensions.DependencyInjection;
using Microsoft.Extensions.Hosting;
using Microsoft.Extensions.Logging;
using SagaFaults.Inventory;
using Wolverine;
using Wolverine.ErrorHandling;

namespace SagaFaults.Orders;

// The orders service's messages, shared by both versions of its Order saga

public record PlaceOrder(Guid OrderId, string Sku, int Quantity, decimal Amount);

// ---- payment by card, handled in the orders service itself -------------------------------------------------------------

// Neither carries a saga id member: like ReserveInventory, they are tied to the Order saga by the saga-id header
public record ChargeCard(decimal Amount);

public record CardCharged(decimal Amount);

public class CardDeclinedException(decimal amount) : Exception($"The card was declined for {amount}");

public static class CardPaymentsHandler
{
    public const decimal Limit = 1000m;

    public static CardCharged Handle(ChargeCard command)
        => command.Amount > Limit ? throw new CardDeclinedException(command.Amount) : new CardCharged(command.Amount);
}

// What a Fault<ReserveInventory> that belongs to no Order turns into (IdNotProvided)
public record UnmatchedInventoryFailure(string Sku);

// What a CardCharged that belongs to no Order turns into (IdNotProvided for any message type)
public record UnmatchedPayment(decimal Amount);

// A stock check the orders service makes outside any saga, asking for its fault explicitly with
// DeliveryOptions.ReturnFaultToSender() or FaultTo(address)
public static class StockChecksHandler
{
    public static void Handle(StockChecked checkedStock, ILogger<PlaceOrder> logger)
        => logger.LogInformation("{Sku} has {Available} in stock", checkedStock.Sku, checkedStock.Available);

    public static void Handle(Fault<CheckStock> fault, ILogger<PlaceOrder> logger)
        => logger.LogWarning("Checking the stock of {Sku} failed: {Message}", fault.Message.Sku, fault.Exception.Message);
}

// ---- compensation -----------------------------------------------------------------------------------------------------

public record PaymentReceived(Guid OrderId, decimal Amount);

public record RefundPayment(Guid OrderId, decimal Amount);

public record CancelOrder(Guid OrderId);

public record NotifyCustomer(Guid OrderId, string Message);

public record OrderAlreadyClosed(string Sku);

/// <summary>A stand-in for the order's ledger. A payment the ledger cannot record is retried, and then compensated</summary>
public class Ledger
{
    public bool Available { get; set; } = true;

    public void Record(Guid orderId, decimal amount)
    {
        if (!Available) throw new LedgerUnavailableException();
    }
}

public class LedgerUnavailableException() : Exception("The ledger is unavailable");

// Retrying cannot make a wrong amount right: a terminal failure, compensated at once
[TerminalFailure]
public class PaymentAmountMismatchException(decimal expected, decimal received)
    : Exception($"Expected a payment of {expected}, but received {received}");

public class RefundAlreadyIssuedException(Guid orderId) : Exception($"Order {orderId} has already been refunded");

// Where the messages compensation sends end up. In a real system, the payment provider and the customer's inbox
public static class StorefrontHandler
{
    public static void Handle(UnmatchedInventoryFailure failure, ILogger<PlaceOrder> logger)
        => logger.LogWarning("A reservation of {Sku} failed, and no order sent it", failure.Sku);

    public static void Handle(UnmatchedPayment payment, ILogger<PlaceOrder> logger)
        => logger.LogWarning("A card payment of {Amount} belongs to no order", payment.Amount);

    public static void Handle(RefundPayment refund, ILogger<PlaceOrder> logger)
        => logger.LogInformation("Refunding {Amount} for order {OrderId}", refund.Amount, refund.OrderId);

    public static void Handle(CancelOrder cancel, ILogger<PlaceOrder> logger)
        => logger.LogInformation("Cancelling order {OrderId}", cancel.OrderId);

    public static void Handle(NotifyCustomer notify, ILogger<PlaceOrder> logger)
        => logger.LogInformation("Telling the customer of order {OrderId}: {Message}", notify.OrderId, notify.Message);

    public static void Handle(OrderAlreadyClosed closed, ILogger<PlaceOrder> logger)
        => logger.LogInformation("A reservation of {Sku} failed for an order that has already closed", closed.Sku);
}
