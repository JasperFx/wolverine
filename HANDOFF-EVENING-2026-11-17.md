# Evening handoff, 2026-11-17 (state for compaction or a new session)

Read with: `CRITTER-STACK-NET11-TRIAGE-2026-11-16.md` (decision log), the scratchpad `triage/WORKER-RULES.md`, Stoat plan `critter-stack-net11`.

## Process rules in force
- **Wolverine:** PRs gated by GitHub Actions; merge with `--merge` only when every check is green. One Wolverine PR at a time.
- **Marten / Polecat / Fisher / Weasel / JasperFx:** batches of up to 5, full local gate through `stoat gate exec critter-stack-net11/gate-slot-<repo>[-b|-c] -- <gate>`, then self-merge with `--merge` on GREEN only.
- Weasel gates also hold `marten-db` (shared Postgres).
- ASB is opt-in for Wolverine gates (`--gate-with AzureServiceBus`).
- Never merge red. Minimize publishing.
- **Approved publishes:** Marten 10.0.0-alpha.2 + Polecat 6.0.0-alpha.5 + Fisher 2.0.0-alpha.3 together, once Marten M4 and Polecat P4 have merged.

## In flight (background agents of the main session, by task id)
- **#5640 ASB times + Bug_4866 race fix**: MERGED 956f6708c (48/48 green).
- **WV3**: MERGED #5641 (999969658).
- **Polecat P6**: MERGED #1069 (104b3f4c0), #1054 + #1065; #6069 fixed for Polecat too.
- **Marten M6**: MERGED #6079 (95654e009), #5225 + #6078.
- **Polecat P7**: MERGED #1071 (f97dace90), #1035 + #1070.
- **Marten M7**: MERGED #6082 (853236c08), #6081 + #6080.
- **Weasel W5**: MERGED #887 (a3b403e40), #883 + #886 + silent FK loss on partition rebuild; unpublished.
- **WV4**: MERGED #5643 (13b3e2053), #5401 + #5634; #5625 held on local branch batch/wv4-5625-multistream (Marten lock-order issue for Jeremy).
- **Flake fixes**: MERGED #5645 (e45b5719d).
- **#5587**: MERGED #5646 (3cfe6c690) and 6.x backport #5648 (c04ab404b).
- **#5644**: PR #5650 open, main session merges on all-green.
- **Marten M8**: MERGED #6084 (d913c4816), #6083 + closed #5811/#5812.
- **JasperFx 3.7**, worker `abf5d5a8f883e96e4`: #1215, #1222, #1227, #1228; full gate, merge; main session bumps + publishes 3.7.0.
- **wolverine#5628** (nexware-sk): CI approved and running; merge as theirs on all-green.
- **Polecat P8**: MERGED #1074 (ad10c627b).
- **Marten M9** #6088, **M10** #6089, **M11** #6090 (JasperFx 3.7.1): all MERGED. Marten has nothing queued; alpha.4 when Jeremy wants it.
- **JasperFx 3.7.1** (#1231, #1232, #1233): worker running; then bump + publish.
- **Wolverine #5554 + #5556** implementation, worker `ab7bd89ca7955a8ad`: on branch gh-5554-5556-specs; ONE PR; main session merges on all-green.
- **Polecat P9** (running): #1057 (option 1, tenant_ordinal), #1032, #1039, #1042, #1047, #1072 (sp_getapplock per missing stream id, approved), #1063 last; one LocalGate, then one PR per issue, self-merge each. Not #490, #1050, #1051, #1053, #1055.
- **Marten M4**: MERGED #6075 (266598069); bump #6076 merged (e0ee158b1). Ready to dispatch `on-manual-do-nuget-publish.yml --ref master`.
- **Fisher alpha.3 prep**: MERGED #631 (202149041), Weasel alpha.10, gate green (Stoat run c47ff10f). Ready: `gh release create v2.0.0-alpha.3 --prerelease --target 202149041bbc88af26abc34f72b2f9078b5534ef -R JasperFx/fisher`.
- **Polecat P4**, `a6e277c5636aadd8b`: #1049 (port of #5799) + #1048 (QueryAcrossAllDatabases). Gating.
- **Wolverine node roles #5601**: MERGED #5639 (9d7725a98) on 48/48 green CI; #5601 closed.
- **Marten M5**: MERGED #6077 (215faafc2), 12 closed; #6003 held (JasperFx 3.7 design).
- **WV-ASB**, worker `ab339839e5faee3b9`: branch gh-asb-test-times, builds locally and WAITS for the main session before opening its PR (WV3 goes first if ready).
- **Polecat P5**: MERGED #1068 (a2824eec3), #1060 + #1034; not in alpha.5.

## Queue after those (no decisions needed)
- **Publish:**
  - Marten: bump PR, then `gh workflow run on-manual-do-nuget-publish.yml -R JasperFx/marten --ref master`.
  - Polecat: bump PR (Directory.Build.props Version 6.0.0-alpha.5), then `gh release create v6.0.0-alpha.5 --prerelease --target <merge sha>`; the `v*` tag push runs "Publish to NuGet" (publish.yml).
  - Fisher: same, `gh release create v2.0.0-alpha.3 --prerelease --target <merge sha>` (title "Fisher 2.0.0-alpha.3"); tag push runs publish.yml.
  - Before dispatching, check `api.nuget.org/v3-flatcontainer/<pkg>/index.json`, and pack locally first. Count "Your package was pushed".
- **Wolverine (one PR at a time):**
  - WV3: pins Marten alpha.2 / Polecat alpha.5 / Fisher alpha.3 / Weasel alpha.10; #5570 Marten 10 adoption; #5620 gap-probe lock registration; drop the IncomingEnvelopeTableDelta begin/lock/commit wrapper, since Weasel #884 covers it.
  - WV4: #5401 read-your-writes (`LastAppendedPosition`, `[WaitForProjection<T>]`, Wolverine-Consistency-Token), #5625 multi-stream testing, #5634 Cosmos fixture.
  - WV-ASB: plan node `wv-asb-test-times`; report at `~/code/wolverine-design-notes/ASB-TEST-TIMES.md`.
  - #5587, plus nexware-sk's PR #5628 (merge as theirs).
- **Marten:**
  - M5: #6003 parking, #6007 late-event recovery (both on #6071), #6035 tag erasure like Polecat, #5642 restore the reverted #5644 fix.
  - M6: #5225 Live aggregate cache (the rest folded into M5).
- **Polecat:** P6 after M5 merges: ports #1053/#1054, #1065 (daemon honours IncludeArchivedEvents like Marten), + any new ports of M5 issues.

## On hold / for Jeremy
- JasperFx 3.7: #1222, #1215, `wv-jobs-core` (#5630). On hold until Jeremy says go.
- polecat#1057: design discussion tomorrow.
- erdtsieck #5710 (two blocking gaps) and elexisvenator #5813 (natural-key PRs) are waiting on them.
- Morning summary due by 5:00 AM Central: write `MORNING-SUMMARY-2026-11-18.md` and an artifact, as on 11/17.

## Published today
JasperFx 3.6.0; Weasel 10.0.0-alpha.8, alpha.9, alpha.10; Marten 10.0.0-alpha.2, Polecat 6.0.0-alpha.5, Fisher 2.0.0-alpha.3 (22:42). JasperFx 3.7.0 (11/18 07:15). Marten 10.0.0-alpha.3; JasperFx 3.7.1; Marten 10.0.0-alpha.4; Polecat 6.0.0-alpha.6; Weasel 10.0.0-alpha.11; Fisher 2.0.0-alpha.4, Polecat 6.0.0-alpha.7, Marten 10.0.0-alpha.5 (all JasperFx 3.8.0).

## Merged today (highlights)
- jasperfx#1216/#1217/#1219/#1221/#1223/#1224/#1226
- weasel#876/#878/#880/#884
- marten#6070/#6072/#5799/#5645 (+#6011)
- polecat#1062/#1064
- fisher#630
- wolverine#5629/#5633/#5637/#5638

## End of this session (Jeremy, 11/18)
When the local Marten, Polecat and Wolverine work is done: list the running Docker containers, STOP (not remove) the ones this work opened (test databases, brokers, ASB and Cosmos emulators), and ask Jeremy about any we didn't start (e.g. `dcb-loadtest-pg17`). Critter Stack work then moves to another agent.

## Wolverine handed off (11/18, Jeremy)
All Wolverine work now belongs to the long-running-jobs session (local_da08fa73-da70-4482-b22a-6ed1adc65f18): #5554/#5556 PR (forwarded when opened), #5654 spike, #5415, #5405, CritterWatch saga issues. This session keeps Polecat P10 + Polecat 6.0.0-alpha.6 and the Docker shutdown.

## End of 11/18 (wrap-up)
Merged today in this session: jasperfx #1236, #1240 (#1237-#1239); weasel #889 (#888), #893 (#890), #894 (alpha.11 PUBLISHED); polecat #1085 (#1075), #1091 (#1086-#1088), #1092 (#1089); fisher #640 (#632-#634,#636,#637), #642 (#635,#638,#639,#641). marten #6099 (#6092 on Weasel alpha.11, #6094, #6098). New: marten#6096/weasel#895 (self-ref FK detach on PG17), marten#6095 (pgstat.stat vs /dev/shm), DCB compliance test failed once under load (not root-caused).
Stale Stoat nodes removed (11). Studies written: COLD-STORAGE-VS-COMPACTION-STUDY-2026-11-18.md (7 decisions), COMPOSITE-MEMBER-TABLES-FEASIBILITY-2026-11-18.md (D1 done; D2-D10 open). Parity audit: scratchpad parity-audit-2026-11-18.md.
For Jeremy on 11/19: marten#5710 (rebase by us? + study decisions), #5813 natural key, #6003 park slice, composite carry-forward D2-D10, weasel#891 (bucket partition + FK design), weasel#892 (partition map; Marten-side look), polecat#1090 (MARS sync I/O), Fisher SelectMany leftovers vs Polecat, wolverine#5667 6.x backport, backfill (marten#5632) still parked.

## Queued for the next Polecat batch (11/20)
- polecat: TryResolveTenant synchronous pc_tenants read without MARS (option b: Polecat-side override, follow-up to #1090/#1096).

## Paused: marten#5710 cold storage (11/20)
Branch gh-5710-cold-storage-paused on JasperFx/marten (dfd0760a8 merge of master into PR head; 9f1e120a4 WIP, 8 test compile errors). Worktree ~/code/marten-5710, state in its PAUSED-STATE.md. Open: Guid identity (refused), Inline missing-doc-with-warm-events null rule, compaction lag-guard rule change, AsyncOptions IgnoreColdStreams flag issue (lag-guard hole already filed as marten#6114). Anne comment draft unposted: scratchpad/m5710-comment-draft.md.

## Paused discussion: marten#6003 park failing slice (11/20)
Design note ~/code/wolverine/PARK-FAILING-SLICE-DESIGN-2026-11-20.md (section 10 = multi-stream identity classes). Decision 1 decided (single + multi-stream in 10.0; class C pauses). Resume at decision 2 (single-stream replay = full re-fold, recommended); then 3-17. Composite carry-forward PARKED by Jeremy 11/20: later, not in the .NET 11 wave.

## In flight at 11/20 ~11:30 (before compaction)
- JasperFx: #6003 phase 2 worker (multi-stream parking, resume fold, slice index, multi-stream RebuildIdentityAsync, stepper contract). Phase 1 merged (jasperfx#1251). Publish JasperFx 3.10.0 AFTER phase 2; then stores adopt (tables, batch ops, loaders reading tags/unreadable rows, enroll ParkedIdentityCompliance; Marten adds natural-key fact); then Wolverine/CritterWatch (#1693).
- Wolverine PRs in CI (merge on all-green, --merge): #5690 pin bump (JasperFx 3.9.0/Weasel a12/Marten a6/Polecat a8/Fisher a6, drops `case Foo _:` workaround, EF Core CI split); #5692 #5676 flake root causes. Workers also on #5635 (6.0 own db prefix, PR vs 6.0), #5545 (supervisor recreates owned degraded services), #5688's 6.0 backport. 7.0 left after these: #5658 (waiting on sharmis-tp), #5613 (esond), #5630/#5598 jobs ON HOLD, #5155 release-time.
- CritterWatch work is NOT for this session (Jeremy 11/20): it goes to a separate session when the box is free.
- Decision log: CRITTER-STACK-NET11-TRIAGE-2026-11-16.md (all #6003 decisions; #5513 removed and converted to a discussion; #5710 paused on branch gh-5710-cold-storage-paused).

## Lid closed 11/20 ~evening (state at suspend)
- Stoat plans: `critter-stack-net11-rc` (59 nodes; old `critter-stack-net11` ARCHIVED, export CRITTER-STACK-NET11-PLAN-ARCHIVE-2026-11-20.yaml), `critterwatch-2-0`, `ai-skills-net11`. Gate slots: `critter-stack-net11-rc/gate-slot-<repo>`.
- Workers in flight (background subagents of session ff60dfd0): saga batch #5698-#5703 (one PR, Wolverine main), Marten #6003 adoption, Polecat #1053 adoption, Fisher #652 adoption, #5635 (PR #5694 vs 6.0, MySQL rename fix). A gate that spanned the suspend is void: rerun the whole gate (not a test retry).
- Wolverine PRs in CI: #5694, #5696 (#5545, Bobcat 1.1), #5697 (CIPersistence split + RabbitMQ fix 68f8d4c44; merge on green is mine), #5704 (jobs session merges).
- Close-out decisions + standing rules (new issues -> .NET 11 milestones; JasperFx follow-ups launched immediately): CRITTER-STACK-NET11-TRIAGE-2026-11-16.md, memory project_net11_closeout_plans_2026_11_20 / feedback_new_issues_go_into_net11_milestones.
- Waiting: #5658 sharmis-tp cutoff Mon 11/23; #5613 esond; perf round HOLD for Jeremy's go-ahead (box completely free).
- Next after current work: marten#6117 + ai-skills#477, wv-parked-health (needs store alphas: ask Jeremy before publishing), parity audit, remaining 8 #5676 flakes + weasel#900 + polecat#1103, then GA dependency sweep.
- #5635 worker (PR #5694) DIED on a network error (ENOTFOUND) at suspend; it was only waiting on CI. On wake: resume it with SendMessage (agent a4c7493841a22d504) or check #5694 CI and merge on all-green (--merge) myself.
- 11/20 15:31 network outage (ENOTFOUND) killed 4 workers (saga batch, Marten, Fisher, #5635); network back, all 4 resumed. Marten (pid 34593) and Polecat (pid 31187) gates survived the outage.
- PENDING LAUNCH: #5676 flake workers (brokers + databases) as soon as the Marten or Polecat adoption worker reports.
