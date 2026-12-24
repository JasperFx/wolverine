# Wolverine for long-running workflows in .NET: how far the claim holds

Date: 2026-12-16. Background for a blog post.

Evidence:
- The SagasVsDurableWorkflows evaluation in CritterStackSamples, which rebuilt eight Temporal, Restate, Durable
  Functions and Dapr samples as sagas.
- New ports of three of those samples (order approval, money transfer, polling) to NServiceBus 10, MassTransit 8 and
  Akka.NET 1.5, with tests, all green (`SagasVsDurableWorkflows/Comparisons/`, write-up at the end of its
  `EVALUATION.md`; nothing committed).
- Wolverine's own docs: testing (`docs/guide/testing.md`, `docs/guide/testing-with-bobcat.md`), event-sourced sagas and
  saga history (`docs/guide/durability/`), error handling (`docs/guide/handlers/error-handling.md`).
- Vendor docs for Durable Task, Dapr Workflow, Elsa and Temporal (sources at the end).

## Bottom line

| Claim | Holds? |
|---|---|
| Lower ceremony than NServiceBus, MassTransit and Akka.NET | **Yes, measured.** About 234 lines for the three samples against 333 for NServiceBus, 376 for MassTransit and 406 for Akka.NET |
| Lower ceremony than Orleans | Yes, but only because Orleans has no workflow model. Not measured |
| Lower ceremony than Temporal | **Split it.** Less infrastructure, no determinism rules, no replay versioning: yes. Fewer lines for straight-line orchestration: no |
| Best testability | **Defensible against all of them**, if the argument is the whole stack: pure functions, plus tracked sessions through real asynchronous messaging, plus Bobcat's failure telemetry. NServiceBus's `TestableSaga` is a real rival at the unit level, and Temporal at the workflow level |
| Seeing and replaying a workflow's state and intermediate work | **A real differentiator**, through event-sourced sagas: the history is business events in your own store, with time travel and no determinism rules. Not "only Wolverine has history": the engines keep one too |
| Error handling and resiliency | **Ahead for the service as a whole** (dead letter queue with replay, circuit breakers, rate limits, compensation as a feature, outbox). Behind Temporal for long single steps (heartbeats) and for rewinding an instance |
| Managing and observing workflows, actors included, and letting AI agents operate them | **Strong, with CritterWatch 2.0**: saga and actor explorers, stuck and compensation queries, time travel, and an MCP server that can act, with server-side confirmation. Temporal's free UI is the bar to concede, and CritterWatch's MCP and actions are commercial |
| The single best tool for long-running workflows in .NET | **Not as written.** Defensible with a scope: workflows inside your own application and database, with no separate workflow server |

## 1. Ceremony against the messaging frameworks (measured)

These are non-blank lines that aren't comments or `using`s, for the same behaviour and the same tests in each tool. The
Wolverine sagas are trimmed to the ported behaviour.

| | Wolverine | NServiceBus | MassTransit | Akka.NET |
|---|---:|---:|---:|---:|
| Order approval saga and messages | **70** | 97 | 110 | 96 |
| Money transfer saga and messages | **50** | 69 | 90 | 69 |
| Polling saga and messages | **61** | 73 | 81 | 86 |
| Step handlers | 41 | 79 | 71 | 49 |
| Host wiring | ~12 | 15 | 24 | 106 |
| **Total** | **~234** | 333 | 376 | 406 |

Where the difference comes from:

- **NServiceBus.**
  - A saga never learns that a command it sent failed. So a refusal becomes a reply message, and a step worth retrying
    needs a watchdog timeout, which can't say why the step failed.
  - Every message needs a marker interface, and the state lives in a separate saga-data class.
- **MassTransit.**
  - The state-machine DSL: a `State` property per state, an `Event` property per message, and a `CorrelateById` per
    event.
  - Its failure model (`Fault<T>` back to the saga) is as good as Wolverine's.
- **Akka.NET.**
  - There is no saga. A third of the code is a workflow base: persist each message with its arrival time, don't
    re-send on replay, re-arm in-memory timers after a restart.
  - Retries are hand-written, and delivery is still at most once without Akka.Delivery.

What the others give for free, so the blog post can say it:
- NServiceBus drops a message for a completed saga.
- MassTransit and Akka.NET replace a rescheduled timeout, so a stale deadline needs no guard.

## 2. Testability: the argument

There are three layers. Each one alone has a competitor that matches it. The combination is what nobody else has.

**Layer 1: pure functions.**
- A Wolverine saga or handler method takes a message and its state, and returns its decisions as messages. You test it
  by calling it, with no host, no mocks and no test context.
- NServiceBus is the only one of the messaging frameworks that comes close. `TestableSaga` runs a saga with no endpoint,
  and `AdvanceTime` moves a `FakeTimeProvider`. But the test goes through a testable context, and replies have to be
  simulated. `SimulateReply` takes one reply type per command, so a step that can succeed or be refused has to be
  driven by hand.
