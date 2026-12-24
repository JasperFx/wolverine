# Morning summary, 2026-11-17 (critter-stack-net11 build-out)

Everything below was opened, merged or decided overnight. Ordered by what unblocks the most.

## 1. PRs waiting on you, in unblock order

### Releases first
| PR | What | CI | You |
|---|---|---|---|
| marten#6024 | Runtime-async on for net11 (#5886) | green | merge: holds Marten 10.0.0-alpha.2 |
| marten#6025 | `IgnoreAdvisoryLockHoldersForGapDetection(long)` (#5791) | green | merge: holds Marten alpha.2 and Wolverine's lock registration |
| weasel#872 | SQL Server key type change across foreign keys (#870) | green | merge, then Weasel **alpha.7** |
| weasel#868 | SQL Server: move a table onto a partition scheme in place | green | merge, then Weasel **alpha.7** |
| jasperfx#1209 | `projections floor` CLI (#1205) | green | merge, then JasperFx **3.5.0** |
| jasperfx#1212 | Read-your-writes position + `WaitForProjectionsAsync` (marten#6004) | green | merge, then JasperFx **3.5.0** |
| wolverine#5614 | 6.x backports of #5577, #5579, #5584 (against `6.0`) | green (49) | merge: frees the one-Wolverine-PR slot |

### Marten 10 (all green unless noted)
- Fixes: #6026 (flake), #6027 + #6028 [9.0] (GIN index), #6029 (duplicate `Index()` throws), #6030 (`QueryPlan`), #6040 + #6041 [9.0] (tenant stream bleed), #6043 (EF-backed aggregates), #6044 (compacted natural key)
- Features: #6045 (`PartitionPerTenant`), #6054 (removals + cleanup)
- Docs: #6046 (Tayra), #6047 (Wolverine-managed distribution)
- **Red, not yet investigated:**
  - #6053 default flips: docs lint MD051 (broken `#metadataconfig-enableall-also-enables-the-user-name` anchor in migration-guide.md:748) and the AOT runtime job
  - #6042 (tombstone DCB counter): 2 Core jobs
  - #6037 and #6038 [9.0] (batch query hang): EventSourcing jobs
- **Red until JasperFx 3.5.0 ships:** #6055 (read-your-writes)

### Polecat / Fisher
- Polecat: **#1040** default changes (green). Merge it before #1044.
- Polecat: **#1044** archived partitioning default (conflicting). Needs #1040 first, then a re-pin to Weasel alpha.7.
- Polecat: **#1043** `UseUnicodeKeys` (red). Needs Weasel alpha.7 and a re-pin.
- Polecat: **#1045** read-your-writes (red). Needs JasperFx 3.5.0.
- Fisher: **#626** Weasel alpha.6 + `AddCollation` (green). It also fixes main's red scoreboard counts.
- Fisher: **#625** 2.0 default changes (conflicting with what merged). Needs main merged in and its counts rerun.
- Fisher: **#627** read-your-writes (red). Needs JasperFx 3.5.0.

### Contributor PRs needing you
- **marten#5799** (elexisvenator, events before snapshot): needs a rebase. Then I run the stress matrix.
- **marten#6011** (erdtsieck, query across databases): your requested changes are pending. Our follow-up node does the all-tenants semantics.
- **marten#5710** (erdtsieck, cold streams): your review is posted with two blocking gaps.
- **jasperfx#1199 / #1200** (erdtsieck): review drafts are ready to post.
  - `~/code/jasperfx-review-pr-1199/REVIEW-PR-1199.md`
  - `~/code/jasperfx-review-pr-1200/REVIEW-PR-1200.md`: **#1200 has a real bug.** A single-tenant lag read on a database-per-tenant store returns empty.

