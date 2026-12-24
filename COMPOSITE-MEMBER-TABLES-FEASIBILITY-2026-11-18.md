# Composite members keeping their tables across a version bump: feasibility (2026-11-18)

Stoat node `critter-stack-net11/jfx-684-feasibility`. Issues: JasperFx/jasperfx#684, JasperFx/marten#5247
(erdtsieck), JasperFx/polecat#490, JasperFx/fisher#109. Related: marten#5632 (backfill, parked 11/18),
jasperfx#1222 (event-range marks, `SubscribeFromPriorVersionMark`, shipped in 3.7), marten#6006 (fingerprint).

Study only. No code merged, no PRs, no GitHub comments. One throwaway Fisher probe was run and deleted (section 1.4).

Code read on origin: JasperFx `main` 245627f9 (v3.7.1+2), Marten `master` 940a0a58a, Polecat `main` d60ffef,
Fisher `main` 2021490, Wolverine `main` cfb5d854e, CritterWatch `main` 1569264f.

This builds on the 11/16 note `~/code/jasperfx-design-notes/jfx-684-composite-member-keep-feasibility.md`. I agree
with its no-go on #684 as written and with its hazard analysis. I disagree with its recommended design, for a
blue/green reason it did not cover (section 3), and I recommend a smaller one (section 4).

---

## Verdict

- **No-go on #684 as written** ("bump the composite; unchanged members keep their tables and progression"). A kept
  member would share its table and progression row with the old composite version still running on the other
  fleet. Two writers on one aggregate table double-apply events. That is not fixable without stopping the old
  version first.
