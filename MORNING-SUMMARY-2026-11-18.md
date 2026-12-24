# Morning summary, 2026-11-18 (critter-stack-net11, overnight 11/17 → 11/18)

Every batch below went through a full local gate (stores) or all-green GitHub Actions (Wolverine) and was merged with a merge commit. Nothing merged red. The decision log is `CRITTER-STACK-NET11-TRIAGE-2026-11-16.md`; the running state is `HANDOFF-EVENING-2026-11-17.md`.

## 1. Needs you

### Four issues the permission classifier would not let workers file
Each is a real bug or a small API request. I did not file them on the workers' behalf. The drafts are in the scratchpad (`/private/tmp/claude-501/-Users-jeremymiller-code-wolverine/ff60dfd0-26e8-4983-9312-17c6ea473e14/scratchpad/`).

| Repo | What | Draft | Blocks |
|---|---|---|---|
| marten | A multi-stream `SaveChangesAsync` locks `mt_streams` rows in append order, so two commits touching the same streams in different orders deadlock (40P01). Retries hide most; about 1 run in 10 they run out. Fix direction: lock every touched stream row up front, ordered by id. Polecat probably has it too. | `marten-lock-order-issue.md` | wolverine#5625 (tests written, held on local branch `batch/wv4-5625-multistream`) |
| jasperfx | `JasperFxAsyncDaemon.CatchUpAsync` can throw "The channel has been closed" after `StartAllAsync()`, though the catch-up worked (about 1 in 220). | `jfx-catchup-issue.md` | nothing |
| weasel | Make `PostgresqlMigrator.RunsInOneTransaction` public, so Wolverine's un-partition inbox script can follow the rebuild transaction rule (its inner `commit;` ends the migrator's transaction early today; the rebuild itself stays atomic). | point 3 of `wv3-questions.md` | nothing urgent |
| wolverine | A TCP listener that can't bind its port still reports itself started, and messages go to whoever holds the port. | `flakes/tcp-issue.md` | nothing |

### Decisions workers made, each built as recommended (review when convenient)
- **marten#6003 (park a failing slice) was not built.** Its core belongs in JasperFx.Events, so it's a JasperFx 3.7 item with #1215/#1222. Six design points: `m5-questions.md`. Polecat's port (#1053) waits on it.
- **Marten M6** (`m6-questions.md`): the Live write cache uses take-on-read, not a copy. The expected-version, batched and `FetchManyForWriting` fetches are still uncached, so Wolverine's aggregate handler chains that carry a version don't benefit yet (worth a follow-up issue). A Live fetch now reports the newest version its reads saw. One gap: `DeleteSingleEventStreamAsync(id)` without a tenant, in a database-per-tenant store, leaves tag-version rows.
- **WV4 read-your-writes** (`wv4-questions.md`, 7 points): no token from write endpoints without the attribute, 5 s default wait, handlers honour an incoming token, malformed tokens are ignored, the token's tenant isn't checked. F# users can't write `[WaitForProjection<T>]` (no generic attributes); a non-generic `[WaitForProjection(typeof<T>)]` would be new public API.
- **WV3** (`wv3-questions.md`): Serializable outboxed sessions are documented with a clear error, not supported. A per-identity rebuild from a node that doesn't own the shard is refused (`ShardLiveOnAnotherNode`); routing it to the owning node is a 7.1 idea, not filed.
- **Polecat P5/P6/P7** (`p5-questions.md`, `p6-questions.md`, `p7-questions.md`): Polecat's daemon progression write now checks the floor (throws `ProgressionProgressOutOfOrderException`, like Marten); late-event detection has an opt-out `opts.Events.EnableLateEventDetection`, off under `RestoreV5Defaults()`.
- **Behaviour changes in the migration guides tonight:** Polecat `SnapshotWithoutStreamException`; Marten `mt_high_water_skips` gains `tenant_id` in its key (a Marten 9 node writing a skip against a 10-migrated schema fails on the old constraint name); re-storing a loaded saga at its loaded revision now throws `ConcurrencyException` (Marten 10); correlation ids are on by default in Marten 10 / Polecat 6 / Fisher 2.

### Smaller calls
- **6.x backport?** The back-pressure race fixed in wolverine#5640 (a node that gave up a slot kept executing its messages) probably exists on 6.x too.
- **Flaky test left alone:** `inbox_outbox_usage.cascaded_response_with_outbox` waits 5 s, which equals the Postgres queue poll interval when notifications are off. The fix is a longer wait or faster polling, and that's your call under the no-loosening rule.
- **Release notes** for Marten alpha.2, Polecat alpha.5 and Fisher alpha.3 are one plain sentence plus GitHub's generated PR list. Rewrite as you like.
- **Polecat's default LocalGate runs one framework.** P4–P6 were gated on net11.0 only; I gated Polecat main on net10.0 afterwards (clean). P7 used `--framework all`. Worth making `all` the default.

