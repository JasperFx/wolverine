# wolverine#5513 plan: store integration consolidation, second half (2026-11-20)

Plan only. No code, PRs or GitHub comments were made. Evidence is from `origin/main` of each repo as fetched on
2026-11-20: wolverine `126a44ab7`, jasperfx `671da122` (3.9.0), marten `40a656901` (master), polecat `d8744374`,
fisher `46d19f4c`. Line numbers are on those commits.

Wolverine main pins JasperFx 3.8.0, Marten 10.0.0-alpha.5, Polecat 6.0.0-alpha.7, Fisher 2.0.0-alpha.4
(`Directory.Packages.props:82-96`). Another worker is moving those to 3.9.0 / alpha.6 / alpha.8 / alpha.6. Everything
below assumes that bump lands first.

## The short version

- The JasperFx contracts #5513 needs are all on JasperFx main already. `ForTenant` arrived in 3.5.0 (#1208), and
  `HasPendingParticipants`, `AddSaveListener`, `AddTransactionParticipant(IDbTransactionParticipant)`, `MetadataContext`,
  `IEventSubscription` / `IEventSubscriptionRegistrar` and `IMessageOutbox` / `IMessageBatch` are on main too. **No new
  JasperFx contract is needed.**
- **What is missing is store adoption.** Every one of those members is a default interface member that throws, and
  Marten and Polecat implement almost none of them. Fisher implements the session hooks but not `ForTenant` or the
  subscription registrar. Until the stores implement them, Wolverine cannot call them. Nobody has filed those store
  issues, and the Stoat plan has no nodes for them.
- Part of #5513 needs no store work and no JasperFx work: an internal per-store adapter, one envelope transaction, one
  session-factory core, and dropping Fisher's reflection. That part is low risk and fits 7.0.
- The outbox-through-hooks bullet and the one-subscription-runner bullet both need new Marten, Polecat and Fisher alphas,
  and they touch outbox correctness and subscription progression. **I recommend 7.1 for those two**, which is where the
  2026-11-11 decision had them. Nothing in them changes public API, so a minor release is fine.
- Two bullets cannot be done as written without breaking public API: `IWolverineSubscription.ProcessEventsAsync`
  taking `IDocumentWriteOperations`, and `MartenOps` / `PolecatOps` / `FisherOps` becoming facades over the core ops.
  Below are the non-breaking versions.
- Wolverine has no public API baseline or ratchet (no ApiCompat, PackageValidation or PublicApiGenerator anywhere in
  `build/`, `*.props`, `*.csproj` or `.github/`). The brief assumes one. Step W0 adds a check.

## 1. Each bullet, now

### 1a. Projection outbox over JasperFx `IMessageOutbox` / `IMessageBatch`

