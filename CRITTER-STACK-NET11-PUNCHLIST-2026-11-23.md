# Critter Stack on .NET 11: revised punchlist, 2026-11-23

Replaces the RC plan's remaining nodes and the 11/22 GA draft (`CRITTER-STACK-NET11-GA-PLAN-2026-11-22.yaml`).
Nothing in Stoat has been changed yet; the plan edits are listed at the end for your OK.

## Where every package stands (NuGet, 11/23 afternoon)

| Package | Published | Unreleased on the default branch | Open in the .NET 11 milestone |
|---|---|---|---|
| JasperFx | **3.14.0** stable (today) | nothing | no milestone; #1287 shipped in 3.14.0 but is still open |
| Weasel | 10.0.0-rc.1 (11/21) | #919 (CREATE TABLE race, weasel#918) | #803 release page, #904 docs review |
| Marten | **10.0.0-rc.2** (today) | nothing; PRs #6168 (Npgsql logging) + #6170 (docs) open | **0 open**; new contributor bug #6165 has no milestone |
| Polecat | 6.0.0-rc.1 (11/21) | #1129 (append allocations) | #1136, #1128, #1127, #1106; **6 issues from today have no milestone** |
| Fisher | 2.0.0-rc.1 (11/21) | nothing | #677, #657; **6 issues from today have no milestone** |
| Wolverine | **7.0.0-beta.2** (today); rc.1 bump reverted | 38 commits: docs review, #5916/#5917/#5920 partitioning, #5924 NATS interop, Marten rc.2 pin | 8 open (below), plus esond's #5835/#5831 with no milestone |
| CritterWatch | 1.5.0 (1.x); 2.0 unpublished | n/a | 22 open, most are epics or post-1.0 |
| ai-skills | 1.18.1 | n/a | 9 open; #480/#481 have no milestone |

## The remaining work, by repo

### JasperFx (no milestone, by policy)
- **#1287**: the null-key rule shipped in 3.14.0 (#1288). Close it, or split out the "diagnostic for unset keys" part if that didn't ship.
- #684 (composite member tables) belongs with Marten 10.1, not .NET 11.
- Nothing else. **JasperFx 3.14.x is the final for the wave** unless a downstream fix needs it.

### Weasel 10.0
- **polecat#1136 may need a Weasel fix.** The shared `pf_/ps_pc_events_is_archived` DDL is check-then-act per schema, so two stores race. If the fix belongs in Weasel's SQL Server partition DDL, it's the last Weasel code change. Otherwise Weasel is code-complete.
- #803 release page/sidebar, #904 docs review (yours, gates GA).
- **Proposal:** no Weasel rc.2. #919 (plus any #1136 fix) rides straight into **10.0.0 GA** once Polecat confirms #1136.

