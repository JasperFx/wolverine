# Stoat usage lessons, 2026-11-16 (plan critter-stack-net11 triage and build-out)

Collected while triaging ~100 open issues/PRs into the plan and driving the build-out from it.

1. **"done" can mean "accepted as partial".** A node shows `done` after a person accepts partial work, and the
   left-out scope only appears in `detail`. Closing wolverine#5153 because its node was done was wrong (all three
   upstream contributions had been left out). Check `detail` for "accepted as partial ... left out" before treating a
   done node as finished work. Worth a distinct status or badge on the board (e.g. `done (partial)`).
2. **Feed and pin observations lag.** Right after adding nodes, Stoat reported Weasel.Postgresql's latest as 9.49.0
   (10.0.0-alpha.5 was on nuget.org) and Marten master's JasperFx pin as 2.102.0 (it was 3.3.0). Both corrected
   themselves within minutes. A freshly added publish/consume node needs a refresh before its status is trusted; a
   "re-observe now" action (or showing observedAt prominently) would help.
3. **Two argument spellings.** Read tools take `slug`/`id` and refuse `agent`; work-loop tools take `plan`/`node`/`agent`.
   The refusal message is clear (good), but a helper that always adds `agent` breaks every read tool.
4. **`change_plan_node` is a full replace.** Appending a decision to a brief means fetching the node, rebuilding every
   field and resending it, and it clears the go-ahead. A `append_node_brief` / `annotate_node` tool (no go-ahead reset
   for an annotation by the person who approved it) would fit triage much better. `report_node` notes are the
   agent-side alternative but don't show as part of the brief.
5. **No agent-settable priority.** "Move this study up" could only be recorded in the title; expedite is a person
   control. That is right for launching, but an ordering hint the coordinating session can set would help when
   Stoat is used as a schedule by one session rather than by `run-plan`.
6. **No "the coordinating session works this" marker.** Several nodes are run by the lead session itself (stress
   matrix, studies); today that lives only in the brief.
7. **Partial `import_plan` documents are risky** for a 300-node plan (diff semantics vs. a fragment); per-node MCP calls
   were the safe path for adding ~120 nodes, at the cost of ~250 calls.
8. **Release-node ties are the useful "must ship before GA" signal.** Linking work to `rel-marten` / `rel-wolverine`
   rather than to alpha gates kept the next alphas from waiting on contributors' PRs.
9. **"Merged upstream" is not "released".** wolverine#5545 was triaged as unblocked because bobcat#824 was closed, but its
   fix (bobcat#833) is only on Bobcat main (1.1.0, unreleased); Bobcat.Supervisor 1.0.3 has no heal API. A cross-repo
   dependency should point at the upstream PUBLISH node (here rel-bobcat-1-1), not at the upstream issue.
10. **Notes need a claim.** `report_node` refuses without a live claim, so recording a person's decision on a node
    nobody is working means claim -> report -> release. A claim-free "annotate" for the coordinating session would help.
11. **Releasing a claim cleared the node's report notes** (seen by the saga worker): the worker had to re-claim and
    re-report so the pointer to its review file stayed visible. Notes that record a hand-off (e.g. "review file at X")
    should survive the release, or a note should be attachable without a claim (see 10).
12. **Workers obey their brief's limits more strictly than the coordinator's relays.** The JasperFx worker drafted, but
    did not file, an unrelated bug because "file issues" reached it through the coordinator rather than from Jeremy.
    State standing permissions in the worker rules file itself, with their source.
13. **A backport node bound to the original issue completes too early.** `wv6-backport-dedup-storebody` was bound to
    #5583, which closed when the main-branch PR merged, so the node showed done (and refused claims) before the 6.x
    backport existed. Backport nodes should be unbound (or bound to the backport PR) rather than reusing the issue.
14. **Claims expire under long-running work.** The id-generation study's claim lapsed during multi-hour measurements and
    had to be re-taken before reporting. Long jobs should claim with a generous `leaseMinutes` or renew it from the loop.
15. **Local verification packs leak into other sessions.** The Polecat worker packed Weasel as `10.0.0-alpha.6-pcarch.1`
    into the shared ~/code/local-nuget; while nuget.org's cache lacked alpha.6, another worker's restore silently took it.
    Verification packs should go to a per-worker folder (or be removed when the worker finishes), and a plan should record
    which local packs exist. (Moved the stale packs to the session scratchpad.)
16. **A third argument spelling.** `bind_plan_node` takes `slug` + `node` (not `id` like the other authoring tools,
    not `plan` like the work loop). The refusal names the right arguments, which saved it, but a single spelling would help.
17. (Not Stoat, process) **Verify a bulk GitHub change by reading state back.** The background `gh workflow disable` loop
    reported FAILED for all 34 workflows (its output was suppressed); re-running showed most had in fact flipped and the
    API state lagged a few seconds. Read `.state` back per item and retry, rather than trusting the command's exit code.
18. **A decision made in chat can't complete a person node.** `ids-choose-generator` (kind person) refuses agent claims,
    so the coordinating session can neither record Jeremy's decision on it nor mark it done; the downstream replacement
    nodes stay blocked until he presses "mark done". A way for an agent to record "decided by <person> in chat" (pending
    the person's confirmation) would keep the board in step with the conversation.

19. **Machine resources are the way to cap gates across worktrees, but only for runs that go through `stoat gate exec`, and they fail open under load.** Declared `gate-slots` (3) plus a db resource per repository as machine resources, and gave each repository three gate-slot nodes (`gate-slot-<repo>`, `-b`, `-c`) with `uses:`. Workers wrap their full gates in `stoat gate exec critter-stack-net11/gate-slot-<repo> -- ...`. Two traps: (a) a node's own runs don't block each other, so two worktrees on the same node both start (hence the lanes); (b) at load 154 the CLI's 5 s start request timed out and the command ran unleased ("could not reach Stoat"), so the 4th gate didn't wait. Filed JasperFx/stoat#278. The status view also lags a second or two, so starts fired 1 s apart can both see room.

20. **A person node with no "mark done" button can still be completed over MCP, but only by the plan's lead.** `mark_person_node_done(plan, node, agent, session, relayFor)` works after `lead_plan(plan, agent, session)`; pass `relayFor` with the person's name, since it records whose decision it was. Release the lead afterwards (`release_plan_lead`) unless you are going to park on `await_questions`, or workers' agent-marked questions will sit with you. Jeremy couldn't find the UI widget for `ids-choose-generator` (2026-11-17).
