# CritterStackSamples #61 / PR #62 friction review (12/15)

## Scaffold (verified on wolverine origin/main 1fad723bd)
1. BUG, blocks 7.2: event-triggered automation w/ declared command -> [WriteModel] on trigger, host stops. FILED wolverine#6602 (milestone 7.2), fix agent running (branch gh-6602-scaffold-automation-command).
2. Translations: no skeleton / no pending spec (SliceScaffolder.cs:796-823, PendingSpecScaffolder.cs:480). Feature, S-M. Route Translation to scaffoldCommand (http:false) + WhenPublished pending spec. Optional for 7.2.
3. Two layouts (chapter Stubs.cs vs Features/<Chapter>/): DESIGN Q for Jeremy. Option: write next to where chapter types live, Features/ fallback; or skill writes one file per slice.
4. Spec project versions: xunit.v3/Test.Sdk/runner literals (SpecProjectWriter.cs:87-89,133-145); Bobcat default now 1.4.0 on main. S: emit XunitV3Version/AlbaVersion props.
5. TestSupport DisableAllExternalWolverineTransports unconditional (EmlangSpecWriter.cs:610). Default is fine; add comment/notice when host has external transports. S, post-7.2.
6. Live view spec ThenReadModel vs ThenSingleReadModel (EmlangSpecWriter.cs:1912-1952). S: emit ThenSingleReadModel for stream-keyed single-stream views (works any lifecycle). Optional / skill note.
7. `--` in XML comments: already fixed in 7.1.1 (#6461/#6462); author's own comment. Nothing.

## ai-skills (origin/main 423c0b7; related open: #580 items 1-2, #583 item 1)
Ranked edits:
1. code-from-specs/references/automation-slice.md + wolverine-scaffold.md:39 -> lead with trigger->command->command handler ([WriteModel] on command), fan-out case, warn 7.1.1 scaffold (wolverine#6602).
2. bobcat-authoring "Specs on a real broker" + new code-from-specs/references/translation-slice.md: WhenPublished locally; one WhenTracked round trip per topic (ReceiveRawJson new envelope); IncludeExternalTransports=false for outbound-only (needs #6518 -> 7.2); drop DisableAllExternalWolverineTransports for broker apps.
3. new-project skill daemon DECISION: Solo for single node/specs, managed distribution for cluster; Bobcat reset vs managed distribution needs Solo until Wolverine fixes WolverineProjectionCoordinator.PauseAsync (=StopAllAsync, doesn't hold assignment) -> NEW WOLVERINE BUG (unfiled; inferred, not reproduced). Fold with #580.
4. specs-from-model:150 + state-view-slice.md: live aggregation -> ThenAggregate/ThenSingleReadModel, never ThenReadModel.
5. code-from-specs:95: [Entity] required by default; Required=false + T?; `?` alone does nothing (unlike [WriteModel] which infers from nullability) -> optional Wolverine feature: [Entity] nullability inference.
6. from-conversation pass 5 + declaring-the-model.md + stream-identity: two swimlanes on one id share a stream or need distinct ids.
7. new-project: ConnectionStrings:postgres + NpgsqlConnectionStringBuilder; WolverineFx.Bobcat.EventModel for spec-first; from-conversation move package add to setup (claim "definitions need it" not borne out: only scaffold/write-specs need it). SAMPLE-STANDARD Bobcat pin 1.3.7 stale.
8. from-conversation pass 2: expect External/MessageHandler SourceDisagreement until JasperFx fix.
9. optional XML `--` line.

## Sample code review (PR #62 @ ccccdce)
Must: (1) gate red until 7.2 (bump, drop README para/FRICTION row); (2) no ConcurrencyException retry (Product stream from 2 Kafka listeners; ArchiveItem vs Add/Remove on Cart -> DLQ, stale price reaches order).
Should: (3) PublishCart not idempotent (duplicate order on redelivery; add Cart.Published guard); (4) CartPublicationFailed doc wrong/unreachable; (5) [WriteModel] Product? no snapshot -> full replay per Kafka msg, Product.Inventory/Price unused; (6) async ValidateAsync w/ IQuerySession in SubmitCart -> LoadAsync + sync Validate; (7) AutoOffsetReset.Earliest on price_changes replays old price changes; (8) vacuous spec an_item_that_goes_out_of_stock_stays_in_the_cart; (9) FRICTION.md shipped in sample -> file issues, move to PR body; (10) client-set price unchecked.
Nits 11-18: split PublishCart class; [FromQuerySpecification]; "none of the book's text" vs 3 short quotes; Test.Sdk 17.14.1 vs 18.0.1; stale scaffold banners; Required=true default; AutoProvision comment; spec for archiving in submitted cart.
Verdict: mergeable after 7.2 bump + retry policy; 3-6 same pass.

## Event model derivation
- BUG wolverine#6603 (7.2): CLI unstarted host ignores .ExternalSystem()/ReceiveRawJson (delayed endpoint config) -> no Translation/External, no outbound edge. 
- BUG wolverine#6604 (7.2): ApplyExternalSystems claims TriggerLabel (GH-4181 rule) -> new hotspot.
  Fix agent running, branch gh-6603-6604-event-model-external-systems.
- Design (recommend NO): External vs MessageHandler compatible like Human? Not needed once derivation works.
- Design: automation trigger handler = stray slice (PriceChanged/CartSubmitted). Rec option 1: declared Automation.On<T>().Command<C>() claims the derived T slice publishing C -> fold as AdditionalEntryPoint (Wolverine EventModelSliceAlignment, S-M). Opt 2 attribute escape hatch. Opt 3 inference rejected (#4829/#6553). Not a blocker but more visible after #6602.
- Later: webhook (declared External, derived Http) always disagrees -> HTTP-side .ExternalSystem marker.

## Bobcat / tracking
- #6517 fixed by #6518 in 7.2 -> sample's red spec green on 7.2.
- BUG wolverine#6605 (7.2 BLOCK): Bobcat reset never pauses WolverineProjectionCoordinator (registered only as Marten's IProjectionCoordinator, not JasperFx's) + scaffold's MartenDaemonModeIsSolo() shadows it. Companion marten#6319. 
- BUG wolverine#6606 (7.2): act attribution ReferenceEquals -> broker round trip loses ThenEvents.
  Fix agent running for both, branch gh-6605-6606-bobcat-reset-and-act-attribution.
- BUG jasperfx#1425: OCE logged at Error during pause (queued).
- DESIGN: IncludeExternalTransports outbound-only timeout. Rec keep default true; complete a send at once when destination has ExternalSystemName or no tracked listener for the URI (S-M, Tracking). Or just document for 7.2.
- Optional: raw mapper keep Wolverine id/correlation-id headers.