- **Also no-go on the 11/16 reframe** (bump one member, keep the composite's version). The composite's shard
  identity, and so its Wolverine agent URI, would no longer say which members it runs. During a blue/green rollout
  both fleets would claim the same agent with different member sets, and the member progression rows would fall out
  of step with the composite's.
- **Go, as a smaller feature: "carry forward" on a composite bump.** The composite still bumps (V21 -> V22), so
  every identity, table name and agent URI changes exactly as today and blue/green keeps working unchanged. The user
  declares which members did not change. Before V22 runs live, its agent: (1) captures V21's mark M once per
  database and tenant, (2) copies each kept member's V21 table into its V22 table in one snapshot consistent with M,
  (3) replays only the changed members from 0 to M, (4) seeds every V22 progression row at M, then (5) runs
  normally from M. Nothing is shared with V21, so there is never a second writer.
- **It is safe only behind guards**: a static refusal for `Updated<T>`/`Deleted<T>` edges between kept and changed
  members, and a runtime tripwire when a changed member reads a kept member's document type during step 3, unless
  the member declares that read time-independent. erdtsieck's return-message members read
  `claimlinebyreferencenumber`, so he needs that declaration.
- **Polecat and Fisher have a bigger problem first.** They do not put the version in the table name, so *any*
  version bump replays into the table the old version is still using. I reproduced it in Fisher: a plain projection
  bump doubles the counts, and a composite bump stops the composite with `ProgressionProgressOutOfOrderException`.
  Polecat has the same table naming and, by code reading, the same double-apply. Versioned tables are a prerequisite
  there, and belong in Polecat 6.0 / Fisher 2.0 since both are in alpha.
- **Release placement:** JasperFx and Marten are additive (a 3.x minor and a 10.x minor). Polecat 6.0 and Fisher 2.0
  need the versioned-table change in the major; carry-forward itself can follow in a minor.

---

## 1. What a composite version bump does today

### 1.1 The shared mechanics (JasperFx)

- A composite registers **one** shard, `{Name}:V{Version}:All` (`CompositeProjection.cs:115-118`, `:152-159`). Its
  Wolverine agent URI is that shard's `RelativeUrl`, `{name}/{key}/v{version}` (`ShardName.cs:215-222`).
- Each member runs under its own name with **the member's own version** and the parent's tenant
  (`ProjectionStage.cs:40-50`, `MemberShardName`), and `ConstituentShardNames()` enumerates them
  (`CompositeProjection.cs:33-51`).
- Every member processes **every** batch: `CompositeExecution.buildBatchWithNoSkippingAsync` runs each stage in
  order (`CompositeExecution.cs:37-74`). Each member writes its progression row into the composite's batch, and that
  row commits atomically with the composite's own row and the member's documents (`ExecutionStage.cs:18-34`, the
  #4751 invariant). So all member rows always equal the composite's row.
- The composite's start position comes only from the composite's own row (`JasperFxAsyncDaemon.cs:431`,
  `AsyncOptions.cs:540`). Member rows are never read on start; they are only written.
- A new version starts continuous from its own (empty) progress, with side effects gated up to the highest prior
  version's mark (`JasperFxAsyncDaemon.cs:623-689`, gate on by default since jasperfx#1075, `AsyncOptions.cs:87`).
  Since #598 the agent starts immediately and carries that catch-up itself (`JasperFxAsyncDaemon.cs:596-602`).
- Aggregation members always load the existing snapshot before applying, whatever the mode
  (`AggregationRunner.cs:285-331`). This matters below: replaying onto a table that already holds the final state
  applies every event twice.
- Teardown runs only on an explicit rebuild (`JasperFxAsyncDaemon.cs:1926`), never on a bump. JasperFx's
  `ProjectionTeardownPlan` lists the composite's row and every member's row (`ProjectionTeardownPlan.cs:129-144`) and
  every member's data (`:146-195`).
- Edges between members: synthetic `Updated<T>`/`Deleted<T>` events flow forward between stages
  (`ExecutionStage.cs:47-53`), and `EnrichWith<T>()` reads the upstream in-memory cache first, then **the database**
  (`SliceGroup.cs:168-189`, DB loads at `:578`, `:659`, `:731`). So a same-stage member can still read a sibling's
  table. The 11/16 note's finding A stands: "single-stage" does not mean "no edges".

### 1.2 Marten

| On a bump V21 -> V22 | What happens | Evidence |
|---|---|---|
| Member versions | Overwritten with the composite's version | `ProjectionOptions.cs:463-466`; `CompositeProjection.cs:276` (members with services) |
| Member tables | Aggregate members get `_22` tables, empty | `ProjectionVersionAliasPolicy`, `ProjectionDocumentPolicy.cs:30-47` (only for `TryFindAggregate` types, `ProjectionGraph.cs:122-139`) |
| Progression | New rows `claim_lines:V22:All` and `Member:V22:All`, first write is a plain `insert` at floor 0 | `ProjectionBatch.cs:33-43`; `InsertProjectionProgress.cs:38`; later `update ... where last_seq_id = ?` (`UpdateProjectionProgress.cs:45`, throws at `:67`) |
| Old version | V21 tables and rows untouched, keep serving the old fleet | no teardown on this path |
| Rebuild of V22 | Tears down every member's V22 table and row | `DocumentStore.EventStore.cs:309-341`, `:459-484` |

So Marten's composite bump is a correct, complete blue/green rebuild of every member. That is erdtsieck's cost.

One side note, not verified by a test: a non-aggregate member (`EventProjection`, flat table, raw `IProjection`) has
no versioned table, so a Marten composite bump replays it onto its existing rows. It is the same class of problem as
1.3 and 1.4, narrower.

### 1.3 Polecat (by code reading, not run)

| On a bump | What happens | Evidence |
|---|---|---|
| Member versions | **Not** overwritten; members keep their own (usually 1) | `PolecatProjectionOptions.cs:186-205` |
| Member tables | **Same table** for every version, `pc_doc_{type}` | `Storage/DocumentMapping.cs:101` (no version anywhere in table naming) |
| Progression | Composite row is new (`V22`); member rows keep their identity (`Member:All`). The first batch at floor 0 **upserts**, overwriting the member row | `PolecatProjectionBatch.cs:127-146` |
| Documents | V22 replays from 0 onto the documents V21 built: every non-idempotent `Apply` runs twice | `AggregationRunner.cs:322` loads them |
| Blue/green | The old fleet's V21 keeps advancing the same member rows; past floor 0 both sides use the floor-checked update (#1060), so whichever loses throws `ProgressionProgressOutOfOrderException` | `PolecatProjectionBatch.cs:136-142` |

Polecat's docs promise the opposite: "stand up a new version alongside the old one and let it rebuild from zero
while the old version keeps serving reads" (`docs/events/projections/async-daemon.md:505-530`). With one table per
type that is not what happens, for composites or plain projections.

### 1.4 Fisher (probed)

Fisher has the same shape as Polecat: no member version overwrite (`FisherProjectionOptions.cs:201-219`), no version
in the table name, and its progression write is floor-checked even at floor 0 (`FisherProjectionBatch.cs:81-91`).

I ran three throwaway tests in a detached worktree of Fisher `main` (deleted afterwards). A single-stream projection
counting events, three events, V1 run to completion, then a new store at V2 on the same file:

| Probe | Result |
|---|---|
| Composite bump, members keep their own version (Fisher's default) | V2 never catches up: `ProgressionProgressOutOfOrderException: Progression for 'ProbeTally:All' is out of order. Expected floor 0 but it had already moved`. Rows afterwards: `probe:All=3, ProbeTally:All=3`, no `probe:V2` row. The composite is stopped. |
| Composite bump, member version set to follow the composite (Marten's behaviour, without versioned tables) | Rows `probe:V2:All=3, ProbeTally:V2:All=3`; **count 6** (every event applied twice) |
| Plain (non-composite) projection bump | Rows `ProbeTally:All=3, ProbeTally:V2:All=3`; **count 6** |

Fisher's migration guide says the new version "replays the event store to build its own documents"
(`docs/migration-guide.md:389-391`), but it writes them into the old version's table.

**This is a real bug in both stores, independent of #684.** I have not filed it (the brief says no GitHub activity
for this study). Suggested issue text is in appendix A. It is decision D1 below.

### 1.5 Summary

| | Marten | Polecat | Fisher |
|---|---|---|---|
| New tables on a bump | yes (aggregates) | no | no |
| New member rows on a bump | yes | no | no |
| Result of a composite bump | correct full rebuild | double-applied documents (code reading) | composite stopped |
| Result of a plain bump | correct full rebuild | double-applied documents (code reading) | double-applied documents (probed) |
| Teardown on bump | none | none | none |
| Event-range marks (3.7) | yes, `MartenDatabase.EventRangeMarks.cs:26` | yes, `PolecatDatabase.cs:1409` | **not implemented** on `main` |

---

## 2. Why #684 as written is not safe

"Members that did not change keep their tables and progression across a bump" means V22 keeps writing the V21
member tables and the V21 member rows. The 11/16 note lists five hazards; the two that decide it:

1. **Two writers.** During any rollout, old nodes run V21 and new nodes run V22. Both write the kept member's table
   and row. Aggregates load and apply (`AggregationRunner.cs:322`), so the table double-applies whatever both sides
   process, and the shared row throws `ProgressionProgressOutOfOrderException` on whichever side loses
   (`UpdateProjectionProgress.cs:67`), stopping that whole composite. Avoiding it needs V21 stopped before V22 takes
   the member over, which is not blue/green.
2. **Edges.** A changed member replaying from 0 reads a kept member's *final* state through `EnrichWith<T>`
   (forward hazard), a kept member's rows were computed from the changed member's *old* shape (reverse hazard), and
   a kept member that is not running produces no `Updated<T>` events for later stages (lost input). Only the last
   is decidable from configuration.

---

## 3. Why the 11/16 reframe also fails: blue/green placement

The 11/16 note recommends keeping the composite's version and bumping only the member, which then catches up as a
side shard and "joins the composite's batch loop at the composite's mark".

The composite's identity is `claim_lines:V21:All` before and after, so its agent URI is the same on both fleets.
Wolverine places an agent by capability; when every node declares it, placement ignores which fleet a node is in
(`AssignmentGrid.Distribution.cs:257`, and `:336-381` for the blue/green matching that only works when the URIs
differ). So the one composite agent can land on either fleet:

- on an old node it runs the old member set, including `R:V21`;
- on a new node it runs the new member set, without R (still catching up) or with `R:V22` (after the hand-in).

Each move between fleets leaves some member row behind the composite's floor, and the next floor-checked write throws.
The old fleet's R table also stops being maintained whenever the composite happens to sit on a new node.

That is fixable only by making the member set part of the composite's identity, which is a version bump. Hence
section 4: keep the bump, and make it cheap.

A second, smaller problem with the reframe: it needs a new in-batch ownership protocol (hold the composite, run the
side shard to exactly the composite's committed position, swap the member in). jasperfx#1216 built such a hold for
one identity of a single-stream projection; nothing comparable exists for a composite member.

---

## 4. Recommended design: carry forward on a composite bump

### 4.1 Shape

```csharp
opts.Projections.CompositeProjectionFor("claim_lines", composite =>
{
    composite.Version = 22;

    composite.Add<ClaimLineByReferenceNumberProjection>();
    composite.Add<InsurerClaimLineProjection>();
    composite.Add<ReturnMessageLineProjection>(stageNumber: 2);
    // ...

    // New: these members are unchanged since V21. Copy their V21 tables forward instead of rebuilding them.
    composite.CarryForwardFrom(21,
        typeof(ClaimLineByReferenceNumberProjection),
        typeof(InsurerClaimLineProjection));
});

// On a changed member that reads a kept member's documents (erdtsieck's return-message members):
// "reading the claim line's state at the carry-forward mark, not at the replayed event, is acceptable".
public ReturnMessageLineProjection()
{
    ReadsCarriedStateOf<ClaimLineByReferenceNumber>();
}
```

Names are placeholders (decision D4).

### 4.2 What V22's agent does before it runs live

Per database, and per tenant where events are tenant-partitioned:

1. **Capture the mark once.** M = V21's composite progression, stored with `TrySetEventRangeMarkAsync` under a key
   like `carry:claim_lines:V22` so every node and every restart uses the same value. This is the same primitive
   `EventRangeMarks.CaptureBackfillCeilingAsync` uses (`EventRangeMarks.cs:84-97`, prior-version lookup at
   `:102-132`). No V21 row: nothing to carry, run a normal full V22 build.
2. **Copy kept members' tables**, V21 -> V22, in one snapshot transaction that also reads V21's composite row, so the
   copy is exactly the state at M. That pairing is valid because V21 commits a member's documents and all its rows
   in one batch (`ExecutionStage.cs:18-34`). Resumable: the copy is one transaction, recorded as done with a mark.
3. **Replay only the changed members from 0 to M**, in Rebuild mode (no side effects), reading only their event
   types: a composite replay over a subset of members with a fixed ceiling. `CompositeReplayExecutor` already does
   the single-pass replay up to a ceiling; it needs a member subset and the subset's event filter. The changed
   members' own V22 rows track this, so a restart resumes.
4. **Seed the rest at M**: kept members' V22 rows and the composite's V22 row, in one transaction.
5. **Run normally from M.** Every V22 row equals M, so the first floor-checked write holds. The side-effect gate
   already suppresses side effects up to V21's mark.

All of it runs inside V22's own agent, after start returns, like the #598 catch-up, so Wolverine assignment is not
held up and nothing new needs placing. V21 is never written by V22. The old fleet keeps V21 fully maintained until
the rollout finishes, exactly as today.

### 4.3 Guards

- **Static refusal at startup** (decidable from configuration): a changed member handles `Updated<K>`/`Deleted<K>`
  for a kept member's document type K, or a kept member handles them for a changed member's type. The message
  names both members. Also refuse carrying a member whose document type has no versioned table in the store
  (Marten non-aggregate members, and Polecat/Fisher until D1).
- **Runtime tripwire during step 3**: a changed member that loads a kept member's document type throws, unless it
  declared `ReadsCarriedStateOf<K>()`. Cover `EnrichWith<T>`/`AllReferenced<T>` in JasperFx (where `SliceGroup`
  resolves storage for a type) and the projection session's load and query paths in each store. Raw SQL escapes it;
  document it as a guard, not a proof.
- **Reverse hazard** (a kept member read a changed member's old rows): not decidable when it goes through
  `EnrichWith<T>`. During step 3 the kept members do not run, so the tripwire cannot see it. Options: a one-time
  check at the first live V22 batch that throws if a kept member reads a changed member's type (fails after the copy
  but before anything is served from V22), or documentation only. Decision D5.
- **#6006 fingerprints** (10.1) as a guard against forgetting: warn or throw when a member declared kept has a
  different fingerprint in V22 than in V21. Key fingerprints by `ConstituentShardNames()` so they are per member from
  the start.

### 4.4 What per-member state each store needs

Almost none, because the kept set is declared on the bump instead of computed from stored per-member versions:

- the mark and a "copy done" flag: event-range marks (3.7), already in Marten and Polecat, missing in Fisher;
- the changed members' progress: their own V22 progression rows, as today.

No new progression keys, no new table, no change to member shard names. If Jeremy prefers members to carry their own
revision numbers instead of a declaration (D3), the store also has to remember V21's member revisions; event-range
marks can hold those as well, with a key per member.

### 4.5 What this gives erdtsieck, and the questions it leaves for him

Per bump: one bulk copy of the two big members' tables per database (about 2.6 GB on the shard he measured, written
once, sequentially, with no event reads), plus a replay of only the return-message members' event types writing
0.55% of today's volume, plus V22's catch-up from M to the head. Today: 239M events read and every document rewritten
many times. The copy is still real write volume for a write-bound workload, so we should not promise the 98%;
he offered numbers, and the copy-versus-rebuild cost is the number to ask for.

Still open on marten#5247 (none answered since August), and they decide eligibility more than "single-stage" does:

1. Which members read which other members' document types (`EnrichWith<T>`, session loads or queries, `Updated<T>`)?
2. Is it acceptable for rebuilt return-message rows to show the claim line's state at the carry-forward mark instead
   of at the time of each return message?
3. Do the kept members (`claimlinebyreferencenumber`, `insurerclaimline`) read anything from the return-message
   members?
4. He is on Marten 9.23 / JasperFx 2.47. This lands in Marten 10 / JasperFx 3.x.

### 4.6 Alternatives considered

| Option | Why not first |
|---|---|
| Share kept tables (no copy), V22 takes them over once V21 is stopped | Saves the copy, but needs an exclusive hand-over: Wolverine would have to hold V22 until no live node declares V21, and the plain daemon cannot know that. Worth it later as a Wolverine-only optimization (D6). |
| Rebuild the whole composite but have kept members compute in memory without writing | Removes the edge hazards, but holds every kept aggregate in memory (1.6 GB member) and still reads every event. |
| Split the composite by hand | erdtsieck costed it: capped at 37% because the return-message members must stay with the claim lines. |
| marten#5632 backfill | Covers "added fields" without a bump. Does not rebuild a changed member, and is parked. |

---

## 5. Risks

- **Blue/green with two versions live.** Handled by construction: V22 owns only V22 tables and rows. During the
  rollout, new nodes reading V22 tables see kept members complete as of M straight away, and changed members filling
  in. That is better than today, where all V22 tables start empty.
- **Wolverine-managed distribution.** No new agent, no new URI. The V22 agent runs longer before it is live (copy and
  member replay), so the agent's start must not block, the steps must be resumable after a reassignment or a health
  check restart, and two nodes briefly holding the agent must not both copy (the stored mark and a "copy done" mark
  make the copy happen once; the copy itself must be idempotent, e.g. truncate-then-insert in one transaction).
  Needs coverage in `MartenTests.Distribution`.
- **Async daemon progression keys.** Unchanged: `{name}:V{n}:All[:tenant]` for the composite and every member. The
  one new rule is seeding kept members' rows at M instead of inserting at floor 0. Per-tenant partitioning gives a
  mark per tenant; one snapshot transaction captures all of them with the table copy.
- **Consistent copy on SQL Server.** Postgres REPEATABLE READ and SQLite's single writer give a consistent copy for
  free. SQL Server needs SNAPSHOT isolation, which a database may not allow, or table locks held across the copy,
  which stall the old fleet's V21 for the copy's duration. Decide per Polecat implementation.
- **Schema drift between versions.** A kept member's mapping could still differ between V21 and V22 (a new
  duplicated field or index). The copy must use an explicit column list and refuse when the shapes do not match.
- **Side tables.** Marten's natural-key tables (`mt_natural_key_{type}`) are not versioned (they are shared across
  versions today, `DocumentStore.EventStore.cs:478-483`). Carry-forward must leave them alone for kept members and
  rebuild them for changed ones.
- **CritterWatch's view.** It already shows members as composite member snapshots (#1466,
  `OrphanProjectionDetector.cs`), and V21 collapses and is ejected by composite name and version once the old fleet
  is gone. Two gaps: (a) V22 spends a while with rows for changed members only, which should read as "carrying
  forward from V21 at M", not as stalled or missing members (an additive field on the member snapshot); (b) the
  eject guard checks only the composite's registered shards (`EjectRetiredProjectionVersionHandler.cs:73-93`,
  `:146-185`), and V21's member rows are left to be orphan-reported one by one, as today. Neither is new risk. If D3
  goes toward per-member revisions, the eject guard must include members.
