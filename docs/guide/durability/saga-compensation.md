# Compensation in Practice <Badge type="tip" text="7.0" />

<!-- Jeremy to review -->
The [saga guide](/guide/durability/sagas#compensating-failed-steps) is the reference for `Compensate` methods, the
compensation status and log, and the undo stack. This page is the practical side of it: the handful of things that
surprised us, or that we had to think about, when we rebuilt the money transfer, trip booking, order approval and
subscription samples from Temporal, Restate and Dapr Workflow as compensating sagas. The code is in the
[SagasVsDurableWorkflows](https://github.com/JasperFx/CritterStackSamples/tree/main/SagasVsDurableWorkflows) sample.

[Saga Compensation in Wolverine 7](https://jasperfx.net/news/saga-compensation-in-wolverine-7) introduces the feature with a rebuilt sample.

## Your own handler, or a step you sent?

<!-- Jeremy to review -->
A saga's steps fail in two different places, and the `Compensate` method's second parameter is how you say which one
you mean:

* **The saga's own handler failed**, in this service. The exception is still there, so a `Compensate(PaymentReceived
  failed, LedgerUnavailableException ex)` gets the live exception object.
* **A message the saga sent failed somewhere else**, maybe in another service. Only a description of the exception
  comes back, inside the step's `Fault<T>`, so you match it by exception type with `RemoteFailure<TException>`, or take
  any failure at all with `ExceptionInfo`. `RemoteFailure<T>` matches through the exception's type hierarchy, so
  `RemoteFailure<BookingRefusedException>` catches a `NoRoomsException` that derives from it.

`RemoteFailure<T>` and `ExceptionInfo` work for both kinds, which is why most `Compensate` methods in the samples use
them. Reach for a concrete exception parameter only when you need the exception object itself.

## A Compensate for a family of steps

<!-- Jeremy to review -->
The money transfer has three steps that can fail at the bank, a withdrawal, a deposit and a ledger entry, plus a fraud
screening step that only large transfers take. All of them get the same answer: undo whatever already happened, newest
first. Rather than three or four copies of the same `Compensate` method, the steps share an interface, and one
`Compensate` covers all of them:

<!-- snippet: sample_compensate_a_family_of_steps -->
<a id='snippet-sample_compensate_a_family_of_steps'></a>
```cs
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
```
<sup><a href='https://github.com/JasperFx/wolverine/blob/main/src/Samples/DocumentationSamples/SagaWorkflows/Transfer.cs#L20-L75' title='Snippet source file'>snippet source</a> | <a href='#snippet-sample_compensate_a_family_of_steps' title='Start of snippet'>anchor</a></sup>
<!-- endSnippet -->

There's one thing to understand about how that works for a step the saga *sends*. A failure in another service comes
back as `Fault<Withdraw>`, `Fault<Deposit>` and so on, and `Fault<T>` isn't covariant: a `Fault<Withdraw>` is not a
`Fault<ITransferStep>`. So Wolverine looks at what the saga's methods say they return, finds every concrete message type
that implements `ITransferStep`, and files the interface's `Compensate` under the fault of each of them. Then it asks
for those faults whenever the saga sends one of those messages.

That only works for the messages Wolverine can *see* the saga sending:

* `Handle(MoneyWithdrawn)` returns `object`, because it sends either a `Deposit` or a `ScreenTransfer`. Wolverine can't
  tell from `object` that a `ScreenTransfer` is ever sent, so the `[Compensates(typeof(ScreenTransfer))]` attribute
  names it.
* A message sent through an injected `IMessageBus` is invisible in the same way, and needs the same attribute.
* If in doubt, name the concrete message type: `Compensate(Deposit failed, ...)` always works, and an exact message
  type beats an interface when both match, as the transfer's refused deposit shows.

[Drawing the saga's flow](/guide/durability/sagas#drawing-a-sagas-flow) with `dotnet run -- saga-flow` shows which
steps each `Compensate` covers, which is the quickest way to check that a step you send isn't left out.

## Not every failure is compensated

<!-- Jeremy to review -->
Compensation is for a step that failed *for good*. That's a decision for your error policies, not for the saga:

* An exception type marked `[TerminalFailure]` (like `InsufficientFundsException` or `BookingRefusedException` in the
  samples) skips the retries, so the saga compensates at once. Retrying a refusal won't change anyone's mind.
* Anything else goes through the endpoint's retries first. Only when those are used up is the step dead lettered and
  compensated.
* A failure that no `Compensate` method matches is retried and dead lettered as usual, and the saga just waits. In the
  trip sample, an airline outage matches nothing, so the booking sits in the dead letter queue and the trip waits until
  an operator replays it. That's deliberate: parking a transient failure where someone can see it is better than
  unwinding a trip because a provider was down for a minute.

A compensation is a handler of its own, with its own retries, and it's never compensated itself. Make undo messages
idempotent: an unwind can run an undo message whose step may or may not have happened on the other side.

Compensation runs when a message is processed from a queue. A failure in `InvokeAsync()` is thrown to the caller and is
not compensated.

## Signals that arrive late

<!-- Jeremy to review -->
A workflow that waits for people gets messages after it has already finished. A manager approves an order that timed
out an hour ago. A customer cancels an order that was already shipped. By default, a message for a saga that no longer
exists fails with an `UnknownSagaException`, because for a message the saga started itself, that's usually a bug.
For a signal from a person or another system, it's normal, so say what should happen:

<!-- snippet: sample_discard_if_saga_missing -->
<a id='snippet-sample_discard_if_saga_missing'></a>
```cs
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
```
<sup><a href='https://github.com/JasperFx/wolverine/blob/main/src/Samples/DocumentationSamples/SagaWorkflows/OrderApproval.cs#L51-L140' title='Snippet source file'>snippet source</a> | <a href='#snippet-sample_discard_if_saga_missing' title='Start of snippet'>anchor</a></sup>
<!-- endSnippet -->

The order approval shows all three options:

* `[DiscardIfSagaMissing]` on the `Handle(ManagerDecision)` method drops a late answer, logged at `Information`.
* `[DiscardIfSagaMissing]` on the `ManagerComment` message type drops a late comment wherever it goes.
* A static `NotFound(CancelOrder)` method always wins, and here tells the customer the order had already closed.

`[SagaMissing(SagaMissingBehavior.Discard)]` on the saga class covers every message the saga handles, which is what the
subscription sample uses. A `TimeoutMessage` for a missing saga is always dropped quietly, with no attribute needed.
See [Dropping Late Messages](/guide/durability/sagas#dropping-late-messages) for the precedence rules.

Faults arrive late too. If the step that failed was sent by the method that completed the saga, its `Fault<T>` finds no
saga. Nothing is compensated then; a `NotFound(Fault<T>)` method handles it if there is one, and otherwise the fault is
dead lettered with the `compensation-saga-missing` tag, so there's a record that a step failed after the saga was done.

## "What happened to order 123?"

<!-- Jeremy to review -->
A saga that completes is deleted by default, and with it the answer to "what happened?". For a compensating saga, keep
it for a while with `[RetainWhenCompleted]`:

* Its `Status` says whether it ended `Compensated` or `CompensationFailed`
* Its `CompensationLog` has an entry per compensation: the failed step, the exception type that was actually thrown,
  the outcome, when it happened, the failed message's envelope id, and the undo messages it sent
* The failed step's dead letter is tagged `compensated` or `compensation-failed`, and `DeadLetterEnvelopeQuery.Tag`
  finds it

The order approval keeps its orders for seven days, so `GET /orders/{id}` still answers after the order is closed; the
subscription keeps its subscriptions for thirty. See
[Keeping Completed Sagas](/guide/durability/sagas#keeping-completed-sagas). To see *how* a saga got where it ended up,
record its [message history](/guide/durability/sagas#recording-a-saga-s-message-history) too, or make it an
[event-sourced saga](/guide/durability/event-sourced-sagas), whose stream is the history.

## A checklist

<!-- Jeremy to review -->
* Derive from `CompensatingSaga` if you want the status, the log or the undo stack, and implement `IRevisioned` on
  Marten, Polecat or Fisher so a concurrency conflict while compensating is caught
* Use `RemoteFailure<T>` or `ExceptionInfo` for steps the saga sends
* Name a step no method signature shows with `[Compensates(typeof(...))]`, and check the result with `saga-flow`
* Mark refusals `[TerminalFailure]`; leave outages to the retries
* Push an undo before its step, and keep undo messages idempotent
* Decide what a late signal does: `NotFound`, `[DiscardIfSagaMissing]` or `[SagaMissing]`
* Keep finished sagas with `[RetainWhenCompleted]` if anyone will ask what happened
