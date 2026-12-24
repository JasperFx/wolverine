# First pass: everything in flight, planned or waiting on you (2026-11-30, late)

Supersedes the running sections of `REVIEW-LIST-EVENT-MODEL-ROUND-TWO-2026-11-29.md` for current state; that file
keeps the history. Ordered for a first pass: what is still moving, then your decisions, then releases, then the
prose to read, then the queue of planned work.

## 1. Still in flight

*Updated 2026-12-01 ~04:30 UTC. Since the ~21:30 update: Bobcat 1.2.5 shipped (#842, #885, #887-#892; #886 open);
critterstack on Bobcat 1.2.5 (`b70d986`); Wolverine #6081 merged and 7.0.0-rc.3 tagged (publishing); ai-skills #515
and #516 merged; fisher#714 filed with fix PR #715. In flight now: Wolverine Bobcat 1.2.5 PR, critterstack #21 fix 2,
samples on rc.3 (CritterCrush excluded), CritterCrush batch 4 (resumed, taking rc.3 itself), the demo dry run.*

*Earlier update, 2026-11-30 ~21:30.*

| What | Where it stands | Lands as |
|---|---|---|
| Bobcat 1.2.5 session | #888–#892 and #842 on `main` and closed; #885 and #887 being tested; #886 decision next; then version, tag, publish | Bobcat 1.2.5 on nuget.org |
| Wolverine PR [#6081](https://github.com/JasperFx/wolverine/pull/6081) (write-specs #6075 + #6077) | its CI was cancelled with every Wolverine run; your Wolverine agent owns re-running and merging it | closes #6075, #6077 |

Done since the first draft: CritterCrush batch 3 pushed (`957c680`, 9 of 28 chapters, 256 specs, 0 failing, session
stopped); the critterstack re-measure posted on #15 (start-up 547 to 368 MB, steady 788 to 491 MB, status read 60 to
8 ms, store 98 to 9.7 MB; burst skipped); critterstack's GitHub CI disabled (tests, gitleaks), local gate only.

## 2. Decisions only you can make

**Spec-driven development**
- [ ] **Pending vs Acceptance for unpassable generated specs.** #6081 writes `[BobcatSpec(Pending = true)]` (body never
      runs); CritterCrush hand-marked its six as `Lifecycle.Acceptance` (body runs, reports, doesn't fail the build) and
      made that a standing rule for the sample. Pick one; the other side changes.
- [ ] **wolverine#6052** (exports carry rules, questions, inferred hints): four questions on the issue (native EM Spec
      fields vs comments; Mermaid grammar beyond `%%`; export guessed hints at all; read exported rules back on import).
- [ ] Older, still open from the round-two list: CC BY-SA licence on the vendored dcb.events fixtures (keep with
      attribution, or swap for MIT Playground fixtures); derived actor naming from the role; compound strong-typed id
      without `IParsable`; renderer showing a Rows outcome as a count.

**critterstack design choices made by sessions (each listed on its issue)**
- [ ] #6 / 3a: `import-event-model` keeps Bobcat's name; `model` takes a verb; `--project` required; which `write-specs`
      flags `model import` passes through.
- [ ] #7 / 3b: seven choices (views depend on any emitting slice, queries on views; automation trigger matched by name;
      gates by module else chapter; gates have no steps; the model owns slice-to-slice edges; slug-collision refusal;
      naming).
- [ ] #8 / phase 4: ten choices; the ones that matter: stored events from diffing passes, retention 7 days or 20,000,
      contradiction grace 30 s GitHub / 15 min feeds, an asserted merge also closes the PR's issue.
- [ ] #13: Done fold looks one step downstream; "needs a person" sorts inside the first group. (You changed Done to
      remembered per browser yourself, `51f519f`.)
- [ ] #21 / #22: 3-second sweep debounce, immediate on `run_finished`; one shared derivation for page and stream.
- [ ] #18: spec evidence now read from memory beside the board, no document load per status read.

## 3. Releases waiting on you

