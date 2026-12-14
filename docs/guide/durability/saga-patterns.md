# Saga Patterns <Badge type="tip" text="7.0" />

<!-- Jeremy to review -->
These are the shapes that keep coming up when you build long-running workflows with Wolverine sagas. Each one
comes from the [SagasVsDurableWorkflows](https://github.com/JasperFx/CritterStackSamples/tree/main/SagasVsDurableWorkflows)
sample in CritterStackSamples, where we rebuilt the samples that Temporal, Restate, Dapr Workflow and Durable
Functions publish for themselves as ordinary Wolverine sagas. None of them needs anything beyond what a saga already
has: messages, saga state, `TimeoutMessage`, and `Compensate` methods.

If you're new to sagas, start with the [tutorial](/guide/durability/saga-tutorial).

## An undo stack with confirmed cancellations

<!-- Jeremy to review -->
**When:** a workflow reserves things one after the other, like a flight, then a car, then a hotel, and a refusal part
way through has to give back what was already reserved, newest first, each cancellation finished before the next one
starts.

Derive the saga from `CompensatingSaga`, push the undo message for each step *before* you send the step, and let a
`Compensate` method unwind the stack with `UndoSequentially()`:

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

The things to notice:

* Each booking pushes its cancellation first, so a booking whose outcome is unknown (it failed, but may have gone
  through on the provider's side) is cancelled too. Keep undo messages idempotent.
* `confirmedBy: typeof(FlightCancelled)` makes the provider's own reply the confirmation that lets the unwind move on
  to the next cancellation. There are no `Handle(FlightCancelled)` methods to write.
* `[TerminalFailure]` on the refusal exceptions skips the retries, so a refusal unwinds right away. Any other failure
  (an outage) is retried, then dead lettered, and isn't compensated at all.
* The `Compensate` method returns a message for the traveller and the undo sequence in one tuple.
* A failure doesn't have to unwind everything. When the hotel has no rooms, `UndoMessagesSince("car")` gives back the
  car and keeps the flight.

The [undo stack](/guide/durability/sagas#the-undo-stack) section of the saga guide has the whole API.

## A loop as a self-scheduling timeout

<!-- Jeremy to review -->
**When:** something happens on a schedule for as long as the workflow runs: bill every month, remind every three days,
check every hour. In a workflow tool this is `while (true) { ...; await sleep(period); }`.

In a saga the loop body is the handler for a `TimeoutMessage`, and going round again is returning the next one. The
subscription from Temporal's subscription tutorial bills once per period like this:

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

Months of waiting are a row in the durable scheduled message store, not a process sitting in `sleep()`. There's no
history that grows with each turn of the loop, so there's nothing like Temporal's continue-as-new to think about, and
a cancellation takes effect the moment it arrives rather than when the sleep wakes up.

**The stale guard.** The catch with a loop is an old timeout. When a customer changes plan, the new plan's billing
period starts right now and the saga schedules a new `BillingPeriodEnded`, but the one already scheduled for the old
period is still sitting in the store and will still fire. You can guard against that yourself: carry the period
number on the timeout and ignore one that doesn't match the saga's current period, as in
`if (ended.Period != BillingPeriodNumber) return;`. Or mark the timeout type with `[ReplacesEarlierTimeouts]` and let
Wolverine drop the superseded one before it ever reaches your handler:

<!-- snippet: sample_replaces_earlier_timeouts -->
<a id='snippet-sample_replaces_earlier_timeouts'></a>
```cs
[ReplacesEarlierTimeouts]
public record BillingPeriodEnded([property: SagaIdentity] Guid SubscriptionId, int Period, TimeSpan Delay)
    : TimeoutMessage(Delay);
```
<sup><a href='https://github.com/JasperFx/wolverine/blob/main/src/Samples/DocumentationSamples/SagaWorkflows/SubscriptionMessages.cs#L41-L45' title='Snippet source file'>snippet source</a> | <a href='#snippet-sample_replaces_earlier_timeouts' title='Start of snippet'>anchor</a></sup>
<!-- endSnippet -->

See [Replacing Earlier Timeouts](/guide/durability/sagas#replacing-earlier-timeouts) for the details.

## Fan-out and fan-in

<!-- Jeremy to review -->
**When:** a workflow starts many pieces of work at once and waits for all of them: copy every file, ask every
supplier for a quote, run every tool an agent asked for.

Return an `OutgoingMessages` with one message per item from `Start`, keep a pending set on the saga, and remove an
item from it as each reply (or `Fault<T>`) comes back. Finish when the set is empty, and finish straight away if there
was nothing to fan out. The replies all come back for the same saga at the same time, so make the saga an
[actor](/guide/durability/actors), or route its replies through partitioned queues grouped by saga id, rather than
relying on optimistic concurrency retries.

This one has a page of its own: [Fan-Out, Fan-In and Sizing](/guide/durability/saga-fan-in).

## Polling with backoff

<!-- Jeremy to review -->
**When:** you're waiting on a slow system that can't tell you when it's done, like a report export, so you have to ask,
and keep asking, waiting a bit longer each time, until it's done or you give up. That's Temporal's polling samples and
Durable Functions' monitor pattern.

### A self-scheduling timeout

The loop is a `TimeoutMessage` that schedules the next one, and backoff is one line. Put the delay on the message
rather than on its type, since it changes every time. A second timeout, scheduled at the start, is the overall
deadline:

<!-- snippet: sample_polling_saga_with_backoff -->
<a id='snippet-sample_polling_saga_with_backoff'></a>
```cs
public record WatchReport(Guid ReportWatchId, string ReportId);

// The wait between polls grows, so the delay is on the message rather than its type
public record PollReport(Guid ReportWatchId, TimeSpan Delay) : TimeoutMessage(Delay);

// The overall deadline
public record ReportWatchExpired(Guid ReportWatchId) : TimeoutMessage(2.Hours());

public record ReportReady(Guid ReportWatchId, string ReportId, Uri Download);
public record ReportAbandoned(Guid ReportWatchId, string ReportId, int Polls);

public class ReportWatch : Saga
{
    public static readonly TimeSpan FirstWait = 1.Minutes();
    public static readonly TimeSpan LongestWait = 15.Minutes();

    public Guid Id { get; set; }
    public string ReportId { get; set; } = "";
    public int Polls { get; set; }
    public TimeSpan Wait { get; set; }

    public static (ReportWatch, PollReport, ReportWatchExpired) Start(WatchReport command)
        => (new ReportWatch { Id = command.ReportWatchId, ReportId = command.ReportId, Wait = FirstWait },
            new PollReport(command.ReportWatchId, FirstWait),
            new ReportWatchExpired(command.ReportWatchId));

    // The body of the loop. If the call throws, the usual retries apply to this one poll
    public async Task<object> Handle(PollReport _, IReportService reports, CancellationToken cancellation)
    {
        Polls++;

        var download = await reports.TryGetDownloadAsync(ReportId, cancellation);
        if (download != null)
        {
            MarkCompleted();
            return new ReportReady(Id, ReportId, download);
        }

        // Back off, up to a ceiling, and go round again
        Wait = TimeSpan.FromTicks(Math.Min(Wait.Ticks * 2, LongestWait.Ticks));
        return new PollReport(Id, Wait);
    }

    public ReportAbandoned Handle(ReportWatchExpired _)
    {
        MarkCompleted();
        return new ReportAbandoned(Id, ReportId, Polls);
    }
}
```
<sup><a href='https://github.com/JasperFx/wolverine/blob/main/src/Testing/CoreTests/Persistence/Sagas/polling_with_backoff_5666.cs#L95-L147' title='Snippet source file'>snippet source</a> | <a href='#snippet-sample_polling_saga_with_backoff' title='Start of snippet'>anchor</a></sup>
<!-- endSnippet -->

The saga calls the external system right in its handler, so there's no activity indirection. If that call throws,
the usual retry policies apply to that one poll. Whichever of `ReportReady` and `ReportAbandoned` comes first completes
the saga, and the poll or deadline still scheduled after that finds no saga and is dropped quietly, because a
`TimeoutMessage` for a missing saga always is.

You can walk a saga like this through time in a test with `PlayScheduledMessagesAsync(advanceBy:)`, which plays only
the scheduled messages that come due in the window, in order. See [testing](/guide/durability/saga-tutorial#testing-it)
in the tutorial.

### Retry until done

If you don't need any state between polls, you don't need a saga either. Temporal's "infrequent polling" sample uses an
activity whose retry policy *is* the polling interval, and Wolverine's error handling can do exactly that on a plain
handler. "Not ready yet" is an exception, and a `ScheduleRetry` policy says how long to wait before asking again:

<!-- snippet: sample_polling_with_scheduled_retries -->
<a id='snippet-sample_polling_with_scheduled_retries'></a>
```cs
public record FetchReport(string ReportId);
public record ReportFetched(string ReportId, Uri Download);

public class ReportNotReadyException(string reportId) : Exception($"Report {reportId} isn't ready yet");

// No saga at all: "not ready yet" is an exception, and the error policy is the polling interval
public static class FetchReportHandler
{
    public static void Configure(HandlerChain chain)
    {
        // Try again in 1, 2, 4, 8 and then 15 minutes. After that, the message is dead lettered
        chain.OnException<ReportNotReadyException>()
            .ScheduleRetry(1.Minutes(), 2.Minutes(), 4.Minutes(), 8.Minutes(), 15.Minutes());
    }

    public static async Task<ReportFetched> Handle(FetchReport command, IReportService reports,
        CancellationToken cancellation)
    {
        var download = await reports.TryGetDownloadAsync(command.ReportId, cancellation);
        return download == null
            ? throw new ReportNotReadyException(command.ReportId)
            : new ReportFetched(command.ReportId, download);
    }
}
```
<sup><a href='https://github.com/JasperFx/wolverine/blob/main/src/Testing/CoreTests/Persistence/Sagas/polling_with_backoff_5666.cs#L149-L176' title='Snippet source file'>snippet source</a> | <a href='#snippet-sample_polling_with_scheduled_retries' title='Start of snippet'>anchor</a></sup>
<!-- endSnippet -->

After the last retry the message is dead lettered, where an operator can see it and replay it. If a saga sent the
`FetchReport`, it can hear about that with a `Compensate(FetchReport, ...)` or `Handle(Fault<FetchReport>)` method and
give up cleanly.

::: tip
<!-- Jeremy to review -->
A tracked session sees the scheduled retry as the message being scheduled, so a test can drive either shape to the end
with `PlayScheduledMessagesAsync(advanceBy: ...)`. See
[Scheduled retries are scheduled messages](/guide/testing#scheduled-retries-are-scheduled-messages) <Badge type="tip" text="7.0" />.
:::

## An agent loop

<!-- Jeremy to review -->
**When:** an LLM agent calls tools: ask the model, run the tools it asks for, feed the results back, and go round again
until it answers. A person approves the risky tools, and the loop gives up after a set number of turns. That's
[temporal-ai-agent](https://github.com/temporal-community/temporal-ai-agent) and the human approval agents in
Restate's AI examples. Wolverine's own AI agent support is being designed in
[GH-4226](https://github.com/JasperFx/wolverine/issues/4226), with the conversation as a saga; this is the pattern it
builds on.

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

How it works:

* **The turn loop is messages.** `CallModel` goes to a handler that calls the model, and its `ModelReplied` comes back
  to the saga. Each turn is one round trip, so the loop is natural, and the conversation is a property any UI can read
  at any time. There's no history limit and no continue-as-new.
* **Parallel tool calls.** When the model asks for several tools at once, the saga sends a `RunTool` for each of them
  and keeps their call ids in `Pending`. That's a [fan-in](/guide/durability/saga-fan-in): the `ToolFinished` replies
  come back together, so make the saga an actor, or route `ToolFinished` through partitioned queues with inferred
  grouping. The sample does the latter, in the same topology as its other fan-in replies.
* **Approval with a timeout.** A tool in `NeedApproval` isn't run right away. The saga asks a person with
  `ApprovalNeeded` and schedules a `ToolApprovalTimedOut`. Whichever comes first wins; the loser finds the call gone
  from `AwaitingApproval` and does nothing.
* **A failed tool is an observation.** `Compensate(RunTool failed, ExceptionInfo ex)` catches a tool that failed after
  its retries and records the failure in the conversation as that tool's result. The model sees "the tool failed" and
  decides what to do about it; the run doesn't end.
* **A limit on turns.** `MaxTurns` stops a model that keeps asking for tools and never answers.

Streaming the model's partial output to a UI is outside the saga; the saga deals in whole turns.

This version owns the whole loop and talks to the model through its own small interface. To build the same thing on
Microsoft.Extensions.AI's `IChatClient`, with `FunctionInvokingChatClient` running the read-only tools inside a turn
and the saga running everything else as durable messages, see [Durable AI Agents](/guide/ai-agents).
