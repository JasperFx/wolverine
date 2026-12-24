# #5669 investigation: parent and child saga links

2026-11-23. Read on `origin/main` at `4a1be49e5` (7.0.0-beta.2 bump). Nothing built or run. Every claim
below comes from reading the code, so the design parts are a sketch to try in a spike, not tested results.

## Summary

- **It can be built, in 7.1, with no breaking change and no schema change in any saga store except EF Core.**
  Wolverine 7.0 already has most of the machinery: a saga that asks for `Fault<T>` gets a reply-to header
  stamped on what it sends (GH-5553), Wolverine files framework messages like `UndoReply<TSaga>` under a saga
  with synthetic handler calls (GH-5673), and the saga state 7.0 added (`CompletedAt`, `LatestTimeoutIds`,
  `CompensatingSaga.Status`/`UndoStack`) rides in the saga body. The parent link is the same kind of thing.
- **The child stores the link and the parent tracks its children. Nothing has to be queried by parent id.**
  That's what keeps the schema unchanged: the lightweight saga tables can't filter on saga members today
  (`PagingOnly`), so a query-by-parent design would need a new column and index on every RDBMS table.
- **One codegen hook covers almost every way a document saga ends.** Completion, compensation, and marking
  `CompensationFailed` all go through `SagaStoreOrDeleteFrame` (or `ConditionalSagaInsertFrame` for a saga
  that completes in `Start`). A "tell the parent" frame just before it sends the notification through the
  same outbox transaction as the save. Event-sourced sagas need the same hook in
  `EventSourcedSagaSupport.AfterHandling` plus a new Wolverine event to carry the link.
- **The hard parts are semantic, not mechanical:** what "failed" means for a child, two parent saga types
  starting the same child type, fan-in on the parent (#5663 is still parked), cross-service routing back to
  the parent, and whether cancellation is automatic.
- **Rough size:** links plus completion/failure notifications for document sagas is about 1,000 to 1,500
  lines of production code plus a provider test matrix. Event-sourced support and the cancellation cascade
  are each a further few hundred lines. Every saga store's gate has to run.
- **My recommendation:** ship the #5666 parent/child pattern page in 7.1 with one small helper (a pending-set
  type with dedupe). Keep the feature parked as the issue says, but with this design attached, so it can be
  built in 7.1 or 7.2 the day someone asks. If you want it now, build phase 1 (links and notifications) and
  leave cancellation for later. The decisions are at the end.

---

## 1. How sagas work today

**Discovery and chains.** One `SagaChain` per (message type, saga type) since GH-5136
(`src/Wolverine/Persistence/Sagas/SagaChain.cs:52-93`; a chain holds exactly one saga type). `DetermineFrames`
sorts the saga's methods into `StartingCalls`, `ExistingCalls`, `NotFoundCalls`, `IdNotProvidedCalls` and
`CompensateCalls` by name (`SagaChain.cs:273-349`; `findByNames` at `:257-271` also accepts the `Async`
suffix). Several saga types can handle one message type, each on its own chain and local queue
(`docs/guide/durability/sagas.md:1597-1606`).

**Starting.** If a message has only `Start` methods, `generateForOnlyStartingSaga` (`SagaChain.cs:494-533`)
calls `Start`, then `SetSagaIdFromSagaFrame` (`:511`) puts the new saga's id on the `MessageContext` so the
cascaded messages carry it, then runs the cascades, and finally runs `ConditionalSagaInsertFrame` (`:531`), which
inserts the saga unless it already completed (`ConditionalSagaInsertFrame.cs:43-50`). A message that can start
or continue goes through `generateCodeForMaybeExisting` (`:418-455`) and `DetermineSagaDoesNotExistSteps`
(`:594-641`).

**Identity.** `DetermineSagaIdMember` (`SagaChain.cs:238-255`) looks on the message for `[SagaIdentity]`, then a
`[SagaIdentityFrom]` name, then `{SagaType}Id`, `{SagaType minus "Saga"}Id`, `SagaId`, then `Id`
(case-insensitive). With no such member, `PullSagaIdFromEnvelopeFrame` reads the `saga-id` header
(`EnvelopeConstants.SagaIdKey`, `EnvelopeConstants.cs:7`; `Envelope.SagaId`, `Envelope.cs:449`; mapped to a
transport header in `EnvelopeMapper.cs:107`) and parses it with the id type's `TryParse`
(`PullSagaIdFromEnvelopeFrame.cs:39-56`). Strong-typed ids need a `TryParse` and a `ToString` that round-trips
(`sagas.md:316-370`).

