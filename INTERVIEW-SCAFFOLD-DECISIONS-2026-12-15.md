# Scaffold interview: decisions (Jeremy, 12/15)

## Round 1
1. **Automation trigger handler:** return `IEnumerable<TCommand>` from a class named after the event, e.g. `PriceChangedHandler.Handle(PriceChanged e, <view> todo) => IEnumerable<ArchiveItem>`. This changes PR #6615. The typed return also lets #6608 claim the handler strictly; see question 21.
2. **Placeholders:** throw everywhere. `Apply`/`Create` bodies throw `NotImplementedException` too, so pending specs fail loudly.
3. **Status codes, across Wolverine (not just the scaffold):**
   - 409 by default for a `ConcurrencyException` of any type;
   - 400 for everything else, including business-rule refusals;
   - 422 only for serialization read failures.
   - Clarification pending: 7.2's #6565 answers a malformed JSON body with 400.
4. **Stream starts:** never inferred. Require `.StartsStream()`. When no slice of an aggregate declares it, print a loud notice naming the likely slice (the one emitting the creation event). The from-conversation skill always asks which slice starts each stream.

## Round 2
5. **A JSON body that can't be read answers 422, in 7.2.** This changes #6565 before it ships: a malformed, empty or wrong-typed body answers 422 ProblemDetails, and OpenAPI lists 422. Query, header and route values that fail to parse stay 400.
6. **Reads key declared in the model.** `Reads<Inventories>(x => x.ProductId)` (or similar); the scaffold then emits `[Entity(nameof(AddItem.ProductId))] Inventories?`.
7. **`[Entity]` infers Required from nullability, in 7.2.** A nullable parameter is not required; an explicit `Required = true/false` still wins. Call it out in the release notes.
8. **Projection lifecycle declarable in the model.** With nothing declared, the scaffold advises Inline when a declared automation `Reads<>` the view, and Async otherwise.

## Round 3
9. **Query endpoints:** a single-stream view gets `[ReadModel]`; a multi-stream or document view keeps `[Entity]`. The class is named after the view (`CartItemsEndpoint`).
10. **Refusal specs:** a refusal's pending spec arranges its Given from the model's example. With no example, it gets an explicit TODO Given and stays Pending.
11. **Spec shape:**
    - one spec per outcome (success and failure separate);
    - a GET spec uses the scenario's stream id instead of `default`;
    - no `ThenNoEvents()` on reads.
12. **Naming and banners:**
    - spec classes are `{slice}_specs` in snake_case, and spec methods describe behaviour;
    - no "Scaffolded by" banners in any generated file.

