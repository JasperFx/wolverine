# Sagas, long-running workflows, faults and CritterWatch saga diagnostics: planning notes (2026-11-12)

## Decisions and filed issues (2026-11-12, after discussion)

- **Fault<T> v2:** workstream A is the intended "new mechanism".
- **Schema changes** (`saga_id` on dead letters, index on `last_modified`): the 7.0 alpha is already out, but these can still land before the official 7.0 release.
- **#5415 moved to 7.1.** All new issues go in 7.1; we may still act on them before 7.0 ships.

| Issue | Workstream |
|---|---|
| JasperFx/wolverine#5553 | A: deliver `Fault<T>` to the sender or saga, opt-in per message (includes the phase-0 tests) |
| JasperFx/wolverine#5554 | A: durable `Fault<T>`, written in the same transaction as the DLQ move |
| JasperFx/wolverine#5555 | A: `ExceptionInfo` type hierarchy |
| JasperFx/wolverine#5556 | B: saga compensation, `Compensate(TMessage, TException)`, plus `SagaStatus` and the compensation log |
| JasperFx/wolverine#5557 | E: dead letters record the saga id, plus a filter |
| JasperFx/wolverine#5558 | E: saga `LastModified` index, typed criterion, idle count |
| JasperFx/CritterWatch#1676 | E: search sagas by last changed, idle counts, alert |
| JasperFx/CritterWatch#1677 | E: a saga's dead letters on its page, plus operator actions |
| JasperFx/CritterWatch#1678 | E: saga status, compensation log, Faulted / stuck view, timeline |

