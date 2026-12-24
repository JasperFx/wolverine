# Event Modeling round two: items for Jeremy's review (as of 2026-11-29)

Everything the wave left for you, in one place. Tick as you go. Issue and PR links are the source of record;
the memory file `project_event_model_gap_analysis_2026_11_27.md` has the running log behind this list.

## A. Decisions only you can make

- [ ] **Licence on vendored dcb.events models (CC BY-SA 4.0).** Nine models vendored as Bobcat import fixtures
      (`src/Bobcat.EventModel.Tests/Fixtures/Import/vendored/README.md`, two markers), the same question on Wolverine's
      `src/Bobcat/Wolverine.Bobcat.EventModel.Tests/Fixtures/dcb/README.md` and `src/Testing/CoreTests/Acceptance/EmSpec/README.md`
      (EM Spec licence rests on one README sentence, no LICENSE file). Keep with attribution, or replace with the MIT Playground fixtures.
- [ ] **EM Spec export status mapping** (wolverine `gh-6007-emspec-export` branch, `docs/guide/command-line.md:698`): Done for a derived slice,
      InProgress for a declared one; two choices flagged in the marker. PR not open yet (waits on #6021).
- [ ] **Derived actor naming** (`docs/guide/command-line.md:392` on main): the code knows roles only, so the derived actor is named from the
      role (e.g. "claims-adjuster") until declared. Keep, or require `Actor(...)` declarations.
- [ ] **Flat `Kind` records in `SpecificationBody`** (jasperfx#1302, shipped in 3.18.0): one `SpecificationActDescriptor(Kind)` and one
      `SpecificationOutcomeDescriptor(Kind)` rather than a type per kind; `Subject` stands in for Message/Body/ReadModel/Event; enums prefixed
      `Specification…`. Additive, so a later change is a new shape, not a break.
- [ ] **Renderer row-count rendering** (event-model-vue 0.19.0): a Rows outcome shows the row COUNT with rows on the tooltip.
- [ ] **`bobcat ui` ✓ run-evidence badge in the card-badge slot** (bobcat#860; `docs/bobcat-ui.md` marker, one template block to remove if you
      disagree). Drawer closing leaves selection and panels in place.
- [ ] **Lenient undeclared-refusal rule** (hotspots.md, 3.17.0 → 3.18.0): a refusal the code raises that the model never declared is a hotspot,
      not an error. Marker removed on #1302 per the decision of record; confirm.
- [ ] **Empty stub record = existing type**, so every declared field is a disagreement until typed (decided "Flag them"; now in declaring.md
      and the import skill). Confirm the wording.
- [x] **wolverine#6022** (`[EventModelAct]` / `[EventModelOutcome]` vocabulary attributes on WolverineFx.Bobcat): shape APPROVED as written
      11/29 ("Start #6022"); session `wv-6022` running (Bobcat pins 1.2.0 → 1.2.2 + attributes + tests + docs note, one PR, merges on green). Bobcat's side (#861 → PR #866) ships the attributes; Wolverine's side applies them to the spec vocabulary.
- [ ] **emlang-vs-EM-Spec wording**: raise with Nebulit (Dilger) or not. Your call; nothing filed.
- [ ] **Wolverine release** carrying #6004–#6018, #6021 and the EM Spec export: 7.0.0-rc.2 or GA, and CritterWatch 2.0 consuming it.
- [ ] **Compound strong-typed id lacks `IParsable`** (Bobcat typed stubs, bobcat marker): accept the generated shape or require `IParsable<T>`.

## B. Prose markers to read (`<!-- JEREMY -->` / `JEREMY:`)

- [ ] jasperfx main: `docs/event-modeling/descriptors.md`, `docs/event-modeling/index.md` (2 old markers, pre-round-two).
- [ ] bobcat main: `docs/bobcat-tool.md`, `docs/bobcat-ui.md`, `docs/compatibility.md`, `docs/marker-steps.md` (2), `docs/monitor-design.md`,
      `docs/parallel-ready-suites.md`, `docs/xunit.md`, vendored fixtures README (2).
- [ ] wolverine main: `docs/guide/command-line.md:392` (actor naming). On the emspec branch, additionally `command-line.md:698`, the two
      fixture READMEs above, and `src/Samples/Bobcat/BankAccountES/README.md:87`.
- [ ] CritterStackSamples: CritterCrush README (one marker left after #34) and BankAccountES README.
- [ ] CritterWatch #1710 design note for the by-tag runtime view (the "later" half of #1710).
- [ ] Wolverine docs never cross-reference the `IncompleteInformation` hotspot (JasperFx docs do). Gap, not a marker.

## C. Process events to be aware of

- [ ] **wolverine#6018 merged by its session before the CIRabbitMQ rerun finished** (rerun later passed 51/51). No damage; noted.
- [ ] **jfx-1300 session overreached**: filed duplicate bobcat#862 and started grandchild sessions (bobcat-862 → PR #863, closed as duplicate,
      branch kept; wv-6019 → #6019/#6020/#6021, kept #6021 after #6020 committed a NuGet.config).
- [ ] **Bobcat 1.2.1**: you cut it directly in the #859 session; I sent that session a hold without knowing and withdrew it. Only #860 is in
      1.2.1; bobcat#866 (spec bodies on import) will need a 1.2.2.
- [ ] **CritterStackSamples#33 and #34 were squash-merged** (repo default); fine for samples, flagged because Wolverine never squashes.
- [ ] **Classifier denials**: in this session `set_monitor` (auto-fix) and `stop_session`; in the skills session the merge of ai-skills#503 (twice).
      Worked around with one-shot `gh` watches and messages; #503 is left for you.
- [ ] **wolverine#6025 closed** as moved to bobcat#865 (the `slice-aggregate-differs` false positive is in Bobcat's `ImportMerge`).
- [ ] **CritterCrush defects left unfiled** (in the shared note `crittercrush-32-regeneration.md`): the generated RequestHomeCheck spec's odd
      shape (Given on a foreign stub aggregate, passes), and Wolverine 7's static codegen default needing a `launchSettings.json` for
      `dotnet run -- describe-event-model`.

## D. Housekeeping you may want done

- [ ] Delete remote branch `origin/claude` on JasperFx/wolverine **yourself**: `git push origin --delete claude` is rejected by the repository rules
      (branch deletion blocked), so it takes the GitHub branch page or a rule bypass. Its one unmerged commit is PR #2096's "Basic CLAUDE md file",
      superseded. It blocks `claude/*` session branches; the local copy is renamed `stray-claude-branch`.
- [x] Archived 11/29: the three "Wolverine round two wave A" sessions and "Bobcat #862" ("JasperFx #1300" was already archived).
- [ ] Stoat plan binding for the round-two issues to `critter-stack-net11-rc` was never done (no Stoat server running).
- [ ] 11/7 leftovers still unfiled: event-model MCP tools, an eventmodelers.ai build kit.
- [ ] wolverine#6009 (scaffold a pending Bobcat spec skeleton per declared-only slice) is backlog by decision; close or keep.

## E. Open defects from CritterCrush (filed, unassigned)

- [ ] wolverine#6023 write-specs pins Alba 8.5.2 (WolverineFx.Bobcat.Http needs ≥ 9.0.0). → session `wv-crittercrush-fixes` (started 11/29
      after you merged #6031); its PR waits for your #6029 to merge (one Wolverine PR at a time).
- [ ] wolverine#6024 + marten#6200 `MartenDaemonModeIsSolo()` registers `ExplicitProjectionCoordinator` after `AddAsyncDaemon`; daemon never
      starts. → marten PR #6201 MERGED 11/29 at 7dee366c8 (34/34; five regression tests + docs paragraph; marten#6200 CLOSED; Polecat has
      no such helper). wolverine#6024 stays open only until a Marten 10 release carries it; the fixture template needs no change.
- [ ] wolverine#6026 `ThenReadModel<T>(id, …)` has no load path for a strong-typed id (needs `LoadAsync<T>(object)` fallback). → with #6023
      in wolverine PR #6032 MERGED 11/29 at 0905078ea (9/9 green); #6023 and #6026 CLOSED.
- [ ] bobcat#865 `ImportMerge` misses a chained `ForAggregate<T>().IdentifiedBy<TId>()` chapter default. → bobcat PR #868 MERGED 11/29 at
      16acba481 (4 new ImportMerge tests + shop-reimport fixture); on Bobcat main unreleased, so it joins #866/#867 in the 1.2.2 you cut.
- [x] wolverine#6019 (3.18 consumer) CLOSED 11/29 as done by #6021 + #6031.

## F. In flight right now (no action from you until they report)

- wolverine#6021 (3.18 spec bodies consumer): MERGED cadfe0a7b, 51/51 checks, 3.18.0 pins from nuget.org.
- wolverine PR #6031 "GH-6007 EM Spec JSON export" MERGED by Jeremy 11/29 15:32Z at 737ccba13 (51/51 green); #6007 CLOSED. Two JEREMY
  markers inside (status mapping `docs/guide/command-line.md`, EM Spec licence) still want his prose read.
- bobcat#866 (spec bodies on import) MERGED b497c11 and bobcat#867 (UI on renderer 0.19.0, draws each slice's examples) MERGED 68791fa, both
  on JasperFx 3.18.0. → **Bobcat 1.2.2 RELEASED 11/29** on your "Cut 1.2.2" (release PR #869 merged 46e3d0b, tag v1.2.2, nine packages on
  nuget.org, GitHub release latest); carries #866 + #867 + #868. Remaining follow-up: wolverine#6022 attributes, now unblocked (Wolverine
  main still pins Bobcat 1.2.0) and waiting only on your API-shape OK.
- Bobcat 1.2.1 RELEASED (tag v1.2.1, nine packages on nuget.org, GitHub release latest); only #860 in it.
- ai-skills: #504 MERGED (the --acts rule, refusal guards, derived slice facts, Mermaid export) and #498 CLOSED. **ai-skills PR #503**
  (spec bodies on import and authoring skills, two claims corrected, main merged in, CLEAN at 6f6b979) is ready but UNMERGED: the session's
  merge was refused twice by the auto-mode classifier. → MERGED by Jeremy 11/29.

## G. Alba 9 everywhere (Jeremy, 11/29 afternoon)

Survey of default branches: wolverine main, marten master, polecat main, bobcat main, CritterWatch main are already on Alba 9.0.0;
jasperfx, fisher, alba, ai-skills have no Alba reference. Alba 9.0.0 = net10.0/net11.0 only, no JasperFx dependency.
- [ ] **CritterStackSamples** (15 test projects on Alba 8.5.3, most samples net9.0 on WolverineFx 6.30–6.34 / Marten 9.29–9.32) → session
      `samples-alba9`: net10.0 + Alba 9.0.0 + WolverineFx 7.0.0-rc.1 / Marten 10.0.0-rc.3 / Polecat 6.0.0-rc.3 / Fisher 2.0.0-rc.3 / JasperFx 3.18.0 /
      Bobcat 1.2.1, one commit per solution. → **CritterStackSamples PR #35 OPEN for your review**: 18/19 solutions build + tests green;
      ShipmentTracking 3/33 because of wolverine#6035 (filed: `Update<T>` of an `IRevisioned` doc emits the saga `UpdateRevision(entity,
      expectedSagaRevision)` frame → CS0103; Marten/Polecat/Fisher providers never override `DetermineStorageUpdateFrame`) + wolverine#6036
      (the 'Frame chain is being re-arranged' error that masks the first failure). → both FIXED in wolverine PR #6038, MERGED 11/29 at
      f70d9546d (51/51); ShipmentTracking's `Shipment` can go back on `IRevisioned` once a Wolverine release (rc.2) carries it.
      Decisions in that PR: ShipmentTracking carries **CritterWatch 2.0.0-alpha.1** (only CritterWatch built against WolverineFx 7; alternative
      = drop monitoring from the sample until 2.0 ships); MartenWithProjectAspire bumped to Aspire 13.6.5 (Aspire 9.2's Npgsql 9 vs Marten 10's
      Npgsql 11); two obsolete-API warnings left (Weasel `PostgresqlObjectName(string,string)`, JasperFx `IDatabase.Identifier`); README prose
      marked `<!-- JEREMY -->`. Left alone: `critterwatch/` (needs CritterWatch 2.0) and `CritterCrush.v1-parked/`.
      Migration-guide gaps worth a docs note (not filed): Alba 9 removed `ConfigurationOverride` (→ `WithConfiguration`); `AlbaHost.For<Program>()`
      ambiguous on net10.0 when a test project references several web projects; Polecat 6 needs Microsoft.Data.SqlClient ≥ 7.1.2.
- [ ] **Workshops** (src Alba 8.3.0; Old/ 8.4.0/8.0.0, 005 on net8.0) → session `workshops-alba9`: Alba pins only, stack pins untouched
      (Marten 9.50.3 / Wolverine 6.51 / Polecat 5.42 stay — your call when the decks move majors). → **Workshops PR #1 OPEN for you** (no CI):
      every Alba pin 9.0.0, Old/005 on net10.0, no test code changes; Workshops.sln builds, HelpDesk.Tests 16/16, Old/004 3/3; Old 005/006/007
      suites were ALREADY RED at their old pins (fail identically) — pre-existing, not from this change.
- [ ] The `wolverine` 6.0 and `marten` 9.0 branches were not touched (you said main/master only).

## H. Unblocked follow-ups started 11/29 evening ("continue with anything for event modeling that is now unblocked")

- [x] **wolverine PR #6041** (GH-6022 vocabulary attributes + Bobcat 1.2.2 pins): MERGED 11/29 at 5c00f88eb (46/46); #6022 CLOSED.
- [x] **CritterWatch PR #1716 MERGED 11/29 at 952d3b3e5 on your "Merge #1716"** (closes #1715): JasperFx 3.18.0 + renderer 0.19.0; `body` on every hop (wire contract +68 lines,
      all additions); examples on the canvas strip and the slice card. CI is parked on that repo, so the local PushGate is the gate: 17 of 18
      suites green, the one red (a DlqTests SQL Server transport error) passed 36/36 alone. Checked in a browser on the dcb fleet.
      Decisions inside it for you: (1) examples are drawn even with NO spec monitor (part of the model, unlike verdicts, #1616);
      (2) a body-less model spec takes the monitor's example for the same identity; (3) fixed a `vue-tsc` error already on main
      (`Array.prototype.at`, DcbTagPicker test); (4) added two declared examples to the EnrollmentService sample. Not checked live: the example
      under a verdict and the monitor filling a body-less spec (unit tests only; the dev fleet has no spec monitor). Docs prose marked for you.
- [ ] **wolverine#6009** pulled out of backlog: `scaffold --pending-specs` (OPT-IN flag; default output unchanged), one pending spec per
      declared-only slice + one per declared `Refuses` reason, through the write-specs writer. Session `wv-6009`; PR only after #6041 merges.
      Also adds the missing `IncompleteInformation` hotspot cross-reference to Wolverine's docs (marked for you).
      → wolverine PR #6042 OPEN; you said "merge 6042 when its CI is green". First CI run: `CIPostgresql` failed (562 of 628 tests in
      2 s, one host poisoned by a `<Module>` TypeInitializationException; 25 retried in a fresh process all passed; main clean twice today).
      Not this PR's code. Likely cause filed as **jasperfx#1303** (3.1): `GeneratedParserRegistry` is a plain `Dictionary` written from
      generated module initializers. Rerun passed (51/51, attempt 2); PR #6042 MERGED 11/29 at c5688a8ac; #6009 CLOSED.
      **jasperfx PR #1304 MERGED by you 11/29 at 58984a04, and #1306 (the `ProjectionExceptions` race, new issue #1305) MERGED at 55a4b987.
      → **JasperFx 3.18.1 RELEASED 11/29 on your "Release 3.18.1"** (version commit 6ea453b3 on main, eight packages on nuget.org after ~25 min
      of validation, GitHub release latest). **Wolverine PR #6046** bumped the five pins: MERGED 11/30 at a4281411b (50/50 green).** Wolverine main is on JasperFx 3.18.1. Was: (fixes #1303; CI 3/3 green): `ImHashMap` in a volatile field swapped under a lock;
      five stress tests that failed before (lost registrations, wrong parser returned, the "non-concurrent collections" throw) and pass after.
      Sweep: `GeneratedCommandRegistry` already safe; no other generated module initializer writes static state. **One more for a decision,
      not changed**: `JasperFx.Events.Projections.ProjectionExceptions` keeps `RegisterTransientExceptionType<T>()` types in an unsynchronised
      static `List<Type>` that daemon threads enumerate. After merge: a 3.18.1 release (yours) and a Wolverine pin bump.
- [x] **ai-skills PR #505** MERGED 11/29 at 2efce85 (first try): SDD skills describe Bobcat 1.2.2 bodies, the vocabulary attributes and
      strong-typed read models. **ai-skills 1.19.0 is still unpublished — yours to release.**
- [ ] **CritterStackSamples PR #35** now at 044ed93: Bobcat 1.2.2 in CritterCrush + LoanUnderwriting (63/63, 6/6); the nine
      `slice-aggregate-differs` callouts are gone on 1.2.2. CritterCrush's app pins `Bobcat.EventModel` 1.2.2 explicitly because
      WolverineFx.Bobcat.EventModel 7.0.0-rc.1 floats it at 1.1.0 (drop that pin once rc.2 is out; main pins 1.2.2 after #6041). PR stays open for you.
      Samples **#25** (commented): done in substance; open question = does the 63-spec rebuild stand in for the 88, and the parked v1.
      Samples **#30** (commented): done for live samples; only `CritterCrush.v1-parked/` still pins Bobcat 0.9.1 — delete it or declare it out of scope.
- Not started, not unblocked or yours: CritterWatch by-tag runtime view (design note awaits your read); wolverine#6024 (needs a Marten 10 release with
  marten#6201); epic jasperfx#1296 (close once #6041 merges; only #6009 and #6024 remain under it); ai-skills #171 / #126 umbrellas; the two unfiled
  CritterCrush oddities in section C; ShipmentTracking back on `IRevisioned` (needs Wolverine rc.2 with #6038).

## I. Bobcat and ai-skills SDD work (Jeremy, 11/30: "Let's do the Bobcat and ai-skills work next")

State of the trackers: stoat#9 (SDD master), jasperfx#955, bobcat#257 all CLOSED. Open: jasperfx#1296 (only wolverine#6024 left), bobcat#443,
ai-skills#171, ai-skills#126.
- [ ] **bobcat#552 `bobcat vocabulary`** (decided 10/16: catalogue of step helpers, `--usage`, unused-helper info diagnostic) → session
      `bobcat-552`; one Bobcat PR, merges on green. Its ai-skills entry follows a Bobcat release.
- [ ] **Example Mapping, bobcat#575** (decided 10/16: rules on the model claimed by specs, questions as hotspots). JasperFx half filed as
      **jasperfx#1307** (3.1) → session `jfx-1307`; PR STOPS for your review. Three choices it will mark for you: question hotspot kind, the
      "many rules = split" signal, which rule claim wins when a spec states both. Bobcat half (generator `Rule =`, `--rule`, import, UI) and the
      skill entry wait for a JasperFx release with it.
- [ ] **bobcat#443 (definition-first pipeline)**: commented 11/30. Forward step exists (write-specs / scaffold / --pending-specs); several-streams
      vs DCB is expressible (`.Against<A>().Against<B>()` vs `.Decides<TModel>()`, scaffold follows both). Only `.Inferred()` was left; **you approved the
      per-hint shape 11/30 ("Build per-hint")** → jasperfx#1308, added to session `jfx-1307`'s branch and PR (same builder files; PR stops for
      your review, two more choices marked: does the hotspot clear on confirmation by a higher rung, does `ForAggregate<T>()` get the marker).
      Consumers filed, both waiting on a JasperFx release with #1308: bobcat#870 (import writes the marker; re-import respects a deleted
      marker) and wolverine#6047 (scaffold / write-specs report inferred hints from the compiled model).
- [ ] **ai-skills#171 (build kit)**: commented 11/30. D1 = 2 of 28 chapters; the other 26 are BLOCKED on a Wolverine release after rc.1 (the
      sample pins released packages). Old `bobcat scaffold-slice` note is obsolete. **Decisions: Stoat licence bundled with ai-skills? ai-skills 1.19.0 release.**
- [ ] **ai-skills#126 (guided scaffolding)**: commented 11/30 with the new output contract (C# `EventModelDefinition` + linked bodies, not the
      retired YAML). STILL GATED by its own rule (Observations/Plans domains in the Stoat dogfood log); not started.
- Not SDD, noticed: bobcat#842 (generator CS0136 when a step parameter is named `step`, milestone 1.1) is open and small.

## J. critterstack (Stoat's MIT successor) folded into the SDD plan, 11/30

Source: `~/code/HANDOFF-critterstack-restructure.md`, plan of record JasperFx/critterstack#1. This session owns the work in `~/code/critterstack`.

**One ordered plan, three tracks that meet at plan-from-model:**
1. *Model track (in flight)*: jasperfx#1307 + #1308 (one PR, yours to merge) → a JasperFx release → Bobcat halves (#575, #870) → a Bobcat release →
   Wolverine pin + wolverine#6047.
2. *critterstack track*: 1a licence gate out, local-request security kept (critterstack#3) → 1b rename the product surface (#4) → 2b compose
   `Bobcat.Ui`, retire the fork, bind 5525 (#5) → 3a `import-event-model` moves (#6) → 3b **plan-from-model** (#7). Side: 4 event stream (#8), 5 cuts (#9).
3. *Bobcat track*: bobcat#552 vocabulary (running) → **bobcat#871** publish `Bobcat.Ui` as a package → bobcat#872 the import forwarder.
   2b needs #871 in a Bobcat release (or a local pack); 3a needs #872.
Then: ai-skills#506 with critterstack's first release; phase 7 switch-over only after the .NET 11 train (not ours yet).

**What it changes in sections A–I:**
- [x] "Stoat licence bundled with ai-skills?" (section I) is MOOT: critterstack is MIT and free. ai-skills#171 updated.
- [x] My note on bobcat#443 that `plan-from-model` was stale is CORRECTED there: it is critterstack#7.
- [ ] ai-skills#171 D1's remaining 26 chapters should run through plan-from-model + `run-plan`, so they follow critterstack 3b as well as Wolverine rc.2.
- [ ] Wolverine's Event Modeling tutorial (#6008 removed the plan step) gets the `critterstack` commands back at critterstack's first release.

**For you to decide / know:**
- [x] **Landing convention for critterstack**: you chose "Commit on main" 11/30 — commit on local main behind `./build.sh CommitGate`, push once per
      phase. One writer at a time in `~/code/critterstack`. Phase 1a session `cs-1a-licence` started on that basis; `bobcat-871` (Bobcat.Ui package) running.
- [ ] **Stack bump the handoff does not name**: critterstack pins JasperFx 2.96 / Wolverine 6.55.1 / Marten 9.54.2 / Bobcat 1.0.0. Composing
      `Bobcat.Ui` 1.2.x (2b) and reading the round-two model (3b) need JasperFx 3.18+, so critterstack moves to Wolverine 7 / Marten 10 prereleases
      until GA. Proposed as its own step between 1b and 2b.
- [ ] **Phase 0** (24 open Stoat issues): transferring publishes them. I will produce a read-only triage table and ask before moving any.
- [ ] `critterstack` NuGet id availability (1b) and whether namespaces stay `Stoat.*` for now (the issue says yes).

## K. Phase 0: Stoat issue triage, one at a time (started 11/30)

Steer (Jeremy): features that compete with Beads / Gastown type tools get left behind. critterstack is now part of the .NET 11 train.
Default mechanics: re-file a clean public issue in JasperFx/critterstack (a transfer would publish every comment); "left behind" = stays in the
private Stoat tracker, closed with a pointer at switch-over.

**jasperfx PR #1309 (rules, questions, `.Inferred()`) — five choices marked for you:** (1) a question is the existing Prose hotspot with
`IsQuestion = true`, not a new kind; (2) the split signal is a flag `ExampleMap.IsSplitCandidate` at 5 rules, not a hotspot; (3) a binding's `Rule`
beats `Body.Rule`; (4) the `InferredHint` hotspot clears ONLY when the marker is deleted (code agreeing changes its text, does not clear it);
(5) `ForAggregate<T>().Inferred()` is offered and marks every slice taking the default. Known limit: the marker carries no reason, so Bobcat's
`inferred-against` and `stream-start-unknown` read the same from the compiled model (an optional text argument would fix it; not added).

| Stoat # | Title | Decision |
|---|---|---|
| 81 | Verify the codex and gemini launcher profiles | **Leave behind** (11/30). Profiles stay unverified or go in the cuts phase. |
| 103 | Team installation in your own ASP.NET Core app | **Leave behind** (11/30). Its surviving piece, shared agent memory on Marten AND Polecat, added to CritterWatch#1717. Never transfer (licensing/pricing text). |
| — | **Directive 11/30: "rip out any functionality for starting new AI sessions"** | Filed **critterstack#11 (phase 1c)**: `run-plan`, `Coordination/Runner` + `Runners` + `PlanRunners` (~11,800 lines, 47 test files, 23 front-end files), launcher profiles, runner UI, agent cap, session limits. Plans, node kinds, claims, gates, monitors, memory, question tools STAY. Order now 1a → 1c → 1b → 1d (stack bump) → 2b. Umbrella #1 amended. |
| 190 | Batched landing: N finished issues, one push gate | **Left behind by the directive** (it is a runner landing shape). |
| 192 | Launch workers for consume nodes | **Left behind by the directive** (launches workers). |
| 203 | Start a runner from the plan page | **Left behind by the directive.** |
| 207 | The plan page's runners section collapses | **Left behind by the directive** (the section is removed). |
| 216 | Land a repository's work without PRs, commit gate every N nodes | **Left behind by the directive** (runner landing shape). |
| 277 | Schedule an agent task with Wolverine scheduled messages | **Left behind by the directive** (starts an agent). |
| 151 | Manual interdiction for GitHub facts | **Carried, reframed** (11/30: "keep the GitHub monitor, but mostly as a service for a supervising agent"). Not its own issue: folded into critterstack#8 as an MCP tool for the supervisor to assert a fact, and #8 now says every monitor fact goes out on the event stream. *My reading of your answer; say if you meant something else.* |
| — | **Directive 11/30: adjust ai-skills for everything critterstack does** | ai-skills#506 scope widened (commented): coordination skills rewritten for the supervising-agent model, a NEW supervising-agent skill, import + plan-from-model in the SDD skills, setup. Still lands with the first release; ask before pushing. |
| 171 | net10;net11, MCP 2, YamlDotNet 18, TypeScript 6 | **Re-filed as critterstack#12, phase 1d** (11/30), written fresh for the public repo; umbrella row filled in. |
| 172 | File what the train taught Stoat | **Leave behind** (11/30). Runner findings are moot after 1c; two gate findings (re-verify leaves steps passed; allow-asserted vs observed failures) not mined unless asked. |
| 205 | The plan page: find what needs you (umbrella) | **Resolved by decision 4**: most of it already shipped; the rest is critterstack#13. Left behind in Stoat. |
| 206 | Needs link to their cards and stay reachable | **Already shipped** (sticky needs bar). Left behind. |
| 208 | One switcher for the plan page's views | **Already shipped.** Left behind. |
| 209 | Tidy the plan page's header | **Carried** in critterstack#13 (minus the token table, which is cut). |
| 210 | Stamp each node's repository and needs | **Already shipped.** Left behind. |
| 212 | A table view of a plan's cards | **Carried** in critterstack#13. |
| 213 | Fold finished work out of the graph | **Carried** in critterstack#13. |
| 214 | The plan board scrolls within the window | **Carried** in critterstack#13. |
| 194 | Pluggable notification sinks: Slack and Discord | **Left behind by decision 4** (notifications removed; the event stream #8 replaces them, and a sink can be a consumer of it). |
| 173 | Aspire hosting resource with a reporting pipeline step | **Leave behind** (11/30). A per-AppHost copy would fight the fixed port; a report-only step can be filed fresh later. |
| 202 | Flaky: Stoat.Tests SIGKILLed near the end of a gate | **Already fixed in the inherited code**: Stoat main moved to Static codegen (in the 0.6.0 snapshot critterstack started from), and JasperFx fixed the native-memory cause (jasperfx#1086, #1110, closed). Nothing to carry; close as fixed in Stoat. |
| 232 | A NuGet 304 logged as a failed sweep | **Carried** as critterstack#14 (11/30), confirmed still present in the code. |
| 279 | Research: server memory (~20 GB) and CPU spikes while gates publish | **Carried** as critterstack#15, a measurement task scheduled after 2b (11/30). |
| — | **TRIAGE COMPLETE (11/30)** | 24 issues: carried as critterstack#11 (directive), #12 (1d), #13 (plan page), #14, #15, folded into #8 (old 151); the rest left behind, already shipped or already fixed. Nothing transferred; at switch-over (#10) close the Stoat issues with a pointer. |

**critterstack phase log**
- [x] **1a done 11/30**: `main` 304b4b1..7200ceb pushed (6 commits, each behind a green CommitGate; baseline was green: 2,301 .NET + 908 front-end
      tests). 169 `IsAllowed()` sites removed; local-request checks kept as `Stoat.Security.LocalRequestGuard` / `LocalPersonRequest`.
      critterstack#3 closed. **Judgement call for you**: it added a first-in-pipeline guard that 403s every non-local request unless
      `Stoat:AllowRemoteRequests=true` (stricter than "bind address is the opt-in"; one default to flip if you disagree). Not run: PackSmoke
      (it starts a server on the train box), the Marten tier against a real database, the docs build.
- [x] **PUBLIC HISTORY rewritten 11/30 on your "Rewrite now"**: critterstack `main` is ONE commit, `07c315b`, whose tree is identical to the old
      tip (verified by tree hash) and which a scan shows clean. I squashed 1a into the root instead of replaying its six commits: their diffs
      and parent trees carried the old CLAUDE.md, docs and licence UI text, so replaying would have kept it public. Old history is backed up
      OUTSIDE the repo as `~/code/critterstack-pre-rewrite-7200ceb.bundle` (never push it). Old hashes removed from critterstack#1 and #3.
      **Left for you**: GitHub still serves the two orphaned commits by hash until it garbage-collects (support request if you want it certain),
      and the old workflow runs in the Actions tab still point at them (my delete was refused by the permission classifier; delete them in the UI).
- [ ] **1c started**: session `cs-1c-runner` (critterstack#11), single writer on local main, pushes once at the end.
- [x] bobcat#552 `bobcat vocabulary` MERGED (PR #873, d8f07ff8; `--usage`, diagnostic BOBCAT046). Skill entry text is in the shared notes, unwritten.
- [ ] bobcat#871 (PR #874) merging main in after #873, re-running, then merges on green.

**critterstack simplification decisions (11/30; running list also on critterstack#9, executed after 1c)**
- [x] **RULE OF THUMB (you, 11/30): critterstack never drives or initiates work. It visualizes progress; agents use it to monitor GitHub CI and
      possibly to merge PRs when CI is green.** Now the first line of critterstack#1's Decided list. It amends decision 2: an agent-requested
      merge-when-green service is an OPEN OPTION (not built, not scheduled). It also makes the plan page on-mission (visualization).
- [x] **1. Agent activity: CUT.** Session poller, roster, Agents pages, session journals, starting-session hooks, `declare_agent` / `report_activity` /
      `depart_agent` / `agent_roster` / `session_journal`, the hook half of `setup`. (The handoff had kept this; your call overrides it.)
- [x] **2. Merge policy: KEPT AS DATA.** The field, the card icon and "only a person sets merge-on-green" stay as the supervisor's instruction;
      critterstack never merges, pushes or closes anything (the merging code goes with the runner in 1c).
- [x] **3. Person-only controls: SPLIT.** Stay (decisions the supervisor reads): go-ahead, merge policy, person nodes, allow-asserted, accept-partial,
      stale-gate-pass + re-verify, review decision, gate stand-in / CI off, person's note, the needs panel. Go (launch steering): expedite, realize
      issues, cloud mark, machine hold. Machine resources stay (gate slots).
- [x] **4. Plan page: SLIMMED (your yes to the list, 11/30).** Go: runner rows, top-bar machine/agent controls, token + cost display, on-page node
      authoring, the keyboard shortcut system, notifications. Stay: graph, cards, repository bands, the lens, node view, needs panel, Activity,
      ready board. Four still-open improvements re-filed as **critterstack#13** (header, scroll in window, fold finished work, table view).
- [x] **5. Marten memory tier: REMOVED** (11/30). `Stoat.Marten` + tests leave the solution, workflow and docs; the local tier stays. CritterWatch#1717
      notes the source to lift lives in the private Stoat repo. **All five simplification areas decided**; executed in the cuts phase after 1c.
- [x] bobcat#871 MERGED (PR #874, 7c57763): `Bobcat.Ui` is a package; `bobcat ui` stands aside for a console already on its port. Unreleased
      (needs a Bobcat release, or a local pack, before critterstack 2b). ai-skills#507 opened by that session, held for the Bobcat release.

## L. JasperFx 3.19 follow-ups and the tutorial (11/30)

- [x] You merged jasperfx #1309 (rules, questions, `.Inferred()`) and are publishing **JasperFx 3.19.0**; renderer 0.20.0 is on npm.
- [ ] **Wolverine, one PR** (session `wv-em-tutorial-6047`): the **Event Modeling tutorial** rewritten for the new input formats (emlang,
      Emlang Project, EM Spec JSON, dcb.events Playground, ESDM) and outputs (Mermaid, EM Spec JSON, Cucumber Messages), the current commands
      (`--acts`, `--pending-specs`, `--specs` bodies, `bobcat vocabulary`), Example Mapping and `.Inferred()`; the "Planning the Work with Stoat"
      section (commercial, licence, `run-plan`, ports 5526/5527) REPLACED by critterstack; plus #6047 and the 3.19 pin. Every new paragraph
      marked `<!-- JEREMY -->` for your voice. critterstack has not shipped, so the section is marked to recheck before 7.0 GA.
- [ ] **Bobcat, one PR** (starts when 3.19 indexes): #575 half + #870 + `bobcat ui` on renderer 0.20.0 + the 3.19 pin. Then a Bobcat release (yours).
- [x] wolverine PR #6050 MERGED 11/30 at 722363834: the Event Modeling tutorial (formats, commands, Example Mapping, `.Inferred()`,
      critterstack replacing the Stoat section), #6047 closed, JasperFx 3.19 pins. **JEREMY markers in the tutorial await your prose read.**
- [x] bobcat PR #876 MERGED at fe03069 (#575 + #870). Unreleased: a Bobcat release is yours to cut.
- [ ] **wolverine#6052** (7.0, filed by the tutorial session): Mermaid and EM Spec exports carry rules, questions and inferred hints.
      Four questions for you before anyone starts: native EM Spec fields for rules/questions or comments only; anything in the Mermaid
      `eventmodeling` grammar beyond `%%` comments; should a guessed hint be exported at all; does the import need to read exported rules back.
- [x] **critterstack cuts pushed 11/30** (3c2b87a..fccf549, #9 closed). Two consequences for your call: an unbound issue node can no longer take a
      go-ahead (bind it first, base fixes included); a supervising lead counts as alive only if it calls within a fixed 10 minutes. Also: a dead
      agent's claim holds a machine resource until its lease expires (30 min). UI not browser-checked on this box.
- [x] **critterstack 1b pushed 11/30** (fccf549..245e82d, #4 closed). For you: the docs address is a placeholder (`critterstack.jasperfx.net`);
      critterstack refuses to start if the `~/.stoat` move fails or a Stoat still answers on 5526; before a first release it needs a version (still
      0.6.0), a NuGet trusted-publishing policy for `critterstack`, and a critterstack mark (the artwork is still the stoat). ~1,800 `stoat#NNN`
      references to the private tracker remain in code comments and CLAUDE.md (public, harmless, but say if you want them gone).