## Round 4
13. **TestSupport:** keep `DisableAllExternalWolverineTransports()`. When the host has external transports, add a comment explaining when to remove it (#6610 item 4).
14. **Solution file:** the scaffold adds the spec project to the `.slnx` in 7.2. Translation listener wiring stays a notice; it is not generated.
15. **Daemon mode:** `UseWolverineManagedEventSubscriptionDistribution = true` stays the default for the real application, but the Bobcat/AlbaHost test host overrides to **Solo** for faster testing.
    - This conflicts with #6617, whose validator refuses `MartenDaemonModeIsSolo()` under managed distribution and whose scaffold drops the Solo call.
    - #6617 must instead provide a supported test-time override from managed distribution to Solo, and the scaffold's TestSupport must use it. Details still to clarify.
16. **No blanket `ConcurrencyException` policy.** The skill must *interview the user*:
    - If the command carries the expected Version, a retry can never succeed: don't retry, answer 409.
    - Otherwise, suggest a retry/cooldown policy.
17. **New-project skill:** connection string `postgres` with `NpgsqlConnectionStringBuilder`; add `WolverineFx.Bobcat.EventModel` up front for spec-first projects.
18. **Idempotent automations:** skill guidance only, and it should suggest Wolverine's de-duplication support (message identity / inbox de-dupe, logical deduplication) as well as an aggregate guard.

## Round 5
19. **Test-time Solo is Wolverine's own Solo mode.**
    - Tests put Wolverine into its Solo durability mode (`RunWolverineInSoloMode()`). Managed projection distribution runs fine on the single node, and it starts faster.
    - Under managed distribution the scaffold's TestSupport emits `services.RunWolverineInSoloMode()` instead of `MartenDaemonModeIsSolo()`.
    - #6617's refusal of `MartenDaemonModeIsSolo()` under managed distribution stays; its message should point at `RunWolverineInSoloMode()`.
    - The new-project skill's test fixture already uses `RunWolverineInSoloMode()`.
20. **#6614 claim rule:** lenient, as built. Untyped `OutgoingMessages`/`IMessageBus` trigger handlers are claimed too.
21. **#6616:** accept both refinements, (a) listened-to destinations wait and (b) broker-routed destinations wait unless `.ExternalSystem`.
22. **#6617 pause holds agents:** ship in 7.2. The release notes call out the `CatchUpMode.AndDoNothing` change under behaviour changes.

## Round 6
23. **Comment density:**
    - one short TODO per decision point (each guard, the body, a missing read);
    - the expected return shape goes in the `NotImplementedException` message, not in comments;
    - drop explanations the console notices already give;
    - drop redundant usings.
24. **#6613's three gaps each get an issue:**
    - `.Named()` is still delayed;
    - sticky handler bindings on an unstarted host;
    - SQS `ReceiveRawJsonMessage` never sets `MessageType`.
25. **Golden scaffold fixture in Wolverine.** A ShoppingCart-sized declared model covering every pattern, a Kafka translation and an automation reading an inline view. CI scaffolds it, compiles the app and the spec project, runs codegen, starts the host, and snapshots the generated files.

## Later decisions (PR #6625)
26. **409 is documented in OpenAPI on every endpoint that can write to a store**, not only on #6549's filter set. Read-only GET/QUERY endpoints without a transaction don't list it. With the 409 switched off, nothing is listed.
27. **A JSON `null` sent for a required body answers 422**, like every other JSON body that can't be read.
28. **An explicitly set `OnMissing` or `MissingMessage` on `[Entity]` implies required.** An explicit `Required = false` still wins.
29. **Refusal spec Givens (#6632):** the Given comes from the slice's model specification whose body refuses with that reason. Skeletons are written even when every specification has a body. Kept as built.
30. **A conventional-routing listener binds to its message's slice** (new issue, 7.2, fix today).

## Review of the rehearsal code (Jeremy's `// JDM` comments)
31. **Infer `[EmptyResponse]`** when the first return value is `EventsToAppend`, `Events`, `OutgoingMessages`, an `ISideEffect` or a storage action, in 7.2 (#6647).
32. **Append without loading the aggregate:** a store-agnostic `StreamAppend` side effect. A comment explains that you opt into optimistic concurrency with `[WriteModel]`; with no write model, the normal exception workflow is enough (#6648).
33. **Scaffold:**
    - `IEnumerable<string>` Validate, plus unit tests;
    - non-nullable single-event returns, `events +=`, `_` for unused event parameters, `TCommand?` for non-fan-out automations;
    - `StreamAggregate<T>` for view queries (Marten, Polecat and Fisher);
    - an immutable vs mutable documents option, which the skills ask the user about.

    All in 7.2 (#6649, ai-skills#591).
34. **Wolverine 7.2 keeps holding** for these.

## Rehearsal follow-ups (Jeremy, 12/15 late)
35. **F5 start-or-append is declared in the model** (JasperFx 3.28). The scaffold emits `[WriteModel] T?` with a "null means new stream" branch for commands, and `StreamAppend` for translations that don't read the aggregate.
36. **CritterWatch #1756** (an eject reports success through `get_command_outcome`) ships in **2.0.1**.
37. **Fixed before 7.2 ships:**
    - the spec-failure diagnostics in JasperFx (`ApplyEventException`) and Bobcat/Wolverine.Bobcat;
    - Alba's NU1903 vulnerability (F17);
    - the JasperFx completeness check (F16);
    - the critterstack lock waiter (F6).

## 12/16 (round 2 follow-ups)
38. **AppendEvents<T> under UseMandatoryStreamTypeDeclaration:** the stores fix it (option a). Only Marten needed a change (marten#6326 → 10.3.1); Polecat and Fisher have no guard and are pinned by tests. The scaffold shape stays (wolverine#6668).
39. **ai-skills release held** until Wolverine 7.2 can ship.
40. **Delivery guarantees and ordering in the logical model (wolverine#6682, jasperfx#1438):**
    - declared per message type (`model.Message<T>().Delivery(...)`);
    - four values: FireAndForget, AtMostOnce, AtLeastOnce, EffectivelyOnce;
    - ordering: Unordered, Sequential, OrderedBy(key);
    - **both ship in 7.2**;
    - Wolverine checks the declaration against the endpoint configuration and raises hotspots.
41. **Durable outbox is NOT a template default.**
    - New-project templates keep Wolverine's defaults. The skill asks whether any outbound message must commit with the data, then adds `UseDurableOutbox()` only on those routes.
    - The per-message answer lives in the Event Model's delivery declarations (#6682). There is no blanket policy, for the same reason there is no blanket ConcurrencyException retry.
42. **Delivery and ordering are inferred from the as-built app, and event-model-vue shows them** (jasperfx#1438, wolverine#6682):
    - Wolverine reports what it observes. JasperFx infers the guarantee and ordering; when the two ends disagree it takes the weakest link and adds a note.
    - event-model-vue shows badges at all times, with quiet defaults: solid when declared, outlined when inferred, amber for a disagreement. Unordered and local messages get no badge.
    - Ships in JasperFx 3.29.0 together with event-model-vue 0.25.0.

## ShoppingCart round 2 code review (Jeremy, 12/16)
43. **App review:** do 1–4 and 8 (#6684, ai-skills#601):
    - an automation command's refusal is a no-op;
    - an aggregate gets a name-only stub when nothing decides against it;
    - view queries take `IQuerySession`, with no snapshot lifecycle needed for a live-aggregated view;
    - no `CreateDatabasesForTenants` in the template;
    - `Validate` takes only what it uses.

    **Keep `CartPublished`.**
44. **Spec review:**
    - (1) A spec drives the sending-failure path with `FailSendsTo`. Skill and scaffold suggest one when an endpoint has a `ConfigureSending` rule.
    - (3) Raw-JSON contract tests for translations (`ReceiveRawJson`), with the sample payload literal.
    - (5) Keep both the HTTP refusal specs and the `Validate` unit tests.
    - (6) One shared Given vocabulary per aggregate (e.g. `CartEvents`), not helpers repeated in every spec class.
45. **EffectivelyOnce requires explicit de-duplication** (`[Deduplicated]` or an idempotency guard). A durable outbox plus inbox on its own infers AtLeastOnce (#6682, PR #6696).
46. **A listener that acks after handling is at-least-once on the listening side.** An Inline or NativeAck listener on a broker that redelivers counts as at-least-once. Durable (inbox) does too. A buffered listener (ack on receipt) is lossy: FireAndForget, or AtMostOnce when nothing retries. On the sending side the outbox is still needed for "commits with the events". The fix goes into JasperFx 3.29.1 and Wolverine's mapping.
47. **A guarantee is a FLOOR.** A stronger configuration satisfies a weaker declaration, so it raises no hotspot. The exception is AtMostOnce: any redelivery breaks "never twice", so that one stays a disagreement. The inferred value still shows in describe-event-model.
48. **No `[Idempotent]` marker.** EffectivelyOnce is met only by Wolverine's own de-duplication (`[Deduplicated]`). With a hand-written guard, declare AtLeastOnce.
49. **EffectivelyOnce de-duplication** can be `[Deduplicated]` or `opts.Policies.RequireDeduplicationId(...)` (the same requirement, applied by policy).
50. **PR #6679 (community):** merged into main as is, with a thank-you review. We add the idempotency docs and the `ReleaseAsync` XML doc ourselves on the 7.2 batch, and backport to 6.0 (no 6.x release).
51. **A DCB boundary narrowed by event type** goes into the Event Model in **JasperFx 3.30** (jasperfx#1445), separately from 7.2.
52. **JSON casing of Stream* GETs vs Wolverine responses:** documentation plus skill advice, with no behaviour change (wolverine#6716).
53. **wolverine#5669 (parent/child sagas) is in Wolverine 7.2, and 7.2 waits for it.**
    - The saga's links are one nested `SagaLinks` member on `Saga`.
    - The child type is inferred from the parent's `ChildSagaCompleted<TChild>` / `ChildSagaFailed<TChild>` handlers. No `[ChildSaga]` attribute.
54. **One 7.2 batch.** `wolverine-7.2-batch` (#6704, #6701) is folded into `wolverine-7.2-rehearsal-fixes` (#6723), and #6704 is closed.
55. **Child sagas (#5669, PR #6730):**
    - Merged into the 7.2 batch.
    - Event-sourced parent/child sagas are deferred to 7.3; they fail at startup with an error.
    - Auto-cancel on parent completion stays.
    - AOT, F# and `describe` are accepted as built.
    - The CritterWatch UI is a follow-up after 7.2.

56. **#6731 event-sourced child report state (Jeremy 12/16): option 1.** An event-sourced child's ChildSagaCompleted/Failed<TChild>.Child is a copy of the loaded state evolved with the store's live aggregator over the handler's new events, sent in the same unit of work. Caveat: timestamps on unsaved events are default, so e.g. CompletedAt on the reported copy is default/now. Rejected: (2) state as loaded, (3) report after commit via FetchLatest (loses atomicity).

57. **#6728 stays in 7.2 (Jeremy 12/16)**, so jasperfx#1445 (JasperFx 3.30) comes into the 7.2 train. Derived DCB boundary event types come FROM THE BOUNDARY AGGREGATE: the event types the handler's [DcbModel]/[BoundaryModel] aggregate folds (Apply/Create/Evolve parameter types); tags still from the command's members; Evolve(object)/batch fold = unknown (no hotspot). Rejected: attribute on Load, capture at startup, runtime observation.
58. **Community PR #6721 (AbhijitK20, #6716 docs) closed with thanks (Jeremy 12/16)**: #6735 already covered it.