How the header gets set on outgoing messages (`MessageContext.cs:1617-1619`): an explicit `SagaId` on the
outgoing envelope wins, then the saga id the current handler resolved (`_sagaId`, set by `SetSagaIdFrame`,
`SetSagaIdFrame.cs:45`), then the incoming envelope's `SagaId`.

**Persistence per provider.** The provider's `IPersistenceFrameProvider` supplies load, insert, update, delete
and commit frames:

| Store | How a saga is kept | Where |
|---|---|---|
| Marten, Polecat, Fisher | A document (JSON) | `src/Persistence/Wolverine.{Marten,Polecat,Fisher}/Persistence/Sagas/*PersistenceFrameProvider.cs` |
| Lightweight tables (PostgreSQL, SQL Server, SQLite, MySQL, Oracle) | `id`, `body` (the whole saga as System.Text.Json), `version`, `created`, `last_modified`, `completed_at` | `Wolverine.Postgresql/Internals/DatabaseSagaSchema.cs:59-66`; `Wolverine.SqlServer/Internals/DatabaseSagaSchema.cs:47-70, 116` |
| EF Core | The user's entity mapping, column per mapped property | `Wolverine.EntityFrameworkCore/Codegen/EFCorePersistenceFrameProvider.cs` |
| RavenDB, CosmosDB, Azure Blob, S3 | A JSON document or blob | `*/Internals/*PersistenceFrameProvider.cs` |
| In memory | The object | `InMemoryPersistenceFrameProvider.cs` |
| Event-sourced (`EventSourcedSaga`, Marten/Polecat/Fisher) | A stream plus an inline snapshot | `Persistence/Sagas/EventSourced/` |

Every store saves the saga in the same transaction as the outbox. The lightweight tables enlist their own
transaction (`Wolverine.RDBMS/MessageDatabase.cs:684-696`), and the others go through their session or
`DbContext`.

**Completing.** `MarkCompleted()` sets a private flag (`src/Wolverine/Saga.cs:28-31`). After the handler,
`SagaStoreOrDeleteFrame` deletes a completed saga or updates a live one. A retained type (`[RetainWhenCompleted]`)
is updated with `CompletedAt` set instead (`SagaStoreOrDeleteFrame.cs:35-61`; `Saga.cs:62`). An event-sourced saga
gets a `SagaCompleted` event (`EventSourcedSagaSupport.cs:21`, emitted by
`AfterEventSourcedSagaHandlingFrame`, `EventSourcedSagaFrames.cs:91-120`). There is also completion from outside
the handlers, `ISagaStoreDiagnostics.CompleteSagaAsync` (`sagas.md:1076-1110`), which runs no saga code at all.

**Compensating.** A `Compensate(T failed, …)` method is filed as the saga's chain for `Fault<T>`
(`HandlerGraph.cs:835-840`, `SagaCompensations.FindCalls`; `HandlerCall.cs:47-55`). When a saga's own handler
fails for good, `CompensateSaga` (`Compensation/CompensationContinuations.cs:16-111`) builds a `Fault<T>`
envelope and runs that chain inline in a new transaction. It goes through the same load/`CompensateSagaFrame`/
save frames (`SagaChain.cs:664-668`, `CompensateSagaFrame.cs:36-43`). If compensation itself gives up,
`TryMarkFailedAsync` runs the same chain once more with a mark-failed header (`SagaCompensations.cs:419-448`).
`CompensatingSaga` adds `Status` (`Active | Compensating | Compensated | CompensationFailed`), `CompensationLog`,
`UndoStack` and `Unwinding`, all kept in the saga body (`Compensation/CompensatingSaga.cs:27-39, 341-354`). By
default, a compensated saga stays open with `Status = Compensated` (`UndoSequentially(completeWhenDone: false)`,
`CompensatingSaga.cs:130-139`).

**Where could the parent's id and type go?**

