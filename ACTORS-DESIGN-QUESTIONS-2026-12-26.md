# Actors: design questions for Jeremy (2026-12-26)

The open issues in the **Actors** milestone, and the decisions each one is waiting on. Read against `main` at
`3b82cfcc`, after batch 1 (#6988) and batch 2 (#6990). Every issue's Pending specifications in
`src/Testing/ActorTests/Specs/Planned` already list these questions in their headers. This file collects them in
one place.

**How to answer:** by number, e.g. `2.4 b`, `7 all recs`, or `A` (every recommendation as written). Anything
left unanswered stays out of the batch.

Each entry gives the problem, the options, a recommendation (**Rec**) and what an answer unblocks. "Breaking" here
means your standing rule: new behaviour goes behind an option or attribute, and is off by default.

---

## 0. Two questions that cut across several issues

### 0.1 A message store that can't hold the actor registry (#6953 comment; also #6951, #6952, #6954)

On an Oracle, RavenDB or CosmosDB message store, `UseActors()` gets the `NullActorStore` and the application
**starts and runs its actors with no registry and no durable reminders, and says nothing** (`IMessageStore.cs:202`,
and the `Store.Enabled` checks in `ActorRuntime.cs:444-561`). Since batch 1, MySQL is no longer affected.

- **a.** Refuse at startup with an `InvalidActorException` that names the store and the issue.
- **b.** Start, and log a warning at startup.
- **c.** Refuse by default, with an explicit opt-out (`actors.AllowMessageStoreWithoutRegistry = true`, a placeholder
  name) for anyone who is knowingly running that way.

**Rec: c.** Losing reminders silently is a data-loss bug, not an API surface. The opt-out keeps anyone who
depends on today's behaviour one line away from it.
**Unblocks:** the IF DECIDED spec in `registry_and_reminders_on_mysql_6953.cs`, plus two Pending specs from #6950.

### 0.2 New members on public actor interfaces

Several items add calls to `IActorRegistry`, a public interface whose only implementation is internal
(`ActorRegistry`): `StateAsync` (#6941), the deepest-mailbox query (#6942) and the ask (#6939). Adding a member to a
public interface breaks anyone who implements it, for example a hand-written fake in a test.

- **a.** Add the members to `IActorRegistry` directly.
- **b.** Add them as default interface members that throw `NotSupportedException`, with the real code in `ActorRegistry`.
- **c.** Put them in extension methods or a new interface (`IActorRegistry2`-style), and leave `IActorRegistry` as it is.

**Rec: b.** It's additive for implementers and reads the same for callers.
**Unblocks:** the API shape of 2.x, 3.x and 4.x below.

---

## 1. The batch itself

### 1.1 What goes in this PR

The plan's wave 1 has no dependencies and reopens nothing. Wave 2 (ask, mailbox bound with failure budget,
request-then-continue) is the main new surface and shares plumbing.

- **a.** This PR: wave 1 plus the small leftovers. The next PR: wave 2.
- **b.** Everything you approve below, in one PR.

**Rec: a.** If you take the recommendations, this PR would hold: 0.1, #6948 (reminder policies), #6944 (loaded-actor
limit), #6946 (record the layout and check it), #6941 tier 1 (read the saved state), #6949 parts 1, 2 and 5 (test
helper), #6945 (fence warning, RabbitMQ single active consumer as an opt-in, the per-transport table), #6947 part 1
(placement key), and what's left of #6950 and #6953. Even that is a big PR. Say if you want it smaller.

### 1.2 What this cloud container can run

There's no .NET SDK installed and no Docker daemon. I'll install the SDK and start PostgreSQL by hand, plus SQL Server
if its package can be fetched (as `Specs/HANDOFF.md` describes). Then I can run the pinned build
(`dotnet build wolverine.slnx -c Release -f net10.0`) and the PostgreSQL/SQL Server actor specifications.
**`./build.sh ActorGate` will not run here.** It needs RabbitMQ, Kafka, MySQL and the other brokers, so those lanes
rely on the PR's CI (`CIActors*`). The PR will say exactly what ran where. Nothing to answer unless you'd rather I
waited for a machine with Docker.