## 2. Decisions waiting on you
1. **Saga Fault specs (7.0 headline, gates #5553 → #5554 → #5556 → #5415 → #5405)**
   - The wording review is in `~/code/wolverine-saga-faults/SPEC-REVIEW-5553.md`: 22 specs and 17 questions.
   - Key questions:
     - how `Compensate(T, TException)` gets a cross-service exception;
     - whether the fault goes to reply-to only or to the routes too;
     - whether `Compensate` stamps reply-to;
     - test seams for #5554.
2. **Id generator** (`~/code/id-generation-study/REPORT.md`)
   - The recommendation is the lock-free NewId layout everywhere, in each database's order. COMB is no better than v7.
   - Three questions:
     - the MAC/process id in public ids;
     - pointing `CombGuidIdGeneration` at the new generator;
     - the new Marten node.
3. **Node roles** (`~/code/wolverine-design-notes/NODE-ROLES-5601.md`), D1–D5:
   - the names;
   - whether Projections is in the first cut;
   - local queues on HTTP-only nodes;
   - whether HTTP-only nodes never lead;
   - whether Durability without Messaging is refused.
4. **#5586 is fixed (non-blocking by default).** Close #5588 as superseded, or keep it as 7.1 API?
5. **Aspire hosting:**
   - package names (`WolverineFx.Aspire.Hosting.*`);
   - `AddLocalStack` clashes with LocalStack's own package;
   - whether `WithReference` should set the AWS/Pub/Sub env vars.
6. **Saga retention (#5572):**
   - a start message for a completed saga is skipped;
   - a user `CompletedAt` property hides the base one;
   - turning retention off leaves rows;
   - the CosmosDB sweep uses the longest period.
7. **Read-your-writes names:**
   - `EventStorePosition`;
   - `LastAppendedSequence` holds the full position;
   - Paused is visible cross-node only with extended progression.
8. **marten#6035:** erase the plaintext tag value in `mt_dcb_tag_version`? The PR is now "Part of".
9. **weasel#869:** a partitioned table whose name contains "using" breaks later migrations. Fix before Marten 10 GA?
10. **jasperfx#1201** (per-identity rebuild): four questions, which you deferred to later this week. Note at `~/code/jasperfx-design-notes/jfx-1201-per-identity-rebuild-design.md`.
11. **Comments only you can post:**
    - the #5887 reply (draft is in the chat);
    - tell elexisvenator on marten#5813 to go with option A and open the PRs.
12. **Issues the permission check blocked workers from filing.** Say "file them":
    - Polecat's `PolecatDatabase` leaves `IDatabase.Id` null (draft at `.../scratchpad/polecat-issue.md`);
    - the Aspire Kafka/RabbitMQ samples fail to start ("targets multiple frameworks").

## 3. Releases ready once their PRs merge
- **Weasel 10.0.0-alpha.7:** #868 + #872. Then re-pin Polecat #1043/#1044.
- **JasperFx 3.5.0:** #1206, #1207, #1208 are merged; plus #1209, #1212. Unblocks Marten/Polecat/Fisher read-your-writes and Wolverine's #3521/#5360 work.
- **Marten 10.0.0-alpha.2:** #6024 + #6025, the JasperFx 3.4+/Weasel alpha.5+ pins, then its gate.
- **Then the Wolverine alpha.3 chain:** pins, #5570, the gate, 7.0.0-alpha.3.

### Wolverine branches ready locally (one PR at a time, after #5614)
| Branch | Worktree | What |
|---|---|---|
| `gh-5586-durable-local-nonblocking` (+ `-6x`) | `~/code/wolverine-5586(-6x)` | publisher never blocks on a full durable local queue; tests on 3 stores |
| `gh-5402-dlq-ordering-today` | `~/code/wolverine-dlq-ordering` | pins today's dead-letter ordering behaviour + docs |
| `locally-owned-dbs-followup` | `~/code/wolverine-locally-owned-dbs` | `IsNone` docs per mode; Polecat/Fisher `Contains(IDatabase)` |
| `gh-5403-analyzers-starter` | `~/code/wolverine-analyzers` | WolverineFx.Analyzers WOLV0001–0004; fixed 15 real hits |
| `gh-5603-aspire-hosting` | `~/code/wolverine-aspire-hosting` | Pulsar / LocalStack / Pub/Sub hosting packages, 14/14 tests |
| `gh-5572-retain-completed-sagas` | `~/code/wolverine-retain-sagas` | completed-saga retention, all 12 stores green |

## 4. Shipped and merged overnight
- **WolverineFx 5.41.1**: 35 packages, release V5.41.1. The first publish failed silently (expired key on `5.0`). Fixed by #5606 (trusted publishing). #3968 is closed.
- **Weasel 10.0.0-alpha.6**: 9 packages, prerelease tag. It contains #864, #865 (9.0), #866 and #867.
- **Wolverine:** #5584, #5577, #5579, #5578, #5608 (transient failure rules ×6 + docs), #5407 (round-trip timestamps; #3645 closed).
- **You merged:** JasperFx #1206, #1207, #1208; Fisher #622, #623; Polecat #1036, #1037, #1038.

## 5. Issues filed overnight
- **wolverine:**
  - #5591–#5597 (transient rules, all closed by #5608)
  - #5598, #5599 (7.1 follow-ups)
  - #5601 (node roles), #5602
  - #5603–#5605 (Aspire hosting)
  - #5607 (publish swallows push failures on main/6.0)
  - #5609, #5610 (MQTT culture-dependent timestamps)
- **jasperfx:** #1201–#1205, #1210 (`projections --advance` does nothing), #1211
- **marten:**
  - #6020
  - #6021–#6023 (older test problems)
  - #6031–#6035 (Polecat leads, all reproduced)
  - #6036, #6039, #6048–#6052 (incl. #6050: compaction may outrun async projections; reproduce first)
- **polecat:** #1032, #1033, #1034, #1035, #1039 (snapshot tests on `master`), #1041, #1042
- **fisher:** #621, #624
- **weasel:** #869, #870, #871
- **CritterWatch:** #1683 (stored-event rewrites), #1684 (tenant removal), #1685 (projection floor), #1686 (compaction skips cold streams)

## 6. Failed, left out, or worth knowing
- **Local Postgres needs cleanup:** the fixed-name MultiTenancy shard databases in `marten-postgresql-1` were left partitioned by a branch run. Marten master's sharding tests fail with 0A000 (weasel#871) until those databases are dropped. I didn't drop them.
- **Port 5433** (Wolverine's Postgres) is held by another project's container, `dcb-loadtest-pg17`. Workers used 5442.
- **Fisher main's README/HANDOFF scoreboard is red** after #622 and #623 merged together. #626 fixes it.
- **#5545 (supervisor heal) is blocked on a Bobcat 1.1 release.** The heal API isn't in any published Bobcat.Supervisor.
- **Your earlier decisions, recorded:** jasperfx#684 is out of this wave (backlog), and #1201 is deferred to later this week.
- **Stoat lessons:** 15 so far, in `~/code/wolverine/STOAT-LESSONS-2026-11-16.md`.
- **Full decision log:** `~/code/wolverine/CRITTER-STACK-NET11-TRIAGE-2026-11-16.md`.
