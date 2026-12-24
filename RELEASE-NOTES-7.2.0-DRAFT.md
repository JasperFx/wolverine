Wolverine 7.2.0 adds HTTP error policies and the `OnCommitFailed` convention, so an HTTP endpoint no longer needs an `async` signature just to compensate for a lost concurrency race. The release also covers:
- **parent and child sagas**: a saga can start child sagas and hear how each one ended;
- a large round of concurrency hardening;
- per-tenant saga diagnostics;
- the Critter Stack releases from 12/14 to 12/16 (JasperFx 3.30, Weasel 10.2, Marten 10.3, Polecat 6.2, Fisher 2.1, Bobcat 1.5, Alba 9.0.1);
- three rounds of spec-driven development fixes, from building the ShoppingCart sample with the AI skills, rebuilding it from scratch, and building a DCB-based HotelManagement sample from scratch: the scaffold, the Event Model, tracked sessions and Bobcat;
- delivery guarantees and ordering in the Event Model, checked against how the application actually sends and listens;
- `Storage.AppendEvents<T>()`, a store-agnostic way to append to an aggregate's stream without loading it;
- `JasperFx.DynamicLinq` becoming opt-in, which keeps it out of Native AOT apps.

**Please read the behaviour changes below before upgrading.** Several of them change HTTP responses and OpenAPI documents.

## Headline features