- MassTransit state machines and Akka.NET actors have no host-free test at all.

**Layer 2: tracked sessions, through real asynchronous messaging.**
- A tracked session sends a message, or an HTTP request through Alba, and waits until every message it caused has
  finished: cascades, retries, compensation, dead letters, scheduled messages that come due.
- It does this through the real handlers, real persistence and the real outbox. With `IncludeExternalTransports()` it
  goes through a real broker (including RabbitMQ fan-out to several queues), and with `AlsoTrack(otherHost)` across
  several services.
- `PlayScheduledMessagesAsync(advanceBy:)` moves virtual time and the app's `TimeProvider` together. It also plays the
  timeouts that new work schedules inside the same window, so a polling test moves four minutes in one call.
- In the ports:
  - NServiceBus has no equivalent, so a separate end-to-end test waited on a `TaskCompletionSource`.
  - MassTransit's harness waits well but can't move time, so its tests shrink the timeouts and wait them out (11 s
    against Wolverine's 3.4 s, which runs against PostgreSQL).
  - Akka.NET's TestKit moves time, but the tests had to step one second at a time and poll the actor.

**Layer 3: Bobcat and its failure telemetry.**
- Specs are written as Given/When/Then over the same tracked sessions.
- When a step fails, Bobcat writes a Message activity report: every envelope of the act, in order, with attempts,
  exceptions and dead letters. Each row carries the message, correlation, causation and saga ids, and the
  OpenTelemetry trace and activity ids. It costs nothing on a green run.
- There are steps for failure across services (`ThenDeadLettered`, `ThenAttempted`, `ThenTheSagaCompensated`,
  `ThenWaitingInTheOutbox`), and for crashes: `GivenTheServiceCrashesAfterItsNextDeadLetter`,
  `WhenTheServiceRestarts`, `GivenTheNextDeadLetterMoveFails`.
- `ThenEventuallyCaused` follows the act's correlation id past asynchronous boundaries (event subscriptions, async
  projections) to the events those append.
- None of the other tools has a test-failure artifact like the activity report.

### Against Temporal, nuanced

The pure-function point is a real advantage, and it isn't the whole story.

**What's true:**
- A Temporal workflow method can't run as a plain function. It awaits `Workflow.ExecuteActivityAsync`, timers and
  signals, so it runs only inside a worker against `WorkflowEnvironment` (the time-skipping test server, or a local
  dev server). Activities are mocked by registering fakes.
- The decision logic of a Wolverine saga is a method you call with a message, and its answer is the messages it
  returns. That's a lower floor, and for business rules it's most of the tests you write.
- Temporal adds a category of test Wolverine never needs: **replay tests**, which check that a code change hasn't
  broken in-flight workflows (nondeterminism). That is a real cost of the replay model, and its versioning (`Patched()`,
  worker versioning) is a design-time cost too.

**What Temporal does well, to concede in the post:**
- The time-skipping environment is mature and high-fidelity. It runs the real orchestration, skips to the next timer
  on its own, and has done that for years. Wolverine's `advanceBy` arrived in 7.0.
- A Temporal test runs the whole workflow, its retry policies and timeouts included, with fake activities, in one
  process and with no database. The Wolverine equivalent needs the database the sagas live in (or the in-memory saga
  store).
- The event history of a test run is a good debugging artifact. Bobcat's activity report is the counterpart, and the
  report is only written on failure.

**Where Wolverine is better, beyond the pure-function point:**
- The saga's state, your business data and the outgoing messages commit in one transaction, so a test sees them as one
  outcome.
- In Temporal, an activity's write to your database is outside the workflow's progress. Making that consistent
  (idempotency keys, outboxes) is the application's job, and Temporal's test server doesn't exercise it.

**Suggested framing:** "Temporal tests the orchestration very well. Wolverine tests the decision as a plain function,
and the orchestration *together with your database and messaging* in one tracked session, with no determinism rules
to test for."

## 3. The other workflow engines

All three replay an orchestration function, as Temporal does, so all three have determinism rules.

