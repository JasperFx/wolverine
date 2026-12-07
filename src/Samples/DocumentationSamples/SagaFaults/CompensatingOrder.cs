using Microsoft.AspNetCore.Builder;
using Microsoft.AspNetCore.Http;
using Microsoft.AspNetCore.Routing;
using Microsoft.Extensions.Configuration;
using Microsoft.Extensions.DependencyInjection;
using Microsoft.Extensions.Hosting;
using Microsoft.Extensions.Logging;
using JasperFx;
using SagaFaults.Inventory;
using Wolverine;

namespace SagaFaults.Orders.Compensation;

// The Order saga the orders service runs by default: it compensates a failed step instead of handling its Fault<T> by
// hand. Compensate methods are selected by the failed message and the exception type, most specific exception first.
// Declaring a Compensate for ReserveInventory is what asks for the fault of every ReserveInventory this saga sends (the
// wolverine.fault.reply-to header), as Handle(Fault<ReserveInventory>) does in the fault-handling version.
// Each Compensate runs as a handler chain of its own, so error policies -- attributes on the method, or global ones --
// apply to it as to any handler. There is no separate retry setting for compensation.
// Any Saga may declare Compensate methods. The CompensatingSaga base type adds the saga's compensation status and log.
// IRevisioned has Marten check the saga's version when it saves it, so another message saving the Order while it is
// compensated is a concurrency conflict, retried like any other failure of the compensation.
#region sample_saga_that_compensates
public class Order : CompensatingSaga, IRevisioned
{
    public Guid Id { get; set; }
    public string Sku { get; set; } = "";
    public int Quantity { get; set; }
    public decimal Amount { get; set; }

    public bool InventoryReserved { get; set; }
    public bool Paid { get; set; }
    public bool Refunded { get; set; }

    public static (Order, ReserveInventory) Start(PlaceOrder command)
        => (new Order { Id = command.OrderId, Sku = command.Sku, Quantity = command.Quantity, Amount = command.Amount },
            new ReserveInventory(command.Sku, command.Quantity));

    public void Handle(InventoryReserved reserved) => InventoryReserved = true;

    // The saga's own handler. It fails when the ledger is down (retried, then compensated) or when the amount is wrong
    // (a terminal failure: compensated at once)
    public void Handle(PaymentReceived payment, Ledger ledger)
    {
        if (payment.Amount != Amount) throw new PaymentAmountMismatchException(Amount, payment.Amount);

        ledger.Record(Id, payment.Amount);
        Paid = true;
    }

    // ReserveInventory failed in the inventory service with OutOfStockException, or a subclass, after that service's
    // retries. Only an ExceptionInfo crosses the wire, so a failure in another service is a RemoteFailure<TException>,
    // matched through the exception's type hierarchy
    public object[] Compensate(ReserveInventory failed, RemoteFailure<OutOfStockException> failure)
        => [new CancelOrder(Id), new NotifyCustomer(Id, $"{failed.Sku} is out of stock")];

    // Any other failure of that step, local or remote
    public RefundPayment Compensate(ReserveInventory failed, ExceptionInfo ex) => new(Id, Amount);

    // The saga's own handler failed, in this service: the live exception
    public RefundPayment Compensate(PaymentReceived failed, PaymentAmountMismatchException ex)
        => Refunded ? throw new RefundAlreadyIssuedException(Id) : new RefundPayment(Id, failed.Amount);

    public RefundPayment Compensate(PaymentReceived failed, LedgerUnavailableException ex) => new(Id, failed.Amount);

    // The saga is gone (completed or deleted) when a fault of its ReserveInventory arrives
    public static OrderAlreadyClosed NotFound(Fault<ReserveInventory> fault) => new(fault.Message.Sku);
}
#endregion