**Done (#5478).** `ProjectionOutboxSource` in core (`src/Wolverine/Runtime/ProjectionOutboxSource.cs`) builds the batch
context for all three stores: tenant, `MultiFlushMode`, ancillary `OverrideStorage`, enlistment. The three
`*ToWolverineOutbox` classes are 28-39 lines each
(`Wolverine.Marten/Publishing/MartenToWolverineOutbox.cs:9`, `Wolverine.Polecat/Publishing/PolecatToWolverineOutbox.cs:23`,
`Wolverine.Fisher/Publishing/FisherToWolverineOutbox.cs:23`).

**Left:** collapsing those three into one class over `JasperFx.Events.Documents.IMessageOutbox`
(`jasperfx src/JasperFx.Events/Documents/IMessageOutbox.cs:43,53`).

| Store | State | Needs |
|---|---|---|
| Marten | `Marten.Events.Aggregation.IMessageOutbox` does **not** derive from the JasperFx one and takes `DocumentSessionBase` (`marten src/Marten/Events/Aggregation/IMessageOutbox.cs:6`). Its `IMessageBatch` is `IMessageSink, IChangeListener`, not the JasperFx batch. | Marten change: derive from the JasperFx interface with a forwarding default member, as Polecat does. |
| Polecat | Derives, and forwards the JasperFx member to its own (`polecat src/Polecat/Events/Aggregation/IMessageOutbox.cs:20`). | Nothing. |
| Fisher | Derives (`fisher src/Fisher/Events/Messaging/IMessageOutbox.cs:17`). | Nothing. |

Even with the Marten change, the store's options still take the store's own `IMessageOutbox` type, so Wolverine still
needs a few lines per store, and the per-store `*EnvelopeTransaction` the batch builds is the real difference (see 1e).
**There is little left to win here.** I'd fold it into W4 (7.1) and not give it its own step.

### 1b. One subscription runner over `IEventSubscription` / `IEventSubscriptionRegistrar`

**Done (#5478):** `SubscriptionMessageContext`, `InlineEventInvoker`, `EventRelay` and the tenant/scope fixes are in
core (`src/Wolverine/Persistence/EventSourcing/Subscriptions/`). The per-store runners are thin, 36-70 lines
(`Wolverine.Marten/Subscriptions/WolverineSubscriptionRunner.cs:17`, `ScopedWolverineSubscriptionRunner.cs:13`, and
the Polecat and Fisher twins).

**Left:** one runner registered through `IEventSubscriptionRegistrar.Subscribe(IEventSubscription, ...)`.

| Store | State |
|---|---|
| JasperFx | `ProjectionGraph<,,>` implements the registrar with a **virtual default that throws** (`jasperfx src/JasperFx.Events/Projections/ProjectionGraph.cs:18,282`). `JasperFxSubscriptionBase.ConfigureFrom(IEventSubscription)` exists (`src/JasperFx.Events/Subscriptions/JasperFxSubscriptionBase.cs:49`). |
| Marten | `ProjectionOptions` does not override `Subscribe(IEventSubscription)` (`marten src/Marten/Events/Projections/ProjectionOptions.cs:26,387` has only its own `ISubscription` overload). Its `SubscriptionBase` already derives from `JasperFxSubscriptionBase` (`src/Marten/Subscriptions/SubscriptionBase.cs:13`). |
| Polecat | No override (`polecat src/Polecat/Projections/PolecatProjectionOptions.cs:21,218`). Its `SubscriptionBase` does **not** derive from `JasperFxSubscriptionBase` (`src/Polecat/Subscriptions/SubscriptionBase.cs:11`). |
| Fisher | No override (`fisher src/Fisher/Projections/FisherProjectionOptions.cs:29,354`). Its `SubscriptionBase` does not derive from it either (`src/Fisher/Subscriptions/ISubscription.cs:64`). |

So all three stores need a `Subscribe(IEventSubscription)` override. The Wolverine runner also needs:

- **The tenant rule.** Marten stamps the database identifier only on multi-database stores (GH-4485,
  `Wolverine.Marten/Subscriptions/WolverineSubscriptionRunner.cs:47-68`). Polecat and Fisher use the session's tenant.
  Both come through the per-store adapter (W1).
- **A store-agnostic envelope transaction**, which needs `AddTransactionParticipant(IDbTransactionParticipant)` on
  Marten and Polecat (see 1e), or the adapter.
- **The cast from `IDocumentWriteOperations` back to the store's type.** The public per-store `IWolverineSubscription`
  hands user code the store's own type: Marten and Polecat `IDocumentOperations`, Fisher `IDocumentSession`
  (`Wolverine.Marten/Subscriptions/IWolverineSubscription.cs:13`, `Wolverine.Polecat/...:10`, `Wolverine.Fisher/...:10`).

The issue's "`IWolverineSubscription.ProcessEventsAsync` taking `IDocumentWriteOperations`" changes a member of three
public interfaces. **That breaks API, so it is out under the 7.0 rule.** See section 2 and decision D4.

### 1c. `Insert` / `Update` / `StoreObjects` and tenant overloads on the core ops; `MartenOps` / `PolecatOps` / `FisherOps` as facades

**Done (#5478):** store-agnostic `DeleteById`, `DeleteWhere`, `ArchiveStream` and `TombstoneStream` on `Storage`
(`src/Wolverine/Persistence/Storage.cs:113-152`, types in `src/Wolverine/Persistence/DocumentSideEffects.cs`). `Storage`
already had `Store` / `Insert` / `Update` / `Delete` (`Storage.cs:26-50`).

**Left:**

- **`StoreObjects` / `StoreMany`** are not on `Storage`. The core `Insert<T>` / `Store<T>` etc. are records shared with
  EF Core, RavenDB and Cosmos DB (`src/Wolverine/Persistence/Insert.cs:12`), so new members there reach every provider,
  not only the document stores.
- **Tenant overloads** are not on `Storage`. JasperFx has `IDocumentWriteOperations.ForTenant`
  (`jasperfx src/JasperFx.Events/Documents/IDocumentWriteOperations.cs:144`), but **its default throws, and no store
  implements it**:
  - Marten declares its own `new ITenantOperations ForTenant(string)` (`marten src/Marten/IDocumentOperations.cs:38`,
    `src/Marten/Internal/Sessions/DocumentSessionBase.cs:430`) with no explicit forwarder.
  - Polecat does the same (`polecat src/Polecat/IDocumentOperations.cs:119`, `src/Polecat/Internal/DocumentSessionBase.cs:797`,
    `NestedTenantSession.cs:286`).
  - So does Fisher (`fisher src/Fisher/IDocumentSession.cs:607`, `src/Fisher/Internal/FisherSession.cs:280`).
  - None of the three compliance fixtures sets `SupportsTenantScopedWrites` (grep is empty in all three).

  jasperfx#1202 is closed and the Stoat node `jfx-storage-fortenant-pending` is marked done, but the dependency is
  **not actually met**: a store-agnostic call to `ForTenant` throws `NotSupportedException` on every store today.
- **Facades.** Each store has about 43 public op types and 4,300 lines across `IMartenOp.cs` (895 lines, 19 public types,
  31 factories), `MartenOps.Documents.cs` (613) and `MartenOps.Events.cs` (287), and the Polecat and Fisher twins. They
  can't become facades over core types without breaking API:
  - `MartenOps.Store<T>` returns `StoreDoc<T>` (`IMartenOp.cs:155`).
  - `IMartenOp.Execute(Marten.IDocumentSession)` is a public interface member (`IMartenOp.cs:24-27`).
  - `DocumentOp.ResolveSession` is `protected` on a public abstract class, so it is surface for subclassers
    (`IMartenOp.cs:851`, `:887`).
  - `ITenantedMartenOp` and `MartenOpExtensions.ForTenant<TOp>` are public (`IMartenOp.cs:35-62`).

  Only the bodies of `Execute` could move, and those differ between stores on purpose. For example, Polecat's
  `StoreObjects` filters nulls (`Wolverine.Polecat/IPolecatOp.cs:505`) and Marten's does not (`IMartenOp.cs:693`).
  One shared body would change behaviour on one store. See D5.
- **Fisher reflection.** `FisherOps` `StoreObjects` still calls `method.Invoke` per document
  (`Wolverine.Fisher/IFisherOp.cs:509`). Fisher implements `IDocumentWriteOperations.StoreObjects` from 2.0.0-alpha.3
  (fisher#581, `src/Fisher/Internal/FisherSession.SharedHooks.cs:153`), and Wolverine pins alpha.4, so the reflection
  can go now. That is an AOT win.

### 1d. Outbox through `AddSaveListener` / `IDbTransactionParticipant`; delete `FlushEnrolledOutboxOnCommit` and the `KeepSaveChangesRunning` participants; `HasPendingParticipants`

**Done (#5484):** one commit sequence, `DocumentSessionOutboxCommit` / `PendingInboxMark`, in
`src/Persistence/Wolverine.RDBMS/Outbox/DocumentSessionOutboxCommit.cs`. The per-store listeners are thin.

**Left, per store:**

| Store | Wolverine side today | Store side today |
|---|---|---|
| Marten | Listener queues mark-handled with `QueueSqlCommand` (`Wolverine.Marten/FlushOutgoingMessagesOnCommit.cs:38`) and the GH-5423 `AssertNotHandledElsewhere` operation (`:46`), both in Marten's own batch. No `KeepSaveChangesRunning` exists on Marten. | No `AddSaveListener`. No `AddTransactionParticipant(IDbTransactionParticipant)`; only Marten's typed `ITransactionParticipant` (`src/Marten/ITransactionParticipant.cs:26`, `DocumentSessionBase.cs:56`). No `DocumentSessionHooks`. |
| Polecat | Listener plus `MarkIncomingAsHandledParticipant`. `FlushEnrolledOutboxOnCommit`, a `ConditionalWeakTable` listener registered on every store's options (`Wolverine.Polecat/FlushOutgoingMessagesOnCommit.cs:53`, registered at `PolecatIntegration.cs:238` and `AncillaryWolverineOptionsPolecatExtensions.cs:356`), because Polecat takes listeners only before a session opens (`IPolecatOutbox.cs:36-40`). `KeepSaveChangesRunning` at `:82`, used at `Publishing/OutboxedSessionFactory.cs:190` and `IPolecatOutbox.cs:40`. | No `AddSaveListener`, no `IDbTransactionParticipant` enlistment (only typed `ITransactionParticipant`, `src/Polecat/ITransactionParticipant.cs:16`, `Internal/DocumentSessionBase.cs:316`), no `DocumentSessionHooks`. |
| Fisher | Listener; `FlushOutgoingMessagesParticipant` for enrolled sessions (`Wolverine.Fisher/FlushOutgoingMessagesOnCommit.cs:47`, `IFisherOutbox.cs:38`); `KeepSaveChangesRunning` at `:74`, used at `Publishing/OutboxedSessionFactory.cs:193`. | **Already done** (fisher#581): explicit `AddTransactionParticipant(IDbTransactionParticipant)` and `AddSaveListener` (`src/Fisher/Internal/FisherSession.SharedHooks.cs:71,113`), and `SaveChangesAsync` honours `HasPendingParticipants` (`FisherSession.cs:767`). |

On JasperFx, `HasPendingParticipants` is on `DocumentSessionHooks` (`src/JasperFx.Events/Documents/DocumentSessionHooks.cs:72`),
`AddSaveListener` on `IDocumentSessionOperations` (`IDocumentSessionOperations.cs:123`) and
`AddTransactionParticipant(IDbTransactionParticipant)` on `IDocumentWriteOperations` (`IDocumentWriteOperations.cs:201`).
All three throw by default.

The issue says "the three `KeepSaveChangesRunning` participants". There are two (Polecat and Fisher); Marten never had
one.

**Marten caveat.** Moving Marten's mark-handled from `QueueSqlCommand` (inside Marten's batched command) to an
`IDbTransactionParticipant` adds one database round trip per handled message. The GH-5423 check would also have to become
a participant that reads and throws, where today it is a batched storage operation. I recommend Marten keep the batched
form behind the adapter (D3).

### 1e. One `OutboxedSessionFactory`; `IMetadataContext` instead of `LastModifiedBy` / `CurrentUserName`; envelope rows through the shared `DbConnection` participant

**Done (#5484):** `DocumentSessionOutboxSupport` has the shared message-store resolution, causation, correlation and user
name (`src/Persistence/Wolverine.RDBMS/Outbox/DocumentSessionOutboxSupport.cs`).

**Left:**

- **Session factory.** The three public `OutboxedSessionFactory` / `OutboxedSessionFactory<T>` classes return
  store-typed sessions, so they stay as public facades (`Wolverine.Marten/Publishing/OutboxedSessionFactory.cs:12,43`,
  and the Polecat and Fisher twins). Their `configureSession` bodies are near-copies:
  - Marten stamps `LastModifiedBy` (`:196`), Polecat `LastModifiedBy` (`:182`), Fisher `CurrentUserName` (`:185`).
  - Marten adds listeners to the open session (`:204-219`); Polecat and Fisher add them to `SessionOptions` before
    opening (`Polecat :117-141`, `Fisher :118-144`) and then add `KeepSaveChangesRunning`.

  All three session classes implement `JasperFx.IMetadataContext` (Marten `QuerySession.Metadata.cs:21-64`, Polecat
  `QuerySession.StorageSession.cs:122`, Fisher `FisherSession.cs:31,2080`), and JasperFx exposes it on the write tier as
  `IDocumentWriteOperations.MetadataContext` (`IDocumentWriteOperations.cs:174`). **The stamping can be unified now with
  no store change.** The listener wiring can't be fully unified until Marten and Polecat have `AddSaveListener` on an
  open session (W4).
- **Envelope rows.** Each store hand-writes its incoming and outgoing insert:
  - Marten: `StoreIncomingEnvelope` / `StoreOutgoingEnvelope` storage operations, queued
    (`MartenStorageExtensions.cs:8-18`, `StoreIncomingEnvelope.cs:28-43`).
  - Polecat and Fisher: their own `StoreIncomingEnvelopeParticipant` / `StoreOutgoingEnvelopeParticipant` with
    hand-written SQL (`PolecatStorageExtensions.cs:11-90`, `FisherStorageExtensions.cs`).

  The shared builders are `DatabasePersistence.BuildIncomingStorageCommand` / `BuildOutgoingStorageCommand`
  (`src/Persistence/Wolverine.RDBMS/DatabasePersistence.cs:71-170`). Polecat's and Fisher's
  `*EnvelopeTransaction` are line-for-line the same apart from the store type (`PolecatEnvelopeTransaction.cs`,
  `FisherEnvelopeTransaction.cs`, both 96 lines). Marten's differs on purpose: its eager-idempotency path opens the
  transaction and relies on Postgres's unique violation (`MartenEnvelopeTransaction.cs:77-113`).
- **Saga history.** GH-5665 (`1176919d8`, this week) added `ISagaHistoryTransaction` to all three envelope transactions,
  through `QueueOperation` on Marten and a `SagaHistoryParticipant` on Polecat and Fisher. A shared transaction has to
  carry it.

### 1f. `IDocumentStoreAdapter` per store (`OpenOutboxedSession`, `Enlist`, `BuildMessageStore`, `IsDuplicateIncoming`)

**Not started.** #5524 added an internal codegen seam, `IDocumentStoreFrameProvider`. Its runtime twin doesn't exist yet.
The duplicate-incoming rule is registered per integration
(`FisherIntegration.cs:72-75` → `SqliteMessageStore.IsDuplicateIncomingEnvelope`, `PolecatIntegration.cs:65`).
`BuildMessageStore` overlaps #5491's `TenantedMessageDatabaseSource<TDatabase>`; the tenant-to-connection step stays per
store because `IEventDatabase` has no connection (#5491 body). **This is the piece that makes everything else cheap, and
it needs nothing from the stores.** I recommend doing it first (W1).

## 2. Constraint check: consumer-facing public API

Nothing in the recommended plan changes a public signature. Public types the work passes through, and how each stays
source- and binary-compatible:

| Public type / member | Plan |
|---|---|
| `Wolverine.{Marten,Polecat,Fisher}.Publishing.OutboxedSessionFactory` and `OutboxedSessionFactory<T>` (incl. the nested public `SessionFactory`) | Keep every constructor and member; bodies delegate to an internal core. Generated handler code calls `OpenSession(context)` / `QuerySession(context)`, so the generated text doesn't change. |
| `IMartenOutbox` / `MartenOutbox`, `IPolecatOutbox` / `PolecatOutbox`, `IFisherOutbox` / `FisherOutbox` (`Enroll`, `Session`) | Keep; `Enroll` body moves into the adapter. |
| `Wolverine.*.Subscriptions.IWolverineSubscription`, `BatchSubscription`, `IPublishingRelay` | **Unchanged.** No change to `ProcessEventsAsync`. A store-agnostic subscription, if wanted, is a **new** core interface (D4), not a changed one. Marten's `SubscriptionVersion` vs Polecat/Fisher's `Version` stays as is. |
| `SubscribeToEvents`, `SubscribeToEventsWithServices`, `ProcessEventsWithWolverineHandlersInStrictOrder`, `PublishEventsToWolverine` extension methods (`WolverineOptionsMartenExtensions.cs:398-560`, `AncillaryWolverineOptionsMartenExtensions.cs:272-417`, twins) | Signatures unchanged. Only the internal registration (W5) changes. The `Action<ISubscriptionOptions>` still reaches the same options. |
| `MartenOps` / `PolecatOps` / `FisherOps` and every op type (`StoreDoc<T>`, `DocumentOp`, `DocumentsOp`, `ITenantedMartenOp`, `MartenOpExtensions`, …) | **Untouched**, apart from dropping Fisher's reflection inside `StoreObjects.Execute`. "Facade" in the strict sense isn't possible without breaking return types (D5). |
| `MartenStorageActionApplier.ApplyAction<T>` (public static, `MartenPersistenceFrameProvider.cs:537-539`) and the Polecat/Fisher twins (`:338`, `:311`) | Unchanged. |
| New core public members (only if D5/D6 say yes) | Additive: new types or new static factories on `Storage`. No new member on an existing public interface. |

**Behaviour changes, each needing a test and a line in the PR:**

1. **Shared row builders write an empty body for a `Handled` incoming row** (`DatabasePersistence.cs:146`). All three
   hand-written writers serialize the body always (`StoreIncomingEnvelope.cs:29`, `PolecatStorageExtensions.cs:43`).
   This affects the eager-idempotency `Handled` copy on Polecat and Fisher (`PolecatEnvelopeTransaction.cs:92`). The rows
   get smaller and nothing reads a Handled row's body for replay, but CritterWatch shows message bodies. D2.
2. **Mark-handled on Marten as a participant** would add a round trip per message (D3). The recommendation avoids it.
3. **GH-5423 handled-elsewhere check on Polecat/Fisher.** Only Marten has it today; #5484 left it as a decision. Giving
   it to Polecat and Fisher is a behaviour change (it refuses a commit Polecat accepts today). D7. Not part of this issue
   unless Jeremy says so.
4. **SaveChanges no-op skip.** Replacing `KeepSaveChangesRunning` with a real participant, plus the store honouring
   `HasPendingParticipants`, must keep "a handler that writes nothing still marks handled and flushes". There is a
   parity test for it in W0.
5. **Subscription progression identity.** A new runner must compose the same `ShardName` (name + version) as the old
   one, or every existing subscription replays from zero on upgrade. W5's upgrade test covers it.
6. **One shared op body** would change Polecat's null filtering or Marten's lack of it (D5: don't).

## 3. JasperFx contract work

**No contract additions are required.** Every member is on JasperFx main (3.5.0+), see sections 1b-1e.

Two **optional, additive** JasperFx 3.x changes would hold all three stores to the same semantics before Wolverine
depends on them:

- **J1: compliance suites** in `JasperFx.Events.ComplianceTests`, gated on new fixture flags, default false:
  - `SessionHooksCompliance`: a listener runs before save and after commit; a participant runs inside the commit
    transaction and rolls back with it; `HasPendingParticipants` keeps a save with nothing else running; a participant
    is refused on a session whose commit the store does not run (the warning at `IDocumentWriteOperations.cs:189-196`).
  - `EventSubscriptionRegistrarCompliance`: subscribe through the registrar; progression is tracked under
    `ShardName.Compose(name, version)`; the filter applies; a failure in `ProcessEventsAsync` rolls back writes with the
    progression row, which is the at-least-once guarantee.

  Today these members have unit tests only against the in-memory store
  (`src/EventStoreTests/Documents/InMemorySessionHookTests.cs`, `src/EventTests/Documents/DocumentSessionHooksTests.cs`).
  There is also a contract-growth ratchet at `src/EventStoreTests/ContractGrowth/abstract-interface-members.txt`; J1 adds
  no interface members, so it stays as is.

**Collision with the marten#6003 (parked slices) worker in JasperFx.Events:** low.

- #6003's design (`PARK-FAILING-SLICE-DESIGN-2026-11-20.md`) touches `AggregationRunner`, `GroupedProjectionExecution`,
  `JasperFxAsyncDaemon`, `SubscriptionAgent` / `SubscriptionExecutionRequest`, dead letters, and
  `ProjectionGraph.Errors` (`ProjectionGraph.cs:83-88`).
- J1 touches only new files under `JasperFx.Events.ComplianceTests/Suites/`, two flags in
  `DocumentStorageComplianceFixture.cs` (next to `SupportsTenantScopedWrites` at `:242`), and the README.
- The only shared files are the fixture and the README, and those collide at merge level, not in meaning.
- The registrar default at `ProjectionGraph.cs:282` is not in #6003's region.

So: start J1 after #6003's JasperFx PR merges, or rebase onto it. Don't hold either one for the other.

Both changes also add rows to the store fixtures. Stores enrol in J1 in their S-steps below.

## 4. Steps

Rules (from WORKER-RULES):

- JasperFx and the stores work in batches with their full local gate under `stoat gate exec … gate-slot-<repo>`, and the
  worker self-merges.
- Wolverine goes through one PR at a time, gated by GitHub Actions, merged with `--merge` only when green.
- Every Wolverine step runs CIMarten (all three shards), MartenSubscriptionTests, CIPolecat (all three shards), CIFisher
  and InMemoryTests. CIEfCore is added where `Wolverine.RDBMS` is touched, and CICodegenTest / CIAotSmoke where frames or
  generated code could move.

### Part A: 7.0, no store or JasperFx dependency

**W0. Parity tests and an API check (S, 1 day).**
- The same scenario class in MartenTests, PolecatTests and FisherTests, written against today's code so it passes
  **before** any change. Scenarios:
  - mark-handled commits with the handler's writes;
  - a failed commit leaves no outgoing rows and the envelope not Handled;
  - a handler that writes nothing still marks handled and flushes (the `KeepSaveChangesRunning` case);
  - an enrolled session (`I*Outbox.Enroll`) flushes once;
  - an ancillary store enlists in its own message store (#5143);
  - ServerlessWithOutbox sends inline (#5016);
  - eager idempotency refuses a duplicate;
  - saga history rides the session (GH-5665);
  - observer hears appends only after commit;
  - subscription tenant rule (Marten multi-db vs single-db, GH-4485).
- An API check: `Microsoft.DotNet.ApiCompat.Tool`, run locally (and in the PR body) against the 7.0.0-alpha.3 packages
  of WolverineFx, WolverineFx.RDBMS, WolverineFx.Marten, WolverineFx.Polecat and WolverineFx.Fisher. It stays a script;
  wiring it into CI is D1.

**W1. Internal `IDocumentStoreAdapter` per store (M, 1 day).**
- An internal interface in `Wolverine.RDBMS`. Members:
  - message-store resolution (typed);
  - `BuildEnvelopeTransaction(session, context)`;
  - `Enlist(session, participant)` over the store's typed participant;
  - `ConfigureOutboxedSession`;
  - `SubscriptionTenantFor(operations)`;
  - `IsDuplicateIncoming`.
- The Marten, Polecat and Fisher integrations implement it with the code they already have. Nothing moves yet; call
  sites go through the adapter. No behaviour change; W0 stays green.

**W2. One envelope transaction (M, 1-1.5 days).**
- `DocumentSessionEnvelopeTransaction` in `Wolverine.RDBMS.Outbox`, for Polecat and Fisher. It writes incoming and
  outgoing rows with `DatabasePersistence.Build*StorageCommand` inside a `DbConnection` participant enlisted through the
  adapter, plus saga history and eager idempotency.
- Delete `PolecatEnvelopeTransaction`, `FisherEnvelopeTransaction` and both hand-written `Store*EnvelopeParticipant`
  pairs.
- Marten keeps its own (queued operations and the Postgres-specific eager path) unless D3 says otherwise.
- Behaviour change 1 (empty body on Handled rows), per D2.
- Suites: as above plus CIEfCore and CIPersistence, since `Wolverine.RDBMS` changes.

**W3. One session-factory core (M, 1 day).**
- An internal `OutboxedSessionConfiguration` that stamps causation, correlation and user through
  `IDocumentWriteOperations.MetadataContext` (`CurrentUserName`), enlists, and decides which listeners apply (fast
  forwarding, append tracking, the GH-4940 concurrent-append hook, mark-handled).
- The three public factories keep their signatures and call it. Listener registration still goes through the adapter
  (open-session on Marten, `SessionOptions` on Polecat and Fisher) until W4.
- Run CICodegenTest so generated code is shown not to move.

**W6a. Fisher `StoreObjects` without reflection (S, 0.5 day; could ride with W3).**
- `IFisherOp.cs:509` calls `IDocumentWriteOperations.StoreObjects`. Add an AOT smoke assertion if one is cheap.

Part A total: about 4.5-5 agent-days, which is 4 Wolverine PRs in series. At the current CI cadence that is about one
week of calendar time.

### Part B: 7.1 recommended (needs store releases)

**S1. Marten 10 batch (M-L, 2 days + `./build.sh LocalGate --framework all`):**
- explicit `IDocumentWriteOperations.ForTenant` forwarders on `DocumentSessionBase` / `NestedTenantSession`, and
  `SupportsTenantScopedWrites = true`;
- `AddTransactionParticipant(IDbTransactionParticipant)` and `AddSaveListener` on an open session, through
  `DocumentSessionHooks`, refusing on `AmbientTransactionLifetime` and a non-batch `ProjectionDocumentSession` (the two
  quiet-drop shapes named at `IDocumentWriteOperations.cs:188-193`);
- `HasPendingParticipants` honoured by the no-op skip in `SaveChangesAsync`;
- `ProjectionOptions.Subscribe(IEventSubscription)` override, through a `SubscriptionBase` adapter using `ConfigureFrom`;
- `Marten.Events.Aggregation.IMessageOutbox : JasperFx.Events.Documents.IMessageOutbox` with a forwarding default member;
- enrol in J1.

**S2. Polecat 6 batch (M, 1.5 days + LocalGate):** the same list, minus `IMessageOutbox`. `SubscriptionBase` either
derives from `JasperFxSubscriptionBase` or the registrar override adapts. `AddSaveListener` on an **open** session is
what removes `FlushEnrolledOutboxOnCommit`.

**S3. Fisher 2 batch (S, 0.5 day + `./build.sh CI`):** the `ForTenant` forwarder, the `Subscribe(IEventSubscription)`
override, and enrolment in J1. The hooks are already there.

**J1. JasperFx 3.10 compliance suites (S-M, 1 day + `./build.sh Test`).** Optional, see section 3 and D8. Lands before S1-S3
so the stores enrol in the same batch.

**R. Releases:** JasperFx 3.10.0 (if J1), Marten alpha.N+1, Polecat alpha.N+1, Fisher alpha.N+1, then one Wolverine pin
bump. That publish is justified under the "publish only when downstream is blocked" rule, because W4 and W5 are blocked.
Coordinate with whoever owns the next pin bump.

**W4. Outbox through the hooks (L, 2 days).**
- One `DocumentSessionOutboxListener : IDocumentSaveListener` and one `MarkIncomingHandledParticipant :
  IDbTransactionParticipant` in `Wolverine.RDBMS.Outbox`, registered through `AddSaveListener` /
  `AddTransactionParticipant`.
- Delete the three `FlushOutgoingMessagesOnCommit` classes, Polecat's `FlushEnrolledOutboxOnCommit` and its two option
  registrations, both `KeepSaveChangesRunning` classes, and Fisher's `FlushOutgoingMessagesParticipant`.
- `I*Outbox.Enroll` uses `AddSaveListener` on the open session.
- Marten's mark emission stays batched inside its adapter (D3). The adapter also carries the projection outbox from 1a.
- Proof: W0 parity green on all three stores, plus the #5143/#5144 regression tests (ancillary drift, double
  mark-handled, `Bug_5423`, the serverless and enrolled-outbox classes).

**W5. One subscription runner (M-L, 2 days).**
- Internal `WolverineEventSubscription : IEventSubscription` (with a scoped variant) registered through
  `IEventSubscriptionRegistrar`. It adapts the per-store public `IWolverineSubscription` (the adapter casts the
  operations back to the store type) and returns one `IDaemonChangeListener` that does the after-commit flush and scope
  disposal.
- Delete the six per-store runners and three `WolverineCallbackForCascadingMessages`.
- Proof:
  - MartenSubscriptionTests and the subscription classes in PolecatTests and FisherTests;
  - a new **upgrade test** per store: run the old runner to a known sequence, swap in the new one on the same database,
    and assert no event is reprocessed and none is skipped;
  - a failure-mid-page test, where progression and outbox rows roll back together and the page is redelivered;
  - one run under `UseWolverineManagedEventSubscriptionDistribution` and one under `DaemonMode.Solo`, so the agent and
    shard names `WolverineProjectionCoordinator` uses are unchanged.

**W6b. Store-agnostic tenant ops (S-M, 1 day, only if D6 = yes).**
- A new additive builder, e.g. `Storage.ForTenant(tenantId).Store(doc)`, returning new side-effect types whose `Execute`
  takes `IDocumentWriteOperations` and calls `ForTenant`. Document stores only; EF Core, RavenDB and Cosmos DB refuse at
  codegen.
- Needs S1-S3.

**W7. Close-out (S, 0.5 day).**
- A "Store consolidation (internal)" note in `docs/guide/migration.md`, saying no API changes and listing the behaviour
  changes accepted above.
- Close #5513 with a table of what landed where.

Part B total: stores about 4 days plus gates, J1 about 1 day, Wolverine about 6.5 days (4 PRs), plus a release round.
About 2-3 calendar weeks.

## 5. Risks and effort

| Risk | Where | Mitigation |
|---|---|---|
| **Outbox correctness**: a mark-handled in the wrong database, flushed before commit, run twice, or lost when the session has no other work | W2, W4 | W0 parity tests first; keep `DocumentSessionOutboxCommit` as the single decision point (it already is); keep Marten batched. |
| **Subscription ordering / at-least-once**: progression and side effects must commit together; a new runner with a different shard name replays everything | W5, S1-S3 | Upgrade and failure-mid-page tests; the J1 registrar suite pins shard name and rollback in every store. |
| **Tenancy**: Marten's GH-4485 rule; the `ForTenant` forwarder must normalise tenant ids the way Marten's own does (#5516 at `DocumentSessionBase.cs:432-436`); database-per-tenant `ForTenant` must refuse a tenant in another database (Marten `InvalidTenantForDatabaseException`, Fisher #415) | W1, W5, S1-S3 | Forward to the store's own `ForTenant`, never reimplement it; the GH-4485 test stays; the J1 tenant-scope facts are already written (#1208). |
| **Solo vs Wolverine-managed distribution**: agents are keyed by shard name | W5 | Run W5's subscription tests in both modes; the plan memory flags the Polecat Solo pause bug (`wv-polecat-solo-pause`), so don't misread that one as a regression. |
| **Codegen / AOT**: frames and generated code must not move; reflection must not grow | W3, W6 | Public factories keep signatures, so generated text is the same; CICodegenTest and CIAotSmoke on those PRs; W6a removes one reflection call. |
| **Pin churn**: Part B needs a second store alpha round while the 3.9.0 bump is in flight | R | Start Part B only after the current bump merges; batch S1-S3 into one release each. |
| **Hidden store gaps**: Marten's quiet-drop shapes for participants | S1 | J1's "refused on a session the store does not commit" fact. |

**Fit for 7.0.** Part A fits: it is internal, needs no releases, and is low risk. **Part B realistically doesn't fit,
and I recommend not forcing it.** It needs three store batches, a release round and two high-risk Wolverine PRs, and it
changes no public API, so 7.1 loses nothing. If Part A also slips, all of it can move to 7.1 with no consequence for
consumers.

## 6. Decisions for Jeremy

- **D1. API compatibility check.** There is no baseline in the repo. Options: a local ApiCompat script per PR (W0), or
  `EnablePackageValidation` with `PackageValidationBaselineVersion=7.0.0` in `Directory.Build.props` after GA.
  **Recommend:** a script now, and package validation from 7.0.0 GA, so 7.x minors are held to it automatically.
- **D2. Empty body on Handled incoming rows** when Polecat and Fisher move to the shared builder. **Recommend: accept.**
  It matches what the durable inbox already writes on the non-session path. Add a line to the PR and check CritterWatch
  doesn't show Handled bodies.
- **D3. Marten mark-handled stays batched** (`QueueSqlCommand` plus the batched GH-5423 operation) inside the Marten
  adapter, rather than becoming an `IDbTransactionParticipant`. **Recommend: keep it batched.** One fewer round trip per
  message, and the Marten-only check keeps working. The cost is that "one adapter" has one store-specific emission
  method.
- **D4. `IWolverineSubscription.ProcessEventsAsync(IDocumentWriteOperations)`.** It can't change under the 7.0 rule.
  Options: (a) drop it; (b) add a **new** core `IWolverineEventSubscription` plus store-agnostic registration in 7.1 and
  `[Obsolete]` the per-store interfaces for 8.0. **Recommend (b), in 7.1, with your naming.** Not in 7.0.
- **D5. Ops "facades".** `MartenOps` / `PolecatOps` / `FisherOps` can't become facades over core types without changing
  return types. Sharing `Execute` bodies would change store-specific behaviour (null filtering). **Recommend:** leave the
  op types alone; do only W6a now; consider `[Obsolete]` in favour of `Storage` for 8.0 once `Storage` has tenant and
  `StoreObjects` support.
- **D6. Store-agnostic tenant ops on `Storage`.** This needs S1-S3. It reaches only document stores, so EF Core, RavenDB
  and Cosmos DB refuse it. **Recommend:** yes in 7.1, as a new builder (`Storage.ForTenant(id)…`) rather than overloads
  on the shared `Insert<T>`/`Store<T>` records.
- **D7. GH-5423 handled-elsewhere check on Polecat and Fisher.** This is a behaviour change. **Recommend:** its own issue
  in 7.1, not part of #5513.
- **D8. J1 compliance suites in JasperFx.** **Recommend: yes.** They are the cheapest way to prove all three stores honour
  the hooks and the registrar the same way before Wolverine leans on them.
- **D9. Scope of 7.0.** **Recommend:** Part A (W0-W3, W6a) in 7.0 if it lands before GA; Part B to 7.1. If you'd rather
  keep 7.0 quiet, move all of it to 7.1. The Stoat node `wv-cons-second-half` would then split into
  `wv-cons-adapter` (Part A) and `wv-cons-hooks-subscriptions` (Part B, depending on new nodes for S1/S2/S3/J1, which
  don't exist in the plan today).
- **D10. Store issues to file** (not filed; no GitHub actions were taken for this plan): Marten and Polecat
  "implement the shared session-contract members `ForTenant`, `AddSaveListener`, `AddTransactionParticipant(IDbTransactionParticipant)`
  and `Subscribe(IEventSubscription)`" (the fisher#581 equivalents); Fisher "`ForTenant` forwarder and
  `Subscribe(IEventSubscription)`"; Marten "`IMessageOutbox` derives from JasperFx's". **Recommend:** file them when Part B
  is scheduled, with the Polecat-mirrors-Marten rule.
