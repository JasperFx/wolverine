# Critter Stack .NET 11 triage log, 2026-11-22 (continues CRITTER-STACK-NET11-TRIAGE-2026-11-16.md)

- Jeremy: "Go ahead, and yes to a 7.0.0-rc.1". CI is the gate today (no full local gates).
- RC plan cleanup: removed stores-adopt-3-11 + wv-pin-rcs (stale); rc-wolverine now depends on wv-agent-pause-after-start, wv-sqs-autopurge-reply-queue, wv-revisioned-sagas, wv-ci-flake-tail-2 (+ perf-round). Added marten-bulk-insert-identity (marten#6142). CSS#24 closed with the write-up link.
- Workers started: Wolverine rc.1 batch (#5747 #5748 #5658 #5736, one PR); Marten #6142 (+ Polecat check, issue only); Polecat #1128 allocations.
- GA plan DRAFT (not imported): CRITTER-STACK-NET11-GA-PLAN-2026-11-22.yaml. Open questions for Jeremy: #5721 for GA?; docs reviews as agent PRs?
- marten#6142 fixed: PR marten#6151 merged 176a09fe4 (34/34 CI green); extra binary COPY into mt_streams_identity under strict identity; Polecat not affected (no bulk event import, no identity table). Perf not re-measured.
- polecat#1128: cause GH-1072 (1808622, #1079) rebuilt the ~1000-char locked-stream read SQL per save; PR polecat#1129 merged 82ded26ff caches it: append-append 83.6k -> 74.8k B/op (V5 defaults 65.8k). ~1.9 KB/op left = SqlClient cost of the longer SQL; #1128 left open for Jeremy's call (accept as cost of the #1072 lock fix?).

## rc.1 fix batch hand-back (PR #5759)
- PR https://github.com/JasperFx/wolverine/pull/5759 (gh-rc1-fixes): 49/50 green, only `Flakiness roll-up` pending; NOT merged yet (waiting on it, then --merge, then remove worktree ../wolverine-rc1-fixes + branch).
- Closes #5658 (IRevisioned sagas on Polecat + Fisher; Fisher workaround policy until fisher#677), #5748 (SQS AutoPurge on first send); part of #5736 (RabbitMQ drain_wait_for_prefetch flake).
- Left out: #5747 agent pause-after-start needs Jeremy's design pick (a) stop to all nodes (b) ask leader to evaluate (c) write assignment row first (d) defer to 7.1. Node released.
- #5736 stays open (SQS can_send_and_wait, unproven cause: first Roslyn compile inside 5s reply wait?).
- Filed wolverine#5760 (flakes retried on main 11/21), fisher#677 (interface conventions on base-class properties).
- Contributor note: sharmis-tp was offered #5658 until Mon 11/23; no reply/PR.
- rc-wolverine still depends on wv-agent-pause-after-start -> needs Jeremy's call (unlink for rc.1 if (d)).
- Jeremy: "(d), and yes, take #5736 off rc.1". #5747 -> milestone 7.1, node wv-agent-pause-after-start unlinked (rc-wolverine, wv-readiness) and removed. wv-ci-flake-tail-2 (#5736) unlinked from rc-wolverine, linked to wv-readiness (GA path). rc-wolverine now waits only on #5759 (wv-sqs-autopurge-reply-queue, wv-revisioned-sagas).
- #5759 MERGED 147d77984 (50/50 green incl. Flakiness roll-up). #5658, #5748 closed; #5736 open. Worktree + branch gh-rc1-fixes removed.
- rc.1 bump PR https://github.com/JasperFx/wolverine/pull/5819 (branch rc1-version-bump, worktree ../wolverine-rc1-bump): 7.0.0-beta.1 -> 7.0.0-rc.1. Waiting on CI (watch bprdi24qi), then --merge, dispatch publish_nugets.yml --ref main, release V7.0.0-rc.1. Skipped local Pack: prerelease -> prerelease deps can't hit NU5104, and the box is CritterWatch's.

## 11/23 morning
- Jeremy merged #5819 (rc.1 bump) himself 12:17Z; then: "Not yet on the 7.0 RC. Let's focus on the 6.* release first, then we'll go back to 7.0 work". rc.1 publish ON HOLD.
- 6.65.0: release V6.65.0 exists (16b11fc28 on 6.0), but its publish run 45106471607 (dispatched 03:31Z) sat queued 8.6h with no runner and was cancelled 12:09Z; NuGet stable still 6.64.2. 6.0 push CI on 16b11fc28 also cancelled.
- My re-dispatch of publish_nugets.yml --ref 6.0 was DENIED by the auto-mode classifier -> surfaced to Jeremy.
- Zombie queued runs: 43286303551 Publish Wolverine Nugets (main, 11/12), 42417663176 Publish docs (main, 11/7).
- Jeremy re-dispatched publish on 6.0 himself: run 45173787032 SUCCESS, 56 pushes, 0 errors / already-exists, ValidatePackList + Pack succeeded (one suppressed Nuke solution-load warning, NuGet.Frameworks 7.9 load, benign). Search API still 6.64.2 right after (index lag); watcher bqvpjwreg.
- Zombie runs 43286303551 / 42417663176: cancel refused ("completed"), force-cancel 409 ("not queued yet"), 0 jobs. Asked Jeremy about deleting them.
- 6.65.0 indexed on NuGet search: WolverineFx, .Http, .Marten, .Kafka, .Polecat, .RabbitMQ all 6.65.0. 6.65.0 DONE.