- **Envelope.** No header means "parent saga" today. `parent-id` (`EnvelopeConstants.cs:22`) is the
  OpenTelemetry parent (`Envelope.cs:461-465`), so it can't be reused. `saga-id` on a child's *start* message
  already holds the parent's id, because the precedence above copies the sending saga's `_sagaId`. That is
  only a side effect, though. It doesn't name the type, it gets replaced by an explicit `SagaId`, and outside a
  saga it carries whatever saga id was on the incoming envelope. New loose headers, the way `FaultHeaders` does
  it (`FaultHeaders.cs:6-41`), cost nothing on envelopes that don't carry them (see the reasoning at
  `EnvelopeConstants.cs:33-40`).
- **Saga state.** No column holds it today. But adding state to sagas without a schema change is a solved
  problem: `LatestTimeoutIds` sits on `Saga` as `[NotMapped]`, with an EF Core opt-in mapping helper
  (`Saga.cs:70-71`; `CompensatingSagaMapping.MapReplacingTimeouts`, `CompensatingSagaMapping.cs:74-88`).
  `CompensatingSaga`'s members work the same way through `MapCompensatingSaga()` (`:25-67`).

## 2. `StartChild(...)`

**What it has to do:**

1. **In the parent.** A `StartChild` call returns the child's start message wrapped in an `ISendMyself`
   (`ISendMyself.cs:10`), the same idea as `UndoSequence : OutgoingMessages` (`UndoStack.cs:119`). When it is
   cascaded, it sends the message with `DeliveryOptions` that:
   - set an explicit `SagaId` = the child's id, so the parent's id never leaks into the child's `saga-id`
     header. Today that leak is a real hazard for a `StartOrHandle` child whose start message has no id member:
     it would load the *parent's* id;
   - add the headers `wolverine.saga.parent-id`, `wolverine.saga.parent-type` (the Wolverine message type name)
     and `wolverine.saga.parent-reply-to`. The reply-to uses the same "sender" placeholder that `DeliveryOptions`
     resolves once the route is known (`DeliveryOptions.cs:95-108`, GH-5553).

   The call also adds the child to the parent's own child set (section 4). It is an instance method, and a
   static `Start` can call it on the new instance (`rollout.StartChild(...)`), because C# allows that for a
   protected member of the same class.
2. **In the child.** A new `LinkToParentFrame` after the `Start` call, in both starting paths
   (`SagaChain.cs:505-521` and `:609-618`), copies the headers onto the saga's link property. It does nothing
   when the headers are absent, so a child started on its own has no parent, exactly as today.

**Can it be done without a schema change?** Yes, for every store except EF Core, as long as the link is a small
value in the saga body (`SagaParent { Id: string, Type: string, ReplyTo: Uri?, TenantId: string? }`, with the
id kept as a string, which also sidesteps strong-typed id serialization):

| Store | Schema change? |
|---|---|
| Marten, Polecat, Fisher documents | No. It's part of the JSON |
| Lightweight tables (all five databases) | No. It's in `body` |
| RavenDB, CosmosDB, Azure Blob, S3, in memory | No |
| **EF Core** | **Yes, for a saga that opts in**: one JSON text column (or owned-type columns) and a user migration. Ship a `MapChildSaga()` / `MapParentSaga()` helper the way `MapCompensatingSaga()` works, and refuse at startup when the opt-in isn't mapped, as `EFCorePersistenceFrameProvider.cs:51-63` does for `CompletedAt` |
| **Event-sourced sagas** | No table change, but a **new Wolverine event** (`SagaParentLinked`, like `SagaUndoPushed`) and its `Apply` on `EventSourcedSaga` |

If we ever want to *find* children by parent id, then the lightweight tables and EF Core would need a column
and index (the lightweight diagnostics are `PagingOnly` today, `Wolverine.RDBMS/Sagas/DatabaseSagaStoreDiagnostics.cs:134`),
and the document stores would want an index for speed. The design below avoids needing that.

AOT: an app that serializes its sagas with a `JsonSerializerContext` must include the new link type in it.

## 3. Child-to-parent notifications