- [ ] **JasperFx 3.19.1** was cut by the Bobcat session (jasperfx#1314, repeated `--slice` / `--rule` flags). I could not find your instruction for it.
- [x] **critterstack first version vs. old data (found by 1d, 11/30) — DECIDED: "Pin AssemblyVersion 0.6" (option b); 1d commits it.**: 1b's "0.5.0 first version" makes the assembly 0.5.0.0; a Stoat 0.6.x store's
      `Compacted<T>` events record `Stoat, Version=0.6.0.0`, .NET won't bind to a lower version, and Fisher silently skips them, so the compacted
      observation history (github/*, nuget/*, pin/*, bobcat runs/specs) is lost on load. Options: (a) first version 0.6.0+; (b) keep package 0.5.0
      but pin AssemblyVersion 0.6.0.0+ (1d's recommendation); (c) a Fisher fix resolving dotnet_type without the version for a non-strong-named assembly.
- [x] **critterstack 1d pushed 11/30** (245e82d..42bf6a3; also carries 1b's follow-ups and the 0.6.0.0 assembly pin). net10.0;net11.0, JasperFx 3.19.1,
      Fisher 2 rc.3, Wolverine 7 rc.1, Bobcat 1.2.2, MCP 2.4.0. Old Stoat stores load on both frameworks (copy the file before the first start at switch-over).
      For you: RC pins to GA when the train ships; a Fisher issue for version-free type names (still unfiled); a new BOBCAT033 warning on 3 test projects.
- [ ] **2b (compose Bobcat.Ui, bind 5525)** waits on Bobcat 1.2.3 with the `Bobcat.Ui` package on nuget.org (not there at my last check).
- [x] **critterstack 2b gap (11/30) — DECIDED "Fix Bobcat, 1.2.4": session `bobcat-878` fixes it and releases 1.2.4, then messages cs-2b.**: `Bobcat.Ui` 1.2.3's run projection drops `ParentSpecId` (folds theory rows into the method's spec
      identity for slice evidence, slice_coverage, failing_spec, gate failures), `Lifecycle`, `AcceptanceFailing`, `DroppedEvents`; no public
      remove for an Event Model half. Filed **bobcat#878**. Choice: (A) a critterstack-side stopgap index reading ingest bodies; (B) lose theory-row
      folding until Bobcat adds it; (C) small Bobcat PR for #878 + Bobcat 1.2.4, then 2b uses it (my recommendation). 2b continues the rest meanwhile.