| Package | Carries | Note |
|---|---|---|
| Bobcat 1.2.5 | #882 (agent session override), #883 (900 s push timeout), #884 (import forwarder) | the forwarder prints `dotnet tool install -g critterstack`, which fails until critterstack ships |
| ai-skills 1.19.0 | #503–#505, #513, #514 (SDD skills, critterstack skills) | merged, unpublished |
| critterstack 0.5.0 (first release) | everything through `d7ded5b` | needs a NuGet trusted-publishing policy for `critterstack`, a critterstack mark (art is still the stoat), the docs address (`critterstack.jasperfx.net` is a placeholder) |
| Wolverine 7.0.0-rc.3 or GA | #6081 once merged, #6067 when fixed | ShipmentTracking goes back on `IRevisioned` after #6067 ships |

## 4. Prose to read (`<!-- JEREMY -->` markers on each default branch)

| Repo | Where | Count |
|---|---|---|
| critterstack | `docs/guide/event-model.md` (3a import, 3b plan) | 4 |
| critterstack | `docs/guide/lead-work-queue.md` (supervising with the stream) | 2 |
| critterstack | `docs/reference/events.md` (opening) | 1 |
| wolverine | `docs/guide/command-line.md` (write-specs, scaffold, exports, actor naming, ports) | 10 |
| wolverine | `docs/guide/testing-with-bobcat.md` (vocabulary attributes, GH-6022) | 3 |
| wolverine | `docs/tutorials/event-modeling.md` (formats, commands, Example Mapping, `.Inferred()`, critterstack) | 13 |
| wolverine | PR #6081 docs (Pending choice) | 2 |
| CritterStackSamples | `CritterCrush/README.md` (chapter table "why" cells, counts, defects, pins) | 9 |
| CritterStackSamples | `CritterCrush/FRICTION.md`, `ShipmentTracking/README.md`, `SagasVsDurableWorkflows/README.md` | 4 |
| bobcat | `docs/bobcat-ui.md` 6, `bobcat-tool.md` 5, `marker-steps.md` 3, `compatibility.md` 2, five others 1 each, vendored fixtures README 2 | 23 |
| jasperfx | `docs/event-modeling/hotspots.md` 6, `declaring.md` 5, `descriptors.md` 3, `index.md` 1 | 15 |

Already public: jasperfx.net serves the critterstack docs (synced through `fb47198`), so the critterstack markers
are in that site's page source until you rewrite them.

## 5. Planned work (not started)

**critterstack**
- A burst measurement on a quiet box, still owed for #21 and #22.
- About 1,860 `SqliteException`s in a 7-minute run, on 15 s / 30 s / 60 s cadences, not logged and not traced (unfiled).
- After Bobcat 1.2.5: bump the pin, then #21 fix 2 (fold only the runs a batch touched, via bobcat#887); bobcat#886 is
  now the biggest memory consumer (the run board, 55% of the live heap).
- #10 phase 7: switch over from Stoat, after the .NET 11 train (copy the store file before the first start).
- `docs/reference/rest-api.md` still describes ingest behaviour 2b removed.

**Bobcat**
- #885 `RunProjection.Scenarios` rebuilds the forwarded-test mirror on every read; #886 keep a finished run's
  scenario detail in its archive; #887 say which runs a batch touched (unblocks critterstack #21 fix 2).
- #888 import: reused type from another chapter gets no `using`; #889 `--aggregate` doesn't override the
  stream-start guess (half of wolverine#6077's given-less cases).
- #842 generator: a step parameter named `step`.
- #443 epic: only a closing comment left.
- A theme hook in Bobcat.Ui so the composed console's buttons match critterstack's plan page (not filed).

**Wolverine**
- #6067 runtime `IStorageAction<T>` appliers still call `session.Update` for an `IRevisioned` doc (ShipmentTracking).
- #6052 exports (waits on your four answers).

**Samples / ai-skills**
- CritterCrush: 19 of the 28 K9CRUSH chapters remain (ai-skills#171 D1); paused at your request. Once Bobcat 1.2.5
  and a Wolverine release with #6081 ship, its hand-made workarounds for bobcat#888–#892 and wolverine#6075/#6077 can go.
- ai-skills#126 guided scaffolding: gated on the old Stoat dogfood rule, probably moot with critterstack.

## 6. Housekeeping

- Sessions that won't archive from here ("still has live work", nothing visible): Bobcat #859, critterstack #20.
  Archive them from the sidebar.
- Remote branch `origin/claude` on wolverine: only you can delete it (repo rules).
- Stoat plan binding for the round-two issues was never done (no Stoat server running); moot if critterstack takes over.
