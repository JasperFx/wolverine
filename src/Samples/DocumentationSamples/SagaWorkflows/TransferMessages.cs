using Microsoft.AspNetCore.Builder;
using Microsoft.AspNetCore.Http;
using Microsoft.AspNetCore.Routing;
using Microsoft.Extensions.Configuration;
using Microsoft.Extensions.DependencyInjection;
using Microsoft.Extensions.Hosting;
using Microsoft.Extensions.Logging;
using Wolverine.Persistence.Sagas;

namespace SagaWorkflows.MoneyTransfer;

// Rebuilt from Temporal's .NET "Saga" sample (samples-dotnet/src/Saga): withdraw from one account, deposit to
// another, then record the transfer in the ledger. When a step fails for good, undo what already happened, newest first.
// Every message carries the transfer id as its saga identity, so the same messages serve the document saga (Transfer)
// and the event-sourced one (EventSourcedTransfer).

#region sample_money_transfer_messages
public record TransferMoney([property: SagaIdentity] Guid TransferId, string FromAccount, string ToAccount, decimal Amount);

/// <summary>A step of a transfer: something the bank is asked to do, which may fail there</summary>
public interface ITransferStep
{
    Guid TransferId { get; }
}

// The steps. Temporal calls these activities; here they are messages to ordinary handlers (Bank.cs), which could just
// as well live in another service
public record Withdraw([property: SagaIdentity] Guid TransferId, string Account, decimal Amount) : ITransferStep;

public record Deposit([property: SagaIdentity] Guid TransferId, string Account, decimal Amount) : ITransferStep;

public record RecordTransfer([property: SagaIdentity] Guid TransferId, string FromAccount, string ToAccount, decimal Amount)
    : ITransferStep;

// The bank's replies
public record MoneyWithdrawn([property: SagaIdentity] Guid TransferId);

public record MoneyDeposited([property: SagaIdentity] Guid TransferId);

public record TransferRecorded([property: SagaIdentity] Guid TransferId);

// The undo steps
public record RefundWithdrawal([property: SagaIdentity] Guid TransferId, string Account, decimal Amount);

public record ReverseDeposit([property: SagaIdentity] Guid TransferId, string Account, decimal Amount);

// How it ended
public record TransferCompleted([property: SagaIdentity] Guid TransferId);

public record TransferFailed([property: SagaIdentity] Guid TransferId, string Reason);
#endregion