**Messages.** `ChildSagaCompleted<TChild>` and `ChildSagaFailed<TChild>` carry `ChildSagaId` (a string), an
optional result, and for a failure the reason and `SagaStatus`. **They must not have a member named `Id`,
`SagaId` or `{Parent}Id`.** Otherwise `DetermineSagaIdMember` would pick it as the *parent's* id
(`SagaChain.cs:250-254`). Without one, the parent's chain falls back to the `saga-id` header, which the
notification sets to the parent's id.

**Where the hook goes.** A new `NotifyParentSagaFrame(saga)` is emitted only for a saga type that opted in:

- In `DetermineSagaExistsSteps`, just before `SagaStoreOrDeleteFrame` (`SagaChain.cs:703-708`). That covers
  `Handle`, `Compensate` (the `Fault<T>` chain) and the mark-failed run, because all three use this path.
- In both starting paths, just before `ConditionalSagaInsertFrame` (`:531`, `:625`), for a child that
  completes in `Start`.
- For event-sourced sagas, inside `EventSourcedSagaSupport.AfterHandling` (`EventSourcedSagaSupport.cs:21`).

The frame calls a runtime helper, in the style of `SagaUndo.BeforeHandling`, and does nothing unless:

1. the saga has a parent link,
2. it hasn't already notified (a "notified" flag on the link stops a retained or still-open compensated saga
   from notifying twice), and
3. something ended: `IsCompleted()` (→ completed), a new `MarkFailed(reason)` (→ failed), or for a
   `CompensatingSaga`, `Status` moving to `Compensated` or `CompensationFailed` (→ failed).

The helper sends through the `MessageContext`, so the notification is in the child's outbox transaction: it
is sent if and only if the child's save commits. It goes to the parent's recorded reply-to address when there
is one, and through normal routing otherwise, with `SagaId` and `TenantId` taken from the link.

**Not covered by the hook:** `CompleteSagaAsync` from outside the handlers (CritterWatch, the operator path)
runs no frames. It would need its own call to tell the parent. That's a decision (D12).

**How the parent handles a closed generic.** This already works. A saga method
`Handle(ChildSagaCompleted<DeviceProvisioning>)` is discovered like `Handle(Fault<ReserveInventory>)` is
today (`sagas.md:581-630`). Message type names for closed generics are built from the pretty name
(`WolverineMessageNaming.cs:84-105`), and the default local queue name strips the brackets
(`LocalTransport.cs:23`). #5754 was about a closed generic *handler type* next to another handler for the same
message, which turned the per-handler-type queue name into a bad URI. It was fixed in #5863 (`a3d36e6de`;
`LocalTransport.cs:107-111`). That matters here, because a notification type with two handler types (the parent
saga plus, say, a generic audit handler or CritterWatch relay) gets one queue per handler type.

**Two new problems:**

- **Two parent saga types for one child type.** Both parent types would have a chain for
  `ChildSagaCompleted<DeviceProvisioning>`, and with separated chains both get every notification. The parent
  that doesn't own the child finds no saga and, by default, throws (`DetermineSagaMissingBehavior`,
  `SagaChain.cs:363-386`). Fix: a guard frame on these chains that returns early when `parent-type` names a
  different saga type, and a default of Discard for a missing parent, the same treatment the undo-reply chains
  get (`SagaChain.cs:375`).
- **Bookkeeping before `Handle`.** Before the user's `Handle` runs, the parent's child set is updated. A
  notification for a child that is unknown or already finished is dropped. That gives the pending set and
  duplicate protection for free, which is most of the sample's plumbing (`DeviceRollout.cs:39-59`). It is a
  generated frame next to the handler call, like `SagaUndoFrame.Before`.

If a parent should get notifications without declaring `Handle`, Wolverine can create the chain the way it
creates the chain for `UndoReply<TSaga>` (a synthetic `HandlerCall` on a never-called method:
`SagaCompensations.cs:240`, `CompensatingSaga.cs:144`). I'd leave that out at first.

**Failure to start.** If the child's start message itself fails for good, no child exists to tell anyone. The
parent already hears about it with `Handle(Fault<ProvisionDevice>)`, because GH-5553 stamps the reply-to header
on what a saga sends (`MessageContext.cs:1635-1639`, `SagaFaultReplies.cs`). The child-set bookkeeping should
also treat that fault as that child failing.

## 4. Cancellation cascade