| | Durable Task (Durable Functions, Durable Task SDK, Durable Task Scheduler) | Dapr Workflow | Elsa 3 |
|---|---|---|---|
| Model | Orchestrator functions replayed from history, with activities, sub-orchestrations, timers and external events | Orchestrator functions replayed from history (the engine is durabletask-go), with activities and child workflows | An activity graph, built in code or a visual designer; waits are bookmarks |
| Infrastructure | Azure Durable Task Scheduler (Dedicated GA Nov 2025, Consumption GA Mar 2026), Azure Storage or MSSQL backends, a local emulator | The Dapr sidecar plus its scheduler and placement services, and a state store | Elsa server: persistence (EF Core and others) and a runtime; MassTransit for distributed dispatch and messaging activities |
| Determinism rules | Yes | Yes (`context.CurrentUtcDateTime`, `NewGuid` on the context, no I/O in the orchestrator) | No replay of your code, but the workflow is a definition the engine interprets |
| Unit tests | Mock `TaskOrchestrationContext` (Moq), per Microsoft's docs | Mock `WorkflowContext` and the Dapr client; no official in-process harness found | Elsa's guidance: test that a wait creates its bookmark and the resume, through the real boundary; check persisted state |
| Integration tests | `Microsoft.DurableTask.InProcessTestHost`: an in-memory engine in the test process. A community library reports its timers run in real time; I couldn't confirm a time-skipping option | Against a real sidecar (Testcontainers, the Dapr CLI or Aspire) | A host with real persistence; in-memory runtime storage won't prove restart recovery |
| Virtual time in tests | Not found in the official .NET SDK | No | No |
| Querying a running instance | Custom status plus the instance query API | The workflow state API | The instance and bookmark tables, the Elsa Studio UI |
| Consistency with your own database | Activities, so idempotency or an outbox is on you | Activities. Dapr's outbox is tied to a Dapr state store, not your EF Core or Marten data | Activities |
| Visibility | Durable Task Scheduler dashboard | Through Diagrid or the Dapr APIs | Elsa Studio: a designer plus instance journals. Its strongest feature |

How to place each one in the post:

- **Durable Task.** It is Microsoft's answer and the most likely "why not just use that". It is Azure-centred (the
  scheduler is an Azure service), and has the same replay model and determinism rules as Temporal. It now has an
  in-process test host, but I found no virtual time.
- **Dapr Workflow.** The sidecar architecture is the cost: every test beyond a mocked unit test needs the Dapr runtime.
  It does bring pub/sub and an outbox, so it's the one rival here that partly covers messaging as well.
- **Elsa.** A different audience: workflows that business users see or edit in a designer, and BPM-style processes. It
  isn't really competing for "code-first workflows a developer writes and unit tests". It also depends on MassTransit
  for its distributed runtime, and MassTransit v9's commercial licence has been discussed in Elsa's own repository.

## 4. Event sourcing: replaying a workflow and seeing its intermediate work

**What Wolverine 7 has:**
- **Event-sourced sagas.** `EventSourcedSaga`, on Marten, Polecat or Fisher, is a saga whose state *is* its own event
  stream. `Start`, `Handle` and `Compensate` return events, which Wolverine appends, and messages, which go out through
  the outbox. The state is rebuilt from the events with `Apply` methods and kept as an inline snapshot.
- **Compensation is in the stream too.** `SagaCompensating`, `SagaCompensated`, `SagaCompensationFailed` and
  `SagaCompleted` are appended in the same transaction as the work, so `Status` and `CompensationLog` can be rebuilt
  at any step.
- **History and time travel.** `ISagaHistoryDiagnostics.ReadSagaHistoryAsync` pages through the stream (version,
  timestamp, type, body). `ReadSagaAtAsync(id, version)` and `ReadSagaAtAsync(id, timestamp)` return the saga as it was
  at that point. CritterWatch builds its saga timeline and "state at step N" view on these.
- **Document sagas can record history too.** `[RecordSagaHistory]` (or `opts.Policies.RecordSagaHistory()`) writes a
  row per message the saga handled, in the saga's own transaction. Each row has the method that handled it, the
  outcome (`Started`, `Continued`, `Completed`, `Compensated`, `NotFound`) and the messages it sent. That gives a
  timeline without time travel, and the saga's dead letters carry its id so they land on the same timeline.

**Why this matters for a long-running workflow:**
1. **"Where is order 123, and how did it get there?"** The answer is the stream: the business events in order, with
   the state after each one. That's the question an operator or a support person asks most.
2. **The history is business data, not engine data.** The events are `PaymentConfirmed` and `ItemsReserved` in your
   own event store, so you can:
   - query across every workflow with SQL or LINQ ("orders waiting for approval for more than a day");
   - project them into read models and dashboards;
   - forward them to other services through event forwarding or subscriptions;
   - keep them as the audit trail.
3. **Replay without determinism rules.** Rebuilding the state runs `Apply` methods over events. It doesn't re-run the
   workflow code, so changing the code doesn't break replay. Events evolve with the event store's own versioning and
   upcasting, which is a well-known problem with known tools.
4. **Reproducing a production workflow in a test.** Copy a stream's events into a Bobcat spec with
   `GivenEvents<TSaga>(id, ...)`, then act on it: the workflow is in exactly the state it was in production. Bobcat
   also has `WhenTheSagaHistoryIsRead`, `WhenTheSagaIsReadAtVersion` and `ThenTheSagaSnapshot` for asserting on the
   history itself.
