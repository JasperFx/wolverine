# Building Sagas: A Tutorial <Badge type="tip" text="7.0" />

This tutorial builds up Wolverine sagas one workflow at a time, from a simple "wait for a person" approval to
compensation, months-long loops and fan-out. Every workflow in it is one of the samples that Temporal,
Restate, Dapr Workflow and Durable Functions publish for their own tools, rebuilt as an ordinary Wolverine saga. If you
know one of those tools, [Sagas for Temporal and Durable Functions Users](/guide/durability/sagas-for-workflow-users)
maps their vocabulary onto Wolverine's.

The complete code, with its tests, is the
[SagasVsDurableWorkflows](https://github.com/JasperFx/CritterStackSamples/tree/main/SagasVsDurableWorkflows) sample in
the CritterStackSamples repository. It needs only PostgreSQL:

```bash
docker compose up -d
cd SagasVsDurableWorkflows/SagaWorkflows
dotnet run
```

The [Sagas](/guide/durability/sagas) guide is the reference for everything used here.

## The setup

Every saga in the sample is stored by Marten, which is also Wolverine's transactional inbox and outbox. Here's the
whole of the infrastructure:

<!-- snippet: sample_saga_workflows_bootstrapping -->
<a id='snippet-sample_saga_workflows_bootstrapping'></a>
```cs
var builder = WebApplication.CreateBuilder(args);

// Every saga in this sample is a Marten document, or a Marten event stream
var connectionString = builder.Configuration.GetConnectionString("postgres")
                       ?? throw new InvalidOperationException("No ConnectionStrings:postgres configured");

builder.Services.AddMarten(opts =>
    {
        opts.Connection(connectionString);
        opts.DatabaseSchemaName = "saga_workflows";
    })
    // Marten stores the sagas, and is the transactional inbox and outbox
    .IntegrateWithWolverine()
    .ApplyAllDatabaseChangesOnStartup();

builder.Host.UseWolverine(opts =>
{
    // Load and save each saga in the same transaction as the messages it sends
    opts.Policies.AutoApplyTransactions();

    // Every local queue is backed by the durable inbox, so a message, a reply or a scheduled
    // timeout survives a crash just like a workflow tool's history does
    opts.Policies.UseDurableLocalQueues();

    // A saga that lost the optimistic concurrency check on IRevisioned simply runs the message
    // again against the fresh saga
    opts.OnException<ConcurrencyException>()
        .RetryWithCooldown(50.Milliseconds(), 100.Milliseconds(), 250.Milliseconds(), 500.Milliseconds());

    // Fan-in. Many replies for one saga at once would mostly lose that concurrency check, over and over.
    // Instead, send the replies through partitioned local queues grouped by saga id: the replies for one saga
    // are handled one at a time, and different sagas still run in parallel
    opts.MessagePartitioning
        .UseInferredMessageGrouping()
        .PublishToPartitionedLocalMessaging("fan-in", 4, topology =>
        {
            topology.Message<FanOutFanIn.FileBackedUp>();
            topology.Message<AgentLoop.ToolFinished>();
            topology.ConfigureQueues(queue => queue.UseDurableInbox());
        });

    // Anything else: try three times in all, then dead letter. A dead lettered step sends its
    // Fault<T> back to a saga that declared a Compensate or Handle(Fault<T>) for it
    opts.OnException<Exception>().RetryTimes(2);
});

builder.Services.AddWolverineHttp();
builder.Services.AddFakeExternalSystems();

var app = builder.Build();
app.MapWolverineEndpoints();

return await app.RunJasperFxCommands(args);
```
<sup><a href='https://github.com/JasperFx/wolverine/blob/main/src/Samples/DocumentationSamples/SagaWorkflows/SagaWorkflowsHost.cs#L22-L82' title='Snippet source file'>snippet source</a> | <a href='#snippet-sample_saga_workflows_bootstrapping' title='Start of snippet'>anchor</a></sup>
<!-- endSnippet -->

A few things in there matter for every saga:

* `IntegrateWithWolverine()` makes Marten the saga storage *and* the outbox, so a saga's new state and the messages it
  sends are committed in the same transaction. A saga can never move on without its messages going out, or send
  messages for a step it didn't save.
* `UseDurableLocalQueues()` backs every local queue with the durable inbox, so a step, a reply or a scheduled timeout
  survives a crash. This is what a workflow tool's history gives you. That costs a database write per message, and
  it's the right trade for a workflow that must not lose a step.
* The error policies decide what a failure *is*. A `ConcurrencyException` is retried quickly. Anything else is tried
  three times and then dead lettered, and that dead letter is what tells a saga a step failed for good.
* The partitioned queues are for fan-in, which we'll get to.

The activities, the bank and the airline and so on, are ordinary Wolverine handlers over in-memory fakes, next to each
saga. In a real system they'd often be in another service. Nothing in the sagas would change.

## 1. Waiting for a person: order approval

We'll start with Dapr's order processing workflow, because it's the case sagas were made for. Reserve stock, ask a
manager to approve a big order and wait for the answer or a timeout, take the payment, then update the stock. Here are
the messages:

<!-- snippet: sample_order_approval_messages -->
<a id='snippet-sample_order_approval_messages'></a>
```cs
public record PlaceOrder(Guid OrderId, string Item, int Quantity, decimal TotalCost);

public record ReserveInventory(Guid OrderId, string Item, int Quantity);
public record InventoryChecked(Guid OrderId, bool Success);

public record RequestApproval(Guid OrderId, decimal TotalCost);

// A person answered. Comes in over HTTP
public record ManagerDecision(Guid OrderId, bool Approved, string Manager);

// A manager's note on the order, marked on the message type itself: late notes are dropped wherever they go
[DiscardIfSagaMissing]
public record ManagerComment(Guid OrderId, string Text);

// The customer cancels. The saga has a NotFound for it, which wins over [DiscardIfSagaMissing]
public record CancelOrder(Guid OrderId);

// Nobody answered in time. The delay is part of the message type
public record ApprovalTimedOut(Guid OrderId) : TimeoutMessage(2.Days());

public record ProcessPayment(Guid OrderId, string Item, int Quantity, decimal TotalCost);
public record PaymentProcessed(Guid OrderId);

public record UpdateInventory(Guid OrderId, string Item, int Quantity);
public record InventoryUpdated(Guid OrderId);

public record NotifyCustomer(Guid OrderId, string Text);
```
<sup><a href='https://github.com/JasperFx/wolverine/blob/main/src/Samples/DocumentationSamples/SagaWorkflows/OrderApproval.cs#L20-L48' title='Snippet source file'>snippet source</a> | <a href='#snippet-sample_order_approval_messages' title='Start of snippet'>anchor</a></sup>
<!-- endSnippet -->

And the saga:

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

Walking through it:

* **Starting.** `Start(PlaceOrder)` is a static method that creates the saga and returns the first messages to send, in
  a tuple. `PlaceOrder.OrderId` matches the saga's `Id` by convention, and so does every other message's `OrderId`.
* **Steps.** Each activity's reply comes back to a `Handle` method, which changes the saga and returns what to send
  next. Returning an `OutgoingMessages` lets a method send nothing, one message, or several.
* **Waiting.** There's no code for waiting. After `RequestApproval` goes out, the saga simply has no message to handle
  until a `ManagerDecision` or an `ApprovalTimedOut` arrives.
* **The timeout.** `ApprovalTimedOut` derives from `TimeoutMessage(2.Days())`, so returning one schedules it two days
  out in the durable scheduled store. Whichever of the answer and the timeout comes first wins, and `Stage` tells the
  other one there's nothing left to do.
* **Status.** Dapr's `SetCustomStatus()` is just the `Stage` property. The saga is a document, so anything can read it.
* **Finishing.** `MarkCompleted()` ends the saga. `[RetainWhenCompleted(Days = 7)]` keeps it around for a week so you
  can still ask what happened to an order.
* **Late signals.** A manager can answer after the order already timed out. `[DiscardIfSagaMissing]` drops that answer
  quietly instead of failing with an `UnknownSagaException`, and the static `NotFound(CancelOrder)` tells a customer who
  cancels too late that the order had already closed.

The signals and the status query come in over HTTP with [Wolverine.HTTP](/guide/http/):

<!-- snippet: sample_order_approval_endpoints -->
<a id='snippet-sample_order_approval_endpoints'></a>
```cs
public static class OrderEndpoints
{
    // Start the workflow. The PlaceOrder goes out through the outbox when the request commits
    [WolverinePost("/orders")]
    public static (AcceptResponse, PlaceOrder) Post(PlaceOrder command)
        => (new AcceptResponse($"/orders/{command.OrderId}"), command);

    // Signal the running workflow
    [WolverinePost("/orders/{orderId}/approval")]
    public static (AcceptResponse, ManagerDecision) Approve(Guid orderId, ApprovalAnswer answer)
        => (new AcceptResponse($"/orders/{orderId}"), new ManagerDecision(orderId, answer.Approved, answer.Manager));

    // Two more signals: a manager's note, and the customer cancelling
    [WolverinePost("/orders/{orderId}/comments")]
    public static (AcceptResponse, ManagerComment) Comment(Guid orderId, Note note)
        => (new AcceptResponse($"/orders/{orderId}"), new ManagerComment(orderId, note.Text));

    [WolverinePost("/orders/{orderId}/cancel")]
    public static (AcceptResponse, CancelOrder) Cancel(Guid orderId)
        => (new AcceptResponse($"/orders/{orderId}"), new CancelOrder(orderId));

    // Query it: the saga is a document, so this is a load by id
    [WolverineGet("/orders/{id}")]
    public static OrderStatus Get([Entity] Order order)
        => new(order.Id, order.Stage, order.Processed, order.IsCompleted());
}
```
<sup><a href='https://github.com/JasperFx/wolverine/blob/main/src/Samples/DocumentationSamples/SagaWorkflows/OrderEndpoints.cs#L19-L46' title='Snippet source file'>snippet source</a> | <a href='#snippet-sample_order_approval_endpoints' title='Start of snippet'>anchor</a></sup>
<!-- endSnippet -->

Starting the workflow and sending it a signal are both just messages, published through the outbox when the request
commits. The status query is a load by id, because the saga is a Marten document: `[Entity]` loads it, and Wolverine
answers 404 for an order that doesn't exist.

## 2. Steps that can fail: a money transfer

Next is Temporal's money transfer: withdraw from one account, deposit to another, record it in the ledger, and if a
step fails for good, undo what already happened, newest first. The messages:

<!-- snippet: sample_money_transfer_messages -->
<a id='snippet-sample_money_transfer_messages'></a>
```cs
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
```
<sup><a href='https://github.com/JasperFx/wolverine/blob/main/src/Samples/DocumentationSamples/SagaWorkflows/TransferMessages.cs#L17-L51' title='Snippet source file'>snippet source</a> | <a href='#snippet-sample_money_transfer_messages' title='Start of snippet'>anchor</a></sup>
<!-- endSnippet -->

The bank's side is a plain handler for each step, which replies to the saga:

<!-- snippet: sample_money_transfer_activities -->
<a id='snippet-sample_money_transfer_activities'></a>
```cs
// The activities. Each is a plain handler that replies to the saga
public static class BankHandler
{
    public static MoneyWithdrawn Handle(Withdraw command, Bank bank)
    {
        bank.Withdraw(command.Account, command.Amount);
        return new MoneyWithdrawn(command.TransferId);
    }

    public static MoneyDeposited Handle(Deposit command, Bank bank)
    {
        bank.Deposit(command.Account, command.Amount);
        return new MoneyDeposited(command.TransferId);
    }

    public static TransferRecorded Handle(RecordTransfer command, Bank bank)
    {
        bank.Record(command.TransferId);
        return new TransferRecorded(command.TransferId);
    }

    public static TransferScreened Handle(ScreenTransfer command, Bank bank)
    {
        bank.Screen(command.Account);
        return new TransferScreened(command.TransferId);
    }

    // Undo steps. In a real bank these would need to be idempotent; so would Temporal's
    public static void Handle(RefundWithdrawal command, Bank bank) => bank.Deposit(command.Account, command.Amount);

    public static void Handle(ReverseDeposit command, Bank bank) => bank.Withdraw(command.Account, command.Amount);

    public static void Handle(TransferCompleted _) { }
    public static void Handle(TransferFailed _) { }
}
```
<sup><a href='https://github.com/JasperFx/wolverine/blob/main/src/Samples/DocumentationSamples/SagaWorkflows/Bank.cs#L72-L108' title='Snippet source file'>snippet source</a> | <a href='#snippet-sample_money_transfer_activities' title='Start of snippet'>anchor</a></sup>
<!-- endSnippet -->

And the saga:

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

* **The undo stack.** `Transfer` derives from `CompensatingSaga`. Each time a step's reply says it happened, the saga
  pushes the message that undoes it with `PushUndo()`. There are no `Withdrawn` or `Deposited` flags to keep.
* **Compensating.** When a step fails for good, Wolverine calls the `Compensate` method that matches the failed message
  and the exception. `UndoMessages()` returns everything on the undo stack, newest first.
* **One method for a family of steps.** Every step implements `ITransferStep`, so one `Compensate(ITransferStep, ...)`
  covers all of them, and an exact `Compensate(Deposit, ...)` wins for a refused deposit.
  `[Compensates(typeof(ScreenTransfer))]` names the one step no method signature shows the saga sending.
* **What counts as "for good".** `InsufficientFundsException` is marked `[TerminalFailure]`, so the saga compensates at
  once, without retries. A ledger outage is retried first, then compensated.

[Compensation in Practice](/guide/durability/saga-compensation) goes into all of this in more depth.

## 3. Undoing one step at a time: trip booking

Restate's trip booking books a flight, a car and a hotel, and a refusal cancels them in reverse order, *each
cancellation finished before the next starts*. `UndoMessages()` sends every undo message at once, so this one needs
`UndoSequentially()`:

<!-- snippet: sample_undo_stack_trip -->
<a id='snippet-sample_undo_stack_trip'></a>
```cs
[RetainWhenCompleted(Days = 7)]
public class Trip : CompensatingSaga, IRevisioned
{
    public Guid Id { get; set; }
    public string CustomerId { get; set; } = "";
    public CarRequest Car { get; set; } = null!;
    public HotelRequest Hotel { get; set; } = null!;

    public static (Trip, BookFlight) Start(BookTrip command)
    {
        var trip = new Trip { Id = command.TripId, CustomerId = command.CustomerId, Car = command.Car, Hotel = command.Hotel };
        trip.PushUndo(new CancelFlight(trip.Id, trip.CustomerId), "flight", confirmedBy: typeof(FlightCancelled));
        return (trip, new BookFlight(trip.Id, trip.CustomerId, command.Flight));
    }

    public BookCar Handle(FlightBooked booked)
    {
        PushUndo(new CancelCar(Id, CustomerId), "car", confirmedBy: typeof(CarCancelled));
        return new BookCar(Id, CustomerId, Car);
    }

    public BookHotel Handle(CarBooked booked)
    {
        PushUndo(new CancelHotel(Id, CustomerId), "hotel", confirmedBy: typeof(HotelCancelled));
        return new BookHotel(Id, CustomerId, Hotel);
    }

    // TripBooked is what the trip says when it's finished, so the catch-all below doesn't cover it
    [CompletesSaga]
    public TripBooked Handle(HotelBooked booked)
    {
        MarkCompleted();
        return new TripBooked(Id);
    }

    // A refusal, wherever the provider runs: tell the traveller why, then cancel everything, newest first, each one
    // confirmed before the next, and close the trip once the last cancellation is confirmed. An outage matches nothing
    // here, so that booking is dead lettered after its retries and the trip waits until someone replays it
    public (TripCancelled, UndoSequence) Compensate(object failed, RemoteFailure<BookingRefusedException> refused)
        => (new TripCancelled(Id, refused.Message), UndoSequentially(completeWhenDone: true));

    // No rooms: give the car back too, all at once, but keep the flight
    public OutgoingMessages Compensate(BookHotel failed, RemoteFailure<NoRoomsException> noRooms) => UndoMessagesSince("car");
}
```
<sup><a href='https://github.com/JasperFx/wolverine/blob/main/src/Samples/DocumentationSamples/SagaWorkflows/Trip.cs#L62-L107' title='Snippet source file'>snippet source</a> | <a href='#snippet-sample_undo_stack_trip' title='Start of snippet'>anchor</a></sup>
<!-- endSnippet -->

Each booking pushes its cancellation *before* it's sent, so a booking that failed but may have gone through on the
airline's side is cancelled too. The provider's cancellation reply, named by `confirmedBy`, lets the unwind move on to
the next one. See [An undo stack with confirmed cancellations](/guide/durability/saga-patterns#an-undo-stack-with-confirmed-cancellations).

## 4. A loop that runs for months: subscription billing

Temporal's subscription tutorial has a free trial, then a charge every billing period up to a maximum, with signals to
cancel or change the plan and queries for how far along it is. The `while (true) { charge; sleep(period); }` loop is a
`BillingPeriodEnded` timeout whose handler schedules the next one:

<!-- snippet: sample_subscription_saga -->
<a id='snippet-sample_subscription_saga'></a>
```cs
[SagaMissing(SagaMissingBehavior.Discard)]
[RetainWhenCompleted(Days = 30)]
public class Subscription : Saga, IRevisioned
{
    public Guid Id { get; set; }

    public string CustomerId { get; set; } = "";
    public TimeSpan BillingPeriod { get; set; }
    public int MaxBillingPeriods { get; set; }

    // Everything Temporal's queries read is a property here
    public bool InTrial { get; set; } = true;
    public int BillingPeriodNumber { get; set; } = 1;
    public decimal BillingPeriodCharge { get; set; }
    public decimal TotalCharged { get; set; }

    public static (Subscription, SendEmail, TrialEnded) Start(StartSubscription command)
        => (new Subscription
            {
                Id = command.SubscriptionId,
                CustomerId = command.CustomerId,
                BillingPeriod = command.BillingPeriod,
                MaxBillingPeriods = command.MaxBillingPeriods,
                BillingPeriodCharge = command.InitialCharge
            },
            new SendEmail(command.SubscriptionId, command.CustomerId, EmailKind.Welcome),
            new TrialEnded(command.SubscriptionId, command.TrialPeriod));

    public OutgoingMessages Handle(TrialEnded _)
    {
        InTrial = false;
        return chargeOrFinish();
    }

    // No "is this the timeout for the current period?" guard: a timeout a later one replaced never gets here
    public OutgoingMessages Handle(BillingPeriodEnded ended) => chargeOrFinish();

    public SendEmail Handle(CancelSubscription _)
    {
        // Temporal notices a cancellation after the trial only when its sleep() wakes up. A saga hears it at once
        MarkCompleted();
        return new SendEmail(Id, CustomerId, InTrial ? EmailKind.CancelledDuringTrial : EmailKind.SubscriptionFinished);
    }

    public void Handle(UpdateBillingCharge update) => BillingPeriodCharge = update.Amount;

    // The new plan's billing period starts now. The BillingPeriodEnded this returns replaces the pending one
    public BillingPeriodEnded Handle(ChangePlan change)
    {
        BillingPeriodCharge = change.Charge;
        BillingPeriod = change.BillingPeriod;
        return new BillingPeriodEnded(Id, BillingPeriodNumber, BillingPeriod);
    }

    // The body of Temporal's while (true) loop: one billing period per timeout
    private OutgoingMessages chargeOrFinish()
    {
        if (BillingPeriodNumber > MaxBillingPeriods)
        {
            MarkCompleted();
            return [new SendEmail(Id, CustomerId, EmailKind.SubscriptionOver)];
        }

        var charge = new ChargeCustomer(Id, CustomerId, BillingPeriodNumber, BillingPeriodCharge);
        TotalCharged += BillingPeriodCharge;
        BillingPeriodNumber++;

        return [charge, new BillingPeriodEnded(Id, BillingPeriodNumber, BillingPeriod)];
    }
}
```
<sup><a href='https://github.com/JasperFx/wolverine/blob/main/src/Samples/DocumentationSamples/SagaWorkflows/Subscription.cs#L16-L87' title='Snippet source file'>snippet source</a> | <a href='#snippet-sample_subscription_saga' title='Start of snippet'>anchor</a></sup>
<!-- endSnippet -->

`[ReplacesEarlierTimeouts]` on `BillingPeriodEnded` means that when `ChangePlan` starts a new billing period, the
timeout already scheduled for the old one never reaches `Handle`. `[SagaMissing(SagaMissingBehavior.Discard)]` on the
saga class drops *any* signal that arrives after the subscription ended. It does the same thing as the
`[DiscardIfSagaMissing]` from the order approval, which only covers the one message it's on. `[RetainWhenCompleted(Days = 30)]`
keeps the queries answering for a month afterward. See [A loop as a self-scheduling timeout](/guide/durability/saga-patterns#a-loop-as-a-self-scheduling-timeout).

## 5. Fan-out and fan-in: a backup

Durable Functions' cloud backup lists the files in a directory, copies every one in parallel, then adds up the bytes:

<!-- snippet: sample_fan_in_backup_saga -->
<a id='snippet-sample_fan_in_backup_saga'></a>
```cs
public record BackupDirectory(Guid BackupId, string RootDirectory);

public record BackupFile(Guid BackupId, string Path);
public record FileBackedUp(Guid BackupId, string Path, long Bytes);

public record BackupCompleted(Guid BackupId, int FilesCopied, long TotalBytes, string[] Failed);

public class Backup : Saga, IRevisioned
{
    public Guid Id { get; set; }

    // Every reply for this backup lands on the same document. IRevisioned turns a lost update into a
    // ConcurrencyException, which Program.cs retries. Saga.Version is the revision (Wolverine 7 refuses
    // a saga that declares its own), so nothing more is needed here.

    // What a workflow tool keeps as a list of pending tasks. Removing a path as its reply arrives also makes a
    // duplicate reply harmless
    public List<string> Pending { get; set; } = [];
    public List<string> Failed { get; set; } = [];
    public int FilesCopied { get; set; }
    public long TotalBytes { get; set; }

    // The listing is the first activity; doing it here is fine because it is a read, safe to repeat on a retry
    public static (Backup, OutgoingMessages) Start(BackupDirectory command, BackupStorage storage)
    {
        var files = storage.List(command.RootDirectory);
        var backup = new Backup { Id = command.BackupId, Pending = [..files] };

        // Fan out: one message per file, processed in parallel by BackupFileHandler wherever it runs
        var messages = new OutgoingMessages();
        messages.AddRange(files.Select(file => new BackupFile(command.BackupId, file)));

        // Task.WhenAll over nothing finishes at once. Here nothing would ever reply, so say so now
        if (files.Length == 0) messages.Add(backup.finishWhenDone()!);

        return (backup, messages);
    }

    // Fan in
    public BackupCompleted? Handle(FileBackedUp copied)
    {
        if (!Pending.Remove(copied.Path)) return null;

        FilesCopied++;
        TotalBytes += copied.Bytes;
        return finishWhenDone();
    }

    // A file that could not be copied after its retries comes back as its Fault<T> (Wolverine asks for it because
    // this method exists). Durable Functions would fail the whole orchestration at Task.WhenAll; this carries on
    public BackupCompleted? Handle(Fault<BackupFile> fault)
    {
        if (!Pending.Remove(fault.Message.Path)) return null;

        Failed.Add(fault.Message.Path);
        return finishWhenDone();
    }

    private BackupCompleted? finishWhenDone()
    {
        if (Pending.Count > 0) return null;

        MarkCompleted();
        return new BackupCompleted(Id, FilesCopied, TotalBytes, [..Failed]);
    }
}
```
<sup><a href='https://github.com/JasperFx/wolverine/blob/main/src/Samples/DocumentationSamples/SagaWorkflows/Backup.cs#L17-L84' title='Snippet source file'>snippet source</a> | <a href='#snippet-sample_fan_in_backup_saga' title='Start of snippet'>anchor</a></sup>
<!-- endSnippet -->

`Start` returns one `BackupFile` per file, and those copies run in parallel wherever their handler runs. The saga keeps
a pending set of paths and finishes when it's empty; a copy that fails for good comes back as a `Fault<BackupFile>` and
counts as failed rather than stalling the backup; and an empty directory finishes at once, because nothing would ever
reply.

The catch is that all those replies come back for the same saga at the same time. That's what the partitioned queues in
the setup are for: they handle the replies for one saga one at a time. In Wolverine 7.0 you can also make the saga an
[actor](/guide/durability/actors), which does that by itself. The [actors tutorial](/tutorials/actors) builds one.
[Fan-Out, Fan-In and Sizing](/guide/durability/saga-fan-in) covers both, and how big a fan-out one saga should take on.

## 6. A loop with a model in it: an AI agent

The last workflow is the one people reach for a workflow engine for now: an LLM agent calling tools. Ask the model, run
the tools it asks for, feed the results back, and go round again until it answers. A person approves the risky tools,
and the loop gives up after a set number of turns. That's
[temporal-ai-agent](https://github.com/temporal-community/temporal-ai-agent) and the human approval agents in Restate's
AI examples. Nothing in it is new. It's the approval and its timeout from the first workflow, the fan-in from the
fifth, and a `Compensate` method from the second.

The messages are the model call, the tool calls, and a person's approval:

<!-- snippet: sample_agent_loop_messages -->
<a id='snippet-sample_agent_loop_messages'></a>
```cs
public record ChatMessage(string Role, string Text);
public record ToolCall(string CallId, string Tool, string Argument);

public record AskAgent(Guid AgentRunId, string Question, int MaxTurns);

// Activities: the model, and the tools
public record CallModel(Guid AgentRunId, ChatMessage[] Conversation);
public record ModelReplied(Guid AgentRunId, string? Answer, ToolCall[] ToolCalls);
public record RunTool(Guid AgentRunId, ToolCall Call);
public record ToolFinished(Guid AgentRunId, string CallId, string Result);

// Human in the loop
public record ApprovalNeeded(Guid AgentRunId, ToolCall Call);
public record ToolApproval(Guid AgentRunId, string CallId, bool Approved);
public record ToolApprovalTimedOut(Guid AgentRunId, string CallId) : TimeoutMessage(1.Hours());

public record AgentAnswered(Guid AgentRunId, string Answer, int Turns);
public record AgentGaveUp(Guid AgentRunId, int Turns);
```
<sup><a href='https://github.com/JasperFx/wolverine/blob/main/src/Samples/DocumentationSamples/SagaWorkflows/AgentRun.cs#L19-L38' title='Snippet source file'>snippet source</a> | <a href='#snippet-sample_agent_loop_messages' title='Start of snippet'>anchor</a></sup>
<!-- endSnippet -->

The model and the tools are activities like any other, a handler each, which reply to the saga:

<!-- snippet: sample_agent_loop_activities -->
<a id='snippet-sample_agent_loop_activities'></a>
```cs
public static class AgentActivityHandler
{
    public static Task<ModelReplied> Handle(CallModel command, IChatModel model, CancellationToken cancellation)
        => model.CompleteAsync(command.AgentRunId, command.Conversation, cancellation);

    public static ToolFinished Handle(RunTool command, ToolBox tools)
        => new(command.AgentRunId, command.Call.CallId, tools.Run(command.Call));

    public static void Handle(ApprovalNeeded request, ToolBox tools) => tools.ApprovalRequests.Enqueue(request);

    public static void Handle(AgentAnswered _) { }
    public static void Handle(AgentGaveUp _) { }
}
```
<sup><a href='https://github.com/JasperFx/wolverine/blob/main/src/Samples/DocumentationSamples/SagaWorkflows/AgentModel.cs#L77-L93' title='Snippet source file'>snippet source</a> | <a href='#snippet-sample_agent_loop_activities' title='Start of snippet'>anchor</a></sup>
<!-- endSnippet -->

And the saga is the loop:

<!-- snippet: sample_agent_loop_saga -->
<a id='snippet-sample_agent_loop_saga'></a>
```cs
public class AgentRun : Saga, IRevisioned
{
    // Tools that change something outside the agent need a person's yes
    public static readonly string[] NeedApproval = ["issue_refund"];

    public Guid Id { get; set; }

    public int MaxTurns { get; set; }
    public int Turns { get; set; }
    public List<ChatMessage> Conversation { get; set; } = [];

    // The tool calls of the current turn that have no result yet, and the ones waiting for a person
    public List<string> Pending { get; set; } = [];
    public List<ToolCall> AwaitingApproval { get; set; } = [];

    public static (AgentRun, CallModel) Start(AskAgent command)
    {
        var run = new AgentRun
        {
            Id = command.AgentRunId,
            MaxTurns = command.MaxTurns,
            Conversation = [new ChatMessage("user", command.Question)]
        };

        return (run, new CallModel(run.Id, [..run.Conversation]));
    }

    public OutgoingMessages Handle(ModelReplied reply)
    {
        Turns++;

        if (reply.Answer is not null)
        {
            Conversation.Add(new ChatMessage("assistant", reply.Answer));
            MarkCompleted();
            return [new AgentAnswered(Id, reply.Answer, Turns)];
        }

        if (Turns >= MaxTurns)
        {
            MarkCompleted();
            return [new AgentGaveUp(Id, Turns)];
        }

        // Run the tools the model asked for, all at once; ask first for the ones that need it
        var messages = new OutgoingMessages();
        foreach (var call in reply.ToolCalls)
        {
            Conversation.Add(new ChatMessage("assistant", $"call {call.Tool}({call.Argument})"));
            Pending.Add(call.CallId);

            if (NeedApproval.Contains(call.Tool))
            {
                AwaitingApproval.Add(call);
                messages.Add(new ApprovalNeeded(Id, call));
                messages.Add(new ToolApprovalTimedOut(Id, call.CallId));
            }
            else
            {
                messages.Add(new RunTool(Id, call));
            }
        }

        return messages;
    }

    public object? Handle(ToolApproval approval)
    {
        var call = AwaitingApproval.FirstOrDefault(x => x.CallId == approval.CallId);
        if (call is null) return null;

        AwaitingApproval.Remove(call);
        return approval.Approved ? new RunTool(Id, call) : record(call.CallId, "The user declined this action");
    }

    public CallModel? Handle(ToolApprovalTimedOut timedOut)
    {
        var call = AwaitingApproval.FirstOrDefault(x => x.CallId == timedOut.CallId);
        if (call is null) return null;

        AwaitingApproval.Remove(call);
        return record(call.CallId, "Nobody approved this action in time");
    }

    public CallModel? Handle(ToolFinished finished) => record(finished.CallId, finished.Result);

    // A tool that failed after its retries is an observation for the model, not the end of the run
    public CallModel? Compensate(RunTool failed, ExceptionInfo ex) => record(failed.Call.CallId, $"The tool failed: {ex.Message}");

    // Go round again once every tool call of this turn has a result
    private CallModel? record(string callId, string result)
    {
        if (!Pending.Remove(callId)) return null;

        Conversation.Add(new ChatMessage("tool", $"{callId}: {result}"));
        return Pending.Count == 0 ? new CallModel(Id, [..Conversation]) : null;
    }
}
```
<sup><a href='https://github.com/JasperFx/wolverine/blob/main/src/Samples/DocumentationSamples/SagaWorkflows/AgentRun.cs#L40-L139' title='Snippet source file'>snippet source</a> | <a href='#snippet-sample_agent_loop_saga' title='Start of snippet'>anchor</a></sup>
<!-- endSnippet -->

* **The loop is messages.** `CallModel` goes to the handler that calls the model, and its `ModelReplied` comes back to
  the saga. Each turn is one round trip, and the conversation is a property of the saga that any UI can read at any
  time. A crash between turns loses nothing, because the conversation so far was saved with the last turn.
* **Parallel tool calls.** When the model asks for several tools at once, the saga sends a `RunTool` for each and keeps
  their call ids in `Pending`. That's the same fan-in as the backup, so `ToolFinished` goes through the same
  partitioned queues in the setup.
* **Approval with a timeout.** A tool in `NeedApproval` isn't run right away. The saga asks a person with
  `ApprovalNeeded` and schedules a `ToolApprovalTimedOut`. Whichever comes first wins, and the other one finds the call
  gone from `AwaitingApproval` and does nothing.
* **A failed tool is an observation.** `Compensate(RunTool, ExceptionInfo)` catches a tool that failed after its
  retries and records the failure in the conversation as that tool's result. The model sees "the tool failed" and
  decides what to do about it. The run doesn't end.
* **A limit on turns.** `MaxTurns` stops a model that keeps asking for tools and never answers.

::: tip
This version owns the whole loop and talks to the model through its own small interface. To build the same thing on
Microsoft.Extensions.AI's `IChatClient`, see [Durable AI Agents](/guide/ai-agents). The
[patterns page](/guide/durability/saga-patterns#an-agent-loop) has more on this one.
:::

## One more pattern

[Polling with backoff](/guide/durability/saga-patterns#polling-with-backoff) asks a slow system until a job is done,
waiting longer each time. It's a self-scheduling timeout like the billing loop, or no saga at all, with a
`ScheduleRetry` error policy. The test below uses it.

## Testing it

Most of a saga's methods are pure functions, so plenty of saga tests need no host at all: create the saga, call
`Handle`, check its state and what it returned. Here are two for the manager's answer in the order approval:

<!-- snippet: sample_testing_a_saga_without_a_host -->
<a id='snippet-sample_testing_a_saga_without_a_host'></a>
```cs
[Fact]
public void an_approved_order_goes_on_to_payment()
{
    // No host, no database: a saga is an object, and its methods return the messages to send
    var order = new Order
    {
        Id = Guid.NewGuid(), Item = "Cars", Quantity = 10, TotalCost = 150_000m,
        Stage = "Waiting for approval"
    };

    var messages = order.Handle(new ManagerDecision(order.Id, true, "Marge"));

    order.Stage.ShouldBe("Processing payment");
    messages.ShouldHaveSingleItem()
        .ShouldBe(new ProcessPayment(order.Id, "Cars", 10, 150_000m));
}

[Fact]
public void a_rejected_order_is_closed_and_the_customer_is_told()
{
    var order = new Order { Id = Guid.NewGuid(), Stage = "Waiting for approval" };

    var messages = order.Handle(new ManagerDecision(order.Id, false, "Marge"));

    order.IsCompleted().ShouldBeTrue();
    order.Processed.ShouldBe(false);
    messages.ShouldHaveSingleItem()
        .ShouldBe(new NotifyCustomer(order.Id, "Order was rejected by approver"));
}
```
<sup><a href='https://github.com/JasperFx/wolverine/blob/main/src/Samples/TutorialSamples/Sagas/order_saga_without_a_host.cs#L9-L41' title='Snippet source file'>snippet source</a> | <a href='#snippet-sample_testing_a_saga_without_a_host' title='Start of snippet'>anchor</a></sup>
<!-- endSnippet -->

For the rest, run the real thing with a [tracked session](/guide/testing): send a message, and wait for everything it
set off, across every queue, to finish. A saga with timers needs one more thing, which is time. A tracked session can
play the scheduled messages that come due in a window of time, in the order they come due, so you can walk a polling
saga through its backoff and its deadline step by step:

<!-- snippet: sample_testing_a_polling_saga_by_letting_time_pass -->
<a id='snippet-sample_testing_a_polling_saga_by_letting_time_pass'></a>
```cs
[Fact]
public async Task the_saga_backs_off_between_polls_until_the_report_is_ready()
{
    var id = Guid.NewGuid();
    _reports.NotReadyFor["r-1"] = 3;

    var session = await _host.InvokeMessageAndWaitAsync(new WatchReport(id, "r-1"));
    session.Scheduled.SingleMessage<PollReport>().Delay.ShouldBe(ReportWatch.FirstWait);

    // Polls at +1, +3 and +7 minutes say "not yet"; the fourth, at +15, finds the report
    session = await session.PlayScheduledMessagesAsync(advanceBy: 10.Minutes());
    session.Executed.MessagesOf<PollReport>().Count().ShouldBe(3);
    loadWatch(id)!.Wait.ShouldBe(8.Minutes());

    session = await session.PlayScheduledMessagesAsync(advanceBy: 10.Minutes());
    session.Executed.SingleMessage<ReportReady>().ReportId.ShouldBe("r-1");
    loadWatch(id).ShouldBeNull();

    // The deadline still fires later, and is dropped quietly because the saga is gone
    session = await session.PlayScheduledMessagesAsync(advanceBy: 2.Hours());
    session.Executed.MessagesOf<ReportAbandoned>().ShouldBeEmpty();
}
```
<sup><a href='https://github.com/JasperFx/wolverine/blob/main/src/Testing/CoreTests/Persistence/Sagas/polling_with_backoff_5666.cs#L47-L71' title='Snippet source file'>snippet source</a> | <a href='#snippet-sample_testing_a_polling_saga_by_letting_time_pass' title='Start of snippet'>anchor</a></sup>
<!-- endSnippet -->

See [Letting time pass](/guide/testing#letting-time-pass) for how the session's clock works, and
[Testing Sagas](/guide/durability/sagas#testing-sagas) for the rest.

The sample's own [tests](https://github.com/JasperFx/CritterStackSamples/tree/main/SagasVsDurableWorkflows/SagaWorkflows.Tests)
send messages and HTTP requests through Alba and wait with tracked sessions, and its
[Bobcat specifications](https://github.com/JasperFx/CritterStackSamples/tree/main/SagasVsDurableWorkflows/SagaWorkflows.Specs)
cover the compensation features as Given / When / Then.

## Seeing the flow

A saga's steps are spread across its methods, so it helps to see them drawn. `dotnet run -- saga-flow` draws every saga
in the application as a Mermaid diagram: each message in, the method that handles it, and what it sends, schedules or
compensates. Here's what it draws for the order approval:

```mermaid
flowchart TD
    %% The flow of Order, drawn by Wolverine from its saga metadata
    msg_PlaceOrder(["PlaceOrder"])
    msg_ApprovalTimedOut{{"ApprovalTimedOut"}}
    msg_CancelOrder(["CancelOrder"])
    msg_InventoryChecked(["InventoryChecked"])
    msg_InventoryUpdated(["InventoryUpdated"])
    msg_ManagerComment(["ManagerComment"])
    msg_ManagerDecision(["ManagerDecision"])
    msg_PaymentProcessed(["PaymentProcessed"])
    msg_NotifyCustomer(["NotifyCustomer"])
    msg_ReserveInventory(["ReserveInventory"])
    msg_UpdateInventory(["UpdateInventory"])
    subgraph saga_Order["Order"]
        Start_PlaceOrder["Start(PlaceOrder)"]
        Handle_ApprovalTimedOut["Handle(ApprovalTimedOut)"]
        Handle_CancelOrder["Handle(CancelOrder)"]
        NotFound_CancelOrder["NotFound(CancelOrder)"]
        Handle_InventoryChecked["Handle(InventoryChecked)"]
        Handle_InventoryUpdated["Handle(InventoryUpdated)"]
        Handle_ManagerComment["Handle(ManagerComment)"]
        Handle_ManagerDecision["Handle(ManagerDecision)"]
        Handle_PaymentProcessed["Handle(PaymentProcessed)"]
        Compensate_UpdateInventory_1["Compensate(UpdateInventory, Exception)"]
    end
    dropped["logged and dropped"]
    runtime["more messages, decided at run time"]
    msg_PlaceOrder --> Start_PlaceOrder
    Start_PlaceOrder --> msg_NotifyCustomer
    Start_PlaceOrder --> msg_ReserveInventory
    msg_ApprovalTimedOut --> Handle_ApprovalTimedOut
    Handle_ApprovalTimedOut -.-> runtime
    msg_CancelOrder --> Handle_CancelOrder
    Handle_CancelOrder -.-> runtime
    msg_CancelOrder -.->|"no saga, or completed"| NotFound_CancelOrder
    NotFound_CancelOrder --> msg_NotifyCustomer
    msg_InventoryChecked --> Handle_InventoryChecked
    Handle_InventoryChecked -.-> runtime
    msg_InventoryUpdated --> Handle_InventoryUpdated
    Handle_InventoryUpdated -.-> runtime
    msg_ManagerComment -.->|"no saga, or completed"| dropped
    msg_ManagerComment --> Handle_ManagerComment
    msg_ManagerDecision -.->|"no saga, or completed"| dropped
    msg_ManagerDecision --> Handle_ManagerDecision
    Handle_ManagerDecision -.-> runtime
    msg_PaymentProcessed --> Handle_PaymentProcessed
    Handle_PaymentProcessed --> msg_UpdateInventory
    msg_UpdateInventory -.->|"fails"| Compensate_UpdateInventory_1
    Compensate_UpdateInventory_1 -.-> runtime
    subgraph legend["Legend"]
        legend_text["Rounded: a message<br/>Hexagon: a message scheduled for later, such as a timeout<br/>Rectangle: a method of the saga<br/>Dashed: scheduled, a failure, or a message that finds no saga or a completed one<br/>A timeout that finds no saga, or a completed one, is dropped<br/>Messages a method sends through IMessageBus, rather than returns, are shown only when it declares them with [Sends] or [Schedules]"]
    end
    classDef message fill:#e8f1fb,stroke:#3b78c2,color:#10243e
    classDef timeout fill:#fff4dd,stroke:#c98a00,color:#3d2a00
    classDef event fill:#ffe2c6,stroke:#d9731a,color:#3d1f00
    classDef method fill:#f4f4f4,stroke:#6b6b6b,color:#1c1c1c
    classDef compensate fill:#fde8e8,stroke:#c53030,color:#3d0d0d
    classDef legend fill:#ffffff,stroke:#b0b0b0,color:#333333
    class msg_PlaceOrder,msg_CancelOrder,msg_InventoryChecked,msg_InventoryUpdated,msg_ManagerComment,msg_ManagerDecision,msg_PaymentProcessed,msg_NotifyCustomer,msg_ReserveInventory,msg_UpdateInventory message
    class msg_ApprovalTimedOut timeout
    class Start_PlaceOrder,Handle_ApprovalTimedOut,Handle_CancelOrder,NotFound_CancelOrder,Handle_InventoryChecked,Handle_InventoryUpdated,Handle_ManagerComment,Handle_ManagerDecision,Handle_PaymentProcessed method
    class Compensate_UpdateInventory_1 compensate
    class legend_text legend
```

A method that returns `OutgoingMessages` decides what to send as it runs, so the diagram shows it as "more messages,
decided at run time". A method with a message in its return type, like `Handle(PaymentProcessed)`, gets its arrow drawn.
See [Drawing a Saga's Flow](/guide/durability/sagas#drawing-a-sagas-flow).

## Where to go next

* [Saga Patterns](/guide/durability/saga-patterns): the undo stack, loops, fan-in, polling and agent loops
* [Compensation in Practice](/guide/durability/saga-compensation)
* [Fan-Out, Fan-In and Sizing](/guide/durability/saga-fan-in)
* [Changing Sagas That Are Still Running](/guide/durability/changing-running-sagas)
* [Event-Sourced Sagas](/guide/durability/event-sourced-sagas): the money transfer, the trip and the subscription are in
  the sample as event-sourced sagas too
* [Actors](/guide/durability/actors)