**Finding the running children.** The parent tracks them. The child set lives in the parent's body
(`ChildSagas`: child id → child type, reply/destination address, state `Running | Completed | Failed |
Cancelling | Cancelled`). `StartChild` adds an entry, and the bookkeeping frame updates it. There's no query
by parent id (see section 2 for why), so nothing changes in any schema. The cost is that a fan-out of N children
rewrites an O(N) list N times. That's the same sizing problem the evaluation found for fan-in (scenario 5), and
the same advice applies: counters, or chunk into intermediate child sagas.

To track a child, the parent needs its **id at `StartChild` time**. That's natural when the parent makes up the
child's id, as the sample does (`Guid.NewGuid()`, `DeviceRollout.cs:33-34`). `StartChild<TChild>(message)` can
read the id from the message with `DetermineSagaIdMember(messageType, typeof(TChild))`, and
`StartChild(message, childId)` covers the rest. A child that makes up its own id would need a
`ChildSagaStarted<T>` acknowledgement. That adds a race with cancellation, so I'd leave it out.

**Where cancellation is sent.** To the address the start message was routed to. `StartChild` can record it,
because cascades are routed before the parent is saved (the cascade frames come before
`SagaStoreOrDeleteFrame`, `SagaChain.cs:657-708`). That needs a small internal hook to see the routed envelope.
Otherwise it falls back to normal routing of `CancelChildSaga<TChild>`.

**`CancelChildren()`** returns `OutgoingMessages` with one `CancelChildSaga<TChild>(reason)` per running child,
`SagaId` = the child's id, and marks those children `Cancelling`. It is in the parent's transaction, so the
cancellations go out only if the parent's save commits.

**The child's default reaction.** Wolverine adds a chain for `CancelChildSaga<TChild>` to every child saga type,
exactly as it does for `UndoReply<TSaga>`. If the child declares `Cancel(CancelChildSaga<TChild>)` (or a
`Cancel()` with no arguments), that runs. Otherwise the child just calls `MarkCompleted()`. A missing child
(already finished) is discarded. Whether a cancelled child then notifies the parent (`ChildSagaCancelled<T>`, so
the parent can wait for confirmed cancellations, as the trip-booking undo pattern does) is a decision (D8).

**Automatic cascade ("parent close policy").** Off by default, because completing a saga must not start sending
messages it didn't send before. It would come as a new attribute, for example `[CancelChildrenWhenCompleted]`, or
`[ParentClosePolicy(Cancel | Abandon)]`, which reuses Temporal's name.

## 5. Hard parts and risks

