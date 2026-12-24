# 6.63 milestone run: handoff (2026-11-07)

## State right now
- (UPDATE: Actions re-enabled; see fourth session) GitHub Actions WAS DISABLED on JasperFx/wolverine. Re-enable only at the very end:
  `gh api -X PUT repos/JasperFx/wolverine/actions/permissions -F enabled=true -f allowed_actions=all`
- Merged today, squash, no CI: #5418 (GH-5406), #5419 (GH-5416, docs only), #5420 (GH-5409 rig), #5421 (GH-5411),
  #5422 (GH-5412), #5424 (GH-5413), #5425 (GH-5410), #5427 (GH-5423).
- Open in 6.63: #5414 (chaos round three), #5426, #5428, #5429, #5430 (filed today, all in the milestone).

## Progress, second session (afternoon 11/7)
- Merged: #5431 (GH-5428 MySQL (status, keep_until) index + bounded delete), #5432 (GH-5429 Oracle fence),
  #5433 (GH-5430 SQLite: store assigns node numbers + health checks parsed as UTC; leg2 seed 55 now CLEAN).
- Left out of #5429: Oracle Free connection exhaustion (ORA-12516) and dead letters during outages. Jeremy: leave them
  in the PR description only, do NOT file (Oracle is lower priority).
- Chain C results: leg4-b CLEAN; leg5 a/b (Toxiproxy) lost work == Work dead letters exactly (transient network
  errors on the commit, rig has no retry policy for them) = expected, not a bug; leg6 a/b (efpg) CLEAN.
- #5414 rig is now COMMITTED as WIP on gh-5414-chaos-round-three (rebased on main) with Processed.EnvelopeId added
  for #5426. Repro loop for #5426: scratchpad r5426/ (rig built at scratchpad rigmain/).
- Chain C DONE. leg7a pgshard: 8 duplicates (likely the #5426 shape, verify with envelope ids); leg7b CLEAN.
- #5426 ROOT CAUSE FOUND (see issue comment 11/7 afternoon): unfenced DB-queue ScheduleRetryAsync lets a resumed
  stale node write a 2nd scheduled copy. NEXT: fence on owner_id = Store.Durability.AssignedNodeNumber when
  WasPersistedInInbox, scheduled insert only if the delete hit (one statement), for PG first then SQL Server/MySQL/
  SQLite/Oracle senders. Red test: inbox row owned by node 99 -> ScheduleRetryAsync -> no scheduled row.
  Existing per-store tests to extend: */Transport/scheduled_retry_is_atomic.cs (none yet for PostgreSQL).
  Verify with rig at scratchpad rigmain (rebuild), seed 31, loop 4+ runs.
- Then: commit #5414 rig (drop WIP msg, write PR incl. leg5 = expected dead letters, leg8 not done), LocalGate.
- Scratchpad for this session: /private/tmp/claude-501/-Users-jeremymiller-code-wolverine/24d7065c-b49b-4ddc-980c-9052eabfe711/scratchpad

## Progress, third session (late afternoon 11/7)
- MERGED #5434 (GH-5426): DB-queue ScheduleRetryAsync fenced on owner_id = AssignedNodeNumber on all 5 stores,
  ALWAYS (not gated on WasPersistedInInbox -- the durable pop does not set it; the first version keyed on it and the
  rig found 41 dups on run 5). Rig seed 31: 8/8 CLEAN after. Issue #5426 closed.
- Open in 6.63 now: only #5414 (the rig PR). Still to check: leg7a pgshard 8 dups (seed 65) -- likely #5426,
  rerun it with the rig rebuilt on main to confirm.
- Intermittent: PostgresqlTests.Transport.inbox_outbox_usage.cascaded_response_with_outbox failed 3x on main
  (pong waits the full 5s poll; notification did not wake the listener), then passed. Watch it in LocalGate.
- Spare containers for MySQL/Oracle tests: WOLVERINE_MYSQL=...Port=3316..., WOLVERINE_ORACLE=...localhost:1531/FREEPDB1
- NEXT: rerun leg7a pgshard on main; commit #5414 rig (drop WIP), PR + merge; LocalGate; re-enable Actions; bump PR.

## Progress, fourth session (evening 11/7)
- leg7a pgshard rerun on main: seed 65 x3 + seed 67 = 4/4 CLEAN. The old 8 dups were #5426 (attempt-2 pairs).
- leg 8 (multi-tenant) BUILT: `CHAOS_TENANTS=1` (Tenancy.cs; red = {schema}_tenant on 5433, blue = same name on
  container wolverine-tenant-pg :5445). First smoke found GH-5435 (agent Uri has no port -> blue never got a
  durability agent, all delayed stuck). FIXED + MERGED #5436 (collision-only port qualification in
  MessageStoreCollection.categorizeStore; no Uri change for non-colliding setups). Smoke CLEAN after.