- **marten#5632 (parked).** Compatible, and they should share one piece. #5632's parked question 1 is "keep the table
  on a bump, or copy it forward". Carry-forward is the copy-forward primitive at the prior version's mark, plus a
  history replay that finishes *before* live starts, so it does not have #5632's open race between backfill patches
  and live writes. Designing the store's "copy a projection's table forward at a mark" seam once serves both.
- **Rebuild during carry-forward.** An explicit rebuild of V22 tears down all V22 tables, carried ones included
  (`ProjectionTeardownPlan` already lists them), and replays from 0. It must also clear the carry marks, or a restart
  would skip the copy. That is the whole teardown change; polecat#490 / fisher#109's "skip members that kept their
  version" is not needed in this design.
- **erdtsieck's timing.** He needs Marten 10 for it.

---

## 6. Where each change lives, release placement and effort

Effort is focused agent days including tests, before review.

| Repo | Change | Breaking? | Release | Effort |
|---|---|---|---|---|
| JasperFx.Events | `CarryForwardFrom(...)` and `ReadsCarriedStateOf<T>()` on composite and members; startup validation (static refusals); the five-step preparation in the composite agent, resumable through event-range marks; member-subset replay with a fixed ceiling; tripwire in `SliceGroup` storage resolution; a store seam `CopyProjectionStorageForwardAsync(...)` with a not-supported default plus `SupportsCarryForward`; a `CompositeCarryForwardCompliance` suite (copy is consistent with M under continuous appends; no event lost or applied twice for changed members; kept tables untouched in V21; refusals; tripwire; resume after a crash at each step; per-tenant marks) | No, additive | 3.x minor | 6-8 days |
| Marten | Implement the copy seam (REPEATABLE READ, explicit columns, `_21` -> `_22` alias), session tripwire, seed rows, enroll the suite, docs | No | 10.x minor | 3-5 days |
| Polecat | **First** versioned table names for projection documents (D1), then the copy seam (snapshot isolation question), tripwire, suite | Versioned tables change table names for any projection at Version > 1 | Versioned tables in **6.0**; carry-forward in a 6.x minor | 3-4 days + 3-5 days |
| Fisher | **First** versioned table names (D1) and event-range marks (needed anyway for #5632 and rewrites), then the copy seam, suite | Same as Polecat | Versioned tables in **2.0**; carry-forward in a 2.x minor | 2-3 days + 2-3 days |
| Wolverine | Probably nothing in code; distribution tests that a long-preparing V22 agent survives reassignment, and a sample | No | 7.x | 1-2 days |
| CritterWatch | "Carrying forward" state on member snapshots; members in the eject guard if D3 goes that way | No | minor | 1-2 days |

Total roughly 4-6 weeks of agent work across the repos, most of it the JasperFx preparation and its compliance
suite. The versioned-table fix in Polecat and Fisher is worth doing now on its own (D1), and is the only part with a
deadline, because it changes table names and both majors are still in alpha.

---

## 7. Decisions for Jeremy

**D1. Polecat and Fisher version bumps write into the old version's table.** File it and put versioned projection
tables (Marten's `ProjectionVersionAliasPolicy` rule, `_{Version}` for Version > 1) into Polecat 6.0 and Fisher 2.0,
with a migration-guide row ("a projection at Version 2 or higher gets a new table and rebuilds once on upgrade").
*Recommendation: yes, now, as its own issue in each repo, independent of #684.* The alternative is to refuse
`Version > 1` or to document "bumping a version needs a manual rebuild", which leaves the blue/green docs wrong.

**D2. Close #684 as written and replace it with the carry-forward design?** *Recommendation: yes.* Re-scope
polecat#490 and fisher#109 to "adopt composite carry-forward" (blocked on D1), since teardown needs no per-member
change in this design.

**D3. How are kept members known: declared on the bump, or per-member revision numbers compared with stored ones?**
*Recommendation: declared on the bump (`CarryForwardFrom(21, ...)`).* No stored per-member state, the user's intent is
explicit, and #6006's per-member fingerprint guards against a wrong declaration later. Per-member revisions can be
added on top without breaking anything.

**D4. API names.** `CarryForwardFrom(priorVersion, params Type[] members)` on the composite and
`ReadsCarriedStateOf<T>()` on a member are placeholders. *Recommendation: pick names you like; keep the declaration
on the composite, not on the member, because "unchanged since V21" is a statement about the bump.*

**D5. The reverse hazard (a kept member that read a changed member).** *Recommendation: refuse what is decidable
(`Updated<T>`/`Deleted<T>`), and add a check that fails at V22's first live batch if a kept member loads a changed
member's document type, before V22 is served.* Document that raw SQL escapes it.

**D6. Shared tables (no copy) as a later Wolverine-only optimization?** *Recommendation: not now.* Ship the copy;
revisit only if erdtsieck's numbers show the copy dominates.

**D7. Where the preparation runs: inside V22's own agent, or as a Wolverine job (wolverine#5630) like the backfill
decision?** *Recommendation: inside the agent.* It works with the plain daemon, needs no new placement, and the
composite is not usable live until it finishes anyway. The backfill went to a job because it runs beside a live
version; this does not.

**D8. Share the copy-forward seam with marten#5632?** *Recommendation: yes.* Answer #5632's parked question 1 with the
same store seam, so one implementation per store serves both.

**D9. Which release.** *Recommendation:* versioned tables in Polecat 6.0 / Fisher 2.0 (D1); carry-forward after the
.NET 11 wave in JasperFx 3.x / Marten 10.x minors, since it is additive. No Marten 9 backport.

**D10. Ask erdtsieck the four questions in 4.5 on marten#5247?** *Recommendation: yes, before building.* His answer to
question 2 decides whether he gets more than the 37% a split gives him.

---

## Appendix A. Suggested issue text for D1 (not filed)

**Polecat / Fisher: bumping a projection's Version replays into the old version's table**

Projection document tables are named from the document type only (`pc_doc_{type}`, Polecat
`Storage/DocumentMapping.cs:101`; Fisher the same), so V2 of a projection writes into the table V1 built and is
still writing. The aggregation loads the existing document and applies every event again.

Repro (Fisher, `main` 2021490): a `SingleStreamProjection` that counts `ProbeIncrement` events; append three; run
the daemon at Version 1; build a new store at Version 2 on the same file; run the daemon. Progression shows
`ProbeTally:All=3, ProbeTally:V2:All=3` and the document's count is 6.

Composite projections are worse in Fisher: members keep their own version, so a composite bump writes the
member's existing row at floor 0 and the composite stops with `ProgressionProgressOutOfOrderException` ("Expected
floor 0 but it had already moved"). In Polecat the floor-0 write is an upsert (`PolecatProjectionBatch.cs:138-142`),
so by code reading the composite proceeds and double-applies instead.

The blue/green docs (Polecat `docs/events/projections/async-daemon.md:505-530`, Fisher `docs/migration-guide.md:389`)
describe the new version building its own documents. Marten does this with `ProjectionVersionAliasPolicy`
(`_{Version}` table suffix for Version > 1, `src/Marten/Events/Projections/ProjectionDocumentPolicy.cs:30-47`) and by
giving composite members the composite's version (`ProjectionOptions.cs:463-466`).

## Appendix B. The probe

Three xUnit facts in a detached Fisher worktree (removed): `jfx684_composite_version_bump_probe` (members keep their
own version; members follow the composite version) and `jfx684_plain_version_bump_probe`, each one SQLite file, V1 run
to non-stale, then a fresh `DocumentStore` at V2 on the same file and the daemon run again. Results are in section
1.4. Not run against Marten (the outcome is fixed by versioned tables) or Polecat (no Polecat SQL Server container was
running; Polecat's result is from code reading).