- **Fan-in on the parent (#5663).** N children finishing at once means N notifications updating one parent, the
  same conflict the evaluation measured (8 and 9 of 25 replies dead lettered under `IRevisioned` plus retries).
  The feature makes this a little easier and doesn't solve it. The notifications always carry the parent's id as
  `SagaId`, so `UseInferredMessageGrouping()` with global partitioning groups them with no extra work
  (`MessagePartitioningRules.cs:215, 314`; `MessageContext.cs:1627-1631`). A marker interface on the
  notification types (`IChildSagaNotification`) lets `topology.MessagesImplementing<...>()` name them all in one
  line, as the sample does with `IFanInReply` (`Program.cs:64-74` in the sample). You decided not to build a
  per-saga sequential switch for now. Without it, the docs must say the parent needs `IRevisioned` and
  partitioning for any real fan-out.
- **Transactions.** Good by construction. `StartChild` and the child-set entry commit with the parent, the link
  commits with the child's insert, and the notification commits with the child's last save (all through the
  outbox). Delivery is at least once, and the child set makes duplicates harmless. Two gaps:
  `CompleteSagaAsync` (no frames run), and a compensation whose mark-failed save itself fails
  (`SagaCompensations.cs:440-447`), where no notification goes out and the DLQ is the only record.
- **Multi-tenancy.** The child inherits the parent's tenant: outgoing messages take the context's tenant
  (`MessageBus.cs:441, 551-561`). The link should still store the tenant id and the notification should set it
  explicitly. Then a child whose last message arrives without a tenant (a timeout, say, or a message from an
  external system) still reaches the right parent database. Cross-tenant parent and child: not supported, and it
  should say so.
- **Strong-typed ids.** Storing the ids as strings avoids serializer problems. Routing the notification back
  through the `saga-id` header needs the parent's id type to `TryParse` what its `ToString()` produced. That's
  already documented (`sagas.md:316-370`), but a strong-typed id without a `ToString` override would fail
  quietly with `IndeterminateSagaStateIdException`. Worth a startup check for parent saga types.
- **Cross-service.** The closed generic name includes the child type's name, so the parent's service must have a
  type with the same message name (shared contract or alias), like `Fault<T>` today. I expect most uses to be
  parent and child in one service, as in Durable Functions' sub-orchestrations.
- **Serverless and inline modes.** `ServerlessWithOutbox` and `Serverless` have no local queues
  (`DurabilitySettings.cs:40-44`). A local parent/child pair would need an external queue for the notifications.
  Under plain `Serverless` there's no outbox, so a notification can be lost between the child's commit and the
  send. `MediatorOnly` has no messaging at all. Suggest refusing the opt-in at startup in `MediatorOnly`, as #5630
  does for jobs, and documenting the `Serverless` caveat. A parent invoked inline (`InvokeAsync`, an HTTP
  `[Saga]` endpoint) is fine: its `StartChild` cascades go through the outbox as usual.
- **F# codegen.** The new frames need `GenerateFSharpCode`, as `SagaStoreOrDeleteFrame` has. The event-sourced
  path already refuses F#.
- **Breaking-change risk.** New members on the `Saga` base class could clash with user properties named `Parent`
  or `Children` (CS0108 hiding, and the serialized shape changes). Opt-in interfaces avoid that (D2).

## 6. Implementation sketch

**Public API (all new, all opt-in):**

```csharp
// Child: opt in by implementing the interface; Wolverine fills it
public interface IChildSaga { SagaParent? Parent { get; set; } }
public sealed record SagaParent(string Id, string Type, Uri? ReplyTo, string? TenantId) { public bool Notified { get; set; } }

// Parent: opt in by implementing the interface
public interface IParentSaga { ChildSagas Children { get; set; } }

// On Saga (protected, new): usable from Start on the new instance
protected ChildSagaStart StartChild<TChild>(object message) where TChild : Saga;
protected ChildSagaStart StartChild(object message, object childId);
protected OutgoingMessages CancelChildren(string reason);
protected void MarkFailed(string reason);   // completes and tells the parent it failed

// Framework messages
public sealed record ChildSagaCompleted<TChild>(string ChildSagaId, object? Result) : IChildSagaNotification;
public sealed record ChildSagaFailed<TChild>(string ChildSagaId, string Reason, SagaStatus? Status) : IChildSagaNotification;
public sealed record CancelChildSaga<TChild>(string Reason);

// Optional policy
[CancelChildrenWhenCompleted] // on the parent type
```

The sample's parent would shrink to a `Start` that calls `rollout.StartChild<DeviceProvisioning>(...)` per
device, plus two one-line `Handle` methods. The child would lose `RolloutId`, both result records and the
manual result returns. Most of the 3:1 gap would be gone, but the fan-in configuration would still be needed.

**Phases:**

| Phase | Content | Rough size | 7.1? |
|---|---|---|---|
| 0 | #5666 pattern page from the ChildWorkflows sample, and a `PendingSet` helper (below) | Docs plus about 100 lines | Yes |
| 1 | Headers, `StartChild`, `IChildSaga`/`IParentSaga`, `LinkToParentFrame`, `NotifyParentSagaFrame`, parent guard and bookkeeping frames, `MarkFailed`, EF Core mapping helpers, a startup refusal in `MediatorOnly`. Document sagas only | 1,000 to 1,500 lines, plus tests on every saga store (Marten, Polecat, Fisher, EF Core, five lightweight databases, RavenDB, CosmosDB, in memory) | Possible, with no breaking change |
| 2 | Event-sourced sagas: a `SagaParentLinked` event, the hook in `AfterHandling` | 300 to 500 lines | Possible |
| 3 | Cancellation: `CancelChildren`, the synthetic `CancelChildSaga<T>` chain, the child's `Cancel` method, the close-policy attribute, recording the routed address | 500 to 800 lines | Later |
| 4 | CritterWatch: parent and child links in the Saga Explorer, `CompleteSagaAsync` telling the parent | CritterWatch issue | Later |

Everything is new types, new opt-in interfaces, new protected methods and new headers. Nothing changes for a saga
that doesn't opt in, so it meets the "no breaking API changes, new behaviour through new attributes or options"
rule. The one place to be careful is adding protected methods to `Saga`; they could be put on the interfaces as
extension methods instead.

## 7. Would the #5666 pattern plus small helpers be enough?

**The evaluation's verdict** (`SAGAS-VS-DURABLE-WORKFLOWS-EVALUATION.md:168-186, 265`; issue #5669): "Nothing
that a feature must fix; it's the fan-in switch from scenario 5 plus a documented pattern." Child workflows are
listed as "not gaps". Your #5666 scope comment (2026-11-18) asks for a parent/child page covering the parent id,
the result messages, the pending set, and cancelling children by message.

**I agree for now.** Most of the value comes from four things, and three of them need no feature:

1. **The pending set with dedupe.** A small serializable helper, say `PendingSet<TKey>` with `Add`,
   `TryComplete(key)` (false on a duplicate or unknown key), `Remaining`, `IsEmpty`, and counters-only mode for big
   fan-outs. This is the one helper worth shipping. It's about 100 lines plus an EF Core mapping.
2. **Fan-in partitioning.** Already possible: `UseInferredMessageGrouping()` plus `GlobalPartitioned(...)` with a
   marker interface. It's a documentation job (#5663 note, #5666).
3. **Child failing to start.** Already there: `Handle(Fault<StartMessage>)` on the parent (GH-5553).
4. **Late messages after cancel or completion.** Already there: `[DiscardIfSagaMissing]` (used in the sample,
   `DeviceProvisioning.cs:17`).

What only the feature removes is carrying the parent id on every child and defining one result message type per
outcome. That's the line-count gap, but it's only typing and nothing a user can get wrong. The feature becomes
worth building when someone needs cancellation that reliably reaches the running children, or parent/child links
shown in CritterWatch.

## Decisions for Jeremy

1. **Build now or keep it parked?** My recommendation: phase 0 (docs plus `PendingSet`) in 7.1, keep #5669 parked
   with this design attached, and build phase 1 when users ask.
2. **How sagas opt in:** interfaces (`IChildSaga` / `IParentSaga`, recommended), members on the `Saga` base class
   (the `LatestTimeoutIds` way), or an attribute (`[ChildSaga]`) with Wolverine-owned storage.
3. **The child's id at `StartChild`:** required (read from the start message by `TChild`, or passed explicitly;
   recommended), or a `ChildSagaStarted<T>` acknowledgement for children that make up their own ids.
