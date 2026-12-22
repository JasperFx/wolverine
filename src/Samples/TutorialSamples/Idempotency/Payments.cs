using Marten;
using Wolverine;
using Wolverine.Attributes;
using Wolverine.Http;

namespace TutorialSamples.Idempotency;

public class Payment
{
    public Guid Id { get; set; }
    public decimal Amount { get; set; }
}

#region sample_idempotency_transactional_handler
public record RecordPayment(Guid PaymentId, decimal Amount);

public static class RecordPaymentHandler
{
    public static int Calls;

    // This handler uses Marten, so Wolverine's transactional middleware is applied.
    // The idempotency check is part of that same transaction
    public static void Handle(RecordPayment command, IDocumentSession session)
    {
        Calls++;
        session.Store(new Payment { Id = command.PaymentId, Amount = command.Amount });
    }
}
#endregion

#region sample_idempotency_idempotent_attribute
public record SendReceipt(Guid PaymentId, string Email);

public static class SendReceiptHandler
{
    public static int Calls;

    // No database work here at all, so ask for the idempotency check
    [Idempotent]
    public static void Handle(SendReceipt command)
    {
        Calls++;
        // call the email service...
    }
}
#endregion

#region sample_idempotency_deduplicated_endpoint
public record StartPayment(decimal Amount);

public static class StartPaymentEndpoint
{
    // Runs once for each value of the Idempotency-Key request header
    [Deduplicated]
    [WolverinePost("/payments")]
    public static Payment Post(StartPayment command, IDocumentSession session)
    {
        var payment = new Payment { Id = Guid.CreateVersion7(), Amount = command.Amount };
        session.Store(payment);
        return payment;
    }
}
#endregion
