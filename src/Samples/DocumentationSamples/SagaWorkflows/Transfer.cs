using Microsoft.AspNetCore.Builder;
using Microsoft.AspNetCore.Http;
using Microsoft.AspNetCore.Routing;
using Microsoft.Extensions.Configuration;
using Microsoft.Extensions.DependencyInjection;
using Microsoft.Extensions.Hosting;
using Microsoft.Extensions.Logging;
using JasperFx;
using SagaWorkflows.MoneyTransfer.Fraud;
using Wolverine;

namespace SagaWorkflows.MoneyTransfer;

// The money transfer as a document saga. Each step's reply moves the transfer on, and one Compensate method answers the
// failure of any step, because every step implements ITransferStep. Fault<T> is not covariant, so Wolverine files that
// method under the fault of every concrete ITransferStep it knows the saga sends -- Withdraw, Deposit, RecordTransfer --
// and asks for those faults when the saga sends them.
// What to undo is the saga's undo stack. Each step pushes its undo once its reply says it happened, and a failure unwinds
// the stack newest first: no Withdrawn / Deposited flags, no hand-written undo() method.
#region sample_compensate_a_family_of_steps
public class Transfer : CompensatingSaga, IRevisioned
{
    // A transfer this large is screened for fraud before the money is deposited
    public const decimal ScreeningThreshold = 10_000m;

    public Guid Id { get; set; }
    public string FromAccount { get; set; } = "";
    public string ToAccount { get; set; } = "";
    public decimal Amount { get; set; }

    public static (Transfer, Withdraw) Start(TransferMoney command)
        => (new Transfer
            {
                Id = command.TransferId,
                FromAccount = command.FromAccount,
                ToAccount = command.ToAccount,
                Amount = command.Amount
            },
            new Withdraw(command.TransferId, command.FromAccount, command.Amount));

    // A Deposit, or a ScreenTransfer first for a large transfer. The signature says object, so it doesn't tell Wolverine
    // that this saga sends a ScreenTransfer
    public object Handle(MoneyWithdrawn withdrawn)
    {
        PushUndo(new RefundWithdrawal(Id, FromAccount, Amount), "withdrawal");
        return Amount < ScreeningThreshold ? deposit() : new ScreenTransfer(Id, FromAccount, Amount);
    }

    public Deposit Handle(TransferScreened screened) => deposit();

    public RecordTransfer Handle(MoneyDeposited deposited)
    {
        PushUndo(new ReverseDeposit(Id, ToAccount, Amount), "deposit");
        return new RecordTransfer(Id, FromAccount, ToAccount, Amount);
    }

    public TransferCompleted Handle(TransferRecorded recorded)
    {
        MarkCompleted();
        return new TransferCompleted(Id);
    }

    // Any step that failed for good (after its retries, or at once for a [TerminalFailure]): undo what already
    // happened, newest first. [Compensates] adds the step no signature shows this saga sending
    [Compensates(typeof(ScreenTransfer))]
    public OutgoingMessages Compensate(ITransferStep failed, ExceptionInfo ex)
        => [..UndoMessages(), new TransferFailed(Id, ex.Message)];

    // An exact type beats an interface: a refused deposit gets its own explanation
    public OutgoingMessages Compensate(Deposit failed, ExceptionInfo ex)
        => [..UndoMessages(), new TransferFailed(Id, $"The deposit to {failed.Account} was refused: {ex.Message}")];

    private Deposit deposit() => new(Id, ToAccount, Amount);
}
#endregion
