# JasperFx.AiSkills 1.20.0 — release notes draft

Draft for Jeremy (not committed, version not bumped). Covers everything merged since V1.19.0 (PRs #573–#606, the
Wolverine 7.2 rehearsal rounds included) plus the open Wolverine 7.2 PRs #607–#612. Two uses:

1. **`docs/release-notes/1.20.0.md`**: the fragment from "### Checked against the shipped releases" down. It is the
   fragment already on main, with five sentences that the 7.2 PRs superseded brought up to date, and new sections for
   #603 and #607–#612. Replace the file with it once those PRs merge, then run `npm run docs:generate`.
2. **The GitHub release (`V1.20.0`)**: the highlights just below, followed by the fragment.

Before using it, drop any bullet whose PR doesn't merge (each new bullet names its PR).

## Highlights

- **Wolverine 7.2**: parent and child sagas, DCB boundaries that say which events they read, declarative query batching
  per store, `Stream*` JSON casing, inferred 204 responses, `Authorize`, `OnCommitFailed` and the end of async HTTP
  endpoints, `Storage.AppendEvents<T>`, delivery guarantees and ordering in the Event Model, and three rounds of
  spec-driven development lessons (ShoppingCart twice, HotelManagement).
- **Bobcat 1.4 and 1.5**: reviewing specs without running them (`bobcat preview`, the Specifications tab, `[StepText]`),
  BOBCAT043 for unawaited `[StepText]` steps, and the narrowed-boundary canvas.
- **Native AOT and serverless** follow-ups for Wolverine 7.2.
- **CritterWatch 2.0.1 / 2.1** MCP reads: actors, actor history, the Event Model, message metrics.
- Version references now name Wolverine 7.2.0, JasperFx 3.30 and Bobcat 1.5.2.

---

### Checked against the shipped releases

Swept against Wolverine 7.2.0 (6.68.4 on the 6.x line), JasperFx 3.30.0, Marten 10.3.1, Polecat 6.2.0, Fisher 2.1.0,
Bobcat 1.5.2, Alba 9.0.1 and @jasperfx/event-model-vue 0.26.0. The Bobcat authoring skill pins Bobcat 1.5.2 and
WolverineFx.Bobcat 7.2.0 in its spec project, and the v6 to v7 migration skill names 7.2.0 as the current release.

### CritterWatch

- **Actors, counted and found** (`wolverine-integrations-critterwatch-actors`): two CritterWatch 2.0.1 reads.
  `get_actor_summary` counts a service's actors per type and status, per node and per slot, without paging the
  registry; `heavy` marks a node far over its share, and `unowned` marks slots no node owns, whose actors are not
  running and whose reminders are not firing. `find_actor` finds an actor by identity, id or the start of an id in
  every service with actor types, where a service that did not answer is unknown, never "no match", and services
  the caller may not read are counted without being named. The skill now says when to use the summary, the list or
  find, and `get_actor`'s reminders carry `overdueBy` and `overdueReason` in 2.0.1.
- **One actor's history** (`wolverine-integrations-critterwatch-actors`): `get_actor_history` (CritterWatch 2.1)
  lists what happened to one actor, newest first: messages it handled, reminders that fired, its long-running steps,
  operators' actions on it and the dead letters of its messages. The skill covers each entry kind, the per-source
  `status` and `partial` (a partial history is never the whole story), where conversation capture and step retention
  end, matching on the whole identity and `tenantUnverified`, and the extra grants for messages, dead letters and
  operator actions.
- **The actors skill, filled out**: the response shape of each read, the errors each returns, what a null and an
  undescribed type mean, `Interrupted` and `stallWindow`, a table of the read that shows each of the ten controls
  landed, how a refusal comes back through `get_command_outcome`, and example prompts.
- **One service's Event Model** (`wolverine-integrations-critterwatch-lifecycle-diagnostics`): `get_event_model`
  (CritterWatch 2.0.1) reads a service's slices and links as the Event Model page draws them, with the page's include
  and exclude type filter: what each list keeps or removes, `ignoredTypes` for a name the model does not have, and
  `linksToHiddenSlices`. License only, no grant.
