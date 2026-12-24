# Demo runbook: Wednesday 2026-12-02

The spec-driven loop on CritterCrush, from board to green, with critterstack watching. Rehearsed end to end on
2026-11-30 (evening, US Central) by a Claude session. On 2026-12-01 (evening) setup steps 1 to 5 and segments 2 to 4 were
**re-rehearsed** on everything that landed that day, and the commands segments 5, 6 and 8 changed were spot-checked.
Every command below ran as written, and every timing is from those runs on this machine with warm NuGet and build caches.
The storyline is `DEMO-READINESS-2026-12-02.md`.

| | Re-rehearsed on (2026-12-01) | First rehearsal (2026-11-30) |
|---|---|---|
| critterstack | `8056fc6` ("Take Wolverine 7.0.0-rc.4…"), built from the throwaway clone `~/code/critterstack-demo` | `b70d986` |
| Wolverine | **7.0.0-rc.4** (carries #6081, #6084/#6089, #6085/#6087, #6086, #6067) | 7.0.0-rc.2 |
| Bobcat | **1.2.6** (#893 to #896) | 1.2.5 |
| CritterStackSamples | `main` at `52a24a4`: 11 chapters built (batch 4 added ResumingADraftApplication and SurrenderingYourDogFullIntake), every sample on rc.4 / Bobcat 1.2.6 | `957c680`, 9 chapters |
| Marten / JasperFx | 10.0.0-rc.4 / 3.20.1, through Wolverine | 10.0.0-rc.4 / 3.20.0 |
| Demo chapter | **VolunteerShiftRoster**: 4 commands, 2 views, 6 board examples (still unbuilt on `main`) | same |

Re-rehearsed and **not** re-run on rc.4: segment 7 (the headless worker), the Done-fold screenshots and fold counts, and
segment 8's assertion pair.

**Why VolunteerShiftRoster and not the hand-over's next chapter.** FRICTION.md's next batch is ResumingADraftApplication,
whose Submit Application folds into a slice TheWouldBeAdopter already built, whose `t: Dog No Longer Available` before an
event is bobcat#891's shape, and whose view example has no given (an unpassable spec). VolunteerShiftRoster is next in the
hand-over's order after batch 4, touches no other chapter, imports with every inference right first time, and every one
of its six examples is satisfiable as drawn. It is small enough to implement live in a few minutes.

**The answer key is the rc.4 rehearsal branch**: `claude/demo-rc4-rehearsal` in
`~/code/CritterStackSamples/.claude/worktrees/demo-rc4-rehearsal`, cut from `main` at `52a24a4`, never pushed. One commit
per step:

| Commit | Step |
|---|---|
| `8b46900` | `critterstack import-event-model`, as generated |
| `9e86ee8` | `write-specs`, as generated |
| `904524a` | review: the inferred `Shift` aggregate and stream start decided (`.Inferred()` removed; triggers left `Human`) |
| `afce914` | `scaffold`, as generated |
| `a5100bc` | CreateShift, SignUpForShift, OpenShifts, ShiftRoster |
| `e01bd74` | CancelShift, as the headless worker wrote it (segment 7) |
| `14794c9` | CancelShiftSignup |

Any step that misbehaves live: `git cherry-pick <commit>` from that branch into the live worktree and carry on. Every
one applies cleanly to `main` at `52a24a4`.

**Do not cherry-pick from the first answer key** (`claude/demo-dry-run-71f3cf` in
`.claude/worktrees/alba-9-net11-train-d5c9db`): it was cut before batch 4, and its implementation commit `2de5f94`
conflicts with `main`'s `Program.cs`, where batch 4 registered `DraftApplication` in the same place. It is kept only
as the record of the rc.2 run.

## Running order for the "AI Friendly" talk (decided 2026-12-02)

The segments are split across three slides of `~/code/presentations/AI_Framework/Making an Application Framework AI
Friendly.pptx` (slide numbers after the CancelAppointment code slide went in as slide 6, the CritterWatch slide as 17 and the LlmCallout code slide as 19):

| Slide | Segments | About |
|---|---|---|
| 11, Event Modeling Demo | 1, 2, 3, then segment 5's `describe-event-model` commands | 7 min |
| 12–13, Spec Driven Development / Specifications with Bobcat | 4: review, scaffold, red, implement, green; then `--hotspots-only` again | 8–12 min |
| 24, Resource Overloading | 6, 7, 8: a plan from the model, agents claiming nodes, the supervisor stream | 14 min |

**Segment 5 now runs before segment 4.** Checked on 2026-12-02 against the answer key, on the commit right after
`write-specs` (`9e86ee8`, so before the review and the scaffold):

- `describe-event-model --chapter VolunteerShiftRoster` (2 s): six slices, all `<- Human` and `(declared)`, and the table
  `VolunteerShiftRoster | 6 | 0 | 6 | 4`: nothing implemented yet, every slice specified, **4 hotspots**.
- `describe-event-model --hotspots-only`: the four commands. The hotspots are the importer's guesses: each command's
  aggregate or stream start is still marked `.Inferred()`.
- `--mermaid --out` works at this point too, and the export carries the guesses as comments
  (`%% inferred: StartsStream Shift (a guess, not a decision)`). A good thing to show on slide 11.
- After the review (`904524a`, `.Inferred()` deleted) `--hotspots-only` prints `0 slice(s)`. So segment 4 opens on
  the four hotspots and the review clears them; run `--hotspots-only` again there as the payoff, before the scaffold.

Segment 5's "awkward" notes about snapshots showing "handled by: nothing yet" only apply after segment 4's implement
step, so they don't come up on slide 11.

**Slide 13's Bobcat bullets (decided 2026-12-02):** show them during segment 4's red run, with no extra build:
human readable / rides on existing test tools / integration-testing friendly (the generated `WolverineHttpSpec` is an
ordinary xUnit test), textual output for AI agents (the red run's `answered 500: … TODO: <Slice>` lines), embedded
telemetry (open one red spec in `bobcat ui`: its HTTP exchange, message activity and events appended), and test
execution monitoring (the run appearing under Runs). **Flaky test detection and resiliency are talked through, not
demoed.**

---

## Setup (do this before the audience arrives; about 10 minutes)

### Windows and pages

| Window | What |
|---|---|
| Terminal A | the sample (`cd $CC`), every `critterstack` and `dotnet` command |
| Terminal B | `curl -N` on the supervisor stream (segment 8), small, to one side |
| Terminal C | the agent session for segment 7 |
| Browser | `http://127.0.0.1:5591/event-model`, `/plans/critter-crush?view=table&done=off`, `/runs`, `/agents` as tabs |
| Editor | the live worktree, `Features/VolunteerShiftRoster/` open |

### 1. The demo critterstack instance (port 5591)

The installed Stoat 0.6.x keeps 5526, and a `bobcat ui` was holding 5525 during the rehearsal, so the demo instance has
its own port, 5591, and its own HOME under `~/code/critterstack-demo/.demo/home`. It never reads or writes `~/.critterstack`,
`~/.stoat` or `~/.claude/stoat`. It **reads** `~/.claude/sessions` and `~/.claude/projects` (read-only; the session
source writes nothing) so the Agents page sees real Claude sessions.

```bash
cd ~/code/critterstack-demo && git fetch github main && git log --oneline -1 github/main
```

The clone is on `8056fc6` (local branch `demo-2026-12-02`) and `.demo/server` was built from it on 2026-12-01. If
`main` moved and you want it, `git checkout -B demo-2026-12-02 github/main` and rebuild (about 10 seconds warm: front
end 8 s, server 2 s). Anything at `f5cdd32` or later carries every fix this runbook relies on (critterstack#23, #24,
#25, #27; Bobcat 1.2.6; Wolverine rc.4). `.demo/server` was rebuilt from `f5cdd32` on 2026-12-01 (evening), after the
rehearsal; the clone is on `demo-2026-12-02` at that commit.

```bash
cd ~/code/critterstack-demo/src/Stoat.FrontEnd && npm ci --no-audit --no-fund && npm run build
```

```bash
cd ~/code/critterstack-demo && dotnet build src/Stoat/ -c Release -f net10.0 -p:EmbedFrontend=true -p:SkipFrontendBuild=true -o .demo/server -v q -nologo
```

Start it fresh (answered in 2 seconds on 2026-12-01):

```bash
rm -rf ~/code/critterstack-demo/.demo/home && ~/code/critterstack-demo/.demo/start-demo.sh
```

`start-demo.sh` sets the measure.sh-style environment, passes `gh auth token` as `GITHUB_TOKEN` in the process
environment only, and sets `CritterStack:AssertedPackageGraceMinutes=1` so segment 8's contradiction arrives in about two
minutes instead of fifteen. Stop it with `kill $(cat ~/code/critterstack-demo/.demo/server.pid)`.

### 2. Every terminal

```bash
export CC=~/code/CritterStackSamples/.claude/worktrees/demo-live/CritterCrush
```

```bash
source ~/code/critterstack-demo/.demo/env.sh
```

`env.sh` sets `CRITTERSTACK_URL` and **`BOBCAT_MONITOR_URL`** to the demo instance (without the latter every run goes
to whatever holds 5525), defines `critterstack` as the demo build's CLI (`dotnet .demo/server/Stoat.dll`), points the
sample at its own Postgres (`ConnectionStrings__Marten`, port 5446), and defines `quiet`, a filter for the host's
startup chatter (wolverine#6084).

### 3. Postgres for the sample (port 5446)

```bash
docker run -d --name crittercrush-demo-pg -p 5446:5432 -e POSTGRES_USER=postgres -e POSTGRES_PASSWORD=postgres postgres:17
```

The app creates its database on first start. 5433 (the repository's compose port) is shared with other projects; the
rehearsal kept off it.

### 4. A live worktree off `main`

```bash
cd ~/code/CritterStackSamples && git fetch origin && git worktree add .claude/worktrees/demo-live -b demo/live-2026-12-02 origin/main
```

```bash
cd $CC && dotnet build CritterCrush.sln -v q -nologo
```

(8 s.) `main` already pins WolverineFx 7.0.0-rc.4 and Bobcat 1.2.6, so no version bump is needed any more.

### 5. Pre-seed the plan with the nine built chapters (about 2 minutes)

So that segment 6 is a re-run that adds the new chapter, not 78 cards appearing at once:

```bash
cd $CC && dotnet run --project CritterCrush -- event-model --url $CRITTERSTACK_URL/api/event-model 2>/dev/null | quiet
```

```bash
cd $CC && dotnet test --project CritterCrush.Specs
```

(29 seconds on 2026-12-01: 335 specs, 317 green, 18 acceptance specs skipped, exit 0. The host push above took 1 s and
published "108 slices, 18 aggregates".)

```bash
critterstack model plan --model CritterCrush
```

Under a second. It printed "created the plan with 91 node(s)" and "left out 33 slice(s) only derived from code that bind
no specification", one per line (GET routes, inline snapshots, trigger events; critterstack#23, rehearsed on `8056fc6`).
**Fallback** on a build older than `5fa2714`: `~/code/critterstack-demo/.demo/plan-from-model.sh`, which trims the model
itself.

Then prove the five chapters with no acceptance specs, so their slices fold under Done:

```bash
cd $CC && for pair in booking-appointments:BookingAppointments volunteering-and-home-checks:VolunteeringAndHomeChecks fostering-adog:FosteringADog surrendering-your-dog:SurrenderingYourDog the-shelter-rescue-org-signing-up:TheShelterRescueOrgSigningUp; do critterstack gate exec critter-crush/gate-${pair%%:*} -- dotnet test --project CritterCrush.Specs --filter-namespace CritterCrush.Specs.${pair##*:} > /dev/null; echo "gate-${pair%%:*} $?"; done
```

(4 to 7 seconds each, 28 s for all five; `gate exec` prints its own "running … finished: passed … recorded" lines to
the terminal.) The same five gates are the provable ones on `main` with 11 chapters. The other six chapters' gates stay
open, each holding a slice whose board example is one of the 18 generated acceptance specs (wolverine#6077). That is
honest work left, and it is what the plan page shows. `gate-critter-crush` holds `shelter-managing-listings`, a declared
slice with no chapter whose specs are acceptance specs, so it stays open too. After this step the plan reads 62 slices
done, 16 waiting, 5 gates done, 7 open.

---

## Segment 1: the board (2 min)

**Open:** `CritterCrush/models/K9CRUSH.emlang.v3.2026-07-31.yaml`, the `VolunteerShiftRoster:` block (line 2128), or the
eventmodelers.ai board if you have it in a browser.

**Say:** 28 chapters, 161 slices; nine chapters built; this one is 4 commands, 2 views, 6 examples. Not rehearsed beyond
reading the file.

## Segment 2: import (about 1 min; the command takes 0.5 s)

```bash
cd $CC && critterstack import-event-model models/K9CRUSH.emlang.v3.2026-07-31.yaml --model CritterCrush --namespace CritterCrush --out ./CritterCrush --chapter VolunteerShiftRoster --strong-typed-ids --url $CRITTERSTACK_URL
```

**The viewer sees:** six slice lines, then seven `⚠` lines: one aggregate `Shift` ("the subject 3 of its 4 events
share"), CreateShift starts the stream, the other three decide against it. "Wrote 7 stub file(s) … Added 1 type to
Identities.cs: ShiftId … Pushed to http://127.0.0.1:5591/api/event-model/import (source 'import')".

**Then show:** `Features/VolunteerShiftRoster/VolunteerShiftRosterModel.cs` (the `⚠ inferred` comments,
`.Inferred()`, `LinksToSpecification` bodies) and the Event Model tab, which already draws the six slices beside the host's 108-slice half (the import's half is its
own source, `import`, so the canvas shows the union and the "N halves" drawer lists both) with a red
"StartsStream Shift is inferred" sticky (screenshot `demo-shots/02-import-canvas.jpg`).

**Commit** (so the audience sees generator output as its own diff):

```bash
cd $CC && git add CritterCrush/Identities.cs CritterCrush/Features/VolunteerShiftRoster && git commit -qm "import-event-model, VolunteerShiftRoster as generated"
```

**`critterstack model import`** (the one-shot import + write-specs + scaffold, 4 s) **is safe on rc.4.** Rehearsed on a
clean copy of `main`: `scaffold` writes the four person-triggered commands as the endpoints `write-specs` posts to
(wolverine#6085, fixed by #6087 in rc.4), and the chapter's six specs run red for the right reason (four `TODO` 500s,
two missing view documents), not 404s. Use it live only if you skip showing the review between `write-specs` and
`scaffold`; the three separate steps tell the story better:

```bash
cd $CC && critterstack model import models/K9CRUSH.emlang.v3.2026-07-31.yaml --project ./CritterCrush --model CritterCrush --namespace CritterCrush --chapter VolunteerShiftRoster --strong-typed-ids --store marten --acts board --dry-run
```

**Fallback:** `git cherry-pick 8b46900`.

Every generated file's header says "Imported … by `critterstack import-event-model`" (bobcat#894, confirmed on
`8056fc6`).

## Segment 3: specs from the model (about 1 min; 2 s on rc.4)

```bash
cd $CC && dotnet run --project CritterCrush -- write-specs "$CC/models/K9CRUSH.emlang.v3.2026-07-31.yaml" --model CritterCrush --namespace CritterCrush --out "$CC/CritterCrush" --chapter VolunteerShiftRoster --strong-typed-ids --store marten --acts board 2>/dev/null | quiet
```

(Absolute paths: `write-specs` runs inside the app and resolves relative paths from the project directory.)

**The viewer sees:** the import's report again, then "Wrote 6 specification file(s) … Every example in the model has a
specification." and one `spec-project-file-kept` callout (expected: the spec project exists).

**Unpassable examples: 0 of 6 for this chapter.** On rc.4 the six generated specs are byte-identical to rc.2's. To
show what a marked one looks like, open a committed one, e.g. `CritterCrush.Specs/CheckingApplicationStatus/`
(`[BobcatSpec(Lifecycle = Lifecycle.Acceptance)]` with its two-line comment; 18 in the suite). Since #6081 (rc.3+) the
generator writes them itself as `[BobcatSpec(Pending = true)]`; this chapter has none to show it on.

**Show:** `CritterCrush.Specs/VolunteerShiftRoster/SignUpForShift.cs`: `GivenEvents<Shift>(theShift,
Specify<ShiftCreated>())`, `WhenPosted(Specify<SignUpForShift>().With(x => x.Id, theShift), "/api/sign-up-for-shift")`,
`ThenEvents(...)`.

**Awkward:** it prints "Merged new specifications into 1 file(s) that already exist. Kept 1" for a run that wrote only
new files (FRICTION batch 1, item 4; still there on rc.4). Say nothing, or say it is a known reporting quirk. Keep
`2>/dev/null | quiet`: `write-specs` still prints the host's startup lines and JasperFx's banner on stdout.

```bash
cd $CC && git add CritterCrush.Specs/GlobalUsings.cs CritterCrush.Specs/VolunteerShiftRoster && git commit -qm "write-specs, VolunteerShiftRoster as generated"
```

**Fallback:** `git cherry-pick 9e86ee8`.

## Segment 4: review, scaffold, implement (8 to 12 min)

**The review** (one edit on rc.4): delete the `.Inferred()` calls by hand in the editor (more visible than sed). Every
guess was right, so deciding them is deleting the marker. Or `sed -i '' 's/\.Inferred()//' …VolunteerShiftRosterModel.cs`.
Commit.

**The `TriggerKind.Human` → `Http` edit is gone.** On rc.4 the scaffold writes a person-triggered command as the HTTP
endpoint `write-specs` posts to (wolverine#6085). The re-rehearsal left the four triggers `Human`, and the scaffold's
output was byte-identical to the first rehearsal's, which had made the edit. The installed skills still tell an agent
to make it; it is harmless if it does.

**Scaffold** (2 s dry run, 1 s real):

```bash
cd $CC && dotnet run --project CritterCrush -- scaffold --dry-run 2>/dev/null | quiet
```

```bash
cd $CC && dotnet run --project CritterCrush -- scaffold 2>/dev/null | quiet
```

**The viewer sees:** four `WROTE … Endpoint appended to the file that declares …`, each with "Triggered by a person
(TriggerKind.Human), so it is scaffolded as the HTTP endpoint a screen posts to, at the route write-specs --acts board
posts to", `Create` methods on both views, four `Apply` methods on `Shift`. If you skip deleting `.Inferred()`, the dry run prints a `⚠ WARN … is marked .Inferred()`
per command, which is a good moment to show why the review matters.

**Red, for the right reason** (11 s on rc.4):

```bash
cd $CC && BOBCAT_RUN_TAG=critter-crush/red dotnet test --project CritterCrush.Specs --filter-namespace CritterCrush.Specs.VolunteerShiftRoster
```

Four `POST /api/… answered 500: System.NotImplementedException: TODO: <Slice>` and two `No OpenShifts document with id …
The projections caught up`. The run appears under Runs.

**Implement** (the agent, or you; four slices: CreateShift, SignUpForShift, OpenShifts, ShiftRoster). Leave CancelShift
and CancelShiftSignup red for segment 7. The whole implementation is `git show a5100bc` on the answer key: two fields on CreateShift /
ShiftCreated, one on SignUpForShift / VolunteerSignedUpForShift, the aggregate's folds, two snapshot views with
`Create(IEvent<T>)`, and three registrations in `Program.cs` (`Snapshot<Shift>` Inline, `Snapshot<OpenShifts>` and
`Snapshot<ShiftRoster>` Async). An agent prompt that worked:

```text
Implement CreateShift, SignUpForShift, OpenShifts and ShiftRoster in CritterCrush/Features/VolunteerShiftRoster so their
specs pass, using the critterstack-sdd-code-from-specs skill. Leave CancelShift and CancelShiftSignup alone. Register the
Shift aggregate Inline and both views Async in Program.cs beside the other snapshots. Never edit a spec.
```

Then the same `dotnet test` line: 4 of 6 green (10 s on rc.4). **Fallback:** `git cherry-pick a5100bc` (re-rehearsed:
applies cleanly to `main`; then 4 of 6 green).

**Note:** the agent uses the installed skills, which still describe `bobcat import-event-model` and say Stoat cannot
make a plan from a board. ai-skills `main` already has the critterstack wording; publish 1.19.0 and reinstall before
Wednesday if the agent's narration is on screen.

## Segment 5: the model in code (about 3 min; each command 1 to 1.4 s)

```bash
cd $CC && dotnet run --project CritterCrush -- describe-event-model --chapter VolunteerShiftRoster 2>/dev/null | quiet
```

**The viewer sees:** each slice with trigger (`<- Http "Create Shift"`), aggregate, events, `handled by`, its spec with
given / when / then, its fields; the table `VolunteerShiftRoster | 7 | 4 | 6 | 0`.

**Do not pass `--specs`** on screen. It makes nearly every built slice a `SourceDisagreement` hotspot (61 across the
sample, against 0 without it), because a spec assembly binding more specs than the board's examples reads as a
disagreement (jasperfx#1327). Without `--specs` the spec bodies still show, from the definitions.

```bash
cd $CC && dotnet run --project CritterCrush -- describe-event-model --hotspots-only 2>/dev/null | quiet
```

"0 slice(s)": the code does what the board said.

**Exports: use `--out`** (rc.4, wolverine#6084 via #6089; spot-checked on 2026-12-01, 1 s, the file starts with the
Mermaid `---` header):

```bash
cd $CC && dotnet run --project CritterCrush -- describe-event-model --chapter VolunteerShiftRoster --mermaid --out /tmp/vsr.mmd && cat /tmp/vsr.mmd
```

```bash
cd $CC && dotnet run --project CritterCrush -- describe-event-model --chapter VolunteerShiftRoster --emspec --out /tmp/vsr.emspec.json
```

**Stdout is still not clean on rc.4.** With the export on stdout, CritterCrush still prints `dotnet run`'s
`Building...`, two `info:` lines its `Program.cs` logs while mapping the HTTP endpoints before the command runs
(wolverine#6095), and JasperFx's `Searching '<assembly>' for commands` banner (jasperfx#1328) ahead of the diagram.
So `--out` is the clean form; to read the export from stdout, keep `quiet`:

```bash
cd $CC && dotnet run --project CritterCrush -- describe-event-model --chapter VolunteerShiftRoster --mermaid 2>/dev/null | quiet > /tmp/vsr.mmd && cat /tmp/vsr.mmd
```

```bash
cd $CC && dotnet run --project CritterCrush -- describe-event-model --chapter VolunteerShiftRoster --emspec 2>/dev/null | quiet > /tmp/vsr.emspec.json
```

The rehearsal's are in `demo-shots/05-volunteer-shift-roster.mmd` and `.emspec.json`; paste the Mermaid into
mermaid.live (or any renderer with the `eventmodeling` diagram) to show it drawn.

**Awkward, say it or not:** the `Shift` aggregate's inline snapshot shows as a derived `[View]` slice "handled by:
nothing yet"; the views implemented as snapshots also say "handled by: nothing yet" (FRICTION batch 2, item 6). The
Mermaid lists slices alphabetically, not in board order.

## Segment 6: a plan from the model (about 4 min)

Push the application's half (1.8 s), so the model carries the new chapter and its spec links:

```bash
cd $CC && dotnet run --project CritterCrush -- event-model --url $CRITTERSTACK_URL/api/event-model 2>/dev/null | quiet
```

"Published the Event Model 'CritterCrush' (115 slices, 21 aggregates)" on `main` plus the new chapter.

Then the plan (0.13 s, re-rehearsed against the demo instance on `8056fc6`):

```bash
critterstack model plan --model CritterCrush
```

**The viewer sees** (re-rehearsed exactly: a re-run on the plan setup step 5 made):

```text
plan 'critter-crush' from model 'CritterCrush', a gate per chapter
  + cancel-shift
  + cancel-shift-signup
  + create-shift
  + sign-up-for-shift
  + open-shifts
  + shift-roster
  + gate-volunteer-shift-roster
  ~ review
  left out 34 slice(s) only derived from code that bind no specification (--include-derived makes nodes for them):
    · GET /api/adoption-listings
    · …   (GET routes, inline snapshots such as Shift, trigger events, one per line)
  recorded 8 event(s)
```

**What to say about the "left out" block:** the application's half of the model describes everything the code does,
including GET routes, inline snapshot aggregates (`Shift`) and messages that cross chapters. No spec is ever written for
those, so `model plan` makes no node for them and names each one it left out; `--include-derived` would make them.
(critterstack#23, found by this rehearsal and fixed before the demo.)

**Fallback** on a build older than `5fa2714`: `~/code/critterstack-demo/.demo/plan-from-model.sh`. It downloads
`GET /api/event-model`, keeps slices with a chapter and a bound spec, and passes the file.

**Open:** `http://127.0.0.1:5591/plans/critter-crush?view=table&done=off`. In the first rehearsal (9 chapters) the fold
read "42 done cards folded"; with 11 chapters on `main` the count is higher (not re-counted on 2026-12-01). Rows
are the two red-or-unclaimed shift commands, the acceptance-blocked slices from batches 2 and 3, and the open gates.
Switch to Graph: "42 done cards folded: none of them feeds unfinished work", proven gates read "proven at <sha> —
CritterCrush.Specs passed (34 clean)". Screenshots `06-plan-table-done-folded.jpg`, `06-plan-graph-done-folded.jpg`.

**Note:** the first load of a plan page shows grey skeleton cards for a second or two. Open the tab before you need it.
The Done fold only folds a chapter's slices once its gate is proven (a done slice feeding an open gate stays as
context), which is why setup step 5 proves five gates.

## Segment 7: watching agents work (about 6 min)

### The runs

Every `dotnet test` above already reached the demo instance through `BOBCAT_MONITOR_URL`. **Runs** shows the suite; a
live run's page shows the tiles, the step tree, and the session that ran it (`session <id>`, picked up from the Claude
session's environment). Screenshots `07-run-page-live.jpg`.

While a run is live, the bar takes no total from an earlier run: with none declared it shows `77 done` and sweeps, and it
counts acceptance apart (`73 passed · 1 failed · 3 acceptance not yet passing`), matching the tiles (bobcat#893, fixed in
Bobcat 1.2.6 and taken by critterstack at `0a1af29`; the rehearsal read `16 / 6` and `4 failed`). The full-suite run in
setup is no longer needed for the denominator. Not re-rehearsed.

### An agent claims a node

**How hooks reach a non-default critterstack.** `critterstack setup --url` writes hooks into `~/.claude/settings.json`,
which on this machine still holds the Stoat 0.6 hooks (sidecars into `~/.claude/stoat/hooks`, journal to 5526). So the
demo session must **not** load user settings. It loads only the demo's hooks and MCP server:

| File | |
|---|---|
| `~/code/critterstack-demo/.demo/claude-demo-settings.json` | SessionStart, SessionEnd and Bash PostToolUse journal hooks posting to `http://127.0.0.1:5591/api/agents/hooks`, plus `env` (`CRITTERSTACK_URL`, `BOBCAT_MONITOR_URL`, the Postgres connection string). The two sidecar hooks are left out: they write into `~/.claude/critterstack/hooks`, and only refine "waiting on a permission prompt". |
| `~/code/critterstack-demo/.demo/claude-demo-mcp.json` | the `critterstack` MCP server at `http://127.0.0.1:5591/api/mcp` |

Rehearsed headless (39 s, 14 turns, $0.15 on Sonnet), from `$CC`:

```bash
SID=$(uuidgen | tr A-Z a-z); claude -p --model sonnet --session-id $SID --setting-sources project --settings ~/code/critterstack-demo/.demo/claude-demo-settings.json --mcp-config ~/code/critterstack-demo/.demo/claude-demo-mcp.json --strict-mcp-config --permission-mode acceptEdits --allowedTools "mcp__critterstack__get_node" "mcp__critterstack__claim_node" "mcp__critterstack__report_node" "mcp__critterstack__release_node" "Bash(dotnet test:*)" "Bash(BOBCAT_RUN_TAG=critter-crush/cancel-shift dotnet test:*)" "Read" "Edit" "Grep" "Glob" "You are a worker on critterstack plan critter-crush. Your agent name is demo-worker and your session id is $SID. get_node(slug: critter-crush, id: cancel-shift), then claim_node(plan: critter-crush, node: cancel-shift, agent: demo-worker, session: $SID). Implement CancelShift in CritterCrush/Features/VolunteerShiftRoster/CancelShift.cs so its spec passes; cancelling an already-cancelled shift records nothing. Do not edit any spec. Prove it with exactly: BOBCAT_RUN_TAG=critter-crush/cancel-shift dotnet test --project CritterCrush.Specs --filter-class '*cancel_shift' . Then report_node and release_node. Do not touch git."
```

For the live demo, run the same as an **interactive** session in Terminal C so the audience watches it (drop `-p`, the
`--output-format`, and put the prompt in the first message):

```bash
cd $CC && claude --model sonnet --setting-sources project --settings ~/code/critterstack-demo/.demo/claude-demo-settings.json --mcp-config ~/code/critterstack-demo/.demo/claude-demo-mcp.json --strict-mcp-config
```

Interactive is **not rehearsed**; the session finds its own id in `$CLAUDE_CODE_SESSION_ID`. Approve the `critterstack`
MCP server when asked.

**`--setting-sources project`** keeps `~/.claude/settings.json` (and the Stoat hooks in it) out; in the live worktree the
project has no `.claude/settings.json`, so only the demo file's hooks load. The rehearsal confirmed nothing was written
to `~/.claude/stoat` or `~/.claude/critterstack`.

**The viewer sees**, in order (all observed in the rehearsal):

- **Agents** (`/agents`): the session appears (`crittercrush-01`, running, its branch and pid). **Every** Claude session on
  the machine is listed with its title, because the instance reads `~/.claude`. Close or rename the sessions you do not
  want on screen before the demo (screenshot `07-agents-page-all-sessions.jpg` shows what it looks like).
- The plan: `cancel-shift` goes `failed` → claimed (`node-claimed … claimed by demo-worker`) → `done` when the tagged run's
  spec passes → released.
- The run's page carries the session; the node's card links the run.
- `session_journal` for the session: `started` (hook), `claimed critter-crush/cancel-shift` with the report note, two
  `ran CritterCrush.Specs`, `ended` (hook).

**Use `--filter-class '*cancel_shift'`** in the worker's proof, not the namespace: the rehearsal's worker ran the whole
VolunteerShiftRoster namespace, so its run read "finished: failed" (CancelShiftSignup is another node's, still red) even
though its node went done. That is correct but confusing on screen. (`--filter-class '*cancel_shift' --list-tests` lists exactly
`cancel_shift.shift_cancelled`; checked after the rehearsal.)

**Fallback:** `git cherry-pick e01bd74` (rc.4 answer key), then the tagged `dotnet test` yourself; the node goes done the
same way.

## Segment 8: the supervisor stream (about 4 min)

**Terminal B, from the start of the demo:**

```bash
curl -N 'http://127.0.0.1:5591/api/events/stream?plan=critter-crush'
```

Needs the demo build at critterstack `4700fb6` or later (critterstack#24 and #25 fixed); `8056fc6` was spot-checked.

It streams `retry: 3000`, then frames like `event: activity` / `data: {…"kind":"node-claimed"…}`. During the rehearsal
it carried the gate runs (`run-started`, `run-progressed`, `run-finished`, `node-status … is done (was running)`), the
needs (`need-cleared … no longer needs claim`), the worker's claim and release, its `session-state … stopped (exited)`,
and the assertions.

With `?plan=critter-crush` the stream carries `session-activity` only for the sessions working the plan (the worker
holding a claim, a session whose run is tagged for a node, the plan's lead), not every Claude session on the machine. A
run that announces no size reads `run-progressed … 4 done, size not known yet` (`total: null`), not `4 done of 4`, and
`run-finished` carries the real total. Spot-checked on 2026-12-01: proving `gate-volunteer-shift-roster` (3 s) gave
`node-status … running`, `need-cleared`, `run-started`, `run-progressed … 4 done, size not known yet`, `run-finished …
passed` (6 of 6) and `node-status … done`, with one `session-activity` for the session that ran it. No
`grep -v session-activity` is needed with `?plan=`.

**`await_events`** the way a lead parks: `~/code/critterstack-demo/.demo/await_events.py <cursor> [until-kind] [rounds]`
calls the MCP tool with `plan: critter-crush` and prints each event. With the fix, a call parks until the plan has news:
a 30-second plan-filtered long poll (`GET /api/events?since=…&wait=30&plan=critter-crush`) timed out with 0 events on
2026-12-01, where the first rehearsal woke every few seconds. Or ask the agent session to call `await_events` itself.

**An assertion confirmed and one contradicted** (rehearsed; 2 minutes end to end with the 1-minute grace):

Add two publish nodes (over MCP, as a lead would; or put them in setup):

```bash
for v in 1.2.5 1.2.6; do curl -s -X POST $CRITTERSTACK_URL/api/mcp -H 'Content-Type: application/json' -H 'Accept: application/json, text/event-stream' -d "{\"jsonrpc\":\"2.0\",\"id\":1,\"method\":\"tools/call\",\"params\":{\"name\":\"add_plan_node\",\"arguments\":{\"slug\":\"critter-crush\",\"id\":\"publish-bobcat-${v//./-}\",\"kind\":\"publish\",\"agent\":\"demo-supervisor\",\"title\":\"Bobcat $v on nuget.org\",\"package\":\"Bobcat\",\"version\":\"$v\"}}}" > /dev/null; done
```

Assert both published:

```bash
for v in 1.2.5 1.2.6; do curl -s -X POST $CRITTERSTACK_URL/api/observations/asserted -H 'Content-Type: application/json' -d "{\"kind\":\"package-published\",\"package\":\"Bobcat\",\"version\":\"$v\",\"by\":\"demo-supervisor\",\"note\":\"merged and pushed a minute ago\"}"; echo; done
```

**The viewer sees** on the stream: `assertion-recorded` ×2; `assertion-confirmed … the sweep confirmed package-published
nuget.org/Bobcat@1.2.5` within seconds; about two minutes later `assertion-contradicted … nuget.org did not list Bobcat
1.2.6 at … (newest 1.2.5)` and `node-status critter-crush/publish-bobcat-1-2-6 is waiting (was done)`.

Each card lists only its own version's assertion (critterstack#24, fixed): the 1.2.6 card shows it pending, then
contradicted; the 1.2.5 assertion is confirmed at once and leaves its card, and the `assertion-confirmed` event names
`publish-bobcat-1-2-5`. The cards can be shown as well as the stream. The 1.2.5 node is already done when added (the feed is read at once), so the "advances at once" moment is the 1.2.6 node going done on the
assertion alone.

**A more natural pair now** is `WolverineFx 7.0.0-rc.4` (real) and `7.0.0-rc.5` (not yet); unrehearsed, same shape.

---

## Teardown

```bash
kill $(cat ~/code/critterstack-demo/.demo/server.pid)
```

```bash
docker rm -f crittercrush-demo-pg
```

```bash
rm -rf ~/code/critterstack-demo/.demo/home
```

Keep `~/code/critterstack-demo` (the build and scripts) and the answer-key worktrees (`demo-rc4-rehearsal` and the older
`alba-9-net11-train-d5c9db`). Remove the live worktree when done:

```bash
cd ~/code/CritterStackSamples && git worktree remove .claude/worktrees/demo-live && git branch -D demo/live-2026-12-02
```

---

## How each segment went

| # | Segment | 2026-12-01 on rc.4 / Bobcat 1.2.6 / `8056fc6` | Time | 2026-11-30 on rc.2 |
|---|---|---|---|---|
| setup | steps 1 to 5 | **Clean**, as written (step 4's version bump is gone) | start 2 s, build 8 s, suite 29 s, plan <1 s, 5 gates 28 s | clean, with the trimming helper |
| 2 | import | **Clean.** Same inferences; headers name critterstack. The `--url` push is its own source, `import`, beside the host's half (critterstack#27, fixed at `f5cdd32`) | 0.4 s | clean |
| 3 | write-specs | **Clean.** 6 specs byte-identical to rc.2's, 0 unpassable | 2 s | clean, 5 s |
| 4 | review, scaffold, implement | **Clean, one review edit fewer**: no `Human` → `Http`. Red for the right reason, 4 green, then 6/6. The old answer key's `2de5f94` conflicts with `main` (use the rc.4 key) | 1 to 11 s per command | clean with two review edits |
| — | `critterstack model import` | **Clean**: specs red on `TODO`, not 404 | 4 s + 5 s run | 404s (wolverine#6085) |
| 5 | describe and exports | **`--out` clean**; stdout still carries host lines (wolverine#6095) and the JasperFx banner; never `--specs` on screen (jasperfx#1327) | 1 s | `quiet` workaround |
| 6 | plan | **Clean**, plain `critterstack model plan`: 7 `+` lines, `~ review`, 34 left out | 0.13 s | trimming helper |
| 7 | runs and agents | not re-rehearsed | | clean headless (39 s worker) |
| 8 | supervisor stream | **Spot-checked clean**: plan filter quiet, run sizes honest. Assertions not re-run | 3 s gate | clean, with noise |

## Rough edges

Filed (no .NET 11 milestone exists in critterstack, jasperfx or bobcat, so those are unmilestoned; Wolverine's are on 7.0):

| Issue | What | Demo impact |
|---|---|---|
| [JasperFx/critterstack#23](https://github.com/JasperFx/critterstack/issues/23) | `model plan` made nodes for derived-only slices; gates waited on them forever | none: fixed in `5fa2714` |
| [JasperFx/critterstack#24](https://github.com/JasperFx/critterstack/issues/24) | a package assertion is attached to every publish node for the package, regardless of version | none: fixed in `4700fb6` |
| [JasperFx/critterstack#25](https://github.com/JasperFx/critterstack/issues/25) | `await_events(plan:)` passes every session's `session-activity`; `run-progressed` reads n of n | none: fixed in `4700fb6`; use `?plan=critter-crush` on the stream |
| [JasperFx/wolverine#6084](https://github.com/JasperFx/wolverine/issues/6084) (7.0) | `--mermaid` / `--emspec` interleaved with host logging on stdout | `--out` fixed in rc.4 (#6089); stdout not fully clean, see #6095 and jasperfx#1328 |
| [JasperFx/wolverine#6085](https://github.com/JasperFx/wolverine/issues/6085) (7.0) | `write-specs --acts board` posts to routes `scaffold` never writes for `TriggerKind.Human`; `model import` gives 404 specs | none: fixed in rc.4 (#6087); re-rehearsed, the `Http` review edit is gone |
| [JasperFx/wolverine#6095](https://github.com/JasperFx/wolverine/issues/6095) (7.0) | after #6084: the `info:` lines `Program.cs` logs while mapping endpoints, before the command runs, still lead `--mermaid` on stdout | use `--out` (filed 2026-12-01) |
| [JasperFx/critterstack#27](https://github.com/JasperFx/critterstack/issues/27) | `import-event-model --url` pushes under `default`, the host export's source, and replaces the application's half | none: **fixed at `f5cdd32`** (2026-12-01): the import pushes under source `import` (`--source` renames it), beside the host's half |
| [JasperFx/jasperfx#1328](https://github.com/JasperFx/jasperfx/issues/1328) | the "Searching … for commands" banner goes to stdout before any command runs | `quiet` on stdout, or `--out` |
| [JasperFx/jasperfx#1327](https://github.com/JasperFx/jasperfx/issues/1327) | a superset of declared spec links reads as `SourceDisagreement`; 61 hotspots with `--specs` | never pass `--specs` live |
| [JasperFx/bobcat#893](https://github.com/JasperFx/bobcat/issues/893) | live progress denominator from the previous run; acceptance counted as failed in the bar | none: fixed in Bobcat 1.2.6, taken by critterstack at `0a1af29` |
| [JasperFx/bobcat#894](https://github.com/JasperFx/bobcat/issues/894) | import headers name `bobcat import-event-model` under critterstack | none: fixed in Bobcat 1.2.6, taken by critterstack at `0a1af29` |

Awkward, not filed:

- **Installed skills are stale.** `critterstack-sdd-event-model-import` (installed) still says `bobcat import-event-model`
  and "Stoat has no command that turns a board into a plan"; ai-skills `main` is already right. Needs ai-skills 1.19.0
  published and installed.
- **The Agents page and the stream show every Claude session on the machine**, with titles, because the demo instance
  reads `~/.claude`. Pointing it at an empty folder hides the demo session too. Tidy the session list before the demo.
- **`describe-event-model`'s help lists `-v` for both `--env-variable` and `--verbose`.**
- **The run's `repository` field** in `GET /api/runs` is the checkout path, not `owner/name`; the card shows
  `CritterStackSamples` correctly.
- **The canvas orders slices alphabetically**, not in board order (CancelShift before CreateShift), and the selected
  chapter chip renders black on black.
- **`write-specs` prints "Merged new specifications into 1 file(s) that already exist. Kept 1"** for new files only
  (FRICTION batch 1, item 4, still there on rc.4).
- **The server log** carries JasperFx's "Searching … for commands" banner and the SQLite schema DDL at startup even at
  `Warning`; nobody sees it unless they open `server.log`.
- **Plan slice nodes carry no repository**, so the graph has a single `plan-level` band.
- **Two copies of the app cannot share one Marten schema.** A clean copy of `main` run against the demo Postgres after the
  rehearsal branch had migrated `crittercrush` failed in fixture setup (`column "mt_version" cannot be cast automatically
  to type uuid`). Give any second copy its own schema (`export Marten__SchemaName=crittercrush_other`); Wednesday's single
  live worktree on a fresh container is unaffected.
- **`describe-event-model`'s Implemented column** counts scaffolded commands whose body still throws (4 of 7 right after
  the scaffold) and no snapshot views.

## What you must do by hand before Wednesday

1. **Nothing to decide on Wolverine**: `main` and the demo are on rc.4, which is what segments 2 to 4 were re-rehearsed on.
2. **Publish ai-skills 1.19.0 and reinstall** so an on-screen agent reads `critterstack import-event-model` and
   `model plan`, not the Bobcat-era wording.
3. **Rehearse segment 7 interactively once** in Terminal C with the command above (approve the MCP server; check the
   session shows on Agents and its claim on the card).
4. **Tidy your Claude sessions** (close or rename) so the Agents page and the stream show nothing you would rather not.
5. **Run setup steps 1 to 5** on the day (about 10 minutes), and open the browser tabs once so the plan page is warm.
6. ~~Decide about `--url` on the segment 2 import~~ (critterstack#27): fixed at `f5cdd32`; keep `--url`, the canvas stays whole.
7. **Use the rc.4 answer key** (`claude/demo-rc4-rehearsal`) for any cherry-pick fallback, not the first one.

Screenshots: `~/code/wolverine/demo-shots/`.