- #5414 rig: WIP commit amended with Tenancy + rebased on 084c9eb06; README tenancy section uncommitted.
- Session scratchpad: /private/tmp/claude-501/-Users-jeremymiller-code-wolverine/300e6214-9c76-4656-bafe-6d89d9353e99/scratchpad
  (r4 = pgshard reruns, r8 = leg 8 chain: seeds 81, 82, 83 with dbdown on wolverine-tenant-pg).
- After the rig PR, remove containers wolverine-tenant-pg, wolverine-mysql-3316, wolverine-oracle-1531, wolverine-toxiproxy.
- leg 8: 3/3 CLEAN (seeds 81-83). Rig bug fixed: ledger envelope_id was varchar(20) on MySQL/Oracle.
- #5438 (MySQL/SQL Server/SQLite outbox->queue move not atomic -> dup after scheduled retry) FIXED + MERGED #5439.
  Confirmation runs: scratchpad r8/mysql2.sh. PR body for #5414 drafted at scratchpad/pr5414.md.
- #5440 (rig, #5414 closed) MERGED. Milestone 6.63 has no open issues. Spare containers removed.
- ACTIONS RE-ENABLED. Bump PR #5441 (6.62.1 -> 6.63.0) open, CI running = the release gate. Monitor it,
  merge only when green (never --auto); run ./build.sh Pack locally before dispatching the publish (NU5104).
- #5441 CI run 1: 45/46, CIPersistence failed (GH-4701 test vs #5427 refusal, bisected); test updated on the bump
  branch (3578f5b77). Run 2: 49/49 GREEN, merge state CLEAN. #5441 MERGED (f54ad4cb4); main = 6.63.0.
  NEXT (11/8, Jeremy): review other open PRs first, THEN ./build.sh Pack + NuGet publish.
- JEREMY 11/7 evening: SKIP LocalGate. Rig PR -> re-enable Actions -> bump PR; its CI is the only gate.

## #5414 in progress
- Worktree `~/code/wolverine-5414`, branch `gh-5414-chaos-round-three`, UNCOMMITTED rig changes:
  Db.cs and Toxiproxy.cs (new), Node.cs, Driver.cs, csproj and README.md. They add the efpg, mysql, oracle
  and sqlite stores, the mysqlqueue, oraclequeue, sqlitequeue and pgshard transports, and the
  CHAOS_HANDLER_DELAY, CHAOS_RETRY_COOLDOWN, CHAOS_TOXIPROXY, CHAOS_DB_CONTAINER and CHAOS_DURABILITY knobs.
- Results so far: `/private/tmp/claude-501/-Users-jeremymiller-code-wolverine/8525f602-827b-43a5-8f8e-491babd767b4/scratchpad/r3/summary.txt`.
  Chain C (`r3/chainC.sh`, running from `scratchpad/rigbin`) runs leg4-b, leg5 a/b (Toxiproxy), leg6 a/b (efpg)
  and leg7 a/b (pgshard). It appends "chainC done" when finished. The leg4-sigterm-b entry marked exit=143 is the
  killed chain B run; chain C reruns it with 45 s of chaos.
- Done: leg1 MySQL (filed #5428 deadlock, plus #5426 evidence), leg1 Oracle (#5429), leg2 SQLite (#5430;
  Solo mode works), leg3 SQL Server dead letter replay (seed 57 clean; seed 58 had 16 duplicates, #5426 evidence),
  leg4a clean (it took 50 min to settle because of the handler delay backlog).
- NOT done: leg8 (multi-tenant inboxes). It needs a database per tenant and a separate tenant container to pause.
  Say so in the PR, and keep #5414 open, or file leg 8 separately.
- Next: read chain C results, file an issue per finding (milestone 6.63), commit the rig, and open and merge the PR.
  Every PR goes to milestone 6.63 and is merged with `gh pr merge --squash` immediately. One at a time.

## Then
1. Fix #5426, #5428, #5429 and #5430, plus anything new, one PR at a time, with tests red then green.
2. Full local gate: `./build.sh LocalGate`. First `docker stop weasel-mysql-1 weasel-oracle-1`, because they hold
   3306 and 1521, and restart them afterwards. Then remove the spare containers: wolverine-mysql-3316,
   wolverine-oracle-1531, wolverine-toxiproxy.
3. Re-enable Actions, then open ONE PR bumping `<Version>` in Directory.Build.props from 6.62.1 to 6.63.0.
   Let CI run as the official release gate, and monitor it.

## User preferences this session
- Spoken updates via `say`, prefixed "For Wolverine, " (user corrected the spelling 11/7).
- Any new issue found goes into milestone 6.63 and the queue.
- Ask for a clean session when context gets full.