5. **Retention without losing history.** A completed saga's stream is archived, never deleted (`[RetainWhenCompleted]`,
   `[ArchiveWhenCompleted]`), and stream compaction is there for streams that grow large.

**Be fair to the engines:**
- Temporal, Durable Task and Dapr Workflow also keep a complete, replayable history of every instance, and their UIs
  show it step by step. Temporal can download a production history and replay it in a test (`WorkflowReplayer`).
- The difference isn't *having* a history. It's what the history is and where it lives:

| | Wolverine event-sourced saga | Temporal | Durable Task | Dapr Workflow |
|---|---|---|---|---|
| What the history records | Your business events | Engine events: activity scheduled and completed, timer fired, signal received, with payloads | Engine events, the same idea | Engine events, the same idea |
| Where it lives | Your own event store (Marten, Polecat, Fisher), next to your other data | Temporal's persistence (Cassandra, PostgreSQL, MySQL, or Temporal Cloud) | Azure Storage, MSSQL, or the Durable Task Scheduler | The Dapr state store |
| Querying across instances | Anything the event store can query, plus projections | Visibility queries over search attributes you register | Instance queries by status, time and custom status | The workflow management API, per instance |
| State at step N | `ReadSagaAtAsync(version)`, and CritterWatch | Reconstructed by replaying the workflow code in a test or the UI | The same | The same |
| What replay costs | `Apply` methods over events: no determinism rules | Re-running the workflow code: determinism rules, `Patched()` | Determinism rules | Determinism rules |
| Using the history for other things | Projections, subscriptions, forwarding, audit | Exporting the history; not a domain event stream | No | No |

**Caveats to state in the post:**
- Event-sourced sagas shipped in 7.0. They need Marten, Polecat or Fisher, and have 7.0 limitations: no
  `IdNotProvided`, no DCB in the saga's own handlers, no F# code generation.
- The timeline and state-at-step-N UI is CritterWatch, which is commercial.
- A busy workflow's stream grows, so archiving and compaction are things to plan for.

## 5. Error handling and resiliency, side by side

| | Wolverine | Temporal | Durable Functions / Durable Task | Dapr Workflow |
|---|---|---|---|---|
| Where a retry policy lives | Per exception type, globally, per endpoint, per message type or on a handler: retry, retry with cooldown, scheduled retry with exponential backoff and jitter, requeue | On each activity call (`ActivityOptions.RetryPolicy`), with a default; also on child workflows | On each activity or sub-orchestration call (`TaskOptions.FromRetryPolicy`, or a custom retry handler) | On each activity or child workflow call (`WorkflowTaskOptions` with a `RetryPolicy`) |
| Failures not worth retrying | `[TerminalFailure]` on the exception type; per-database transient-failure classifiers (`OnTransientPostgresFailure()` and others) | Non-retryable error types in the policy, or a non-retryable application failure | A `Handle` predicate on the retry policy, or a retry handler | Catch in the activity and return a value; the policy retries every exception by default |
| How the workflow learns of a failure | `Compensate(step, exception)` or `Handle(Fault<T>)` on the saga, after retries; the fault is sent back to the sender or saga durably, with the dead letter | The awaited activity throws an `ActivityFailureException` into the workflow code | `TaskFailedException` in the orchestrator | `WorkflowTaskFailedException` in the workflow |
| Compensation | `CompensatingSaga`: `Compensate` methods, an undo stack (`PushUndo`, `UndoSequentially`), a compensation log and `SagaStatus`; recorded as events on an event-sourced saga | Hand-written in the workflow: `try`/`catch` and a list of compensations (the Saga sample) | Hand-written `try`/`catch` | Hand-written `try`/`catch` |
| Timeouts for a step | Message execution timeout (`DefaultExecutionTimeout`, `[MessageTimeout]`); saga timeouts with `TimeoutMessage` | Four kinds: schedule-to-start, start-to-close, schedule-to-close, and heartbeat | Durable timer plus `Task.WhenAny`, written by hand | Timers, written by hand; Dapr's resiliency spec covers sidecar calls |
| Long-running steps | No Temporal-style heartbeat for a single handler. Long work is an actor's long-running step, or a saga split into steps | **Heartbeats** with progress details, so a retried activity resumes where it left off | No | No |
| A bug in the workflow code | The message retries, then goes to the dead letter queue. Fix and deploy, then replay it, and the saga carries on | The workflow task fails and **retries until a fix is deployed**; the workflow stalls rather than fails | The orchestration fails; *rewind* (for failed instances, with caveats) re-runs it after a fix | The workflow fails; rerun is a newer operation |
| Parking a failure for an operator | **Dead letter queue**: query, replay, tags, failure groups, a saga's own dead letters, a REST API, expiry; triage in CritterWatch | The failed workflow is the record; **Reset** to an earlier point in the history; terminate, cancel | Failed instances; rewind, terminate, purge | Failed instances; terminate, purge, rerun |
| Circuit breaker | Per endpoint, built in | None in the engine | None in the engine (Polly in your code) | Dapr resiliency spec, for components and service calls; its state is per sidecar and not persisted |
| Rate limiting | Distributed, per message type or endpoint, with time-of-day windows | Task queue rate limits on workers | None in the engine | Dapr middleware for HTTP |
| Pausing on an outage | Pause a listener on an error condition, observable | None per se | None | None |
| Idempotency and consistency with your database | Durable inbox (deduplication) and a transactional outbox in the same transaction as the saga and your data | Activities run at least once; idempotency and the outbox are yours | Activities at least once; yours | Activities at least once; Dapr's outbox only with Dapr state stores |
| Concurrent updates to one instance | Optimistic concurrency with retry; partitioned sequential processing, or actors | One workflow task at a time per instance, by design | One at a time per instance | One at a time per instance |
| Surviving a node crash | Durable inbox, outbox and scheduled store; orphaned work is recovered by the node agents. Covered by the durability chaos rig | The Temporal service keeps the history; workers are stateless | The backend keeps the history | The state store keeps the history |