- **Parent and child sagas** (#5669). One saga can start others and wait for their results, like Temporal's child workflows or Durable Functions' sub-orchestrations:
  - `StartChild<TChild>(message)` sends a child saga's starting message and records the child among the parent's running children;
  - when the child calls `MarkCompleted()` or `MarkFailed(reason)`, Wolverine sends the parent `ChildSagaCompleted<TChild>` or `ChildSagaFailed<TChild>`, carrying the child's final state;
  - `HasRunningChildren()` tells the parent whether it is still waiting;
  - `CancelChildren(reason)` sends `CancelChildSaga<TChild>` to every running child, and a parent that completes cancels its running children anyway.

  The links live in the saga's own state (`SagaLinks`), so no messages need a parent id and no schema changes are needed. They work on every document saga store. EF Core sagas map the links with `MapSagaLinks()`. **Event-sourced sagas** (#6731) record the links in their own stream as `wolverine_saga_child_started`, `wolverine_saga_child_finished` and `wolverine_saga_parent_linked` events, so the history and point-in-time reads show them. This works on Marten, Polecat and Fisher, and event-sourced and document sagas can be parents and children of each other. A new docs sample, adapted from Temporal's order management reference app, shows an `Order` that starts a `Shipment` child saga per fulfillment. `describe` and saga descriptors name each saga's parent and child types. See the new "Parent and Child Sagas" docs page.
- **Delivery guarantees and ordering in the Event Model** (#6682, #6700, #6712, #6715; JasperFx 3.29). Declare each message type's guarantee (`FireAndForget`, `AtMostOnce`, `AtLeastOnce`, `EffectivelyOnce`) and ordering (`Unordered`, `Sequential`, `OrderedBy`) with `model.Message<T>()`.
  - Wolverine reports how each message is actually sent and received: durable outbox, inbox, a listener that acknowledges after handling (Kafka offsets, interop database queues), deduplication, and publish-only routes.
  - `describe-event-model` and `scaffold` flag a declaration the configuration doesn't meet.
  - Nothing is turned on automatically. The durable outbox and inbox remain decisions you make per endpoint.
- **DCB boundaries say which events they read** (#6728; JasperFx 3.30, jasperfx#1445).
  - Declare the events a boundary reads with `.Decides<T>().ByTag<TTag>(...).Of<E1, E2>()`.
  - `describe-event-model` shows which events the code folds, read from the `[DcbModel]`/`[BoundaryModel]` aggregate's `Apply`/`Create`/`Evolve`/`ShouldDelete` methods, for example `RoomAvailability (model) folds [RoomAdded, RoomBooked] by roomNumber`.
  - A declaration that doesn't match the code raises a `BoundaryDisagreement` hotspot. It also appears in `--hotspots-only` and in the JSON export.
  - `scaffold` turns a declared `.Of<...>()` into `AndEventsOfType<...>()` and writes `Apply` methods for exactly those events.

- **HTTP error policies** (#6575). HTTP endpoints share the message handlers' `OnException` grammar, with HTTP-level and per-endpoint overrides in `MapWolverineEndpoints` and on the endpoint:
  - `Retry` and cooldowns;
  - `Discard`, which lets the exception propagate;
  - `DeferToMessage()`, which answers `202 Accepted` with a `Location` and lets a durable handler finish the work;
  - `[MaximumAttempts]`;
  - a retry budget bounded by the request's cancellation token.

  Each attempt gets a fresh DI scope. Nothing a failed attempt sent through the outbox goes out. Responses the rules can produce are described in OpenAPI.
- **`OnCommitFailed`** (#6551). A handler, an HTTP endpoint or a middleware type can declare `OnCommitFailed`. It runs when the transaction's commit fails, for example a lost DCB or stream concurrency race on Marten, Polecat, Fisher or EF Core.
  - It receives the exception and anything the chain created before the commit, such as a `Before` method's return value.
  - It can answer with an `IResult` or `ProblemDetails`, or cascade messages.
  - Nothing the failed transaction sent goes out.
  - With error policies, it runs once, after the final attempt.
  - Its responses appear in OpenAPI.
  - Used as global middleware, it turns every lost race into the same response.
- **HTTP `QUERY` endpoints in OpenAPI on .NET 11** (#6576, PR #6577 by @uniquelau). They appear in documents from Microsoft.AspNetCore.OpenApi and Swashbuckle 11:
  - as `query` in OpenAPI 3.2;
  - as `x-oai-additionalOperations.QUERY` in 3.1 and 3.0.

  When NSwag is registered, they stay out of ApiExplorer so NSwag 14's 3.0 document stays valid, and Wolverine logs which routes it left out.
- **Saga diagnostics per tenant** (#6533, #6534, #6535, #6539, #6540, #6513, #6514, #6579):
  - retention sweeps, idle queries and counts run per tenant;
  - document stores take a tenant on saga queries;
  - an ancillary store's tenant databases, and conjoined tenants on a single-file Fisher store, are covered.
- **HTTP additions** (#6574, #6581, #6582, #6548):
  - `[ReadDcbModel]`;
  - Polecat and Fisher streaming results;
  - `Authorize` as a middleware convention, functionally identical to `Before` and `Validate`;
  - SSE keep-alive.

- **Spec-driven development fixes from the ShoppingCart sample** (CritterStackSamples#61, by @attrectomma):
  - **Automations:** `scaffold --pending-specs` writes an event-triggered automation that declares a command as two handlers (#6602). The trigger handler is named after the event and returns the commands, as in `PriceChangedHandler.Handle(PriceChanged) => IEnumerable<ArchiveItem>`. The command's own handler takes `[WriteModel]`. A declared automation's slice claims its trigger handler, so no stray slice is left over (#6608).
  - **External systems:** `describe-event-model`, `write-specs` and `scaffold` see a listener's or subscriber's `.ExternalSystem(...)`, `.Named(...)`, `ReceiveRawJson` and sticky handlers without starting the host (#6603, #6604, #6622, #6623, #6624).
  - **Scaffold output** (#6621, #6610, #6611, #6612), reworked after a review of the generated code:
    - Every placeholder, including `Apply` and `Create` methods, throws `NotImplementedException` with the expected shape in its message.
    - Stream starts are never inferred. A `stream-start-undeclared` warning names the slice that probably starts the stream, so you can declare `.StartsStream()` on it.
    - Query endpoints are named after their view (`CartItemsEndpoint`). A single-stream view is read with `[ReadModel]`, and a multi-stream view or document with `[Entity]`.
    - A keyed read declared with JasperFx 3.27's `Reads<TView, TMessage>(x => x.Key)` becomes `[Entity(nameof(Cmd.Key))] TView?`.
    - Projection advice follows the declared view lifecycle. With none declared, a view an automation reads is Inline and every other view is Async.
    - A refusal's spec takes its Given from the model's example for that refusal. The other pending specs change too:
      - Each outcome gets its own spec.
      - GET specs read with the scenario's stream id.
      - Single-stream views are checked with `ThenSingleReadModel`.
    - Translations get a message-handler skeleton and a `WhenPublished` pending spec.
    - Spec classes are named `{slice}_specs`. No "Scaffolded by" banners, one TODO per decision point and no redundant usings.
    - New slice files go next to the chapter's existing types, with `Features/` only as a fallback.
    - The spec project gets version properties (`XunitV3Version`, `AlbaVersion`, ...) and is added to the solution file.
    - `TestSupport.cs` notes the app's external transports.
    - `scaffold --json` and `write-specs --json` write only JSON to stdout.
    - A golden ShoppingCart-sized scaffold fixture in CI compiles the generated app and specs and boots the host.
  - **Conventional-routing listeners** exist without starting the host and bind to their message's slice (#6630, #6637), and `ListenWithStrictOrdering(name)` is named immediately (#6629).
  - **Tracked sessions:** a send to an `.ExternalSystem(...)` destination, or to one no tracked host listens to, completes when sent, even while external transports are tracked (#6609).
  - **Bobcat:**
    - a spec's act owns its commits after a round trip through a serializing transport (#6606);
    - `ResetAsync` works under managed event-subscription distribution (#6605);
    - the recommended test host is `services.RunWolverineInSoloMode()`.

- **Append to an aggregate's stream without loading it** (#6648). `Storage.AppendEvents<T>(id, events)` returns an `AppendEvents<T>` side effect that works the same on Marten, Polecat and Fisher, with Guid or string stream keys and conjoined tenancy:
  - nothing is fetched, and a missing stream is started and recorded as `T`'s stream;
  - the Event Model credits `T` as the slice's write model;
  - **there is no optimistic concurrency check.** Use `[WriteModel]`, `[WriteAggregate]` or `FetchForWriting` when the decision needs the aggregate's state or version.
- **Spec-driven development fixes from rebuilding ShoppingCart from scratch** (the 7.2 release rehearsal, and a review of the generated code):
  - **`StartsOrAppendsTo<T>()`** (#6659, JasperFx 3.28). A slice that starts its stream when it is missing and appends when it exists scaffolds as an `EventsToAppend` handler with an `if (cart is null)` stream start, instead of a `StartStream` that collides on the second call.
  - **`Validate` returns `IEnumerable<string>`** (#6657), one `yield return` per declared refusal, answered as a 400 ProblemDetails with `errors`. `scaffold --pending-specs` also writes a pending unit test per refusal (`{slice}_validation_tests`), and an endpoint's `Validate` takes the documents the endpoint loads with `[Entity]` (#6644).
  - **Skeleton style** (#6657, #6665):
    - non-nullable single-event returns and `events += ...` on `EventsToAppend`;
    - `[EmptyResponse]` only where the first return would otherwise be the response body;
    - a translation that only records what it is told appends with `Storage.AppendEvents<T>` instead of taking an unused `[WriteModel]`;
    - single-stream view queries read with `StreamAggregate<T>` (Marten, Polecat and Fisher);
    - `scaffold --documents mutable|immutable`, or `[assembly: ScaffoldDocuments]`, picks the document style.
  - **Stream ids** (#6645). A stream start uses the id its command carries, instead of minting a new one.
  - **Event forwarding** (#6643). `scaffold` raises a `forward-trigger-event` notice when an automation reacts to an event the application appends but the store doesn't forward appended events to Wolverine. `IEventForwarding` gains `ForwardsEventsOnCommit`.
  - **Pending specs** (#6646). `TestSupport.cs` names the external systems a test host stubs, and a translation that starts its own stream arranges nothing.
  - **`describe-event-model`** (#6651). Redirected to a file, standard output carries the report alone and host logging goes to standard error. A keyed read names its key.
  - **Bobcat failures name their cause** (#6652 to #6656):
    - an act that throws shows its inner-exception chain;
    - `ThenReadModel` on a view no projection builds says the view is unregistered;
    - a missing `ThenCaused` or `ThenMessageSent` says when the trigger event was never forwarded to Wolverine;
    - a refusal or status step on an HTTP 500, or on an endpoint that threw, names the server exception;
    - `WhenReceived` on a command only an HTTP endpoint accepts names the endpoint and says to use `WhenPosted`.

## Behaviour changes

- **HTTP status defaults** (#6619):
  - any `ConcurrencyException` (Marten, Polecat, Fisher, EF Core, DCB, saga) now answers **409** ProblemDetails by default;
  - a JSON request body that can't be read (malformed, empty or the wrong type, also under Native AOT) answers **422** ProblemDetails, documented in OpenAPI;
  - query, header and route values that fail to parse, and business-rule refusals from `Validate`, still answer 400.

  - 409 ProblemDetails is listed in OpenAPI on every endpoint that can write to a store.
  - To answer 409 only on the endpoints #6549 selects, as in 7.0/7.1, set `opts.AnswerConcurrencyFailuresOnEveryEndpoint = false`. `DoNotMapConcurrencyFailuresToConflict()` turns the 409 off entirely.
  - To keep 400 for an unreadable body, set `WolverineHttpOptions.InvalidRequestBodyStatusCode = 400`.
  - `RestoreV6Defaults()` restores both earlier behaviours.
- **HTTP error rules never refuse message-only actions** (#6627). `[MoveToErrorQueueOn]`, `[ScheduleRetry]` and `[RequeueOn]` on an endpoint, and those actions in `Configure(HttpChain)`, `IHttpPolicy` or `MapWolverineEndpoints()`, no longer stop the host.
  - `MoveToErrorQueue` on an endpoint means "let it bubble": it decides, so no application-wide retry runs. A concurrency failure answers 409, and `OnCommitFailed` still runs.
  - Scheduled retry and requeue are passed over, as for inline `InvokeAsync()`.
  - This makes a global concurrency retry rule plus a per-command `[MoveToErrorQueueOn(typeof(ConcurrencyException))]` opt-out work on HTTP endpoints.
- **`[StickyHandler("name")]` binds to an existing endpoint of that name** (#6622). With `.Named(...)` now applied immediately, `[StickyHandler("x")]` binds to a non-local listener named `x`, as the sticky-handler docs describe. Before, it created a `local://x` queue instead.
- **Wolverine.HTTP startup refusals have specific exception types** (#6631). The types are `InvalidHttpBindingException`, `InvalidHttpEndpointException`, `InvalidUnionResponseException`, `InvalidOperationStatusEndpointException`, `InvalidHttpDeduplicationException`, `InvalidApiVersioningException` and `InvalidWolverineHttpConfigurationException`. Each is an `InvalidOperationException` and has a page under `/errors/`. Refusals that threw `NotSupportedException` or `ArgumentOutOfRangeException` now throw these too.
- **`[Entity]` infers Required from nullability** (#6620), as `[WriteModel]` does. `[Entity] Inventories? inventories` no longer answers 404 when the document is missing, while an explicit `Required = true/false` still wins, and an explicitly set `OnMissing` or `MissingMessage` implies required.
- **Pausing projections holds them under managed distribution** (#6605). `WolverineProjectionCoordinator.PauseAsync` keeps each agent assigned, stops its shard and marks it Paused; `ResumeAsync` restarts exactly those shards.
  - After `CatchUpMode.AndDoNothing`, shards now stay paused until `ResumeAsync`. Before, the self-healing check restarted them within one check period.
  - Under managed distribution, `MartenDaemonModeIsSolo()` and the Polecat and Fisher equivalents are refused at startup, because they would hide Wolverine's coordinator. Use `services.RunWolverineInSoloMode()` in test hosts.
- **Inferred empty responses are now documented and tested** (#6647). Since 2023, Wolverine.HTTP has answered 204 with no body, and documented 204 in OpenAPI, when an endpoint's first return value is `EventsToAppend`, a store's `Events`, `OutgoingMessages`, an `ISideEffect` or a storage action. Nothing changes at runtime; `[EmptyResponse]` is simply unnecessary there.
- **An unreadable JSON body logs at Debug** (#6650) under the endpoint's logger, instead of as an error. A server-side failure still answers 500 and logs at Error.
- **Scaffolded `TestSupport`** calls `services.RunWolverineInSoloMode()` instead of a store-side solo daemon when the app uses managed distribution.

- **Global error policies now apply to HTTP endpoints by default** (#6575). Apps with global retry rules will see their HTTP endpoints retry too. Turn this off with `opts.ApplyGlobalErrorPolicies = false`. `DeferToMessage()` is endpoint-level only and is refused at startup anywhere else.
- **Relayed 409s** (#6549). An endpoint that takes `IMessageBus` or `IMessageContext` and isn't a GET or QUERY now answers 409 ProblemDetails, and lists the 409 in OpenAPI, when a handler it calls through `InvokeAsync()` throws a `ConcurrencyException`, `DcbConcurrencyException` included. Before, it answered 500. To keep the 7.0 scope, pass `ConflictMapping.IsTransactional` to `MapConcurrencyFailuresToConflict()`.
- **Read-only GET and QUERY endpoints get no transaction** (#6571). Under `AutoApplyTransactions()`, a GET or QUERY endpoint that only reads is no longer wrapped in a transaction, even when it takes an `IDocumentSession` or `DbContext`. "Only reads" means:
  - it returns nothing but its response body (no cascaded messages, side effects or storage actions);
  - it doesn't take `IMessageBus` or `IMessageContext`.

  Such an endpoint gets no `SaveChangesAsync()`, outbox flush or 409. **A GET that writes through its session without returning a side effect must now be marked `[Transactional]`.** An endpoint with its own `OnCommitFailed` and no transaction fails at startup.
- **An unreadable JSON body in OpenAPI** (#6565, #6619). Every endpoint that reads a JSON body now lists a 422 `application/problem+json` response, unless something else already declared one. Under Native AOT, a malformed, empty or wrong-typed JSON body now answers 422 ProblemDetails instead of a 500 with an empty body.
- **`JasperFx.DynamicLinq` is opt-in** (#6596).
  - `WolverineFx` no longer references it.
  - Default saga listings, counts, idle queries and retention sweeps order by identity with typed LINQ.
  - User-supplied `Where`/`OrderBy` text on saga queries or the EF Core document explorer needs the `JasperFx.DynamicLinq` package. Without it, those queries are refused and `SagaQueryCapabilities` reports `PagingOnly`.
  - The CritterWatch saga explorer's filters need it in the monitored app or agent.
- **Saga stores without tenancy refuse a named tenant** (#6540, #6578). Check `SagaQueryCapabilities.CanScopeToTenant`.
- **Tracked sessions** (#6517, #6542, #6543):
  - In a session that doesn't track external transports, a send to an external transport is listed under `Sent` only. It is no longer recorded as scheduled or replayed by `PlayScheduledMessagesAsync`.
  - A send to a stubbed broker counts as sent at once, so tracked sessions and Bobcat specs on hosts with `StubAllExternalTransports()` no longer time out.
  - A message natively scheduled on the application's `TimeProvider` is listed under `Scheduled`.
- **Aggregate id members** (#6520). `[AggregateHandler]` and `[DeciderFunction]` read a command's stream id by the `[WriteModel]` rule: `[Identity]`, then `{Aggregate}Id`, then `Id`. A member found by its name counts only when its type matches the stream identity type. A command carrying both `Id` and `{Aggregate}Id` now loads by `{Aggregate}Id`.
- **`describe-event-model` slice patterns** (#6553).
  - A declared slice pattern, from `[SlicePattern]` or the declared Event Model, always wins and raises no hotspot.
  - With nothing declared, every message handler is a `Command`, including timeouts and cron-scheduled messages. An HTTP `GET` is a `Query` and every other verb a `Command`. An inbound external system makes a `Translation`.
  - `Automation` is only ever declared, never inferred.
- **Class-wide middleware mismatch** (#6554). A class-wide `Load`/`Before`/`Validate`/`Authorize`/`OnCommitFailed` that doesn't fit a sibling handler now throws `HandlerClassMiddlewareMismatchException`, recommending one handler or endpoint per class.
- **Fisher 2.1 through Wolverine.HTTP**: `StreamPaged<T>` writes the `PagedResult<T>` envelope, which changes the body for clients. `StreamOne` serves unversioned documents.
- **SQS raw JSON reads with the endpoint's serializer** (#6693).
  - **What changed:** `ReceiveRawJsonMessage(type)` used to read with a case-sensitive `new JsonSerializerOptions()`, so camelCase JSON from outside Wolverine silently bound nothing. It now reads like Kafka, NATS and the other transports: with the endpoint's serializer, which is camelCase with case-insensitive reads by default and honours `UseSystemTextJsonForSerialization(...)`.
  - **The `configure` overload** now starts from Wolverine's default System.Text.Json settings, and the result becomes the endpoint's serializer, so durable-inbox replays use it as well.
  - **A new overload, `ReceiveRawJsonMessage(Type, JsonSerializerOptions)`,** takes options exactly as given. Pass `new JsonSerializerOptions()` to restore the old strict reads.
  - **A queue the app both receives raw JSON on and sends to** now writes camelCase, so it reads back what it writes.
  - `SendRawJsonMessage()` writes are unchanged (PascalCase).
- **Sending-failure logging** (#6681): each failed send attempt logs one Error line (event 201) instead of two. When a sending-failure rule's action runs, an Information line (event 211) names the rule and what it did.
- **WolverineFx.Bobcat failure messages** (#6673): an HTTP step that answered 5xx now shows only the server's exception lines, not the whole response body. A `WhenReading` that answers 5xx fails its own step.
- **Scaffold output** (#6684, #6685):
  - A refusal on a command that only an automation issues returns nothing instead of throwing.
  - An aggregate that no slice decides against is scaffolded with only its id.
  - `Validate` no longer receives a document the slice only passes on.
  - Pending specs gain a sending-failure spec, raw-JSON contract tests, and one shared Given class per aggregate.
- **`describe`** (#6680) has a new "Sending Failure Rules" section.
- **Event Model delivery guarantees and ordering** (#6682, JasperFx 3.29): Wolverine reports each message's sending and listening configuration to the Event Model. A declared guarantee or ordering that the configuration doesn't meet raises a hotspot and a scaffold notice. Nothing is changed automatically; the durable outbox and inbox stay per-endpoint choices.

## Fixes

- **Spec-driven development fixes from building HotelManagement from scratch** (the second 7.2 rehearsal, a DCB-based sample):
  - **DCB scaffolding** (#6714): the scaffolded boundary covers only the tags the slice reads, `[BoundaryAggregate]` is generated, specs build `DateOnly` values directly instead of parsing them, automation to-do specs act on the trigger event, and the test fixture surfaces host startup failures instead of a `NullReferenceException`.
  - **Event Model derivation** (#6711, #6713):
    - a DCB automation, or one with several `On<>` triggers, merges with its scaffolded handlers;
    - a batch `IProjection` registered for a view counts as that view's code, and the scaffold stops advising `Snapshot<T>` for it.
  - **Translations** (#6703): a wired raw-JSON listener no longer marks a declared translation as implemented, so its handler skeleton and contract test are written.
  - **EM Spec export** (#6706): a slice is Done only when a handler, endpoint or projection implements it, not just a listener.
  - **Projection-folded views** (#6720): a multi-stream view's `Apply` stubs go on its scaffolded `{View}Projection` class, not on the view itself, so no dead, throwing stubs are left behind. If the app already has an unregistered projection class for the view, the scaffold doesn't write another one. Instead it raises a `register-existing-projection` notice naming any events that class doesn't fold yet.
  - **Response casing** (#6716): every `StreamAggregate<T>` GET the scaffold writes gets a `stream-response-casing` notice. It points to new docs on why those responses use the store's JSON casing, and how to make the two match.
  - **BOBCAT043** (#6720) catches every unawaited WolverineFx.Bobcat step, including `ThenSendAttempts`.
- **Bobcat and tracked sessions** (#6708, #6709, #6710):
  - `RestoreSends()` and `ResetAsync` resume a sender that a sending-failure rule paused, so a pause no longer leaks into later specs;
  - `ThenMessageSent` sees the compensation message `OnCommitFailed` sent, even when the act was refused with a 409;
  - `WhenReading` waits for async projections, as `ThenReadModel` already did.
- **Declarative queries** (#6729): `[FirstOrDefault]` and the other query attributes are batched with `[All]` and `[Entity]` in one round trip. `[Entity]` unwraps a strong-typed id, and the error for an id it can't use is clearer.
- **Event-sourced saga history** (#6701): history and point-in-time reads, as CritterWatch makes them, work for a Guid-keyed or strong-typed-id saga whose id arrives as text.
- **`[Deduplicated]`** (PR #6679 by @maximerety): a cancelled execution releases its deduplication claim, so a retry isn't refused as a duplicate.
- **Concurrency** (#6524 to #6529):
  - copy-on-write endpoint subscriptions;
  - native scheduling;
  - message naming;
  - the routing cache;
  - Redis multiplexers;
  - the circuit watcher;
  - ASB and Pub/Sub subscriptions;
  - tenanted store caches and master tenant sources;
  - EF Core disabled tenants per host;
  - multi-tenanted listeners;
  - `EvictTenant` notifying listeners;
  - the MQTT listener memo.
- **Sagas** (#6601):
  - A saga whose instance `Start` method returns the new saga now compiles. The returned saga is the one stored.
  - Sagas with `required` members are created without `new T()`.
- Every handler type of a pushed or durability-pass message now runs (#6536, PR #6538 by @akselkvitberg).
- The Amazon SQS health check probes a queue the app knows about with `GetQueueAttributes`, so a queue-scoped IAM role no longer reports a working feed as unhealthy. It falls back to `ListQueues` only when the transport knows no queues (#6638). Feedback from a user team.
- RavenDB dead-letter replay:
  - one subscription is reused across restarts and replicas (PR #6511 by @danielwinkler);
  - replay resets handler attempts (PR #6512 by @danielwinkler);
  - replay is hardened, with replay parity in the compliance tests (#6545).
- `[Entity]` finds the identity by the store's mapped id member name, tried after `Id` (#6552).
- Scaffold and Event Model tooling:
  - natural-key and string-keyed stream ids (#6505, #6509, #6521, #6530, #6531);
  - `--url` takes the console's address (#6507, #6523);
  - `[ReadDcbModel]` parameters are classified as reads (#6587).
  - Contributions by @attrectomma.
- Bobcat integration:
  - persisted envelopes reset;
  - `ThenNothingCaused`;
  - refusals an error policy handled (#6555, #6556, #6557);
  - `ThenMatches` with a top-level collection expectation (#6597).
- Serverless and Pub/Sub (#6560 to #6564, #6583):
  - inline send timeout;
  - `ReceivedByPush`;
  - stubbed send failures;
  - flush without Kestrel.
- Native AOT (#6566 to #6570):
  - a JSON type startup check;
  - IL2111 in `HttpAotRoots`;
  - suppression codes;
  - a strict AOT lane;
  - the `aot.md` guide.
- `RequestIdMiddleware.Apply` is no longer emitted twice (#6547).
- The RDBMS, Marten, Polecat and Fisher message stores use Weasel's thread-safe tenant-id API (#6537).
- Polecat saga tenancy uses Polecat 6.2's public `TenancyStyleFor`.
- **Assembly versions** (#6650). 47 of the 61 shipped assemblies had `AssemblyVersion` 0.0.0.0 and no file version. Every package now carries the release version, and the pack checks it.

## Dependencies

| Package | Version |
|---|---|
| JasperFx | 3.30.0 |
| Weasel | 10.2.0 |
| Marten | 10.3.1 |
| Polecat | 6.2.0 |
| Fisher | 2.1.0 |
| Bobcat | 1.5.0 |
| Alba (test projects) | 9.0.1 (NU1903, Microsoft.Bcl.Cryptography on net11.0) |
| Microsoft.Data.SqlClient | 7.1.2 |

## Docs

- Parent and Child Sagas (#5669, #6731), with an event-sourced sample adapted from Temporal's order management reference app.
- Delivery guarantees and ordering: what each declared value means for Wolverine's endpoints.
- JSON casing: `Stream*` GETs return the store's JSON, while Wolverine-serialized responses use Wolverine's settings (#6716).
- Durable AI Agents (#4226).
- HTTP exception handling: error policies, `OnCommitFailed` and the "No async endpoints" guidance.
- Saga query filtering and ordering.
- AOT.

**Thanks** to @attrectomma, @akselkvitberg, @danielwinkler, @maximerety and @uniquelau for their contributions to this release.

**Full changelog:** https://github.com/JasperFx/wolverine/compare/V7.1.1...V7.2.0