4. **What counts as "failed":** a new `MarkFailed(reason)`, and/or `CompensatingSaga.Status` reaching `Compensated`
   or `CompensationFailed`. Should a compensated child that stays open notify at once, or only when it completes?
5. **The result payload:** none, `object? Result`, or a typed `ChildSagaCompleted<TChild, TResult>`.
6. **A notification for a missing parent:** Discard (recommended, as for undo replies) or Throw like other saga
   messages.
7. **Tracking children in the parent:** the full child set, counters only, or both with a size cap and a warning.
8. **Cancellation:** explicit `CancelChildren()` only, or a parent close policy attribute too. The child's default
   (complete without a word, recommended, or a `Cancel` method). Should a cancelled child confirm with
   `ChildSagaCancelled<T>`? And what happens to a completion that arrives after the parent cancelled that child?
9. **Where notifications go:** back to the parent's reply address, GH-5553 style (recommended, no routing rules
   needed), or normal routing only.
10. **Two parent types starting the same child type:** a guard on the parent-type header (recommended), or refuse
    the combination at startup.
11. **Event-sourced sagas** in the first cut or later.
12. **`CompleteSagaAsync` from outside the handlers** (CritterWatch, operators): should it tell the parent?
13. **Fan-in:** is it enough for the docs to say "partition the notifications", with #5663 still parked, given
    that the feature makes a parent with many children more common?
14. **Durability modes:** refuse in `MediatorOnly`, and allow `Serverless` / `ServerlessWithOutbox` with a
    documented caveat, or refuse those as well.
15. **Jobs:** should `IJob` (#5630 / #5598) report completion to a saga with the same notification shape later, so a
    saga can start a long-running job as if it were a child?