**Where Wolverine is ahead:**
- Resiliency *infrastructure* for the whole service: circuit breakers, rate limits, pausing a listener, transient
  database classifiers, and a real dead letter queue with replay. The engines leave those to your code or to Polly.
- Failures reach the workflow as data. `Compensate` gets the failed step and its exception, after retries.
- Compensation is a feature, with an undo stack, a log and a status. In the engines it's a `try`/`catch` you write.
- A step's database work, the saga's state and the messages it sends commit together, with inbox deduplication.

**Where the engines are ahead, and the post should say so:**
- **Temporal's activity timeouts and heartbeats** are richer than anything in Wolverine for a long single step: a
  retried activity resumes from its last heartbeat.
- **A workflow code bug stalls instead of failing** in Temporal, and resumes on its own once the fix is deployed. The
  Wolverine equivalent (dead letter, fix, replay) gets the same result, but an operator has to act.
- **Temporal's Reset** rewinds an instance to any point in its history. Wolverine has no equivalent for a document
  saga. An event-sourced saga can be inspected at any version, but not rewound to one.
- **One step at a time per instance** is built into all three engines. Wolverine needs a choice: optimistic
  concurrency with retries, partitioning, or an actor. The fan-in finding in the evaluation is this.

**Suggested framing:** "The workflow engines make the *orchestration* resilient. Wolverine makes the *service*
resilient: retries, circuit breakers, rate limits, a dead letter queue you can replay, and an outbox. It gives the
saga compensation as a feature rather than a `catch` block."

## 6. Operating the workflows: CritterWatch 2.0, and AI agents over MCP

