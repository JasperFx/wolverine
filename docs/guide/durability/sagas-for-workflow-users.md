# Sagas for Temporal and Durable Functions Users <Badge type="tip" text="7.0" />

<!-- Jeremy to review -->
If you've built long-running workflows with [Temporal](https://temporal.io), [Restate](https://restate.dev),
[Azure Durable Functions](https://learn.microsoft.com/en-us/azure/azure-functions/durable/) or
[Dapr Workflow](https://docs.dapr.io/developing-applications/building-blocks/workflow/), you'll want to know how the
same things look in Wolverine. The short answer is that Wolverine doesn't have a "workflow as code" engine, and after
trying hard to find a reason to build one, we decided it doesn't need one. A Wolverine [saga](/guide/durability/sagas)
covers the same ground.

To check that, we took the samples those tools publish for themselves and rebuilt each one as plain Wolverine sagas on
Marten, with tests. The code, and a write-up of what we found, is in the
[SagasVsDurableWorkflows](https://github.com/JasperFx/CritterStackSamples/tree/main/SagasVsDurableWorkflows) sample in
CritterStackSamples. This page puts those samples side by side with the originals.

This live stream was an early look at the long running workflow features in Wolverine 7, recorded before the release:

@[youtube](JvZb5G5hs94)

## The big difference

<!-- Jeremy to review -->
A workflow engine lets you write a workflow as one `async` method, and makes that method durable by recording what it
did and *replaying* the method to get back to where it was. That's why those tools have determinism rules: no
`DateTime.Now`, no `Guid.NewGuid()`, no I/O in the workflow body, and versioning helpers like Temporal's `Patched()` for
changing a workflow while instances are running.

A saga doesn't replay anything. It's a piece of state, saved in your own database, plus a handler method per message.
Each step is a message in, a change to the saga's state, and messages out, all committed in one transaction with
Wolverine's outbox. "Waiting" isn't code at all, it's just the absence of the next message. So there are no
determinism rules, and changing a saga that's still running is a question about its data, not about replay (see
[Changing Sagas That Are Still Running](/guide/durability/changing-running-sagas)).

What you give up is reading the whole flow top to bottom in one method. A saga's steps are spread over its `Start`,
`Handle` and `Compensate` methods, and you follow them by message type.
[Drawing the saga's flow](/guide/durability/sagas#drawing-a-sagas-flow) with `dotnet run -- saga-flow` helps with that.

## Translating the vocabulary

<!-- Jeremy to review -->
| Workflow tool | Wolverine |
|---|---|
| Workflow, orchestration | A [saga](/guide/durability/sagas) class, derived from `Saga` |
| Workflow id, instance id | The saga's `Id`, carried on every message for that saga |
| Starting a workflow | Sending the message the saga's `Start` method takes |
| Signal-With-Start | A `StartOrHandle` method: start the saga if it doesn't exist, otherwise handle the message |
| Activity, activity function | A message to an ordinary [handler](/guide/handlers/), here or in another service, whose reply comes back to the saga |
| Activity retry policy | [Error handling policies](/guide/handlers/error-handling) on the handler or the endpoint |
| Non-retryable error types | `[TerminalFailure]` on the exception type |
| Signal, external event, `WaitForExternalEventAsync` | A message to the saga, often from an HTTP endpoint |
| Query, custom status | Saga properties. The saga is a document or a row, so read it from an endpoint, CritterWatch or SQL |
| Timer, `sleep()`, `CreateTimer` | A [`TimeoutMessage`](/guide/durability/sagas#timeout-messages) the saga returns |
| A `while` loop with a sleep | A timeout whose handler returns the next timeout (see [the patterns](/guide/durability/saga-patterns#a-loop-as-a-self-scheduling-timeout)) |
| Continue-as-new | Not needed: there's no history that grows with each turn |
| Saga pattern, compensations | [`Compensate` methods](/guide/durability/sagas#compensating-failed-steps) and the undo stack on `CompensatingSaga` |
| `Task.WhenAll` over activities | [Fan-out and fan-in](/guide/durability/saga-fan-in) with a pending set |
| Child workflow, sub-orchestration | A second saga, started with `StartChild<TChild>()`, reporting back with `ChildSagaCompleted<TChild>` or `ChildSagaFailed<TChild>` (see [Parent and Child Sagas](/guide/durability/saga-children)) |
| Parent close policy, cancelling child workflows | `CancelChildren()`, and a parent that completes cancels its running children (see [Cancelling children](/guide/durability/saga-children#cancelling-children)) |
| Durable entity, virtual object | An [actor](/guide/durability/actors): a saga with its own mailbox, one message at a time |
| Workflow versioning, `Patched()` | Nothing to replay; see [Changing Sagas That Are Still Running](/guide/durability/changing-running-sagas) |
| Workflow history | [Saga message history](/guide/durability/sagas#recording-a-saga-s-message-history), or an [event-sourced saga](/guide/durability/event-sourced-sagas) whose stream is its history |
| Time-skipping test environment | `PlayScheduledMessagesAsync(advanceBy:)` in a [tracked session](/guide/testing#letting-time-pass) |

## The samples, side by side

<!-- Jeremy to review -->
Each of these is in the SagasVsDurableWorkflows sample, rebuilt from the original's description. The
[tutorial](/guide/durability/saga-tutorial) walks through most of them.

| Sample | Original | What it shows in Wolverine |
|---|---|---|
| [Money transfer](https://github.com/JasperFx/CritterStackSamples/tree/main/SagasVsDurableWorkflows/SagaWorkflows/MoneyTransfer) | Temporal's .NET [Saga sample](https://github.com/temporalio/samples-dotnet/tree/main/src/Saga) | Withdraw, deposit, record; a failure undoes what already happened, newest first, from the undo stack. One `Compensate` for every step, and `[TerminalFailure]` instead of `NonRetryableErrorTypes` |
| [Trip booking](https://github.com/JasperFx/CritterStackSamples/tree/main/SagasVsDurableWorkflows/SagaWorkflows/TripBooking) | Restate's [sagas example](https://github.com/restatedev/examples/tree/main/typescript/patterns-use-cases/src/sagas) | Flight, car, hotel. A refusal cancels in reverse order, each cancellation confirmed before the next, like Restate's `for (const c of compensations.reverse()) await c()` |
| [Order approval](https://github.com/JasperFx/CritterStackSamples/tree/main/SagasVsDurableWorkflows/SagaWorkflows/OrderApproval) | Dapr's [order processing workflow](https://github.com/dapr/dotnet-sdk/tree/master/examples/Workflow/WorkflowConsoleApp) | Waiting for a manager with a timeout, signals and a status query over HTTP. The case sagas were made for |
| [Subscription](https://github.com/JasperFx/CritterStackSamples/tree/main/SagasVsDurableWorkflows/SagaWorkflows/Subscriptions) | Temporal's [subscription tutorial](https://github.com/temporalio/subscription-workflow-project-template-typescript) | A trial, then a charge every period for months. The loop is a self-scheduling timeout, and the queries still answer after it ends |
| [Fan-out / fan-in](https://github.com/JasperFx/CritterStackSamples/tree/main/SagasVsDurableWorkflows/SagaWorkflows/FanOutFanIn) | Durable Functions' [cloud backup](https://learn.microsoft.com/en-us/azure/durable-task/common/durable-task-fan-in-fan-out), Restate's parallelizework | Copy every file in parallel and add up the bytes. A failed copy comes back as a `Fault<T>` and the backup carries on |
| [Polling](https://github.com/JasperFx/CritterStackSamples/tree/main/SagasVsDurableWorkflows/SagaWorkflows/Polling) | Temporal's [polling samples](https://github.com/temporalio/samples-dotnet/tree/main/src/Polling), Durable Functions' [monitor](https://learn.microsoft.com/en-us/azure/durable-task/common/durable-task-monitor) | Ask a slow system until the job is done, backing off, then give up |
| [Agent loop](https://github.com/JasperFx/CritterStackSamples/tree/main/SagasVsDurableWorkflows/SagaWorkflows/AgentLoop) | [temporal-ai-agent](https://github.com/temporal-community/temporal-ai-agent), Restate's AI examples | An LLM tool loop with parallel tool calls, approval for risky tools, a failed tool fed back to the model, and a turn limit |
| [Hybrid agent loop](https://github.com/JasperFx/CritterStackSamples/tree/main/SagasVsDurableWorkflows/SagaWorkflows/HybridAgentLoop) | Microsoft.Extensions.AI's `FunctionInvokingChatClient` | The same loop on `IChatClient`: read-only tools run inside a turn, side-effecting and long-running tools run as durable messages between turns. See [Durable AI Agents](/guide/ai-agents) |

## Where a saga does better

<!-- Jeremy to review -->
* **Waiting.** Flows that mostly wait and react, like an approval, a subscription, polling or an agent loop, come out
  as short as the workflow version or shorter, and clearer, because waiting isn't code.
* **Querying.** A running saga is a document or a row. Any endpoint, report or SQL query can read it, and with
  `[RetainWhenCompleted]` it still answers after the saga finishes. Nothing has to replay to answer a query.
* **Transactions.** A step's database work, the saga's new state and the messages it sends commit together. A
  workflow activity that writes to your database isn't in the same transaction as the workflow's progress.
* **Failures in the open.** A step that fails for good is dead lettered where an operator can see and replay it, tagged
  with how its compensation went, and the saga's `CompensationLog` says what was undone.
* **No history limits.** A saga that runs for years has the same small state on day one thousand as on day one. No
  continue-as-new.
* **Testing.** Saga methods are often pure functions you can unit test with no host at all, and tracked sessions cover
  the rest.
* **Your own infrastructure.** Sagas live in the database you already have, with Marten, Polecat, Fisher, EF Core or the
  lightweight saga tables, and the messages go over the transports you already use. There's no workflow cluster to run.

## Where the workflow code reads better

<!-- Jeremy to review -->
We'd rather be honest about it:

* **Straight-line orchestration.** Withdraw, then deposit, then record, reads top to bottom in one workflow method. In a
  saga it's spread over several methods, and the order is in the message types. The money transfer is about the same
  length either way, but the workflow is easier to follow.
* **Fan-in.** A workflow instance does one thing at a time, so `Task.WhenAll` never makes you think about concurrent
  replies. A saga's replies can arrive at the same moment, so you make it an [actor](/guide/durability/actors) or route
  its replies through partitioned queues. See [Fan-Out, Fan-In and Sizing](/guide/durability/saga-fan-in).