Not filed (still open questions): keeping completed document sagas for N days, and the terminal-failure marker (it is open question 2 in #5556).

---

This document is for planning only. It is based on:

- every open Wolverine issue (only 30 are open; 6 touch sagas or workflows)
- the CritterWatch backlog
- the current code on `origin/main` (`598dc971c`) and on CritterWatch `origin/main`
- a web survey of other tools (Temporal, Restate, Dapr, Durable Task Scheduler, Step Functions, Camunda 8, MassTransit, NServiceBus/ServicePulse, Inngest)

Survey claims marked *[unverified]* come from memory, not docs.

---

## 1. What already exists (it changes the starting point)

Three of the topics have more groundwork than the issue list suggests.

| Topic | What is on main today | The gap |
|---|---|---|
| **`Fault<T>`** | Shipped in #2695. `opts.PublishFaultEvents(includeDiscarded, includeExceptionMessage, includeStackTrace)` turns it on, and per-type `PublishFault()` / `DoNotPublishFault()` refine it (`src/Wolverine/ErrorHandling/FaultPublisher.cs`, `WolverineOptions.Faults.cs`). It is raised only when the message is moved to the DLQ (or discarded, if opted in). It guards against a fault of a fault, can redact the exception, and copies the headers. | (a) It is **published through routing only**. Nothing sends it back to the sender of `T` or to the saga that sent `T`; with no route it is logged at Debug and dropped. (b) It is **best-effort and not part of the DLQ transaction**; the doc comment says a crash between the DLQ insert and the publish loses it. (c) `ExceptionInfo.Type` is a single string, so a receiver cannot match on an exception's base type. (d) **No test covers a saga handling a `Fault<T>`.** |
| **Saga last-modified** | #5345 (7.0, merged 11/11) added `Saga.LastModified`, stamped by every saga store. Lightweight Postgres has a `last_modified` column, and Marten maps it from `mt_last_modified`. | CritterWatch's "Stuck sagas…" preset (`sagaInstanceRead.ts:stuckSagaQuery`) predates it. The operator still types a member name, and the preset builds a free-text `Where` (`LastModified < "…"`). I did not find an index on `last_modified`. |
| **Querying saga instances** | #5296: `ISagaStoreDiagnostics.QuerySagasAsync` with `Where`, `OrderBy` and paging, and capability flags per store. CritterWatch 1.2 shipped the Saga Explorer: instance page, query, derived state-machine view, MCP saga tools (#1523, #1528–#1530). The instance page lists pending timeouts and scheduled messages for the saga id. | The instance page has **no linked dead letters or faults**: `DeadLetterEnvelopeQuery` has no SagaId filter and the dead-letter tables have no saga id column. **Completed sagas are deleted**, so there is no history of finished or compensated instances. |

How a saga finds its id on a `Fault<T>` today: `Fault<T>` has no `Id`/`SagaId` member, so `SagaChain` falls back to `PullSagaIdFromEnvelopeFrame`. `MessageContext` copies the failing envelope's `SagaId` onto outgoing envelopes, including the fault. In theory, then, `Handle(Fault<ReserveInventory>)` on the saga that sent `ReserveInventory` already correlates by header. Before building anything on it we need a test that proves this, locally and across two services.

---

## 2. Backlog inventory

### Wolverine (open)

| # | Title | Milestone | Role in this plan |
|---|---|---|---|
| **#5415** | First-class event-sourced sagas on Marten/Polecat/Fisher | **7.0** | Audit trail and "state at step N" through time travel; also gives a history of completed sagas |
| **#5405** | Durable workflow-as-code compiled to sagas | 7.1 | The new syntax. Jeremy's comments put compensation (no routing slip) and long-running jobs (hosted on `IAgent`, perhaps virtual actors) inside it |
| **#4484** | Infer saga id from the `saga-id` header (inferred message grouping), incl. `Fault<T>` | 7.1 | Partitioned sagas plus faults; George's `IdNotProvided` hook idea |
| #5402 | Sequence-aware dead lettering | 7.1 | A saga on a partitioned endpoint should park its group on failure; overlaps with compensation |
| #5403 | WolverineFx.Analyzers | 7.1 | Saga identity rules; later, compensation-signature rules |
| #4226 | AI agents, conversation as a saga | 7.1 | Later consumer of #5405 |

### CritterWatch (open, related)

| # | Title | Milestone | Role |
|---|---|---|---|
| #1654 | Gate console reads of business data like their MCP twins | 1.3 | Saga state is business data; any new saga page or action goes behind it |
| #1668 / #1669 | Conversation retention by time and trace-provider mode | 1.3 | The saga timeline's message half comes from conversations |
| #1633 | Workflow: does the handler-only fallback read as a complete model? | 1.3 | Will matter once #5405 workflows exist |
| #1458 | Scheduled messages by GroupId | 2.0 | Relevant if saga timeouts get grouped |

**Nothing open in either repo covers** compensation by exception type, sending faults back to the originator, a saga status beyond completed/not completed, linked dead letters per saga, or a first-class last-modified filter. Each of those would be a new issue.

---

## 3. Proposed workstreams

### A. `Fault<T>` v2: send it back to the originator

The existing `Fault<T>` is a broadcast. The new mechanism should be about **who receives it** and **whether it is durable**.

1. **Routing in priority order, as MassTransit does:**
   1. an explicit fault address on the envelope (new header, e.g. `wolverine.fault.reply-to`, set through `DeliveryOptions.FaultTo(uri)`)
   2. the saga that sent `T` (envelope `SagaId` plus the endpoint the saga lives on)
   3. the sender's reply endpoint (`ReplyUri`)
   4. routing (today's behaviour)

   A message a saga sends would carry its fault address automatically. That is what makes "the saga hears about its step's failure" work across services without a routing rule for each `Fault<T>`.
2. **Opt-in at the sending side, per message.** For example, `bus.SendAsync(cmd, new DeliveryOptions().ReturnFaultTo...)`, or automatically for saga-sent messages once a saga declares a `Fault<T>` handler. The receiving service then emits the fault even if `PublishFaultEvents()` is off globally, but only to the requested address. This avoids fault storms to topics nobody reads.
3. **Durable emission.** When the receiving endpoint is durable and the DLQ is the database, write the fault into the outbox **in the same transaction as the DLQ move**. Keep best-effort only for non-durable endpoints. That closes the gap the doc comment admits to. For sagas the fault is a workflow signal, not telemetry, so it must not be lost.
4. **`ExceptionInfo` gains the type hierarchy** (`IReadOnlyList<string> TypeHierarchy`, or `Is(string typeName)`). This is additive, and lets a remote receiver match `OutOfStockException : InventoryException` by base type. Workstream B needs it.
5. **Fields MassTransit has and we lack:** `FaultId` and `FaultedMessageId` (we put the id in a header today), plus the node or host. These are cheap to add; we need to decide whether they go on the record (a breaking change for anyone constructing `Fault<T>` positionally) or stay headers only.
6. **#4484 piece:** inferred grouping reads `saga-id` from the header, plus the `IdNotProvided` hook. A fault for a message the saga never sent arrives with no saga id; today that throws `IndeterminateSagaStateIdException`. The hook lets the saga ignore it or handle it.

### B. Saga compensation by exception type and message

A saga sees two kinds of failure:

- **(1) Its own handler throws.** The saga's `Handle(PaymentReceived)` fails after retries.
- **(2) A step it started fails downstream.** It sent `ReserveInventory` and some other handler failed; this reaches the saga as a `Fault<ReserveInventory>` (workstream A).

Both should be expressed the same way, as **convention methods on the saga, selected by message type and exception type**:

```csharp
public class OrderSaga : Saga
{
    // (1) or (2): ReserveInventory failed with OutOfStockException (or a subclass), after retries were exhausted
    public object[] Compensate(ReserveInventory failed, OutOfStockException ex)
        => [new CancelOrder(Id), new NotifyCustomer(Id, "out of stock")];

    // (2) Fallback for any other failure of that step; the remote exception arrives as ExceptionInfo, not as a live Exception
    public RefundPayment Compensate(ReserveInventory failed, ExceptionInfo ex) => new(Id);

    // Catch-all for the saga
    public void Compensate(object failed, ExceptionInfo ex) => MarkCompleted();
}
```

The design choices to discuss:

- **Built on the existing failure pipeline.** `SagaChain` turns each `Compensate` method into a `FailureRule`, ordered most-specific exception first, then by message type, then the fallback, the same ordering as `OnException<T>`. Its new continuation runs **after** the chain's retry rules are exhausted. Retry first, then compensate, as in Temporal, Restate and Step Functions.
  - Optional, Restate's lesson: a marker such as an `ITerminalFailure` interface or a `[Terminal]` attribute on the exception type. It skips retries and goes straight to compensation, so business refusals are never retried.
- **Execution.** The failed transaction rolls back. The continuation loads the saga **fresh in a new transaction**, calls `Compensate`, persists the saga and cascades the returned messages through the outbox.
  - Should the original envelope still go to the DLQ? Default: yes, tagged "compensated". Option: discard once compensated.
- **Matching by exception type for case (2)** uses `ExceptionInfo.TypeHierarchy` (workstream A.4). An `Exception` parameter on a method that serves remote faults matches by name and gets an `ExceptionInfo`. Rehydrating exceptions across the wire is not worth doing.
- **When compensation itself fails:** retry under its own policy. Then flag the saga `CompensationFailed` and dead-letter. Never loop compensation into compensation.
- **Visible state.** Sagas only have `IsCompleted()` today. We could add an opt-in `SagaStatus` (`Active | Compensating | Compensated | CompensationFailed`) and a small compensation log (step, exception type, outcome, timestamp) on the base `Saga`. Both are stored in the saga body, so no schema change for document stores or lightweight JSON. They give CritterWatch a "faulted / compensating" filter (workstream E).
- **Ordering of multiple completed steps (LIFO).** A hand-written state-machine saga already knows its steps, so the method set above is enough. An automatic undo stack belongs to the workflow syntax (workstream C), where `ctx.OnFailure(...)` per step compiles down to this same primitive.

**Recommendation:** build B's primitive on plain `Saga` first (7.1). Make #5405's `OnFailure` and #5415's event-sourced saga reuse it rather than each growing their own.

### C. Long-running workflows: the new syntax (#5405)

#5405 already states the right model: **steps are memoized and stored, not replayed**. That sidesteps Temporal's determinism rules, and every `await` on `IWorkflowContext` becomes a saga state. The survey adds the following:

- **`WaitForAsync<T>(timeout)` returns the message or a timeout result.** Durable Functions throws `TaskCanceledException` on timeout, which reads badly; we should return a result instead. Underneath it is a `TimeoutMessage` plus a saga handler.
- **Compensation in the syntax.** `ctx.OnFailure(step, undo)` is **registered before the step runs**, as Restate does, so a crash between the step succeeding and the confirmation arriving still compensates. It runs in LIFO order and compiles to workstream B.
- **Versioning in-flight instances** is the hard part every tool struggles with.
  - Stamp each instance with a definition hash and step index.
  - At startup, refuse or flag instances whose definition changed under them (CritterWatch can list them).
  - Worker or version pinning (Temporal Worker Versioning) does not fit Wolverine.
  - An explicit `[WorkflowVersion(2)]` plus keeping the old generated saga class for draining instances does fit, because the generated saga is readable code.
- **Replay testing:** a Bobcat or test helper that runs a recorded saga history through the new definition.
- **Hosting long jobs** (progress, cancel, resume) on `IAgent`, per Jeremy's comment. This is a separate slice from the syntax; keep it out of the first cut.
- **Event-sourced storage (#5415)** would make every workflow step an event, so a workflow's timeline comes from the store for free. Settle the order of #5415 and #5405 early. Building #5405 to persist through `ISagaStorage` keeps it independent of #5415.

**First cut**, as #5405 suggests: a codegen spike that turns one static `[DurableWorkflow]` method into a readable saga class. It would cover: send, `InvokeAsync`, `WaitForAsync` with timeout, `OnFailure`, no loops across awaits. No new runtime.

### D. Event-sourced sagas (#5415)

Unchanged from the issue, plus two cross-links:

- **Compensation:** `Compensate` methods (B) return events to append, the same way `Handle` methods do.
- **Completed-saga history:** the stream outlives completion, so CritterWatch can list finished, compensated and failed sagas. Document sagas cannot, because they are deleted.

**Milestone question:** #5415 is the only item here in 7.0. It counts against the gate of fewer than 10 open issues before an alpha. By the 11/11 triage rule ("additive work that doesn't need the 7.0 major") it is additive (a new base class), so it could move to 7.1.

### E. CritterWatch saga diagnostics

What the survey shows others do well:

- Temporal: search attributes, saved views, a "task failures" view, reset.
- DTS: a created-time window, tags, raise-event and terminate with a reason, Flow and Timeline tabs.
- ServicePulse: failures grouped by exception type and endpoint.
- Camunda Operate: edit variables, then retry.

The usual gaps: a last-updated filter, failures linked from the instance page, and attempts recorded as well as successes (SagaAudit only records successes). CritterWatch can fill those gaps.

1. **Last modified as a first-class filter** (Jeremy's explicit ask):
   - Remove the operator-typed member now that `Saga.LastModified` is universal.
   - Add a "Last changed" before/after/between picker and a sortable column, defaulting to oldest first for the stuck view.
   - Add a per-type "idle for more than N" count on the Saga Explorer catalog.
   - Wolverine side:
     - Either a typed criterion (`ModifiedBefore/After` on the saga query, or `DocumentQueryOptions` in JasperFx) instead of string `Where`, so stores that cannot filter on members can still filter on the column.
     - A cheap `CountIdleAsync(type, olderThan)` on `ISagaStoreDiagnostics` for metrics and alerts.
     - An **index on `last_modified`** for the lightweight stores. That is a schema change; check whether 7.0 can still take it before the alpha.
2. **Alert rule** "sagas of type X idle for more than N" in the CritterWatch alerts surface.
3. **Linked failures on the instance page.** Dead letters and faults for this saga id. This needs a Wolverine change: a `saga_id` column on the dead-letter tables (7.0 schema window again) and a `SagaId` filter on `DeadLetterEnvelopeQuery`. Then a "retry this saga's dead letters" action.
4. **Status filters:** Faulted, Compensating, CompensationFailed, from workstream B's `SagaStatus`. Add a predefined "Faulted / stuck" saved view, as Temporal does. Saved views should be server-side and per-user, not only in the browser.
5. **Operator actions**, all audited and gated (#1654):
   - send a message to the saga (DTS "raise event", with a picker from the saga's handled messages)
   - fire a pending timeout now
   - mark completed or terminate with a reason
   - retry linked dead letters
   - later, and carefully: edit state (Camunda-style) and reset to step N (event-sourced or workflow sagas only, through time travel)
6. **Timeline:** merge conversations (messages in and out, including **failed attempts**) with state over time. For event-sourced sagas, state over time comes from time travel per #5415's comment.
7. **Searchable saga members:** `[SagaSearchable]` (or reuse a descriptor) to promote members to columns and filters, like Temporal search attributes. Lower priority.
8. **Workflow (#5405) instances:** show the current step index, the definition version or hash, and a flag for "definition changed under this instance".

---

## 4. Suggested sequencing

| Phase | Wolverine | CritterWatch |
|---|---|---|
| **0: prove the base** | Tests: a saga handling `Fault<T>` locally and across two services (by header); document what happens today | none |
| **1: 7.0 schema window** (only if still open) | `saga_id` on dead letters, an index on saga `last_modified`, `ExceptionInfo` type hierarchy (additive) | none |
| **2: Faults v2 + compensation (7.1)** | A1–A3, A6 (#4484 folded in), B with `SagaStatus` and the compensation log | Last-modified picker, idle counts and alert; status filters; linked dead letters; first operator actions |
| **3: Event-sourced sagas** | #5415 (7.0 or 7.1, to decide) | Timeline with state over time; completed-saga history |
| **4: Workflow syntax** | #5405 codegen spike, then `WaitForAsync`, `OnFailure`, versioning stamp | Step and version view, "definition changed" flag |
| **later** | Long jobs on `IAgent` / virtual actors; #4226 | Edit state, reset to step |

Phase 2 is the core of what was asked for. A and B depend on each other: compensation for downstream steps needs faults that reliably reach the saga.

---

## 5. Questions to settle in discussion

1. **"New mechanism" for `Fault<T>`:** is it what A describes (send back to the originator or saga, durable, opt-in per send)? Or did you have a different shape in mind, given that `Fault<T>` already ships?
2. **After compensation**, should the original envelope still be dead-lettered (tagged) or discarded?
3. **A `SagaStatus` on the base `Saga`:** acceptable as opt-in and additive, or should it be a separate base class or interface?
4. **Terminal-failure marker** that skips retries and compensates immediately: worth having?
5. **The 7.0 schema window:** can `saga_id` on dead letters and an index on `last_modified` still go in before the alpha, or do they wait for an opt-in migration in 7.x?
6. **#5415 in 7.0 or 7.1** (it counts against the fewer-than-10-open gate).
7. **Order of #5415 and #5405:** should workflows persist through the event-sourced saga, or through any `ISagaStorage`?
8. **Completed document sagas:** add an optional "keep completed for N days" (soft delete) so CritterWatch can show finished and compensated instances without event sourcing?
