# critterstack lessons learned (from using it on the .NET 11 train, 2026-12-03)

Running notes from the release-train supervisor session's first day using critterstack (0.5.0-local.1, built from
`~/code/critterstack` main 490b967) for plan visualization and PR monitoring. Each item: what happened, and a
suggestion. Filed 2026-12-03 as JasperFx/critterstack #29-#40 (mapping below); 5, 12 and 17 not filed (by design / positive / covered by #17).

## Install and running

1. **Not on nuget.org, and the local pack is non-obvious.** `dotnet pack src/Stoat` silently produces nothing
   ("packaging has been disabled") unless `-p:EmbedFrontend=true` is passed. Suggestion: say so in the
   installation guide (or fail loudly when packing without it), or ship a `./build.sh PackLocal`.
2. **`dotnet tool install --add-source` fails under NuGet package source mapping**, which this box (and many
   enterprise boxes) uses. Needed a temporary `nuget.config` mapping `critterstack` to the local feed.
   Suggestion: a documented `--configfile` recipe, or a `PackLocal` target that also writes that config.
3. **No way to run it as a service.** I wrote `~/Library/LaunchAgents/net.jasperfx.critterstack.plist` by hand
   (RunAtLoad, KeepAlive on failure, PATH including `gh` so `gh auth token` works under launchd). Suggestion:
   `critterstack service install|uninstall` for launchd/systemd/Windows service.
4. **A standing `bobcat ui` on 5525 blocks start-up**: it had been running since Nov 5, so it had to be stopped.
   Works as documented, but the message could say "stop it with ..." and give the pid.
5. **Moving off Stoat**: with `~/.critterstack` already present (created by an earlier probe), the `~/.stoat`
   move is skipped ("BothExist"), which was what I wanted, but it is easy to get by accident. `critterstack
   setup` would also write hooks back into `~/.claude/settings.json`; I did not run it.
6. **The MCP endpoint was not registered in this session**, so every tool call went through a hand-written
   JSON-RPC helper (`cs_mcp.py` posting `tools/call` to `/api/mcp`). It works well, since the endpoint is stateless.
   Suggestion: a tiny `critterstack mcp call <tool> '<json>'` CLI for scripts and watchers.

## Plans and YAML

7. **Plain-scalar YAML traps**: a `brief:` containing `": "` fails the import with only line/column
   ("found invalid mapping"); a brief containing `" #"` silently truncates at the `#` (YAML comment). Suggestion:
   docs examples always use `brief: |`, and the import error could name the node id.
8. **Card titles default to the node id**, even though the server observes the issue's title
   (`observedTitle`). Suggestion: show the observed title when `title` is not set.
9. **No `kind: pr` YAML example in the docs** (plans.md lists the kind but every example is issue/publish/consume).
   Had to guess `repo:` + `pr: <n>`; it worked.
10. **Re-importing a hand-written YAML would undo person decisions.** After relaying merge-on-green through
    `set_merge_policy`, my source YAML still said nothing about `merge`, so a later `PUT` would reset the policy to
    manual-review (import diffs the whole node). Workaround: replace the file with `GET /api/plans/{slug}/export`
    after every relayed decision. Suggestion: an import should not clear person-owned fields (merge policy,
    go-ahead) that the document leaves out, or should warn that it is about to.
11. **Every new issue node needs a go-ahead.** For a supervisor-run queue, the needs panel fills with "give a
    go-ahead" items (28 open needs today) that mean nothing for nodes a session is already working. Not wrong,
    but noisy for a queue rather than a worker plan.

## Watching CI and merging

12. **`await_events` is the useful part**: `ci-progress` events ("N passed, M failed, K running of T") tied to
    plan nodes replaced five ad-hoc `gh pr view` polling scripts with one watcher.
13. **The `plan` filter does not filter everything.** A plan-filtered snapshot still carried the *other* plan's
    needs (`net11-train-ga` go-aheads) and every session-activity event on the box. Suggestion: scope needs to the
    plan and allow `type: activity` without session noise (or a `kinds` filter).
14. **"Failed" doesn't say which check or why.** A job cancelled at the 20-minute `timeout-minutes` cap counts
    the same as a real test failure. This train's rule is that a cap-cancel of an unrelated suite doesn't block
    a merge, so I still go to `gh` for check names. Suggestion: carry the failing check names and conclusions
    (FAILURE vs CANCELLED vs TIMED_OUT), and let a repository declare checks that may be cancelled at the cap.
15. **critterstack never merges** (by design), so merge-on-green is data for whoever merges. That works; the
    supervisor merges with `gh pr merge --merge` on the event. A "merge when green" service for an agent was
    an open option in the critterstack#9 decisions and would have saved the watcher script.
16. **`set_merge_policy` needs a live lead** (`lead_plan`, alive while calling within 10 minutes). Fine for
    relaying; worth a sentence in the supervisor skill that relays must happen right after `lead_plan`.

## Sessions

17. Sessions started from this one appear as `session-activity` events by Claude session id, not by the app's
    session name or the node they work, so the event stream cannot say "wv-6142 is running its suites".
    Suggestion: let a session claim its node (`claim_node`) as part of the brief, so its activity is on the card.

## Filed

| Lesson | Issue |
|---|---|
| 1, 2 | critterstack#29 (pack + install) |
| 3 | #30 (service install) |
| 4 | #31 (bobcat ui holding 5525) |
| 6 | #32 (mcp call CLI) |
| 7, 9 | #33 (YAML brief traps, pr example) |
| 8 | #34 (observed titles on cards) |
| 10 | #35 (re-import resets merge policy) |
| 11 | #36 (go-ahead needs on tracked nodes) |
| 13 | #37 (snapshot filter, follow-up to #25) |
| 14 | #38 (failing check names, cap-cancel) |
| 15 | #39 (merge-when-green service) |
| 16 | #40 (docs: relays need a live lead) |

18. **A pending check that will never matter blocks "finished".** `ci-progress` counted the flakiness roll-up (queued for hours, never gating) as running, so the watcher never fired on a PR that was mergeable by the repository's own rule; I had to look the check names up in `gh`. Same root as #38: name the pending and failing checks in the event, and let a repository mark checks as non-gating.
