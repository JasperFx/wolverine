# Interview: generated and scaffolded code (ShoppingCart / PR #62 lessons), 12/15

Source material: `scratchpad/gallery/GALLERY.md`, which shows what `scaffold --pending-specs` writes today on 7.1.1 for the ShoppingCart model, with the notices it prints and the issue mapping. The stripped app is in `gallery/model-only` and its git history shows the diff.

Already decided today, so not re-asked:
- stray automation slice (#6608);
- outbound-only tracking (#6609);
- the four scaffold extras (#6610);
- the layout follows the chapter's types (#6611).

The filed bugs #6602–#6606 and #6612 are in progress; their fixes stay open to change after this interview.

## A. Handler skeletons

1. **Automation shape (#6602, in progress).** The plan is a trigger handler that returns the command, plus the command's handler with `[WriteModel]`.
   - Trigger handler signature: return `TCommand` directly, return `OutgoingMessages`, or return `IEnumerable<TCommand>` for fan-out (ArchiveItem: one per cart holding the product)?
   - The trigger's `Reads<CartsWithProducts>()`: a `Load`/`LoadAsync` TODO, `[ReadModel]`, or a query-plan / `[FromQuerySpecification]` stub?
   - Should both handlers go in one class or two? (House rule: one handler class per middleware use.)
2. **Placeholder bodies.** Handlers `throw new NotImplementedException("TODO")` while `Apply` methods are empty `// TODO` bodies, so views silently stay at their defaults.
   - Should they be consistent, and which way? Throwing makes the pending specs fail loudly, which is good. Empty bodies compile and run but silently return defaults.
3. **Refusal guards.** Today each declared refusal becomes `var x = false; // TODO`, with `Status = 400` hard-coded.
   - Is 400 right, or is 409/422 better for business-rule refusals? Should the status be declarable in the model?
   - Should a slice with no `Refuses` still get an empty `Validate`, or none?
4. **Comment density and banners.** Comments run at about one line per line of code, and every file opens with the two-line "Scaffolded by … It is yours now" banner. There are also redundant `using System;` and `using Wolverine;` lines.
   - Which comments are worth keeping? What's the ideal size for a skeleton?
5. **Aggregate construction.** The scaffold writes `Apply(CartCreated)`, where the sample uses `static Create(CartCreated)`. It also writes `Apply` methods for events no decision reads (CartPublished, CartPublicationFailed).
   - Which should be the default: `Create` for the stream-starting event, and Apply only for events whose fields the aggregate's decisions read?
6. **Stream-starting slices.** AddItem emits `CartCreated` but takes a non-nullable `Cart`, so the first item gets a 404. The model never declares `.StartsStream()`, and the "make it `Cart?`" hint is printed on the *other* slices.
   - Should the scaffold infer a start from the model? For example, a slice that emits the event the aggregate is created from, or the first event in the aggregate's lifecycle.
   - Or should it only follow `.StartsStream()` and refuse or warn loudly when no slice starts the stream?
   - Should the from-conversation skill always ask "which slice starts this stream?"
7. **Reads with a key under another name.** AddItem `Reads<Inventories>()` keyed by `ProductId`. The scaffold only matches an `InventoriesId` member, so it drops the read to a TODO, and it gives the automation's reason in the warning.
   - Should it emit `[Entity(nameof(AddItem.ProductId))] Inventories?` when there is exactly one id-like member of the right type? Or a `Load` method? Should the model be able to declare the key (`Reads<Inventories>(by: x => x.ProductId)`)?
8. **`[Entity]` required by default.** `[WriteModel]` infers "required" from nullability; `[Entity]` doesn't, so `T?` alone still answers 404.
   - Should `[Entity]` infer from nullability like `[WriteModel]` (a behaviour change; 7.2 or 8.0)? Or should only the skills explain it?

## B. Views and queries

9. **Projection lifecycle advice.** Every view gets `Snapshot<T>(SnapshotLifecycle.Async)`. CartItems is a live aggregation in the sample. SubmittedCartData must be inline, because the PublishCart automation reads it in the same transaction, so following the advice introduces a race.
   - Should the model declare a view's lifecycle (Live/Inline/Async)? Or should the scaffold infer Inline when an automation in the model `Reads<>` the view?
10. **Query endpoints.** These use `[Entity("cartId")] CartItems`, which loads a stored document and fails for a live view; the sample wrote `[ReadModel]` by hand. Class names come from the route (`GETApiCartsCartIdEndpoint`).
    - Should the default be `[ReadModel]` for single-stream views, which works for any lifecycle? What naming should query endpoints get (after the view: `CartItemsEndpoint`)?

## C. Pending specs

11. **Refusal specs** have no Given and use the same act as the happy path. They can't express the rule yet.
    - Should the scaffold arrange a Given from the refusal's declared example values (when the model has examples)? Or leave an explicit TODO Given and mark the spec `Pending`, as today?
12. **Mixed outcomes.** The PublishCart pending spec expects both `CartPublished` and `CartPublicationFailed`; the success and failure events are merged into one spec.
    - Should it be one spec per outcome, with the failure event paired to its refusal or condition?
13. **GET specs** pass `default /* TODO */` as the route value (giving CS8625 warnings) and assert `ThenNoEvents()` on a read.
    - Should they take the scenario's stream id, and drop `ThenNoEvents` from reads?
14. **Spec naming.** Class names mix styles (`inventories_slice` vs `add_item_feature`), and the files keep "pending skeletons" comments and banners after they go green.
    - What convention should spec class and method names follow? Should the banner go once a spec stops being Pending?

## D. Spec project and wiring

15. **`TestSupport`** always calls `DisableAllExternalWolverineTransports()` and `MartenDaemonModeIsSolo()` (#6605, #6610 item 4).
    - Default for a broker-backed app: stub the brokers with a comment explaining when to remove it, which is today's plan, or test against the real broker when docker-compose provides one?
16. **Solution file.** The spec project isn't added to `.slnx`; the scaffold only warns.
    - Should it add it?
17. **New-project skill defaults:**
    - managed distribution vs Solo for a single node and for specs (#6605 makes managed work with Bobcat);
    - connection-string name `postgres` vs `Marten`;
    - adding `WolverineFx.Bobcat.EventModel` up front;
    - a `ConcurrencyException` retry policy by default (the sample review flagged its absence as a must-fix).

## E. Process

18. **Idempotency.** PublishCart re-sends the order on redelivery.
    - Should the automation skeleton or the skill say anything about idempotent automations (a "published" guard on the aggregate)?
19. **Translations' Program.cs wiring.** #6610 item 1 writes the handler.
    - Should the scaffold also write the listener (`ListenToKafkaTopic(...).ReceiveRawJson<T>().ExternalSystem(...)`) when the model declares the inbound system? Or leave that to notices and skills?
20. **Gating.** Should the CritterStackSamples sample standard require running the scaffold on a stripped copy (this gallery exercise) as a regression check for new samples? Or should that be a Wolverine test fixture (a golden scaffold of a ShoppingCart-sized model)?

## F. From the fix PRs (raised while the interview was being prepared)

21. **#6614 (automation claims its trigger handler).** The trigger handler is claimed even when it publishes nothing the code can read: it returns `OutgoingMessages` or uses `IMessageBus`, which is the sample's shape. The decision said "publishes C".
    - Keep this lenient rule, or require `[Sends(typeof(C))]` / a typed return to claim it?
    - It also points specs that act with `WhenReceived(new PriceChanged(...))` at the automation, so they still link. Is that OK?
    - In PublishCart, both handlers are on one class, so the entry point reads `PublishCartHandler.Handle` twice. Should we file a JasperFx trigger-handler role to tell them apart?
22. **#6613 (`.ExternalSystem()` on an unstarted host).** It leaves three gaps:
    - `.Named(...)` is still applied late.
    - A slice bound to a listener only through sticky handlers still doesn't show its external system.
    - SQS's `ReceiveRawJsonMessage` never sets the endpoint's message type.

    Which of these are worth issues?
23. **#6615 (#6602 automation split), as built.** For ArchiveItem it writes:
    ```csharp
    public static class ArchiveItemAutomationHandler
        public static OutgoingMessages Handle(PriceChanged priceChanged)      // Reads<CartsWithProducts> = Load TODO
    public static class ArchiveItemHandler
        public static ItemArchived? Handle(ArchiveItem command, [WriteModel] Cart cart)
    ```
    Both are written to `Features/ArchiveItem.cs`, or the command's handler is appended to the command's own file when that file exists.
    - Names: is `{Automation}AutomationHandler` / `{Command}Handler` right, or should the trigger handler be named after its event (`PriceChangedHandler`, as the sample does)?
    - Should the trigger handler return `OutgoingMessages`, `IEnumerable<ArchiveItem>`, or `ArchiveItem`?
    - The pending spec is `WhenReceived(PriceChanged)`, then `ThenCaused<ItemArchived>()` and `ThenMessageSent<ArchiveItem>()`. Is that right?
    - `Refuses(...)` alone doesn't split the automation (per GH-6006's test). Is that OK?
    - The docs rows are marked `<!-- Jeremy to review -->`.
24. **#6616 (#6609 outbound-only tracking), as built.**
    - A send completes when sent if its endpoint has `.ExternalSystem(...)`, or if no tracked host could receive it.
    - **Refinement:** a destination a tracked host *listens to* still waits, even when the endpoint is named `.ExternalSystem(...)`. A listener's `.ExternalSystem` sets the name on the same endpoint, so without this a test playing the outside system by publishing to an inbound topic would complete too early. Is that OK?
    - Brokers with routing the session can't see still wait when the app listens on the same broker, unless the destination is declared `.ExternalSystem(...)`. That covers RabbitMQ exchanges, ASB topics, Pulsar, NATS, MQTT, Pub/Sub, Redis and SignalR. Queues and Kafka topics need no declaration. Is that conservative default right?
    - There is a new extension point: `protected internal virtual bool couldBeReceivedAt(Endpoint listener, Envelope envelope)` on `Endpoint`, with Kafka and SNS overrides.
25. **#6617 (#6605 + #6606), as built.**
    - Pausing a projection coordinator under managed distribution now *holds* each agent: its shard stops, its assignment is kept, and its status reads `Paused`. Resume restarts exactly the held agents. This was needed because the GH-3519 wedge recovery used to restart shards in the middle of a pause.
    - **Behaviour change:** after `CatchUpMode.AndDoNothing`, shards now really stay paused until `ResumeAsync`. Before, the wedge recovery silently restarted them within one check period. OK for 7.2?
    - With managed distribution, the scaffold's `TestSupport` writes a comment and no daemon call. The startup validator refuses `MartenDaemonModeIsSolo()` when it would hide Wolverine's coordinator.
    - **Not covered:** ancillary stores under managed distribution (they only register `IProjectionCoordinator<T>`). File a follow-up?