A long-running workflow is mostly *operated*, not written: finding the stuck ones, seeing why, and acting on them. This
is where the workflow engines have been strongest (Temporal's UI above all), and where CritterWatch 2.0 now competes
directly. Sources: the CritterWatch docs (`docs/ui/saga-explorer.md`, `actor-explorer.md`, `workflow.md`,
`docs/integrations/mcp.md`), CritterWatch `main` at 2bcdfcab1.

**Sagas (the Saga Explorer):**
- **A fleet-wide catalog** of every saga in every service. Each row shows its storage, how many messages it handles,
  **open instances idle for more than 2 days**, and, for a `CompensatingSaga`, how many are compensating and how many
  of those failed.
- **Searching instances.** A WHERE and ORDER BY over the saga's own members, run by the service's own saga storage.
  There are presets for **stuck sagas** (unchanged for N days), **compensation status** (Active, Compensating,
  Compensated, CompensationFailed), **Faulted / stuck** and **Compensating > N days**. Searches can be saved per
  operator, and retained completed instances can be included.
- **The shape of a saga.** A sequence diagram drawn from each saga method's description: what it sends, schedules and
  appends, and what its `Compensate` methods undo.
- **Declared against observed.** A **Saga flow** that sets what the saga declares beside what its instances were seen
  to do, with counts on each arrow. One instance can be lit up on it, with its pending timeouts.
- **One instance's story.** Its state from storage, the messages it executed, what it hasn't seen yet, its pending
  timeouts, and every OpenTelemetry trace carrying its id, stitched into one "what happened" sequence that includes
  scheduled re-entries.
- **History.** An event-sourced saga's timeline and **state at step N** (section 4); a `[RecordSagaHistory]` document
  saga's message history; and the saga's own dead letters.

**Actors (the Actor Explorer, new in 2.0):**
- **The actor registry:** each actor's identity (`actor://{alias}/{id}`), its status (Active, Passivated, Completed),
  its slot and the node holding it, its durable reminders, and when it last did anything.
- **Long-running steps,** an import or a projection backfill, with **X of Y progress reported from every node**,
  skipped and failed counts, and a **Stalled** reading after 5 minutes without a report.
- **Controls:** start an actor, stop it, passivate it, cancel its running step, and purge a tenant's actors. Each one
  is checked against its own RBAC capability, audited, and acknowledged by the service. Irreversible ones need a
  reason and the identity typed back.

**The fleet's structure (the Workflow screen):** where a message, event or saga fits across every service, drawn from
the code's structure (*inferred*), from what was seen at run time (*observed*), and both (*confirmed*). It links both
ways with live conversations.

**AI agents over MCP (`CritterWatch.Mcp`):**
- **One MCP endpoint for the whole fleet** (`/api/mcp`, streamable HTTP), next to the per-service servers
  (`WolverineFx.Mcp`, `Marten.Mcp`, `Polecat.Mcp`).
- **Saga tools:**
  - `list_sagas` and `list_saga_instances`, with the same WHERE and ORDER BY search as the console;
  - `get_saga_instance`, which returns state, executed, outstanding and pending timeouts in one call, and says which
    source answered each part;
  - `get_saga_history`, with `atVersion` for an event-sourced saga;
  - `list_saga_failures`;
  - and actions: `send_message_to_saga` and `complete_saga_instance`.
- **Actor tools:** `list_actors`, `get_actor` and `list_actor_steps`, and the actions `start_actor`, `stop_actor`,
  `passivate_actor`, `cancel_actor_step` and `purge_tenant_actors`. Every actor screen and control has an MCP twin.
- **Around them:** dead-letter replay and discard (single, or by failure group), listener pause and restart,
  scheduled-message cancel and reschedule, recurring schedules, projections, tenants and alerts.
- **Safety rails for agents that act:**
  - Every tool declares `readOnlyHint` and `destructiveHint`, conservatively.
  - **The server asks for confirmation** for an irreversible call: the first call changes nothing and returns a
    preview and a token, and only a second call with the token acts. A client set to auto-approve can't skip it.
  - Every action has its own RBAC capability (a grant to stop chaos doesn't let you raise it).
  - A **read-only mode**: investigate, never act.
  - Every action is audited with channel **MCP**, the caller and the client.
  - `get_command_outcome` follows an accepted command to what the service actually did, because "accepted" isn't
    "applied".
  - Errors are structured, and an argument a tool doesn't declare is refused rather than silently ignored.

**Against the rest:**

| | Operations console | Workflow and actor visibility | MCP for agents |
|---|---|---|---|
| **Wolverine + CritterWatch 2.0** | CritterWatch. Read-only monitoring is free, actions and MCP are commercial | Saga catalog, stuck and compensation queries, declared-against-observed flow, per-instance story with traces, event-sourced time travel; actor registry, step progress, stall detection, controls | **Read and act** across the fleet, with server-side confirmation, per-action RBAC, a read-only mode and an audit trail |
| **Temporal** | Temporal Web UI, free and mature; `tctl`/`temporal` CLI; batch operations | Search by status and registered search attributes, full event history, pending activities, stack trace query; signal, cancel, terminate, **reset** | **Official server, pre-release, read-only by default**: inspect executions, history and task queues, with opt-in starting of workflows. Community servers can do more |
| **Durable Task Scheduler** | A dashboard per task hub (Azure, or the local emulator), behind Azure RBAC | Filter orchestrations, inspect status, input and output, drill into sub-orchestrations and activities | None found |
| **Dapr Workflow** | The CLI and workflow APIs; commercial consoles from Diagrid | Per-instance status through the API | None found |
| **NServiceBus** | ServicePulse (failed messages, retries, monitoring) and ServiceControl's API, which captures saga state changes | Failed-message groups and retries; saga state changes from audit data | **Docs only**: Particular's MCP server serves documentation, not live system data |
| **MassTransit** | No first-party operations console found; OpenTelemetry | Through your tracing backend | None found |
| **Akka.NET** | Phobos (commercial OpenTelemetry plus Grafana dashboards), Petabridge.Cmd | Cluster, shard and actor metrics; no workflow view | None found |
| **Orleans** | The community OrleansDashboard; OpenTelemetry | Grain and silo metrics; no workflow view | None found |
| **Elsa** | Elsa Studio: designer and instance journal | Strong for designer-built workflows | None found |

**What the post can say:**
- **"CritterWatch is the only operations console in the .NET space that covers sagas, actors, event-sourced history,
  dead letters and projections in one place, and lets an AI agent operate all of it through MCP with server-side
  safety rails."** That is defensible on what I could find.
- For actors in particular, nothing comparable exists for Akka.NET or Orleans: there, actors are observed through
  metrics, not managed through a registry with controls.

**What to concede:**
- Temporal's UI is free, mature, and has reset and batch operations. Its MCP server is official, though pre-release
  and read-only by default.
- CritterWatch's actions and its whole MCP surface need a commercial licence. Read-only monitoring in the console is
  free.
- Some CritterWatch views are bounded. The saga flow reads the newest 5,000 hops; per-instance traces depend on the
  tracing backend's retention. CritterWatch itself says "not observed is not did not happen".
- Actors and most of the saga views shipped in 2.0, with Wolverine 7.0, so they have weeks of production use, not
  years.

## 7. "You'd still need something like Wolverine"

This is a strong argument, and mostly true, but it varies by engine.

**Why it holds:**
- Temporal, Durable Task and Elsa orchestrate. None of them is an application framework for the rest of a service:
  - no handler pipeline for commands and events;
  - no HTTP endpoints wired to it;
  - no broker integration with retries, error queues and routing;
  - no transactional outbox and inbox around your own database work;
  - no event-sourcing integration.
- Their own guidance pushes every side effect into activities that must be idempotent, and leaves the consistency
  between your database and the workflow's progress to you. Temporal's community forum recommends an outbox to start
  workflows reliably, and idempotency keys for Kafka.
- So a typical Temporal or Durable Task service is three things: the workflow engine, a web framework, and a
  messaging library (MassTransit, NServiceBus, Kafka clients) for events between services.
- **Wolverine is the messaging library you'd pick anyway, and its sagas cover most of what you'd bring the engine
  in for.** That's one tool instead of two, one transaction instead of a dual write, and one test harness.

**Where it's weaker:**
- **Dapr** provides pub/sub, an outbox and state, so a Dapr shop may not need another messaging library. But it gets
  them as a sidecar runtime, not in-process, and its outbox is bound to Dapr state stores.
- **Elsa** already embeds MassTransit for messaging.
- **Temporal** users often say they don't want a message bus. The workflow *is* the integration, and signals and
  Nexus cover cross-service calls. That's true inside one Temporal estate, and it stops being true at the edge, where
  events go to other teams.

**Suggested framing:** "Most teams adopting a workflow engine still need a messaging framework, a transactional
outbox and an HTTP layer. Wolverine is that framework, and for most business workflows its sagas mean you don't need
the second tool."

## 8. Child workflows: how important?

Not very, for the claim.

**What child workflows are for in the replay engines:**
1. **Keeping history small.** A fan-out of thousands of steps in one workflow outgrows Temporal's 50,000-event history
   limit, or slows Durable Functions replays. This reason does not apply to sagas, which have no history to replay.
2. **A separate lifecycle and visibility for each sub-process.** A Wolverine child is already a first-class saga:
   queryable, retained and compensated on its own.
3. **Reusing a sub-process.** Any saga started by a message does that.
4. **Parent-child plumbing:** the result reported back to the parent, and failure and cancellation cascading down
   ("parent close policy"). This is the only part Wolverine actually lacks today. It's what made the device-rollout
   sample about three times the workflow version's length.

**Recommendation:**
- **Don't make 7.2 wait for it.** 7.2 is already held for the ShoppingCart and HotelManagement reviews, and adding a
  feature that touches every saga chain's code generation would lengthen that.
- **Do it as the next saga feature after 7.2.** It's already designed (#5669, decided 12/8: the report to the parent
  carries the child's final state) and spiked (`spike/gh-5669-child-sagas`). The feature list is also where blog
  comparisons will look first: every workflow engine's checklist has "child workflows", and leaving the row blank
  costs more than the feature does.
- **In the post,** say that a child workflow in Wolverine is another saga plus a result message, that a saga has no
  history to split up, and that a parent/child helper is coming. Don't make the argument depend on it.

## 9. Suggested claims for the post

- **"For long-running workflows that live inside your .NET services, Wolverine has the lowest-ceremony coding model and
  the best testing story of any tool, against NServiceBus, MassTransit, Akka.NET, Orleans and the workflow engines."**
  This is defensible. Back it with the line counts in section 1 and the three testing layers in section 2.
- **"And unlike Temporal, Durable Task or Dapr Workflow, there's no workflow server, no determinism rules and no replay
  versioning, and the workflow commits in the same transaction as your data."** True, and it's the real
  differentiator.
- **"With event-sourced sagas, a workflow's history is your own business events: query it, project it, time-travel
  it, and reproduce it in a test, without replaying code."** Defensible; see section 4.
- **"Resilience is built in to the whole service, not just the orchestration: retries with terminal failures, a dead
  letter queue you can replay, circuit breakers, rate limits, and compensation as a first-class feature."**
  Defensible; see section 5.
- **"CritterWatch gives operators, and AI agents over MCP, one place to find stuck sagas, follow an instance's
  story, time-travel an event-sourced saga, watch an actor's import, and act on all of it safely."** Defensible;
  see section 6.
- **Concede, in the post:**
  - Temporal reads better for straight-line orchestration.
  - Temporal and Durable Task have mature history UIs (Wolverine's is CritterWatch, which is commercial).
  - Temporal has the bigger scale story and many languages.
  - Temporal's heartbeats, its stall-until-fixed behaviour for workflow bugs, and Reset are resiliency features
    Wolverine doesn't match.
  - Temporal's operations UI is free; CritterWatch's actions and MCP surface are commercial.
  - Wolverine's saga features (compensation, event-sourced sagas, actors, `advanceBy`) are weeks old.
- **Avoid:** "the single best tool for long-running workflows in .NET", unscoped.

## Sources

- [Unit testing Durable Functions and Durable Task SDKs (Microsoft Learn)](https://learn.microsoft.com/en-us/azure/durable-task/durable-functions/durable-functions-unit-testing)
- [Microsoft.DurableTask.InProcessTestHost (NuGet)](https://www.nuget.org/packages/Microsoft.DurableTask.InProcessTestHost)
- [UnitTestEx (Avanade), the note on real-time timers in the Durable Task host](https://github.com/Avanade/unittestex)
- [Durable Task Scheduler Dedicated SKU GA](https://techcommunity.microsoft.com/blog/appsonazureblog/announcing-azure-functions-durable-task-scheduler-dedicated-sku-ga--consumption-/4465328/replies/4485309), [Consumption SKU GA](https://techcommunity.microsoft.com/t5/apps-on-azure-blog/the-durable-task-scheduler-consumption-sku-is-now-generally/ba-p/4506682)
- [Dapr Workflow .NET SDK](https://docs.dapr.io/developing-applications/sdks/dotnet/dotnet-workflow/)
- [Diagrid workshop solutions (unit tests without the Dapr runtime)](https://github.com/diagrid-labs/dapr-workshop-solutions)
- [Elsa: Testing & Debugging Workflows](https://docs.elsaworkflows.io/guides/testing-debugging), [Long-running workflows](https://docs.elsaworkflows.io/guides/running-workflows/long-running-workflows), [MassTransit activities](https://docs.elsaworkflows.io/activities/masstransit)
- [Elsa discussion #6583 on MassTransit v9 licensing](https://github.com/elsa-workflows/elsa-core/discussions/6583)
- [Temporal .NET testing suite](https://docs.temporal.io/develop/dotnet/testing-suite)
- [Temporal community: starting a workflow in a transaction](https://community.temporal.io/t/what-is-recommended-approach-on-starting-workflow-in-transaction/16248), [Kafka exactly-once with Temporal](https://community.temporal.io/t/thoughts-on-implementing-kafka-exactly-once-messaging-integration/13495)
- [Temporal retry policies](https://docs.temporal.io/encyclopedia/retry-policies), [activity timeouts (.NET)](https://docs.temporal.io/develop/dotnet/activities/timeouts), [detecting activity failures](https://docs.temporal.io/encyclopedia/detecting-activity-failures), [error handling best practices](https://docs.temporal.io/best-practices/error-handling)
- [Durable Task: handle errors and retries](https://learn.microsoft.com/en-us/azure/durable-task/common/durable-task-error-handling), [instance management (rewind, terminate, purge)](https://learn.microsoft.com/en-us/azure/durable-task/common/durable-task-instance-management), [durabletask#811, rewind with retries](https://github.com/Azure/durabletask/issues/811)
- [Dapr: manage workflows](https://docs.dapr.io/developing-applications/building-blocks/workflow/howto-manage-workflow/), [WorkflowTaskOptions (1.16)](https://docs.dndocs.com/n/Dapr.Workflow/1.16.0/api/Dapr.Workflow.WorkflowTaskOptions.html), [Dapr resiliency](https://docs.dapr.io/operations/resiliency/_print/), [workflow access policies (rerun)](https://docs.dapr.io/operations/security/workflow-access-policy/)
- [Temporal MCP server (official, pre-release)](https://github.com/temporalio/temporal-mcp), [Temporal: develop with AI](https://docs.temporal.io/with-ai)
- [Durable Task Scheduler dashboard](https://docs.azure.cn/en-us/azure-functions/durable/durable-task-scheduler/durable-task-scheduler-dashboard)
- [ServicePulse configuration (its docs MCP server)](https://docs.particular.net/servicepulse/how-to-configure-endpoints-for-monitoring), [ServiceControl](https://docs.particular.net/servicecontrol/)
- [Phobos for Akka.NET](https://phobos.petabridge.com/)
- [NServiceBus saga scenario testing](https://docs.particular.net/nservicebus/testing/saga-scenario-testing)
- [MassTransit v9 announcement](https://masstransit.io/introduction/v9-announcement)