- **Counting sagas** (`wolverine-integrations-critterwatch-sagas`): `count_saga_instances` gets its own section, where
  a null count is "not counted", never zero. `list_saga_instances` gains `lastModifiedBefore` / `lastModifiedAfter`
  for stalled sagas and `includeCompleted` for a retained saga type, on services on Wolverine 7.
- **Which message is it?** (`wolverine-integrations-critterwatch-alerts`): `get_message_type_metrics` (executions,
  failed attempts, dead letters and timings per message type, weighted over the Metrics tab's window) and
  `get_handler_percentiles` (p50 / p95 / p99 from the bound Prometheus or VictoriaMetrics source), with what
  `hasData: false`, `available: false`, a null quantile and `aboveTopBucket` mean. The skill also covers the
  `ActorStepStalled` and `ActorStepFailed` alerts.
- **`get_command_outcome` corrected** (the service actions, setup, scheduled messages, DLQ triage, projection
  troubleshooting, tenant operations and recurring schedules skills): it needs `mcp.conversations.read` since
  CritterWatch 1.3, and it does report success for three families: listener commands (`applied` / `applying`, with
  the nodes), from 2.0 a scheduled-message cancel or reschedule (what it changed), and, on a service running
  Wolverine.CritterWatch 2.1, the two projection ejects (`applied` with the node that deleted the rows, CritterWatch
  #1756). Every other command still reports only failures, and `unknown` is neither a success nor a failure (#594).
- **Cancel or move every matching scheduled message** (`wolverine-integrations-critterwatch-scheduled-messages`):
  `cancel_scheduled_message` and `reschedule_scheduled_message` take a `groupId` or a filter as well as one
  `messageId`, and `get_command_outcome` returns `cancelled`, `rescheduled`, `tooLate` and `notCancellable`.
- **Smaller corrections**: `restart_listener`'s `alertId` and its breaker outcome fields (service actions); the
  setup skill's tool catalog lists the 2.0.1 tools and `get_command_outcome`'s grant, and its confirmation table says
  which actor controls run unconfirmed. It also says what a tool missing from the console's `tools/list` means:
  the console is older than the version the skill names, so fall back to the 2.0 reads.

### Spec-driven development and Wolverine 7.2

Lessons from the ShoppingCart sample, built spec-first with these skills (CritterStackSamples #61), and the
Wolverine 7.2 / JasperFx 3.27 behaviour behind them.

- **Automations as trigger, command, decision** (`critterstack-sdd-code-from-specs`): the trigger handler is named
  for the event and returns one command per item on its to-do list, and the command's handler decides against the
  aggregate with `[WriteModel]`. The to-do list is an `[All]` parameter when it is every document of a type, and a
  `LoadAsync` for any custom query. Wolverine 7.1.1's scaffold put `[WriteModel]` on the trigger and stopped the
  host; 7.2 scaffolds the two handlers. Also new: how to keep an automation from acting twice on a redelivered
  trigger.
- **Translations** get a reference of their own: the handler, a plain listener, and a rule to ask about
  interoperability rather than default to raw JSON when the other system is not Wolverine. The Bobcat authoring
  skill covers specs on a real broker: outbound-only sends complete when sent in 7.2, and a raw-JSON listener
  is proved with one `WhenTracked` round trip per topic.
- **Concurrency failures: ask first** (new-project, resiliency and concurrency skills). A command that carries
  its expected version can never succeed on a retry; everything else gets one application-wide retry rule, with
  `[MoveToErrorQueueOn]` opting the versioned commands out, on handlers and, from Wolverine 7.2, on endpoints.
- **New projects**: the `postgres` connection string with `NpgsqlConnectionStringBuilder` for the maintenance
  database, `RunWolverineInSoloMode()` in test hosts and never `MartenDaemonModeIsSolo()` under managed
  distribution, `WolverineFx.Bobcat.EventModel` up front for spec-first work, and durable local queues.
- **A slice that starts its stream or appends to it** (`StartsOrAppendsTo<T>()`, JasperFx 3.28 and Wolverine 7.2): the
  conversation skill declares it for a cart that begins with its first item and for a stream either of two reports can
  start; the scaffold reference describes the nullable `[WriteModel] T?` it writes and the two pending specifications; the
  declaring reference lists the verb; and the code skill's rule that a creating slice never takes `[WriteModel]` names it
  as the exception.
- **Lessons from the Wolverine 7.2 release rehearsal** (the book's ShoppingCart, built from a modeling conversation
  with the skills alone). The conversation skill records each example on the model as a specification body, so the
  pending specifications arrange a refusal's history from it; declares an automation with the command it issues
  (`.On<E>().Command<C>().Against<T>()`), the shape the scaffold writes two handlers from; covers a slice that starts a
  stream or appends to it; puts each slice in a file of its own; and may batch questions against a source the team
  trusts. The automation reference adds the full-cascade specification that catches an automation whose event is never
  forwarded, and the scaffold reference the 7.2 `forward-trigger-event` notice, stream starts under the command's id,
  `Validate` taking the endpoint's `[Entity]` reads and the external systems named in `TestSupport.cs`. The CritterWatch
  setup skill suggests event metadata when CritterWatch monitors the application, at least outside Production; the
  new-project skill keeps the template's `launchSettings.json`; and the spec skills say where an `ApplyEventException`'s
  real cause is.
- **Test fixtures run Wolverine's solo mode** (`wolverine-testing-integration`, `wolverine-testing-integration-marten`,
  `marten-advanced-async-daemon-deep-dive`, `critterstack-sdd-code-from-specs`): every test host for an application on
  Wolverine's managed distribution calls `RunWolverineInSoloMode()`, and `MartenDaemonModeIsSolo()` is kept only for an
  application on Marten's own daemon, because Wolverine 7.2 refuses to start a host that has both. Two of these skills
  showed the pair together, which the Wolverine 7.2 release rehearsal caught.
- **Wolverine 7.2 HTTP defaults** (HTTP, troubleshooting and migration skills): 409 for a concurrency failure from
  any endpoint, 422 for a JSON body that cannot be read, and business-rule refusals still 400.
- **`[Entity]` infers whether it is required from nullability** in Wolverine 7.2 (declarative persistence and the
  spec skills), with the behaviour change called out.
- **Live views** are asserted through `FetchLatest` with `ThenAggregate` or `ThenSingleReadModel`, never
  `ThenReadModel`, and a query over a single-stream view takes `[ReadModel]`.
- **Wolverine 7.2 scaffold output** (`critterstack-sdd-code-from-specs`, `references/wolverine-scaffold.md`): Apply
  bodies that throw, no banners, query endpoints with `[ReadModel]` named for the view, keyed reads, projection advice
  from the declared lifecycle, translation skeletons, new files beside the chapter's types, the stream-start warning,
  and pending specs that are one per outcome, take a refusal's Given from its example and join the solution.
- **What a failure names** (`critterstack-sdd-bobcat-troubleshooting`, `critterstack-sdd-code-from-specs`,
  `critterstack-sdd-bobcat-authoring`): a table of the Wolverine 7.2 failure messages that name their cause, and the
  move for each: an act's inner-exception chain (with JasperFx 3.28 an `ApplyEventException` names the event, the
  projected type and the `TODO`), a view no projection builds, an automation whose trigger event was never forwarded
  to Wolverine, a refusal or status step on an endpoint that failed with a 500, and `WhenReceived` on a command only
  an HTTP endpoint accepts. A step that throws by itself gets the same chain from Bobcat 1.4.1. The
  projection and spec skills no longer say an `ApplyEventException`'s message names only the event's sequence.
- **Modeling from a conversation**: always ask which slice starts each stream, declare a read's key and a view's
  lifecycle with the JasperFx 3.27 builder, declare translations with `model.Translation`, and decide what two
  swimlanes keyed by the same id are, since stream ids are unique across stream types (also in the stream
  identity skill).
- **Lessons from the second Wolverine 7.2 release rehearsal** (#596). The conversation and code skills ask for
  mutable or immutable documents before the first scaffold, explain the trade-off and record the answer as
  `[assembly: ScaffoldDocuments(...)]` (or `scaffold --documents`), with the stubs written in that shape. The
  translation reference shows what 7.2 scaffolds for a translation that starts or appends to its stream,
  `Storage.AppendEvents<T>(id, ...)` with no load, keeps the nullable `[WriteModel] T?` for a decision that needs the
  aggregate or a concurrency check, and says that under `UseMandatoryStreamTypeDeclaration` the scaffolded shape needs Marten
  10.3.1, which Wolverine 7.2 requires (wolverine#6668). The conversation skill claims a rule from an example with `SpecificationBody.Rule`, says
  what `AccumulatedFrom` may name on an event and on a view, names a Query by its route so it merges with the
  scaffolded GET endpoint, and says a chapter may share a name with its aggregate from 7.2.
- **A broker endpoint is not in the outbox unless you say so** (#598; the new-project skills for Marten, Polecat,
  EF Core and Cosmos DB, every broker transport skill, `wolverine-messaging-endpoint-modes` and
  `wolverine-messaging-resiliency-policies`). `AutoApplyTransactions()` and `UseDurableLocalQueues()` look durable,
  but a Kafka topic, RabbitMQ queue or other broker endpoint still sends from memory after the commit, so a crash in
  between loses the message, which is what the second Wolverine 7.2 release rehearsal found on its outbound Kafka
  topic. The skills now say that an event and the message it causes commit together only with `UseDurableOutbox()`
  on that publishing rule, added on purpose per route, since each durable send costs a message-store insert and
  delete. The new-project templates keep Wolverine's defaults and ask which outbound messages must commit with the
  data, and point ahead to the 7.2 Event Model's per-message delivery guarantee. They show
  how to check, with `wolverine-diagnostics describe-routing --all` and the log category (`DurableSendingAgent`
  versus `BufferedSendingAgent` or `InlineSendingAgent`). The resiliency skill gains sending failure policies
  (`opts.SendingFailure`, `ConfigureSending`): `CompleteAsync()` in a custom action that gives up, proving a policy
  with Wolverine 7.2's `SimulateSendFailures` or a broken topic on the real broker, checking the rules in 7.2's
  `describe` (Sending Failure Rules), and the 7.2 log: one `Error` line per failed attempt (event id 201) and an
  `Information` line naming the rule that took it (event id 211).
- **From the review of ShoppingCart round two** (#601). The Marten new-project template no longer creates its own
  database: docker-compose's `POSTGRES_DB` makes it, and `CreateDatabasesForTenants(...MaintenanceDatabase...)` is
  an option with a note on when you want it (a server where the database may not exist yet, database per tenant).
  The Polecat, EF Core and Cosmos DB templates never had it. A refusal of a command only an automation issues is a
  no-op, not an exception: the handler records nothing and logs at Debug, its spec asserts that nothing changed
  (`ThenTheActSucceeded()` + `ThenNoEvents()`), and the conversation skill says so when it asks about the refusal,
  as Wolverine 7.2's scaffold will (wolverine#6684). A single-stream view query returns the store's
  `StreamAggregate<T>`, on `IQuerySession` for Polecat and Fisher and `IDocumentSession` for Marten, and a view read
  only through it needs no snapshot. The spec skills add what no example shows: a spec that makes a send fail with
  Wolverine 7.2's `SimulateSendFailures` / `FailSendsTo` to drive an endpoint's sending-failure rule end to end, a
  contract test over a literal sample payload for every `ReceiveRawJson<T>()` listener, the `Validate` unit tests
  kept beside the HTTP refusal specs, and one Given vocabulary per aggregate (`CartEvents.Created(id)`) in place of
  the same `Specify` chains in every spec class (wolverine#6685). The scaffold reference, the code and spec skills
  and the railway skill now say that Wolverine 7.2 scaffolds an HTTP guard as a `yield return` in an
  `IEnumerable<string> Validate`, paired with `ThenRefusedWith`, where 7.0 and 7.1 wrote a `ProblemDetails` (GH-6649).
- **Delivery guarantees and ordering, declared and checked** (wolverine#6682, jasperfx#1438; Wolverine 7.2 and
  JasperFx 3.29.1+). The conversation skill adds a sixth pass. For each message that leaves a slice or comes from another
  system, it asks whether the message must commit with the slice's events and whether it may be lost, duplicated or
  neither, then records the team's answer with `model.Message`'s `.Delivery(...)`: `FireAndForget`, `AtMostOnce`,
  `AtLeastOnce` or `EffectivelyOnce`. It asks about `.Sequential()` or `.OrderedBy(...)` only where order matters. It
  never picks a guarantee for the team. A new reference, `critterstack-sdd-code-from-specs/references/delivery-guarantees.md`,
  explains what each guarantee and ordering means and what it asks of Wolverine: sender and listener modes, outbox and
  inbox, de-duplication, retry and requeue rules, and what is inferred. A listener that acknowledges after handling
  (durable inbox, inline or native-ack, on a broker that redelivers) counts as at-least-once; a buffered listener
  is lossy on every transport but Kafka; the sending side still needs the durable outbox to commit with the events. A guarantee is a floor: a
  stronger route meets a weaker declaration with no hotspot, except `AtMostOnce`, which any redelivery breaks. These
  checks need JasperFx 3.29.1+ with Wolverine 7.2. `EffectivelyOnce` is met only by `[Deduplicated]`; a handler with
  a hand-written guard is declared `AtLeastOnce`. The durable inbox's envelope-id check alone only catches a
  redelivered envelope, not a business message sent twice. The code skill and its scaffold reference read the new
  Messages section of `describe-event-model`, the delivery and ordering disagreements, the undeclared-message
  Question, and the `delivery-not-met` / `ordering-not-met` notices. The scaffold never changes configuration, and
  the durable outbox and inbox stay per-route choices made with the user, never defaults. The provisional "coming in
  7.2" notes in the Marten and Polecat new-project skills and `wolverine-messaging-endpoint-modes` now show the
  shipped API. The EF Core and Cosmos DB new-project skills, the builder reference and every broker transport skill
  point to it.
- **Lessons from the third Wolverine 7.2 release rehearsal, HotelManagement take 2** (#605). A DCB decider's stub
  goes in without `[BoundaryAggregate]`, since an empty one is error JFXEVT007, and gets the attribute once the
  scaffold writes its Apply methods (the conversation, DCB and build diagnostics skills). The DCB skill gives the
  attribute's namespace (`JasperFx.Events.Aggregation`), says a tag wraps only a string, Guid, int, long or short and
  that Marten refuses anything else only when the store starts (marten#6331), points to `SingleTagProjection` for one
  document per tag value, and shows a lost race over HTTP compensated by an `OnCommitFailed` method. The middleware
  skill covers `OnCommitFailed` (GH-6551): the exception as its first parameter, a `ProblemDetails` return as the
  answer, other return values sent as messages straight away over HTTP, once after the last attempt, and its need for
  a transaction. The code skill narrows each tag of a DCB `Load` with `AndEventsOfType`, which the 7.2 scaffold now does
  too (wolverine#6714). The Bobcat authoring skill adds the 7.2 delivery steps `ThenSendAttempts`,
  `ThenOutboxIsEmpty`, `ThenNoOutgoingEnvelopesFor` and `WhenReceivedRaw`, the endpoint's `ReadRawMessageAsync` for
  raw-JSON contract tests, `AfterAsyncDaemonsCatchUpAsync()` before a `WhenReading` of an async view (wolverine#6710),
  `ThenMessageSent` for a message a refused act sent, which Wolverine 7.2 judges (wolverine#6709), and dates written as constructors so
  `bobcat preview` reads them (bobcat#972). The flat table skill declares its `EventProjection` partial (JFXEVT003)
  and uses an `EventProjection` with `QueueSqlCommand` when one event writes many rows. The Marten and Polecat
  new-project skills, the HTTP and Marten skill and the optimization skill advise choosing one JSON casing up front,
  since stream results write the store's JSON while Wolverine.HTTP writes camelCase (wolverine#6716).
- **A buffered Kafka listener is at-least-once** (#605, wolverine#6715; Wolverine 7.2 and JasperFx 3.29.2). Wolverine
  commits a Kafka offset only once the record's message is handled, buffered listeners included, so
  `delivery-guarantees.md`, the Kafka skill and the endpoint modes skill now say that a buffered listener acknowledges
  on receipt on every transport but Kafka. A `TailFromLatest()` listener and Kafka's own auto-commit stay
  at-most-once. `AtMostOnce` on Kafka needs `.TailFromLatest()` or a weaker declaration, never `.BufferedInMemory()`.
  JasperFx 3.29.1 still infers a buffered Kafka listener as lossy.

### Bobcat 1.4.0

- **The shared clock reaches the whole host** (`critterstack-sdd-bobcat-authoring`): with `ShareClock()`, a spec's
  fixed clock now reaches Alba TestServer requests, handlers on Wolverine's local queues and background services.
  The hand-written clock workaround is gone, and the one caveat that remains is that parallel specs share the
  host's clock.
- **A top-level collection can be matched**: `ThenMatches` over a list with `Expect.InAnyOrder`, a bare
  collection or `Expect.Value`, with WolverineFx.Bobcat 7.2.
- **Typed stub ids** (`critterstack-sdd-event-model-import`): a stub's id follows its stream's identity type, and a
  bare `[BobcatSpec]` keeps its class's slice binding. (The skills now describe Bobcat 1.5.2 and WolverineFx 7.2.0; see Bobcat 1.5 below.)

### Wolverine.HTTP

- **Unions, streams and raw bodies** (`wolverine-http-fundamentals`): C# 15 union returns, each case its own
  response, as the exception to the advice against result unions; `[StreamResponse]` over an async stream as NDJSON,
  a JSON array or Server-Sent Events, with the Wolverine 7.2 keep-alive; and `[RawBody]`, which lets a webhook's
  signature check be an ordinary `Validate` beside the typed model, replacing the hand-read request body. The
  troubleshooting and v6 to v7 migration skills mention all three.
- **Relay endpoints**: one handler serving two transports through an endpoint that relays with `InvokeAsync`, and the
  Wolverine 7.2 409 for a concurrency failure relayed out of it.
- **Wolverine 7.2's specific startup exceptions** (`wolverine-troubleshooting-http`): Wolverine.HTTP now refuses a bad
  endpoint or configuration with one of seven types (wolverine#6631), `InvalidHttpBindingException`,
  `InvalidHttpEndpointException`, `InvalidUnionResponseException`, `InvalidOperationStatusEndpointException`,
  `InvalidHttpDeduplicationException`, `InvalidApiVersioningException` and `InvalidWolverineHttpConfigurationException`,
  each an `InvalidOperationException`. The skill maps each type to its causes and fixes, and adds the refusals it did
  not cover: short circuit and antiforgery, conditional requests, paging, validate-only, operation status endpoints,
  response replay and authorization decisions. It also explains `InvalidHttpErrorPolicyException`, the refusal of an
  HTTP error policy that defers a request to a message it cannot send (wolverine#6634). The Wolverine docs' error pages
  link to it. `wolverine-messaging-logical-deduplication`, `wolverine-messaging-serverless` and
  `critterstack-aot-and-trimming` name the new types, and the deduplication skill no longer says a form endpoint is
  refused.

### Sagas (Wolverine 7.2)

- **Parent and child sagas** (`wolverine-handlers-sagas`, new `references/parent-child-sagas.md`; wolverine#5669; #608):
  - Wolverine 7.2's `StartChild<TChild>()`;
  - `ChildSagaCompleted<T>` and `ChildSagaFailed<T>`, carrying the child's final state;
  - `HasRunningChildren()`, `CancelChildren()` / `CancelChildSaga<T>` and `MarkFailed()`.

  Also covered: the startup checks, grandchildren, where each store keeps the links, testing, and fan-in (an actor or
  partitioning by saga id, never a blanket concurrency retry). Whether a report commits with the child is a
  durable-outbox question for the user, not a default.
- **Event-sourced parents and children** (wolverine#6731; #608): links are kept as `wolverine_saga_child_started`,
  `wolverine_saga_child_finished` and `wolverine_saga_parent_linked` events, so history and point-in-time reads show
  them. The report carries the child's state with its last events applied. `CompletedAt` on that copy is the time of
  the report, not the stream's timestamp. The CritterWatch sagas skill notes the events in `get_saga_history` and
  `atVersion`.
- **EF Core child sagas need `MapSagaLinks()`** (`wolverine-handlers-efcore`; #608) on both the parent and the child
  mappings, plus a migration. Without it nothing fails, and the parent never hears back.

### Event Model, DCB and the scaffold (Wolverine 7.2, JasperFx 3.30)

- **DCB boundaries say which events they read** (#610; `critterstack-sdd-code-from-specs`,
  `critterstack-sdd-event-model-import`, `critterstack-sdd-event-model-from-conversation`,
  `marten-advanced-dynamic-consistency-boundary`):
  - JasperFx 3.30's `.Decides<T>().ByTag<TTag>(…).Of<E1, E2>()` declares the narrowing that a `Load()` builds with
    `AndEventsOfType`.
  - `describe-event-model` prints `reads [...]` or `folds [...]` on each boundary read.
  - A decider that folds a different set than the declaration names is a `BoundaryDisagreement`, listed by
    `--hotspots-only` and in the JSON export.

  The conversation skill asks which of a tag's events the decision needs, and the skills say to declare the tag member
  the way the code reads it.
- **The Wolverine 7.2 DCB scaffold** (wolverine#6714, #6728; #610):
  - `Load()` is narrowed to the declared events;
  - the decider gets `[BoundaryAggregate]` and only the `Apply` methods its boundary reads;
  - pending specs write dates as constructors, act on the trigger for an automation's to-do examples, share a Given
    class per tag type, and say why the host did not start.
- **Views and their projections** (wolverine#6713, #6720; #610):
  - a multi-stream view's `Apply` stubs go on its scaffolded `{View}Projection`;
  - an existing unregistered projection class gets a `register-existing-projection` notice;
  - a registered batch `IProjection` counts as the view's code.
- **What counts as code behind a slice** (wolverine#6703, #6706, #6711, #6712; #610). A wired raw-JSON listener no
  longer hides a translation from the scaffold, and the EM Spec export marks a slice `Done` only with a handler,
  endpoint or projection behind it. Also, the `stream-response-casing` notice on every scaffolded `StreamAggregate<T>`
  GET (wolverine#6716).
- **Skeleton style and stream starts** (wolverine#6657, #6665, #6668; #610):
  - non-nullable single-event returns, `events +=`, `Apply(E _)` discards, `TCommand?` for an automation that issues
    one command, and no `[EmptyResponse]` where 7.2 infers a 204;
  - `Storage.AppendEvents<T>` starts a stream under `UseMandatoryStreamTypeDeclaration` from Marten 10.3.1.

### Persistence and HTTP (Wolverine 7.2)

- **Which declarative reads batch, per store** (`wolverine-handlers-declarative-persistence`,
  `wolverine-refactor-to-batched-loads`; wolverine#6729; #607):
  - `[FirstOrDefault]` and the DCB reads batch with `[All]`, `[Entity]` and the aggregate loads on Marten, Polecat and
    Fisher;
  - the skills have a per-store table of what joins the batch, and what never does.
- **`[Entity]` unwraps a strong-typed id, and finds the store's mapped identity member** (wolverine#6729, #6552; #607).
  A mismatch it can't unwrap fails with an `InvalidEntityLoadUsageException` that names the member, its type and the
  identity type.
- **Stream\* JSON casing, per store** (`wolverine-http-marten-integration`,
  `critterstack-arch-new-project-wolverine-polecat`; wolverine#6716; #607):
  - what changing Marten's casing costs, compared with changing Wolverine's JSON options;
  - Polecat and Fisher stream with their store's camelCase serializer, except in Polecat 6.2.0 and Fisher 2.1.0.
- **One handler or endpoint per class whenever it has middleware methods**, `Authorize` as the same convention as
  `Validate`, and **no async HTTP endpoints**: outside calls in `Before`, compensation in `OnCommitFailed`, retries in
  error policies, and no hand saves. Covered in the middleware, handler, HTTP, A-Frame and codegen troubleshooting
  skills, and code-from-specs (wolverine#6554, #6582, #6551, #6575; #612; ai-skills#580, #583). The codegen
  troubleshooting skill now explains `HandlerClassMiddlewareMismatchException`.
- **`[EmptyResponse]` only where the first return could be a body** (wolverine#6647; #612): `EventsToAppend`, `Events`,
  `OutgoingMessages` and every `ISideEffect` answer 204 without it.
- **`Storage.AppendEvents<T>`** in `marten-aggregate-handler-workflow` (wolverine#6648; #612), for a handler that
  records without deciding, with no concurrency check.
- **`DateTimeOffset now`** for a pure handler, with the caveat that it reads the system clock (#612).

### DCB modelling and projections (#612, ai-skills#583)

- **Stream-identity tags** (`AsStreamIdentity()`, jasperfx#1419; Marten 10.2, Polecat 6.2, Fisher 2.1). The skills
  explain how to choose between a single-stream projection, `SingleTagProjection` / `[AggregateByTag]` and
  `IdentityFromTag`, in the DCB and multi-stream skills.
- **`[ReadDcbModel]` for read-only GETs** (wolverine#6574), and the deciding endpoint as a pure decider.
- **Before a hand-written `IProjection`**, try `Identities<T>` fan-out with enrichment, a range document with an index,
  or a flat table.
- The DCB workflow no longer suggests a blanket `DcbConcurrencyException` retry.
- **Slice patterns are inferred** (wolverine#6553), and Automation is only declared.
- **New projects ask whether documents are mutable or immutable** (Marten and Polecat new-project skills,
  ai-skills#591).

### Bobcat 1.5

- **Reviewing specs without running them** (Bobcat 1.5.0, bobcat#967; #603): `bobcat preview`, `--html`, the
  Specifications tab in `bobcat ui`, `[StepText]` for a vocabulary's review text, and BOBCAT047.
- **Specs after a refusal, async reads and paused senders** (Wolverine 7.2; #609):
  - `ThenMessageSent` and the other message steps judge a refused act, so they see the compensation an
    `OnCommitFailed` sends with a 409 (wolverine#6709);
  - `WhenReading` waits for the async daemons (wolverine#6710);
  - `RestoreSends`, `ResetAsync` and the new `host.ResumeSendingAsync(uri?)` resume a sender that a `PauseSending`
    rule paused (wolverine#6708);
  - a `WolverineSpec`'s `ResetAsync` clears persisted envelopes (wolverine#6555; #612).
- **BOBCAT043 catches unawaited `[StepText]` steps** (Bobcat 1.5.1; #609). On 1.5.0, an unawaited
  `ThenSendAttempts(...)` passed when it should have failed.
- **Making a stubbed send fail** (`wolverine-testing-integration`, `wolverine-messaging-resiliency-policies`; #609):
  `SimulateSendFailures`, `SimulateHungSends`, `SendAttempts`, `ClearSendAttempts`, `RestoreSends` and
  `ResumeSendingAsync`.
- **The Bobcat 1.5.2 canvas** shows a narrowed DCB boundary as "only …" and a `BoundaryDisagreement` badge (#609).

### Serverless and Native AOT (Wolverine 7.2; #611, ai-skills#581, #582)

- **Testing a serverless application** (`wolverine-messaging-serverless`):
  - Alba with stubbed transports and a short `OutboxStaleTime`;
  - resetting Wolverine's storage as well as Marten's;
  - outbox recovery proved with `SimulateSendFailures` / `RestoreSends` and `RunDurabilityPassAsync`;
  - a crafted Pub/Sub push body.

  Also from Wolverine 7.2: `InlineSendTimeout`, `ReceivedByPush()`, `storage flush` without Kestrel, and the end of the
  requeue fan-out false positive.
- **Native AOT on Wolverine 7.2** (`critterstack-aot-and-trimming`):
  - Wolverine.HTTP's internal JSON context, and the `MissingJsonTypeInfoException` startup check;
  - a malformed-body probe expecting 422;
  - `AotRootVerification.Verify()`;
  - a codegen drift check that catches new files;
  - suppressions narrowed to a `runCommands` wrapper.

### Migration

- **Landing on 7.2** (`wolverine-migration-v6-to-v7`; #612) lists the 7.1 and 7.2 defaults an application moving
  straight from 6.x meets:
  - global error policies on HTTP endpoints;
  - read-only GETs without a transaction;
  - relayed 409s;
  - `[Entity]` nullability;
  - opt-in DynamicLinq;
  - the solo-mode refusal;
  - `[StickyHandler]` binding;
  - class-wide middleware;
  - aggregate id members;
  - SQS raw JSON reads.