### Marten 10.0
- Merge #6168 (+ the 9.0 backport #6169) and #6170 (docs).
- **#6165** (DateTime.Kind lost in LINQ object projections, from ondrejjanecka): under the contributor rule this goes into 10.0, gets a 9.0 cherry-pick and a Polecat check. It's not a regression, so it **doesn't block GA** if it slips.
- #6125 docs review (yours, gates GA). The other session's docs work is #6170.
- Everything else is in 10.1.0 (cold storage, natural key uplift #5813, #6114, etc.).

### Polecat 6.0 (the most remaining work)
- **#1136** shared partition function/scheme race (real bug, found from a Wolverine CI flake). Must fix.
- **Marten 10.0 burn-down port**, filed today with no milestone:
  #1130 aggregate stream stats (jasperfx#1282), #1134 adopt marten#6144 defaults, #1135 check the #6147/#6148 fetch-plan shapes,
  #1137 null natural key rule + LINQ summary + docs review pattern, #1132/#1133 docs. **Proposal: all six into 6.0.**
- #1128 allocations: about 1.9 KB/op is left after #1129, which is SqlClient's cost of the longer #1072 lock SQL. **Your call:** accept it and close, or keep digging.
- #1127 review every changed default (manual, yours).
- #1106 docs review (yours, gates GA).
- → **Polecat 6.0.0-rc.2** once those land, because the defaults and the stats API change behaviour.

### Fisher 2.0
- **#677** IRevisioned/interface conventions on base-class properties (Wolverine #5658 carries a workaround until it's fixed).
- **Port of the same burn-down**, filed today with no milestone: #678, #682, #683, #684, plus docs #680/#681. **Proposal: all into 2.0.**
- #657 docs review (yours).
- → **Fisher 2.0.0-rc.2**, same reason as Polecat.

### Wolverine 7.0
| # | What | State | Blocks |
|---|---|---|---|
| **#5926** | Kafka buffered listener loses an in-flight message on stop | deterministic repro, no PR | **rc.1** (data loss) |
| **#5756 → #5897** | Natural keys (elexisvenator's PR), then the API/docs review | #5756 CONFLICTING; another session has a `natural-keys-5756-rebased` worktree | **rc.1** (API shape is the 7.x commitment) |
| **#5721** | [DeduplicatedWithResponse] + UpdatedAggregate claim in tx | esond is waiting on a Marten with `ProjectLatestForCommit`; #5930 pinned rc.2 today, so it's **unblocked** | rc.1 (or 7.1 if esond can't get to it) |
| #5835 | [Deduplicated] commit-then-fail treated as a duplicate | #5868 fixed Marten + Http; confirm Polecat/Fisher | **milestone 7.0** |
| #5831 | [Deduplicated] gRPC telemetry | small, two naming questions | **→ 7.1** |
| #5695 | partitioned topology loop | loop fixed (#5763/#5764); left open for the per-group ordering redesign | **→ 7.1** (re-milestone; the 7.0 bug is gone) |
| #5736, #5760 | CI flake tails | partially fixed | GA (CI comes back at GA) |
| #5155 | migration guides vs the shipped diff | | GA |
| #5715 | docs review | the other session's docs review work feeds it | GA (yours) |
- Then **7.0.0-rc.1**, pinned to Polecat rc.2 + Fisher rc.2 + Marten rc.2 + JasperFx 3.14.x + Weasel (rc.1 or GA).
- **Perf gate (decision 4 from 11/20):** rc-wolverine still waits on `perf-round`. **Your call:** run the Wolverine perf round before rc.1 as planned, or move it to a GA gate so rc.1 can go out as soon as the fixes land.

### CritterWatch 2.0 (after Wolverine rc.1, per the 11/20 plan)
- Plan nodes `cw-consume-wolverine` / `cw-gate` / `cw-publish` wait on Wolverine rc.1.
- Real 2.0 work: **#1706** SignalR batching response loss (a bug), #1684 remove tenant (in progress: `net11-1684` worktree), #1683 stored-event rewrites, #1336 slow registration with no feedback.
- **#1687 jobs view should leave 2.0.** Jobs (wolverine#5630) moved to 7.1, so the view has nothing to show.
- **Proposal: cut 2.0 to the bugs plus the started work.** Move the `post-1.0` epics (#14, #208, #487, #621, #675) and the discussion/plan/investigate items (#819, #890, #1544, #1611, #1633, #1669) out to 2.1 or Backlog. The rest (#1386, #1525, #1695, #1696, #1697, #836) need your keep-or-move.
- Untriaged: mysticmind's six (#1699–#1704) and uniquelau's #1698 (DurableEndpointGuard is a CritterWatch class, so it belongs here). These need triage. #1698 is a user-facing bug and the obvious 2.0 candidate.

### ai-skills (.NET 11, last)
- #327/#328/#329 migration skills wait on each repo's readiness. #330/#331/#332 can start now. #477/#478 are ready.
- **Proposal:** #480 and #481 (marten#6144 defaults) go into .NET 11.
- #333 is the release that ships alongside the GA replay.

## Proposed order

1. **Now (parallel; no publishing):**
   Wolverine #5926 · Polecat #1136 (+ Weasel fix if needed) · Polecat burn-down six · Fisher #677 + burn-down six ·
   Marten #6168/#6170 merges + #6165 triage · natural keys #5756 (other session) → #5897 · nudge esond on #5721.
2. **Publish round:** Polecat 6.0.0-rc.2, Fisher 2.0.0-rc.2 → Wolverine pins them → (perf round?) → **Wolverine 7.0.0-rc.1**.
3. **CritterWatch 2.0** consumes Wolverine rc.1 (the cut-down list) → 2.0.0-alpha/beta. ai-skills #330/#331/#332/#477/#478 run alongside.
4. **GA gate per repo:** your docs reviews (#904, #6125, #1106, #657, #5715, jasperfx#1262), migration guides (#5155), Polecat defaults review (#1127),
   GitHub Actions back on with one green run on the release commit, flake tails (#5736/#5760).
5. **GA order:** Weasel 10.0.0 → Marten 10.0.0 → Polecat 6.0.0 + Fisher 2.0.0 → Wolverine 7.0.0 → CritterWatch 2.0.0 → ai-skills release (#333).

## Decisions (answered 11/23): 1 perf before GA · 2 yes · 3 yes · 4 yes to all · 5 yes · 6 add nodes to the RC plan
Applied 11/23: milestones moved; polecat#1128 closed as accepted; CritterWatch post-1.0/discussion items + #1687 → no milestone (backlog);
CW#1698 → 2.0. RC plan got the fix nodes, polecat-rc2/fisher-rc2, wv-pins-rc2, docs-review nodes on the readiness nodes,
perf-wolverine-ga, and ga-weasel/marten/polecat/fisher/wolverine. perf-round unlinked from rc-wolverine.
critterwatch-2-0: cw-jobs-view removed; cw-signalr-batching (#1706) + cw-durable-endpoint-guard (#1698) gate cw-gate.
ai-skills-net11: #480/#481 added under skills-complete.

## Decisions as asked
1. Wolverine perf round: still before rc.1, or move it to GA?
2. Polecat #1128: accept the ~1.9 KB/op residual?
3. Polecat rc.2 + Fisher rc.2 before Wolverine rc.1: yes/no?
4. Re-milestone: #5695 → 7.1, #5831 → 7.1, #5835 → 7.0; the 12 Polecat/Fisher ports into 6.0/2.0; #480/#481 into ai-skills .NET 11. (Standing rule says yes. Listed here because another session filed them today.)
5. CritterWatch 2.0 scope cut as above, including #1687 out.
6. Stoat: archive `critter-stack-net11-rc` (11 non-done nodes left, 6 of them idle `-b/-c` gate slots) and import one `critter-stack-net11-ga` plan built from this list, keeping the gate-slot nodes. Or keep the RC plan and only add nodes?

## Stoat edits once you OK it
- Mark stale: the RC plan's `weasel/marten/polecat/fisher-readiness` nodes are READY/unrealized, but those RCs already shipped. Their real remaining content is the GA items above.
- New plan nodes: #5926, natural keys (#5756/#5897), #5721, #5835, polecat #1136 + six ports, fisher #677 + six ports, polecat-rc2, fisher-rc2, wv-pins-rc2, rc-wolverine (perf-gated or not), GA chain (from the 11/22 draft).
- `critterwatch-2-0`: drop `cw-jobs-view`, add #1706/#1698, re-point at the new plan's rc-wolverine.
- `ai-skills-net11`: add #480/#481; re-point the readiness deps at the new plan.