### Environment on this box
- `dcb-loadtest-pg17` holds port 5433, so Wolverine's own `wolverine-postgresql-1` is only "Created". Workers used the CritterWatch Postgres on 5442 in their own databases.
- Six Cosmos emulator containers, 10–13 h old, are still running.
- The #5587 worker briefly ran EfCoreTests against `dcb-loadtest-pg17` (holds 5433) in its default `postgres` database before stopping it; Wolverine/EF schemas may be left there.
- Leftover test databases: `marten_testing_m4` (Marten Postgres), `polecat_p5` (SQL Server), `wv_bug4866`, `wv_flakes*` (CritterWatch Postgres).
- Workers dropped two stale DCB test schemas (`tracked_appends`, `dcb_tx_dedup`) on the shared Postgres that were failing MartenTests.

## 2. Published
- Marten **10.0.0-alpha.2** (9 packages), Polecat **6.0.0-alpha.5** (3), Fisher **2.0.0-alpha.3** (4), all on JasperFx 3.6.0; Marten and Fisher on Weasel alpha.10, Polecat on alpha.9. Marten alpha.2 includes M5.
- Earlier on 11/17: JasperFx 3.6.0; Weasel 10.0.0-alpha.8, .9, .10.
- **Not published yet:** Marten M6/M7, Polecat P5–P7 and Weasel W5 are on main/master for the next alphas.

## 3. Merged overnight

| Repo | PR | What |
|---|---|---|
| marten | #6075 | M4: per-identity rebuild (#6071), provisioning timeout (#6060), sequential Guid ids, `LastAppendedPosition` |
| marten | #6077 | M5, 12 issues: late events (#6007), tombstone tag versions (#6035), #5642 restored, #6021, #6022, #6039, #6049, #6052, #6063, #6069, #6073, #6074 |
| marten | #6079 | M6: Live aggregate write cache (#5225); tag versions on archive / un-archive / `AssignTagWhere` / stream delete (#6078) |
| marten | #6082 | M7: **Marten 9 DCB tag tables now migrate to the 10.0 defaults (#6081)**; `AssignTagWhere` stays in its tenant (#6080) |
| polecat | #1066 | P4: fetch-for-writing version race + `SnapshotWithoutStreamException` (#1049), `QueryAcrossAllDatabasesAsync` (#1048) |
| polecat | #1068 | P5: per-identity rebuild (#1060), stored-event rewrite (#1034) |
| polecat | #1069 | P6: late-event recovery (#1054), daemon honours `IncludeArchivedEvents` (#1065), gate track locks |
| polecat | #1071 | P7: Live cache never serves an archived/deleted stream (#1035), `AssignTagWhere` tag versions (#1070) |
| fisher | #631 | Weasel alpha.10 |
| weasel | #887 | W5: FK migration ordering (#883 Postgres, #886 SQL Server); also a partitioning rebuild that kept its PK silently dropped referencing FKs |
| wolverine | #5639 | Node workloads (#5601) |
| wolverine | #5640 | ASB suite ~59 → ~18 min; **back-pressure race fix** (a node that gave up a slot kept running its messages) |
| wolverine | #5641 | WV3: Marten alpha.2 / Polecat alpha.5 / Fisher alpha.3 / Weasel alpha.10 (#5570), gap-probe lock registration (#5620) |
| wolverine | #5643 | WV4: read-your-writes `[WaitForProjection<T>]` + `Wolverine-Consistency-Token` (#5401), Cosmos fixture cleanup (#5634); also an F# codegen fix for `IQuerySession` |
| wolverine | #5645 | Three timing-dependent tests fixed at the root (Bug_4777 backlog leak, TCP fixed port, queue-ordering first poll); none caused by #5640 |
| wolverine | #5646 | #5587: a destination slow to take messages no longer holds up the others, in flushes and durable recovery (all stores); default behaviour, no new API (decisions in wv5587-questions.md); 6.x backport #5648 merged to 6.0 on 49/49 green (unreleased; docs badge says 6.65) |

Plus the version bumps marten#6076 and polecat#1067.

## 4. Filed overnight
marten#6078, #6080, #6081; polecat#1065, #1070 (+ a comment on #1035); weasel#886 (by a worker); wolverine#5644 (F# HTTP AOT roots block doesn't compile, by a worker).

## 5. Still open / next
- **Blocked on you:** wolverine#5625 (Marten lock-order issue), polecat#1053 (#6003 / JasperFx 3.7), polecat#1057 (design discussion today), #1050/#1051 (contributor PRs #5813/#5710), #1055 (marten#5632).
- **Wolverine queue:** nexware-sk's PR #5628 has no CI yet because its fork workflows need your approval to run; #5644 (F# AOT roots) is next.
- **Next alphas** when you want them: Marten alpha.3 (M6, M7), Polecat alpha.6 (P5–P7), Weasel alpha.11 (W5).