---

## 2. Ask an actor through its mailbox (#6939)

`InvokeAsync()` stays inline (decided 12/24). This adds an explicit ask that waits behind the mailbox, is answered from
the in-memory copy, and has a bounded wait.

| # | Question | Options | Rec |
|---|----------|---------|-----|
| 2.1 | How the caller learns of failed, refused or timed-out asks | **a** typed exceptions (`ActorAskTimeoutException`, ...); **b** a result type from `TryAskAsync<T>`; **c** both | **a**, the same as `InvokeAsync<T>()`. A result type can be added later without breaking anything |
| 2.2 | Where the call lives | **a** `IActorRegistry`; **b** an `IMessageBus`/`IMessageContext` extension (`bus.AskActorAsync<T>(msg, timeout)`); **c** an actor-typed entry point | **b**. The cycle breaker needs the current message context, which the registry doesn't have. It's also an extension, so 0.2 doesn't come up |
| 2.3 | An ask to a paused actor | **a** refuse at once; **b** hold it until the timeout | **a** |
| 2.4 | May an actor ask from inside its own handler? | **a** yes, with the call-chain header, depth limit and slot permit hand-back; **b** no: an ask from a mailbox handler is refused, and actors use request-then-continue (#6940) between themselves | **b** for the first version. It removes the call-chain header, the depth limit and the permit juggling, which is most of the risk. Allowing it later is additive |
| 2.5 | A generated gRPC service or HTTP endpoint for asks | in this issue / later | **later** |

**Unblocks:** #6939, #6941 tier 2 and the "refused" outcome in #6943 (6.4). Planned for the wave 2 PR.

## 3. Request-then-continue (#6940)

An actor sends a request, finishes its message, and gets the reply (or a timeout) as a new message in its own mailbox.

| # | Question | Options | Rec |
|---|----------|---------|-----|
| 3.1 | API shape | **a** a return type (`RequestReply<TReq, TReply>`); **b** a method on `Actor` that queues the request, like `ScheduleReminder` (`Request(msg, timeout)` returns a request id); **c** `DeliveryOptions` | **b**. It matches how reminders already work, and handles several requests from one handler |
| 3.2 | Is the reply handler told which request it answers? | **a** yes: `RequestTimedOut<T>.RequestId`, and the id available to the reply handler; **b** it's the application's job | **a** |
| 3.3 | A reply that arrives after the timeout was handled | **a** delivered anyway; **b** dropped | **a**, the actor decides |
| 3.4 | Fan-out (ask N, continue when all answer) | in / out | **out** |

**Unblocks:** #6940 (wave 2), and part 2 of the gated #6958 later.

## 4. Read an actor's state (#6941)

| # | Question | Options | Rec |
|---|----------|---------|-----|
| 4.1 | Tier 2 (read-only handlers on the owner, ahead of the backlog) | yes / no / wait for demand | **wait for demand**. Tier 1 covers most of it |
| 4.2 | What tier 1 hands back | **a** a detached copy of the actor; **b** a projection the caller must supply | **a**, documented as detached and never put into a slot. A projection overload can come later |
| 4.3 | The tenant argument | `string? tenantId = null`, like the rest of `IActorRegistry` | **yes** |

**Unblocks:** tier 1 in this PR (small, reopens nothing).

## 5. Mailbox bound, overflow policy, control lane (#6942)

| # | Question | Options | Rec |
|---|----------|---------|-----|
| 5.1 | The `Defer` policy and ordering | **a** ship it, and say a deferred message may run after a later one; **b** defer everything for the actor until it drains, then recover in order; **c** leave `Defer` out of v1 and ship `DeadLetter`, `Discard` and `Park` | **c** |
| 5.2 | Can applications put their own messages in the control lane? | yes / no | **no**, only Wolverine's own controls, until someone asks |
| 5.3 | A default bound in 8.0 | decide now / after rig numbers | **after #6936** |

**Unblocks:** #6942 with #6943 (wave 2).

## 6. Failure budget that parks an actor (#6943)

| # | Question | Options | Rec |
|---|----------|---------|-----|
| 6.1 | Registry status | **a** a new `ActorStatus.Parked`; **b** `Paused` with a system reason, plus an `IsParked` flag on the snapshot | **b**. No new enum value for CritterWatch or `ActorQuery.Status` to learn |
| 6.2 | What counts | **a** only messages that ran out of retries (and failed loads, failed reminders); **b** every failed attempt | **a** |
| 6.3 | Resume | **a** manual only in v1; **b** automatic, with a doubling delay | **a**. Automatic resume is additive later |
| 6.4 | Asks to a parked actor | refused at once | **yes**, follows 2.3 |

**Unblocks:** #6943 (wave 2, ships with #6942).

## 7. Limit on loaded actors per slot (#6944)

| # | Question | Options | Rec |
|---|----------|---------|-----|
| 7.1 | Unit | **a** a count; **b** a count plus a share of memory | **a**. Memory pressure is a later step |
| 7.2 | Registry status of an actor dropped by the limit | **a** `Passivated`; **b** stays `Active` | **a**, the same as idle passivation |
| 7.3 | A default limit in 8.0 | now / after rig numbers | **after #6936** (off by default now) |
| 7.4 | An option to turn off the eager load at slot start (`EagerLoad = false`) | yes / no | **yes**, it's nearly free here |

**Unblocks:** #6944 in this PR.

## 8. The hung-owner story (#6945)

| # | Question | Options | Rec |
|---|----------|---------|-----|
| 8.1 | The fence for actor slots on database queues | **a** on by default; **b** opt-in, with a startup warning when a `Balanced` actor topology on database queues runs unfenced; **c** documentation only | **b**. Under your "off by default" rule, (a) changes connection counts for existing applications. Revisit (a) for 8.0 |
| 8.2 | RabbitMQ slot queues don't declare single active consumer (confirmed by the spec "A RabbitMQ slot read by two nodes") | **a** opt-in now (`UseShardedRabbitQueues(..., x => x.SingleActiveConsumer())`, placeholder), for new queues, with documented migration (delete and redeclare while the cluster is stopped), for every global partitioned topology on RabbitMQ; **b** later in this plan; **c** fix the docs only | **a**, and correct the sentence in `exclusive-node-processing.md` that says RabbitMQ already does this. Opening a separate non-actor issue is your call |
| 8.3 | A lease with an expiry for a frozen (SIGSTOP'd) owner | build / don't | **don't**. Document "safe but stalled", and have the waiting owner's degraded health name the lock holder |
| 8.4 | The per-transport fencing table (new checklist item) | **a** written from reading each transport's code, marked for your review; **b** also a two-reader spec per broker | **a**, plus a two-reader spec for Kafka. From the code, Kafka appears fenced by its shared consumer group, Pulsar has `Failover`/`Exclusive` overrides but defaults to shared, and SQS and GCP have nothing. To be confirmed while writing |

**Unblocks:** finishing #6945 in this PR.

## 9. Topology layout guard (#6946)

| # | Question | Options | Rec |
|---|----------|---------|-----|
| 9.1 | A node whose layout (slot count, aliases, placement) disagrees with the recorded one while others are alive | **a** refuse to start its slots; **b** start and log an error | Record the layout always, **log an error by default, refuse with an opt-in** (`actors.RefuseLayoutMismatch`); flip it in 8.0. If you'd take a safety default over the "off by default" rule here, **a** |
| 9.2 | Growing a topology without a full stop | design later / never | **not now** |
| 9.3 | Where the record lives for non-relational stores | in the `IActorStore` behind a small optional interface, per store | **yes**. Raven and Cosmos add it when they get a store |
| 9.4 | The `relayout` step (moving in-flight messages) | this PR / later | **later**. It first needs the finding on what happens to in-flight messages today |

**Unblocks:** the record and check in this PR.

## 10. Placement keys and node constraints (#6947)

| # | Question | Options | Rec |
|---|----------|---------|-----|
| 10.1 | Part 1 (`PlaceBy(id => ...)`, a generalised `TenantPlacement`) alone first | yes / with parts 2-3 | **yes**. Parts 2-3 are agent-assignment work |
| 10.2 | Node labels: a new concept or `NodeWorkloads` | — | **defer** with parts 2-3 |
| 10.3 | Version-aware assignment (part 4) | here / into #6925 | **#6925** |

**Unblocks:** part 1 in this PR. It also adds a placement fingerprint to the 9.x layout record.

## 11. Reminder policies (#6948)

| # | Question | Options | Rec |
|---|----------|---------|-----|
| 11.1 | `CatchUp(max)` for missed occurrences | in / out | **out**. Ship `FireOnce` (today's behaviour), `Skip`, `Until`, `Times`, `Jitter`, `DeliverWithin` and the slot's start-burst cap |
| 11.2 | What `Times` counts | firings / successful handlings | **firings**, known at fire time |
| 11.3 | Cron with a time zone | in / out | **out** |

Storage: new nullable columns on `wolverine_actor_reminders` for PostgreSQL, SQL Server, SQLite and MySQL. Additive;
Weasel adds them on migration.
**Unblocks:** #6948 in this PR.

## 12. Test helper (#6949)

| # | Question | Options | Rec |
|---|----------|---------|-----|
| 12.1 | Package | `WolverineFx.Actors` / a new `WolverineFx.Actors.Testing` | Parts 1, 2 and 5 (reload switch, round-trip check, reminder reader) in **`WolverineFx.Actors`**. The reload switch has to be in the runtime anyway |
| 12.2 | The cluster helper (part 3) and storage faults (part 4) for users | ship / keep internal | **keep internal** to `ActorTests` for now |
| 12.3 | `ReloadOnEveryMessage` outside Development | refuse / warn / allow | **warn** at startup |

**Unblocks:** parts 1, 2 and 5 in this PR.

## 13. What's left of #6950 (docs)

- **13.1** Event-sourced actors through EF Core are refused at startup. Add a spec and a sentence? **Rec: yes.**
- **13.2** Neither the execution timeout nor `InvokeAsync`'s timeout applies to an invoked actor message (or to any
  inline invoke). **a** document it; **b** fix it. **Rec: a now.** The fix is a core `Executor` change outside
  actors, so it belongs in its own issue if you want it.
- **13.3** "What's Not Here" in `from-orleans-and-akka.md` should link the planned issues. You said it was left for
  you. **a** I draft it with review markers; **b** leave it. **Rec: a.**
- **13.4** The two timing specs (a killed node after `StaleNodeTimeout`, a stopped node at the next check) need real
  minutes and a killable process. **Rec:** move them to the chaos rig (#6937) and close them out of #6950.

## 14. CosmosDB (#6951)

The questions: **14.1** reminders in the state's partition, or written after the commit; **14.2** how the registry is
partitioned; **14.3** test slots on Azure Service Bus (emulator) or RabbitMQ.
**Rec: not in this batch.** It's medium to large and can't run here. When it comes: **14.1 after the commit** (the
saga document's container and partition aren't the registry's, so a shared transactional batch rarely works), with the
crash window documented. **14.2 partition by actor alias**, querying `hash % count = slot` inside each partition.
**14.3 RabbitMQ** in CI, with Azure Service Bus opt-in.

## 15. RavenDB (#6952)

The questions: **15.1** slot query by a computed index or stored buckets; **15.2** cluster-wide transactions for the
first registration of a declared actor.
**Rec: not in this batch.** Wait for #6909 / PR #6908 (RavenDB commit handling), as the issue says. Then **15.1 an
index with the modulo computed at query time if RQL allows it**, otherwise buckets. **15.2 compare-exchange** for the
declared-actor race.

## 16. What's left of #6953 (MySQL)

Done in batch 1: the tables, the registry, paging, the clock, counts and reminders, on RabbitMQ slots, with
`CIActorsMySql`.

- **16.1** `UseShardedMySqlQueues`: **a** this issue; **b** a separate issue; **c** not wanted. **Rec: b** (or c if
  nobody asks).
- **16.2** Finish the Pending specs (a second registration updates the row, a slot reads only its own actors, a
  reminder across a restart, a reminder change that commits with the state). **Rec: yes, in this PR.** The MySQL
  lane runs in CI, not here.
- **16.3** EF Core on MySQL needs a new EF provider package reference in `ActorTests` (Pomelo or Oracle's).
  **Rec: leave it out** unless you want that dependency.
- Then close #6953 with 16.1 split out.

## 17. Oracle (#6954)

The Oracle message store is **not a `MessageDatabase`**: it implements `IMessageDatabase` directly
(`OracleMessageStore.cs:33`), so it can't reuse `RdbmsActorStore`. It needs its own `IActorStore`: `:name` parameters,
`MOD()` in place of `%`, `MERGE` for the upsert, `NUMBER(1)` booleans, `OFFSET ... FETCH` paging, empty string as
null, identifier lengths, and reminder changes written inside the actor's transaction. It's medium-sized, not the
"small to medium" in the issue. `CIOracle` exists.

- **17.1** Do it: **a** in this PR; **b** a later batch; **c** wait for a user to ask. **Rec: c** (b at the earliest).
  It's the lowest-priority store, and with 0.1 an Oracle application at least gets told.
- **17.2** Post that sizing as a comment on #6954? **Rec: yes**, but only with your go.

## 18. Tenant purge deletes state (#6955)

- **18.1** Wanted at all? **Rec: no for now.** Close it as not planned, and reopen on a data-deletion request from a
  user.
- **18.2** Tombstones: **Rec: no.**
- **18.3** Event-sourced: archive or delete. **Rec: archive**, if it ever happens.

## 19. Performance rig (#6936)

The rig has no actor lanes. Writing them is mechanical. Producing numbers needs PostgreSQL and RabbitMQ under the
rig's hygiene, and the CLAUDE.md rule (interleaved runs, two worktrees) wants a quiet machine.

- **a** Write the lanes, knobs, `cells-actors.sh` and README in this PR, and get the numbers on your machine or a
  Docker session.
- **b** Leave the whole issue for a local session.

**Rec: b.** Lanes written without ever running them tend to need rework at the first run, and the numbers are the
point. Keep #6936 first in the next local session.

## 20. Durability chaos rig (#6937)

It needs kill, SIGSTOP and Toxiproxy against several worker processes, and several containers. **Rec: a local
session**, after #6936, since #6945's paused-owner scenario wants it. Nothing in this PR.

## 21. The gated four (#6956–#6959)

Gated on rig numbers and your sign-off (12/24). Nothing in this batch whichever way you answer.

- **21.1 #6956 group commit.** The real question is whether one hot actor is a case to be good at. **Rec:** keep it
  gated until #6936 cell 2 says how much of the time is the commit.
- **21.2 #6957 hooks, non-persisted members, timers.** Should parts 1-2 (activation hooks, unsaved members) leave the
  gate? **Rec: not yet.** Wait for a user case; the test helper's reload switch (12) covers the unsaved-member
  mistakes in the meantime.
- **21.3 #6958 client push and callbacks.** **Rec:** push becomes a documented recipe with a sample, not a feature;
  callbacks wait for #6940 and a user.
- **21.4 #6959 write-behind.** **Rec:** record option B (acknowledge first, save later) as decided against, fold
  option A into #6956, and call option C (volatile actors) a product decision: not planned.

---

*Generated with Claude Code for Jeremy's review. Nothing here has been posted to GitHub.*
