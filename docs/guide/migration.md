# Migration Guide

[Upgrading to Wolverine 7](https://jasperfx.net/news/upgrading-to-wolverine-7) gives a recommended path through the 7.0 upgrade. If you would like help with yours, see the [JasperFx support plans](https://jasperfx.net/support-plans/).

## Key Changes in 7.5

* **Named broker names are lower cased.** A `BrokerName` with an upper case letter, such as `new BrokerName("Internal")`,
  is now stored as `"internal"`, the same as the `Uri` scheme of its endpoints. See
  [Connecting to Multiple Brokers](/guide/messaging/transports/rabbitmq/multiple-brokers). Publishing to such a broker
  never worked before, but listening did, and the Amazon SQS, Kafka and Redis listeners build a message's identity
  from the broker name. So if an application was already listening on a broker whose name has an upper case letter,
  a message redelivered across the upgrade gets a new identity once, and can be handled a second time. Drain those
  listeners before you deploy if that matters to you. Names that were already all lower case change nothing.
  <!-- Jeremy to review -->
* **Native-ack listeners on Amazon SQS, Redis Streams and Pulsar pause at 1,000 messages.** So do those on Azure Service
  Bus with `PrefetchCount(0)`. These brokers don't limit how many unacknowledged messages a listener holds, and before
  7.5 such a listener took up to 10,000 into memory. Now the endpoint's `BufferingLimits` apply: it stops receiving above
  1,000 and goes on at 500. It keeps its connection, and still handles, acknowledges and renews the messages it holds, so
  the pause redelivers nothing. If a listener needs more messages in memory to keep up its throughput, raise its
  `BufferingLimits`. See
  [What limits how many messages a listener holds](/guide/messaging/listeners#what-limits-how-many-messages-a-listener-holds).
* **Inline and native-ack listeners limit how many messages wait in batches.** Messages batched with
  `BatchMessagesOf<T>()` are acknowledged when they enter their batch, so the broker's own limit didn't see them, and
  slow batches could fill the memory. Now the listener's `BufferingLimits` apply on every transport: with 1,000 messages
  in batches, the next one waits, unacknowledged, until a batch is finished. Messages of other types behind it on the
  same listener wait too. Raise `BufferingLimits` for large batches, or give the batched messages a listener of their
  own. A crash still loses the messages that wait in a batch on these listeners, as before, so use the durable inbox
  if you can't lose messages. See
  [How many messages wait in batches](/guide/handlers/batching#how-many-messages-wait-in-batches).
* **Batched messages from SignalR clients have a limit.** If you batch messages that arrive over the SignalR transport, at
  most 1,000 of them can be in batches at once. Until now there was no limit. At the limit the next message waits, and in
  the default buffered mode so do the other messages that clients send to the hub. Raise the limit with
  `UseSignalR().BufferedInMemory(new BufferingLimits(5000, 2500))`, or use `ProcessInline()` so that only the connection
  that sends the batched messages waits. See
  [Batching Messages from Clients](/guide/messaging/transports/signalr#batching-messages-from-clients).
* **MQTT connections have a Receive Maximum of 10,000.** So far Wolverine didn't name one, so an MQTT 5 broker could send
  up to 65,535 messages that weren't acknowledged yet, and a paused listener kept them all in memory. Mosquitto allowed
  only 20 for a client that named no number, and now follows the 10,000 too. If you have set `WithReceiveMaximum()`
  yourself, nothing changes. The limit counts for the whole connection. A paused listener that
  reaches it also holds up the other topics on that connection.
* **A paused MQTT listener keeps a limited number of messages at quality of service 0.** That is its
  `BufferingLimits.Maximum`, 1,000 by default. It drops newer ones and logs how many. See
  [While a Listener Is Paused](/guide/messaging/transports/mqtt#while-a-listener-is-paused).
* **Buffered Kafka listeners with a cluster per tenant pause instead of closing.** At its `BufferingLimits` such a
  listener now keeps its consumers and their partitions, as one with a single cluster already did.
* **A paused Pulsar listener keeps its subscription.** `UnsubscribeOnClose`, which is on by default, used to delete the
  subscription at every pause, and the messages published during the pause were lost. Now only a shutdown of the
  application deletes it. A listener that is paused at that moment leaves its subscription behind.
* **Subscribers can get second copies when a buffered listener stops.** A buffered listener on Azure Service Bus, or on
  core NATS with a queue group, now puts the messages that still wait in its memory back when it is paused or shut down.
  Before 7.5 they were lost. For an Azure Service Bus subscription without system queues, and on core NATS, the copy goes
  to the topic or subject, so other subscriptions or queue groups get a message they already had. A copy keeps its envelope
  id. Make your handlers idempotent, or let the [durable inbox](/guide/durability/idempotency) discard the copies where
  the transport has one. See
  [When a Buffered Listener Stops](/guide/messaging/listeners#when-a-buffered-listener-stops), which also names the
  transports that still lose these messages.

## Key Changes in 7.4

* **A new inbox index under `ServerlessWithOutbox`.** The first start after the upgrade of an application in
  `ServerlessWithOutbox` mode adds `idx_wolverine_incoming_envelopes_stale` on PostgreSQL, SQL Server and SQLite. The
  durability pass reads the stale inbox rows through it. Before, each page of inbox recovery and its count read the
  whole inbox table. See [The Inbox Stale Index](/guide/serverless#the-inbox-stale-index). Nothing changes in any
  other durability mode unless you set `opts.Durability.ProvisionInboxStaleTimeIndex = true`, and MySQL and Oracle get no
  new index. The index is applied the same way as every other Wolverine schema change: by AutoCreate at startup, or by
  `resources setup` and `db-apply` when you migrate as part of the deployment. The DDL is:

  ```sql
  -- PostgreSQL: built concurrently, so writes to the inbox continue
  CREATE INDEX CONCURRENTLY idx_wolverine_incoming_envelopes_stale ON <schema>.wolverine_incoming_envelopes
      USING btree (timestamp) WHERE (status = 'Incoming' AND owner_id <> 0);

  -- SQL Server: built offline, so writes to the inbox wait until it's done
  CREATE INDEX idx_wolverine_incoming_envelopes_stale ON <schema>.wolverine_incoming_envelopes (timestamp)
      WHERE ([status]='Incoming' AND [owner_id]<>0);
  ```

  On a laptop, with a 10 million row inbox (about 8 GB on PostgreSQL and 12 GB on SQL Server, 96% of it handled rows,
  and 100,000 rows owned by a running process), the build took 2 to 3.5 seconds on PostgreSQL while writes continued.
  SQL Server took 0.4 to 1.7 seconds, and writes to the inbox waited for that long. SQL Server builds the index from
  the existing owner index, so its time depends on how many rows a process owns, not on the size of the table. A
  plain `CREATE INDEX` on PostgreSQL would have blocked writes for 0.5 to 1.1 seconds. Adding the index made no
  measurable difference to how fast messages are written to the inbox and marked as handled. If you can't afford
  any wait on SQL Server, create the index yourself first, with `WITH (ONLINE = ON)` on an edition that supports it.
  Wolverine sees it already there and leaves it alone.

## Key Changes in 7.3

7.3 needs no code change. Behaviour you might notice:

* **New inbox and outbox indexes on MySQL, Oracle and SQLite.** The first start after the upgrade adds the indexes
  that recovery, the scheduled-message poll, the expired-handled cleanup and the orphan sweep read, which PostgreSQL
  and SQL Server already had. MySQL and Oracle get `idx_wolverine_incoming_envelopes_recover` (status, owner_id,
  received_at), `..._scheduled` (status, execution_time) and `idx_wolverine_outgoing_envelopes_recover`
  (owner_id, destination); Oracle also gets `..._keep_until` (status, keep_until). SQLite gets partial `owner`,
  `recover`, `keep_until` and `scheduled` indexes on the inbox, `owner` and `recover` on the outbox, and a
  `lower(id)` index on both, which the id lookups this store makes can use. Nothing else changes and no row is
  rewritten. Building them read a one-million-row inbox in about 8 seconds on MySQL (online, writes continue),
  2.3 seconds on Oracle (writes to the table wait) and 1.8 seconds on SQLite, on a laptop. With a much larger inbox,
  trim the handled rows first or create the indexes ahead of the deployment.
* **Oracle keeps handled inbox rows for `KeepAfterMessageHandling`**, as every other store does. They were written
  with no `keep_until`, so the cleanup never removed them and the table only grew. Handled rows already in an Oracle
  inbox keep their empty `keep_until`; delete them by hand (`status = 'Handled' and keep_until is null`) if the
  table has grown.

## Key Changes in 7.2

7.2 is a minor release and needs no code change for most applications. Behaviour you might notice:

* **Assembly versions.** Every WolverineFx assembly now carries the package version (`7.2.0.0`, with a matching file
  and informational version). Before, 47 of the 61 assemblies reported `0.0.0.0`, for example in JasperFx's command
  discovery.
* **HTTP startup refusals have their own exception types.** See [HTTP endpoints](/errors/#http-endpoints) in the
  error reference. Most still derive from `InvalidOperationException`; a few that threw `ArgumentOutOfRangeException`
  or `NotSupportedException` do not.
* **An unreadable JSON request body answers 422**, not 400, and is logged at `Debug`, not `Error`. See
  [Unreadable Request Bodies](/guide/http/json#unreadable-request-bodies). `opts.InvalidRequestBodyStatusCode = 400`
  or `RestoreV6Defaults()` restore the 400.
* **Managed event subscription distribution refuses a shadowed coordinator.** A host using
  `UseWolverineManagedEventSubscriptionDistribution` that also registers a store-side daemon coordinator, such as
  `MartenDaemonModeIsSolo()` in a test fixture, fails at startup. Use `RunWolverineInSoloMode()` in test hosts. See
  [Managed Event Subscription Distribution](/guide/durability/marten/distribution).
* **Amazon SQS `ReceiveRawJsonMessage()` reads camelCase JSON.** It reads with the endpoint's serializer, Wolverine's
  configured System.Text.Json settings, as Kafka's and NATS's `ReceiveRawJson()` and every `DefaultIncomingMessage<T>()`
  listener already did. Before, it read with `new JsonSerializerOptions()`, which is case-sensitive, so camelCase JSON
  bound nothing. Its `configure` callback now starts from Wolverine's default settings, and a new overload takes exact
  `JsonSerializerOptions`: pass `new JsonSerializerOptions()` to keep the old strict reads. See
  [How the JSON is read](/guide/messaging/transports/sqs/interoperability#how-the-json-is-read).

## Key Changes in 7.0

### At a glance: settings & APIs that changed in 7.0

| Setting / API | 6.x | 7.0 | Migration action |
|---|---|---|---|
| `WolverineFx.Kafka` client library | Confluent.Kafka (librdkafka) | **Dekaf** (pure C#, KIP-848-only) *(BREAKING for custom config, mappers, schema-registry serializers; requires Kafka 4.0+)* | Swap Confluent config types for [Wolverine's Kafka option classes](#kafka-transport-now-runs-on-dekaf-breaking); wire format is unchanged |
| `UseCooperativeStickyAssignment()`, `UseNextGenerationRebalanceProtocol()` | rebalance opt-ins | **removed** *(BREAKING)* | Delete the calls; KIP-848 rebalances are always incremental |
| `KafkaProducerOptions.Acks` below `All` | accepted (librdkafka producers were not idempotent by default) | **startup fails** unless idempotence is off *(BREAKING)* | Call `DisableIdempotentProducer()` (or set `EnableIdempotence = false`) alongside the acks, or use `Acks.All`; `RestoreV6Defaults()` also turns idempotence off. See [Kafka behaviour changes](#kafka-behaviour-changes) |
| `CommitMode.PerMessage` | committed before the handler's completion returned | committed on the listener's next consume pass, at most about a second later, one commit per pass | None |
| `OffsetCommitMode.Auto` offset storage | stored when the record is delivered | stored once the listener asks for the next record (`AfterProcessing`) | None; inline listeners and one-at-a-time durable listeners now redeliver after a crash instead of losing the record |
| Kafka client option names | Confluent's (`SecurityProtocol`, `EnableAutoCommit`, `*Ms` integers) | Dekaf's (`UseTls`, `OffsetCommitMode`, `TimeSpan`s) *(BREAKING)* | Rename the properties; see [the mapping](#kafka-transport-now-runs-on-dekaf-breaking) |
| Kafka producers | one per sending topic, plus dead letter and retry producers, again per tenant | one per cluster for each distinct set of producer options | None; give a topic its own options with `ConfigureProducer(...)` to keep it on its own producer |
| `InlineKafkaSender`, `KafkaSenderProtocol` | `IAsyncDisposable` | not disposable *(BREAKING)* | Drop any `DisposeAsync()` calls; the transport disposes the producers |
| Async serializers on the send path | `IMessageSerializer.Write` called synchronously | `IAsyncMessageSerializer.WriteAsync` awaited, at publish time for durable messages | None; see [async serializers](#async-serializers-are-awaited-when-sending) |
| `BackgroundReceiveLoop.UsesBlockingIteration` | opt-in dedicated thread for blocking iterations | **removed** *(BREAKING)* | Make the iteration async; see [transport author changes](#disposal-and-receive-loop-changes-for-transport-authors-breaking) |
| `BatchedSender`, `InlineSendingAgent`, `ListeningAgent` | `IDisposable` | `IAsyncDisposable` only *(BREAKING)* | Call `await DisposeAsync()` |
| `ISenderRequiresCallback` | extends `IDisposable` | does not *(BREAKING)* | Implement disposal on the sender itself if it needs it |
| `UseAutomaticForwarderDiscovery()`, `WolverineOptions.EnableMessageCausationTracking`, `WolverineOptions.EnableAutomaticFailureAcks`, `Policies.PublishAgentEvents`, `AgentAssignmentsChanged`, `ApplyDeduplication(IChain)`, Fisher `TransportSchemaName`, `MqttEnvelope.ShouldRequeue` | `[Obsolete]` or unused | **removed** *(BREAKING)* | See [dead and obsolete flags removed](#dead-and-obsolete-flags-removed-breaking) |
| `DurabilitySettings.EnableRecurringMessages` | public, "never set this by hand" | `internal` *(BREAKING)* | Delete the line; registering a recurring schedule sets it. See [dead and obsolete flags removed](#dead-and-obsolete-flags-removed-breaking) |
| `INodeAgentPersistence.HasLeadershipLock()` | synchronous, pinged the lock's database session with blocking I/O | `HasLeadershipLockAsync(CancellationToken)` *(BREAKING for custom node persistence)* | See [leadership lock probe is asynchronous](#the-leadership-lock-probe-is-asynchronous-breaking) |
| Several handler types for one message type | combined into one chain and one transaction by default (`ClassicCombineIntoOneLogicalHandler`) | **one chain per handler type**, each with its own transaction, local queue and generated type *(BREAKING)* | See [one handler chain per handler type](#one-handler-chain-per-handler-type-breaking); regenerate pre-generated code |
| `WolverineOptions.MultipleHandlerBehavior`, the `MultipleHandlerBehavior` enum, `AssertNoBatchHandlerConflicts()` | `ClassicCombineIntoOneLogicalHandler` (default, `[Obsolete]` in 6.52) or `Separated` | **removed**: 7.0 always behaves like `Separated` *(BREAKING)* | Delete the setting and the call; `AssertNoCombinedHandlers()` is an `[Obsolete]` no-op for one major version |
| `InvokeAsync(msg)` for a message type with several handler types | ran the one combined chain in one transaction | runs each chain in turn, each in its own transaction; the first failure throws `HandlerInvocationException` *(BREAKING)* | See [InvokeAsync with several handler types](#invokeasync-and-streamasync-with-several-handler-types) |
| `InvokeAsync<T>` / `StreamAsync<T>` for such a message type | ran the combined chain | run only the chain that returns `T`; none or several throw `AmbiguousHandlerChainException` *(BREAKING)* | Make exactly one handler type return `T` |
| `LocalQueueFor<T>()` / `[LocalQueue]` on a message type with several handler types | the message type's queue received the message | the queue only drains rows left over from 6.x; each handler type's own queue receives the message *(BREAKING)* | Move the queue's settings to the handler types' queues |
| New database queue tables (PostgreSQL, SQL Server, MySQL, Oracle, SQLite transports) | no ordering column; SQL Server classic layout | deterministic ordering, and SQL Server's throughput layout, **for new tables only** | None for existing tables; see [queue tables](#new-queue-tables-get-deterministic-ordering-and-sql-server-s-throughput-layout) |
| `WolverineFx.MQTT` client library | MQTTnet 4 + `MQTTnet.Extensions.ManagedClient` | **MQTTnet 5** *(BREAKING for code using MQTTnet types directly)* | See [MQTT runs on MQTTnet 5](#mqtt-transport-runs-on-mqttnet-5-wolverinefx-mqtt5-retired-breaking) |
| `WolverineFx.Mqtt5` package | MQTTnet 5 flavor of the MQTT transport | **retired**; last published in 6.x *(BREAKING)* | Reference `WolverineFx.MQTT` instead; nothing else changes |
| Per-store `[DocumentExists<T>]` / `[DocumentDoesNotExist<T>]`, `IEventForwarding`, `EventForwardingTransform<T>` (Marten, Polecat, Fisher) | one copy per store | **`[Obsolete]`**: one core type each, same names; removed in 8.0 | See [obsolete in 7.0](#obsolete-in-7-0) |
| JasperFx / Weasel / Marten / Polecat / Fisher | 2.x / 9.x / 9.x / 5.x / 1.x | 3.0 / 10.0 / 10.0 / 6.0 / 2.0 *(BREAKING)* | Upgrade them together; see [dependency majors](#dependency-major-versions-in-7-0-breaking) |
| Wolverine's OpenTelemetry `Meter` name | `Wolverine:{ServiceName}`, so only `AddMeter("Wolverine*")` collected it | exactly `Wolverine` *(BREAKING for exact-name meter filters)* | `AddMeter("Wolverine")` now works; `AddMeter("Wolverine*")` keeps working. See [meter and metric names](#opentelemetry-meter-and-metric-names-breaking) |
| Wolverine metric instrument names | dashed (`wolverine-messages-sent`) | dotted (`wolverine.messages.sent`) *(BREAKING for dashboards and alerts)* | Rename the series in dashboards, alerts and recording rules; see [the full table](#opentelemetry-meter-and-metric-names-breaking) |
| `WolverineOptions.ServiceName` default | the entry assembly name | `OTEL_SERVICE_NAME` when set, then the entry assembly name | None, unless a service relied on the assembly name while `OTEL_SERVICE_NAME` was set to something else: set `opts.ServiceName` explicitly |
| `Saga.CompletedAt`, `[RetainWhenCompleted]`, `opts.Policies.RetainCompletedSagas()` | not there | completed sagas can be kept for a retention period; off by default. New nullable `completed_at` column on every lightweight saga table *(schema change for EF Core sagas)* | EF Core: add a migration for the new column or `Ignore()` it. Nothing else; see [saga CompletedAt](#saga-completedat-and-retaining-completed-sagas) |
| `[RecordSagaHistory]`, `opts.Policies.RecordSagaHistory()` | not there | document sagas can record a row per handled message, read through `ISagaHistoryDiagnostics`; off by default. New `wolverine_saga_history` table in the relational message stores, created only when some saga records its history | None. See [recording a saga's message history](/guide/durability/sagas#recording-a-saga-s-message-history) |
| `Saga.LastModified` | not there | new `DateTimeOffset` property on the base `Saga`, set to UTC now by every saga store on insert and update *(schema change for EF Core sagas)* | EF Core: add a migration for the new column or `Ignore()` it. Nothing else; see [saga LastModified](#saga-lastmodified-is-set-by-every-saga-store) |
| A saga type that declares its own `Version` | compiled with warning CS0108 and hid `Saga.Version`, the revision the saga stores check for concurrent updates, so the check could quietly stop working | **startup fails** with `InvalidSagaException` naming the saga type *(BREAKING)* | `Saga.Version` is the saga's revision. Remove your own `Version`, or rename it if it meant something else. A saga that implements `JasperFx.IRevisioned` needs nothing of its own |
| `ITrackedSession.PlayScheduledMessagesAsync(timeout)` | a local scheduled message ran inline through `InvokeAsync()`, so a failure skipped dead-lettering and compensation and was thrown at the test | the message goes through its local queue as if its time had come: the endpoint's retries, dead-lettering and a saga's `Compensate` methods apply, and the session waits for them. It runs in the caller's async flow, so the queue's ordering and parallelism settings don't apply to it *(BREAKING for tests that expected the exception)* | Pass `playInline: true` to keep the 6.x behaviour. The new `PlayScheduledMessagesAsync(advanceBy:)` and Bobcat's `WhenTimePasses` and `WhenScheduledMessagesAreExecuted` work the same way. See [letting time pass](/guide/testing#letting-time-pass) |
| A `TimeProvider` registered in the container | not read: scheduling, the durable scheduled message pollers and Wolverine's scheduled retries all used the real clock | the application's clock for whether a message is due, for every message store's and database queue's poller, and for the retries Wolverine schedules itself; housekeeping timers stay on the real clock | None in production. A test with a frozen `FakeTimeProvider` advances it to make durable scheduled work come due. See [scheduling reads the registered `TimeProvider`](#scheduling-reads-the-registered-timeprovider) |
| `IMessageStore.ScheduledMessages` without a message store | `CancelAsync()` and `RescheduleAsync()` silently did nothing while the in-memory scheduler still ran the message | they cancel and reschedule the messages waiting in the in-memory scheduler | None. See [cancelling and rescheduling scheduled messages](#cancelling-and-rescheduling-scheduled-messages) |
| A scheduled send held in Wolverine's store for an endpoint without native scheduling | stored as a wrapper envelope with a new random id | the wrapper's id is derived from the scheduled envelope's id, so cancelling by that id finds it | None |
| A message sent with a `ScheduledTime` already in the past (such as `DateTimeOffset.MinValue`) or a zero `ScheduleDelay` | marked `Scheduled`: a durable local queue left it for the next scheduled-job poll, and a tracked session recorded it as scheduled and could play it a second time | sent right away like any other message | None |
| Exceptions recorded during a tracked session stage (`AddStage()`, `PauseThenCatchUpOnMartenDaemonActivity()`) <!-- Jeremy to review --> | dropped: a handler that threw during a stage left the session green | fail the session like exceptions in the main action; `DoNotAssertOnExceptionsDetected()` and the session's ignore rules cover them *(BREAKING for tests whose stages throw)* | Fix the failure, or call `IgnoreExceptionsInStages()` on the session to keep the 6.x behaviour. See [exceptions in tracked session stages](#exceptions-in-tracked-session-stages-fail-the-session) |
| The `Envelope {Name}#{Id} was rescheduled to queue` log line (every `Requeue()`, `ScheduleRetry()`, `DeferAsync()`) <!-- Jeremy to review --> | always `Error` | the handler chain's `FailureLogLevel` (`opts.Policies.MessageFailureLogLevel()`, `chain.FailureLogLevel`, `[WolverineLogging(FailureLogLevel = ...)]`), `Error` by default (GH-5661) | None, unless a log alert keys on that line at `Error` after you lowered the failure log level. See [failed attempts](/guide/logging#failed-attempts) |
| Graceful shutdown with a durable handler still running after `DrainTimeout` <!-- Jeremy to review --> | its inbox row was released with the rest of the node's rows, so another node could start it while it still ran | the row stays with the stopping node and another node's orphaned-message sweep hands it back once the node is gone (GH-6435); envelopes that were only queued are handed back at once (GH-6431) | None |
| A `[DcbModel]` handler or endpoint that returns a null single event <!-- Jeremy to review --> | threw `ArgumentNullException` from `AppendOne(null)` | appends nothing, as the aggregate handler workflow does for a null single event (GH-6371) | None |
| Roslyn analyzers | none | **`WolverineFx.Analyzers`**, a dependency of `WolverineFx`: rules `WOLV0001`-`WOLV0004`, all warnings, on by default | Fix what they report, or lower a rule's severity in `.editorconfig` (`dotnet_diagnostic.WOLV0004.severity = none`). Builds that treat warnings as errors fail on them; see [Wolverine's analyzers](#wolverine-s-analyzers-are-on-by-default) |
| Code generation in the `Production` profile (Wolverine hosts) | `TypeLoadMode.Dynamic`: compiled at runtime | `TypeLoadMode.Static` with `AssertAllPreGeneratedTypesExist`: pre-generated code is required *(BREAKING for applications that deploy without `codegen write`)* | Run `dotnet run -- codegen write` in the build, or call `RestoreV6Defaults()`. See [deploying 7.0 to production](#deploying-7-0-to-production) |
| Transport timestamp headers (`sent-at`, `time-to-send`, `deliver-by`) | written as `yyyy-MM-dd HH:mm:ss:ffffff Z` | written in round-trip ISO 8601 (`"o"`, UTC); both formats are still read | 5.x nodes running beside 7.0 nodes need WolverineFx 5.41.1 or later; 6.x already reads both. See [transport timestamp headers](#transport-timestamp-headers-are-written-in-round-trip-iso-8601) |
| Publishing to a full durable local queue | once the queue held 10,000 messages, a publish to it, and the flush after a committed transaction, waited for room in the queue | the message waits in the inbox and the durability agent moves it into the queue as the queue drains; the publisher does not wait | None. See [a full durable local queue no longer holds the publisher](#a-full-durable-local-queue-no-longer-holds-the-publisher) |
| Durable recovery, and the flush after a commit, when one destination is slow | a destination that was slow to take its messages held up recovery for the others (RavenDB and CosmosDB: everything behind it; relational stores: once 20 were stuck), and the flush waited on each destination in turn | each destination is recovered and flushed on its own; nothing more is claimed for a destination still taking its last page | None. See [one slow destination doesn't hold up recovery](/guide/durability/#one-slow-destination-doesn-t-hold-up-recovery) |
| `DurabilitySettings.Workloads` | not there: every node ran listeners, agents and scheduled polling | new, default `All`, so nothing changes; `None` makes an HTTP-only node | None. Roll out workloads other than `All` only after every node runs 7.0; see [node workloads](#node-workloads-http-only-messaging-and-durability-nodes) |
| A stream that does not exist, on an HTTP endpoint of the aggregate handler workflow with an expected version | a `ConcurrencyException`: a 500, or a 409 with `MapConcurrencyFailuresToConflict()`. 6.66 could opt in to the 404 with `EntityDefaults.CheckExpectedVersionAfterMissingAggregate` | 404, or what the aggregate's `OnMissing` asks for, whatever the expected version. Message handlers are unchanged *(BREAKING for clients that expect a 409)* | Delete any `CheckExpectedVersionAfterMissingAggregate` line; 7.0 has no such setting. See [Wolverine.Http defaults](#wolverine-http-defaults-that-changed-in-7-0) |
| Wolverine.Http OpenAPI `operationId`, `summary`, `description` and default tag <!-- Jeremy to review --> | the generated code file name (`POST_orders`) for all three, and the endpoint class's full name as the tag | `operationId` from the handler method (`Search`, `PlaceOrderEndpoint_Post`), no summary or description unless the endpoint supplies one, the class name as the tag. The endpoint name `LinkGenerator` uses is unchanged | Regenerate any client built from the document; `opts.OpenApiNaming = OpenApiNamingStyle.GeneratedFileNames` or `RestoreV6Defaults()` keeps the 6.x names. See [OpenAPI names](#openapi-operation-ids-summaries-and-tags-in-7-0) |
| Form, file and multipart endpoints on .NET 11 | antiforgery validation only with `AutoAntiforgeryOnFormEndpoints()` or `[ValidateAntiforgery]` | required by default on net11: a cross-site browser request answers 400. net10 is unchanged | `opts.DisableAutoAntiforgeryOnFormEndpoints()` in `MapWolverineEndpoints()`; `RestoreV6Defaults()` doesn't turn it off. See [antiforgery](/guide/http/antiforgery#net-11-on-by-default-for-form-endpoints) |
| `write-specs` (`WolverineFx.Bobcat.EventModel`): the act of a command example | always `WhenReceived` | `--acts board`: the board's `apiEndpoint`, else an HTTP endpoint for a command a screen triggers, else `WhenReceived` | Pass `--acts message` to keep writing every command as a message received. See [which act a command gets](/guide/command-line#which-act-a-command-gets-acts) |
| Actors (`Actor`, `EventSourcedActor`, `UseActors()`, `IActorRegistry`) <!-- Jeremy to review --> | not there | new in 7.0, in the **`WolverineFx.Actors`** package. 7.0.0-rc.9 shipped them in core `WolverineFx` | None for 6.x applications. An application that used actors on 7.0.0-rc.9 adds the `WolverineFx.Actors` package reference. See [actors ship in their own package](#actors-ship-in-the-wolverinefx-actors-package) |
| Runtime-async on .NET 11 (`opts.CodeGeneration.UseRuntimeAsync`) <!-- Jeremy to review --> | not there | on `net11.0`, Wolverine's own assemblies are compiled with C# runtime-async, and so is the handler code Wolverine compiles at runtime (`UseRuntimeAsync` is `true`). Nothing changes on `net10.0`, or for pre-generated code, which your own project compiles | None. Set `opts.CodeGeneration.UseRuntimeAsync = false` if something that hooks async state machines misbehaves; `RestoreV6Defaults()` doesn't change it. See [runtime-async on .NET 11](/guide/codegen#runtime-async-on-net-11) |
| Open saga counts (`wolverine.sagas.open`, `IWolverineObserver.SagaCounts`) <!-- Jeremy to review --> | not there | on by default: the node that owns each message database's durability agent counts the open instances of every saga type once a minute, without ever creating saga storage | `opts.Durability.SagaCountsEnabled = false` turns it off and `opts.Durability.SagaCountPeriod` changes the period; `RestoreV6Defaults()` doesn't turn it off. See [open saga counts](/guide/logging#open-saga-counts) |

### Wolverine's analyzers are on by default

`WolverineFx` now depends on `WolverineFx.Analyzers`, a set of Roslyn analyzers for Wolverine's handler, saga and
testing conventions. They report warnings, so a project that treats warnings as errors fails to build on whatever
they find. Every rule is meant to report real mistakes only, but you can lower or turn off any of them in
`.editorconfig`:

```ini
[*.cs]
dotnet_diagnostic.WOLV0001.severity = suggestion
dotnet_diagnostic.WOLV0004.severity = none
```

See [Analyzers](/guide/analyzers/) for the rules.

### Kafka transport now runs on Dekaf (BREAKING)

`WolverineFx.Kafka` replaced the Confluent.Kafka client library with [Dekaf](https://thomhurst.github.io/Dekaf/), a pure C# Kafka client with no native librdkafka dependency that is friendly to Native AOT. The transport's fluent configuration API, commit modes, dead letter queue, retry topics, replay, multi-tenancy, and multi-topic listening all keep their shape (see [Kafka behaviour changes](#kafka-behaviour-changes) for what runs differently), but there are several visible changes:

- **Kafka 4.0+ broker required.** Dekaf speaks only the [KIP-848](https://cwiki.apache.org/confluence/display/KAFKA/KIP-848%3A+The+Next+Generation+of+the+Consumer+Rebalance+Protocol) consumer-group protocol, so consumers cannot join their groups on older brokers.
- **Wolverine-owned option classes replace the Confluent config objects.** `ConfigureConsumers()`, `ConfigureProducers()`, `ConfigureClient()`, and `AutoProvision(...)` keep their shapes, but now hand you `KafkaConsumerOptions`, `KafkaProducerOptions`, `KafkaClientOptions`, and `KafkaAdminClientOptions` from the `Wolverine.Kafka` namespace instead of Confluent's `ConsumerConfig` / `ProducerConfig` / `ClientConfig` / `AdminClientConfig`. The curated properties cover connectivity, SASL/SSL, group and fetch settings, and producer delivery settings; anything beyond them is reachable via `ConfigureConsumerBuilders()` / `ConfigureProducerBuilders()` / `ConfigureAdminClientBuilders()`, which expose Dekaf's fluent builders. Their names and types follow Dekaf's rather than Confluent's:
  - `SecurityProtocol = SecurityProtocol.Ssl` becomes `UseTls = true`; `SaslSsl` is `UseTls = true` plus a `SaslMechanism`, and `SaslPlaintext` is a `SaslMechanism` alone.
  - `SaslMechanism` is Dekaf's `Dekaf.Security.Sasl.SaslMechanism`. `Plain`, `ScramSha256` and `ScramSha512` are configured from these options; `Gssapi`, `OAuthBearer` and `AwsMskIam` stop the host from starting, and are configured on the builders with `WithGssapi(...)`, `WithOAuthBearer(...)` or `WithAwsMskIam(...)`.
  - `EnableAutoCommit = true` / `false` becomes `OffsetCommitMode = OffsetCommitMode.Auto` / `OffsetCommitMode.Manual`.
  - Millisecond integers become `TimeSpan`s named after Dekaf's builder methods: `AutoCommitIntervalMs` is `AutoCommitInterval`, `MaxPollIntervalMs` is `MaxPollInterval`, and `LingerMs` is `Linger`. A consumer that does not poll within `MaxPollInterval` (5 minutes unless set) leaves its group, and inline and retry-tier listeners run the handler on the consume loop, so raise it for a handler that can run longer.
  - `SessionTimeoutMs` and `HeartbeatIntervalMs` become `SessionTimeout` and `HeartbeatInterval`, but under KIP-848 the broker decides both, so raising them no longer does what it did in 6.x. `SessionTimeout` is only how long the client tolerates failing heartbeats, and is not sent to the broker: the broker's `group.consumer.session.timeout.ms` evicts members. `HeartbeatInterval` is used only until the broker sends its `group.consumer.heartbeat.interval.ms`.
  - `AutoOffsetReset`, `IsolationLevel` and `Acks` are Dekaf's enums. `AutoOffsetReset.ByDuration` takes its window from `AutoOffsetResetDuration`.

  `TopicSpecification` becomes Wolverine's `KafkaTopicSpecification` (with `ToNewTopic()` for hand-off to Dekaf's admin API), and `TopicCreation(...)` callbacks receive `Dekaf.Admin.IAdminClient`.
- **Custom envelope mappers change signature.** `IKafkaEnvelopeMapper` is now `IEnvelopeMapper<Dekaf.Consumer.ConsumeResult<string, byte[]>, OutgoingKafkaRecord>` -- incoming records are Dekaf's `ConsumeResult`, outgoing records are Wolverine's mutable `OutgoingKafkaRecord` (`Key`, `Value` where null means a tombstone, `Headers`, `Timestamp`, `Partition`).
- **Schema registry serializer constructors changed.** `SchemaRegistryAvroSerializer` and `SchemaRegistryJsonSerializer` now build on the Dekaf.SchemaRegistry packages: constructors take a `Dekaf.SchemaRegistry.ISchemaRegistryClient` (`new SchemaRegistryClient(new SchemaRegistryConfig { Url = "..." })`) plus optional `AvroSerializerConfig` / `JsonSchemaSerializerConfig` (and optional `JsonSerializerOptions` for JSON) instead of the Confluent.SchemaRegistry.Serdes types. The wire format is still the Confluent framing, so records interoperate with Confluent serdes on the other side.
- **Rebalance opt-ins removed.** `UseCooperativeStickyAssignment()` and `UseNextGenerationRebalanceProtocol()` are gone from both the transport and listener configuration. Under KIP-848 rebalances are always broker-driven and incremental, so there is nothing to opt into. Delete the calls. `UseStaticMembership(...)` is unchanged and fully supported.
- **Full wire interop.** The transport remains wire-compatible with applications using Confluent.Kafka or any other Kafka client: keys, values, headers, timestamps, and tombstones all round-trip.

See the [Kafka transport docs](/guide/messaging/transports/kafka) for the full configuration surface.

### Kafka behaviour changes

- **Producers are idempotent by default, and acks are checked at startup.** Dekaf producers are idempotent unless `EnableIdempotence = false`, and an idempotent producer always waits for every in-sync replica. A producer configured with `Acks.None` or `Acks.Leader` and idempotence left on now stops the host from starting with an explanation that names `DisableIdempotentProducer()`, rather than failing every send (`Acks.None`) or being silently raised to `Acks.All` (`Acks.Leader`). See [the transport defaults below](#sqs-inline-heartbeat-kafka-idempotent-producers-and-rabbitmq-prefetch-drain-are-on-in-7-0).
- **Keyed records go to different partitions.** librdkafka's default partitioner in 6.x was `consistent_random` (CRC32 of the key). Dekaf's default hashes the key with murmur2, as the Java client does, so most keys move to another partition after the upgrade (GH-6000). During a rolling deployment, 6.x and 7.0 nodes publish the same key to two partitions at once, so per-key ordering is lost for every key that moved until the old partition's backlog drains, and afterwards the keys stay on their new partitions, which matters to anything that keeps state, compaction or resequencing per partition. To keep every key on its 6.x partition, set `Partitioner = PartitionerType.ConsistentRandom` in `ConfigureProducers(...)` (or a topic's `ConfigureProducer(...)`). `RestoreV6Defaults()` does that on every producer that doesn't choose a partitioner itself.
- **Consumers read committed records, and a listener's own consumer options inherit the node's isolation level.** Dekaf consumers read uncommitted records by default, where 6.x's librdkafka read committed ones, so Wolverine sets `IsolationLevel.ReadCommitted` on the transport's consumers (GH-6098): listeners never see records of aborted transactions, nor of open ones before they commit, as in 6.x. Set `IsolationLevel.ReadUncommitted` in `ConfigureConsumers(...)` to read them. A listener with consumer options of its own (`BeginAtEarliest()`, `BeginAtLatest()`, `ConfigureConsumer(...)` and the like) now inherits the node-wide isolation level, which 6.x dropped for such a listener.
- **The Kafka client logs through `ILogger`.** librdkafka wrote its diagnostics to stderr unless you routed them with `SetLogHandler` / `SetErrorHandler`, which are gone with Confluent.Kafka. Wolverine now hands the host's `ILoggerFactory` to every Dekaf producer, consumer and admin client (GH-6001), so lost connections, unreachable brokers, authentication failures, rebalances and producer retries are logged under categories starting with `Dekaf` (for example `Dekaf.Networking.ConnectionPool` and `Dekaf.Producer.KafkaProducer`). Filter that prefix to tune them. A `ConfigureXBuilders(b => b.WithLoggerFactory(...))` call still replaces it.
- **`ConfigureProducerBuilders()`, `ConfigureConsumerBuilders()` and `ConfigureAdminClientBuilders()` add up.** Each call now runs after the earlier ones instead of replacing them (GH-5999), so separate pieces of configuration, such as connection settings in one place and a partitioner in another, all apply. A broker-per-tenant cluster's own builder callbacks run after the ones it inherits from the default cluster.
- **Offsets are committed by the listener's consume loop.** Handlers queue each finished offset, and the loop commits or stores them before it next polls, at least once a second. `CommitMode.PerMessage` therefore commits shortly after a message finishes rather than before its completion returns, and a pass commits every partition that advanced in one call. `BatchInterval` now commits as soon as its interval passes, instead of waiting for the next message to finish. When partitions are revoked, the offsets finished on them are committed before they are handed to another consumer.
- **A rebalance waits for the messages still running on the partitions it moves.** librdkafka served a rebalance from inside the poll, so an inline listener gave a partition up only once its running handler returned. Dekaf revokes on its heartbeat path, which in the 7.0 release candidates let the partition go at once, and the next owner ran the same record at the same time. The revoking node now waits for the revoked partitions' running messages, inline or buffered, up to `DrainTimeout` and never more than 30 seconds, then commits them. One still running after that is logged as a warning and redelivered to the next owner (GH-6228).
- **`OffsetCommitMode.Auto` stores offsets after processing.** The offset of a record becomes committable once the listener asks for the next record, instead of when the record is delivered. Inline listeners, and durable listeners receiving one record at a time, now redeliver their in-flight record after a crash instead of losing it. Buffered listeners and durable micro-batches ask for the next record before processing finishes, so they behave as before.
- **A retry-tier record that is not due yet only holds back its own partition.** The listener pauses that partition and rewinds it to the record until the record's delay has passed, rather than waiting inside the consume loop, so the other partitions the consumer owns keep flowing.
- **Producers are shared per cluster.** Every topic without its own producer options, the dead letter topic and the retry-tier topics share one producer per cluster, and each broker-per-tenant cluster gets its own. Topics that share a producer share its send buffer, so a topic that fills it can slow sends to the others; give a topic its own options with `ConfigureProducer(...)` to keep it separate. Producers are flushed and disposed with the transport, not with each sender.
- **Health checks read the live Kafka clients.** The transport health check reports from the connection status of the running consumers and producers: Unhealthy when none has a live broker connection, Degraded when some have none or a producer's send buffer is full. It only falls back to an admin-client probe before any client has connected. Endpoint health reports consumer lag as the broker queue depth.
- **Each listener derives its own `group.instance.id` from a node-wide `UseStaticMembership(...)`.** In 6.x every listener without consumer options of its own joined the transport's group with the node-wide id itself, so with two or more such listeners the broker refused all but one with `UNRELEASED_INSTANCE_ID` and the others never consumed. Each now uses `{node id}-{endpoint name}` (GH-6109). A node with a single such listener changes its id once at the upgrade, so the old static member keeps its partitions until the broker's session timeout evicts it. A listener's own `UseStaticMembership(...)` is used as given.
- **A listener whose consumer stopped for good is rebuilt.** librdkafka kept retrying after an authentication failure or an error of the consumer group, such as `GroupAuthorizationFailed`; a Dekaf consumer stops fetching for good. After three such failures in a row, Wolverine rebuilds the listener with a new consumer: 5 seconds later, doubling with each rebuild that does not help, up to 2 minutes (GH-6128). The back-off is counted per cluster, and only a consumer that delivers a record, or polls without the error for 2 minutes, starts it over. Under broker-per-tenant, only the failing cluster's listener is rebuilt; the default cluster's and the other tenants' consumers keep running. The transport health check reports Degraded while a listener waits for its rebuild (GH-6227).
- **Fetch errors for a single partition do not stop the consumer.** `TopicAuthorizationFailed`, `ClusterAuthorizationFailed`, `UnsupportedCompressionType`, `UnsupportedVersion` and an out-of-range position under `AutoOffsetReset.None` (`OffsetOutOfRange`) are thrown for the partition they concern, as from the Java consumer's `poll()`. The consumer and its other partitions go on, and the partition is fetched again after its backoff, so the error is logged again until its cause is fixed (an ACL granted, the group's offset reset). A rebuild cannot fix them, so they do not trigger one (GH-6227).
- **`resources check` reads topic metadata instead of producing into the topics.** It used to write a `ping` record into every application topic and, under `auto.create.topics.enable`, created a missing topic with the broker's defaults. It now asks the admin client whether each topic exists, with topic auto-creation off, and also checks the topics of a consume-only application (GH-6132).
- **A latched sender's resume probe writes nothing into the topic.** After an outage, the probe that decides whether to resume a Kafka sender produced the same `ping` record into the application's topic, and the batched sender reported "resumed" whether or not the broker took it. It now reads the topic's metadata, with auto-creation off, and resumes the sender only once the cluster answers (GH-6229).
- **`kafka-replay` starts the application with its external listeners disabled.** It used to replay on a host that never started, so no handler ran and compressed topics could not be read, while it reported every record as replayed. `ReplayKafkaTopicAsync()` on a host that has not started now throws (GH-6126). For a `DurabilityMode.Solo` application, the command's host starts without Solo's node agents and under a node number of its own, so it no longer releases the running application's inbox and outbox rows (GH-6226). For a `DurabilityMode.Balanced` application, it joins the cluster as a node with no workloads, so the leader no longer moves agents and exclusive listeners onto it while it runs, and it no longer takes the leadership (GH-6242).
- **A replay never creates the topic it reads.** `ReplayKafkaTopicAsync()` and `kafka-replay` ask for the topic's metadata with auto-creation off, so a missing or misspelt topic fails the replay with an `InvalidOperationException` instead of being created by a broker with `auto.create.topics.enable` (GH-6102). <!-- Jeremy to review -->

### Async serializers are awaited when sending

Wolverine now awaits `IAsyncMessageSerializer.WriteAsync` (the schema registry serializers, encryption, claim checks) when it batches outgoing messages, rather than calling the synchronous `Write`. For a durable message the serialization runs when the message is published, before it is written to the outbox, so the outbox write does not block on an async serializer. A serializer failure, such as an unreachable schema registry, now fails the handler that published the message and goes through its error policies, rather than surfacing later when the outbox is flushed.

### A full durable local queue no longer holds the publisher

A durable local queue keeps up to 10,000 messages in memory. In 6.x, once its handlers fell that far behind, publishing another message to it waited for room. That included the flush after a transaction committed, so an HTTP request could stay open after its changes were already saved, and a client could time out and retry work that had succeeded.

In 7.0 the publisher never waits on the queue. When the queue is full, the message is written to the inbox owned by any node instead of this one, and it stays there until the durability agent recovers it into the queue, which happens once the queue drains below its `BufferingLimits`. The queue stops taking new messages directly at 10,000 and starts again once it has drained to its `BufferingLimits.Restart`. Nothing changes for a queue that never fills.

Two things to know:

- Messages that waited in the inbox can run after messages published later. If you rely on the order of a sequential local queue under that kind of load, look at partitioned or global partitioned messaging instead.
- Recovery runs on the durability agent's schedule, `DurabilitySettings.ScheduledJobPollingTime`, so a message that waited in the inbox starts up to that long after the queue has room.

### Disposal and receive loop changes for transport authors (BREAKING)

These only affect code that builds custom transports or drives Wolverine's sending and listening agents directly:

- `BatchedSender`, `InlineSendingAgent` and `ListeningAgent` are `IAsyncDisposable` only; replace `Dispose()` calls with `await DisposeAsync()`. Wolverine now also disposes senders and sender protocols that are only `IAsyncDisposable`.
- `ISenderRequiresCallback` no longer extends `IDisposable`.
- `BackgroundReceiveLoop.UsesBlockingIteration` is removed. Kafka was its only user, and its consumer is now async. A transport whose client only offers a blocking receive should run that receive on its own thread rather than inside the loop's iteration.
- `TransportBase.BuildHealthCheck(IWolverineRuntime)` is now `virtual` (GH-5963). A transport deriving from `TransportBase` that declares its own `BuildHealthCheck` has to mark it `override`, or it hides the base method (warning CS0114) and Wolverine's health checks never see it.

---

### Defaults that changed in 7.0: `RestoreV6Defaults()`

To take Wolverine 7 without its new runtime defaults, call `opts.RestoreV6Defaults()` once at the top of your
`UseWolverine` lambda:

```csharp
builder.Host.UseWolverine(opts =>
{
    opts.RestoreV6Defaults();
    // … the rest of your configuration
});
```

That puts back the Wolverine 6.x value of every default in the table below, including the ones that belong to
Wolverine.Http, the transports and the message stores, wherever in your configuration those are set up. Anything you
set explicitly still wins. Treat it as a temporary step: remove the call, then adopt each new default when you are
ready for it.

`RestoreV5Defaults()` is gone in 7.0. The one 6.0 default it covered, `ServiceLocationPolicy.NotAllowed`, is the 6.x
value, so `RestoreV6Defaults()` leaves it alone. If you still call `RestoreV5Defaults()`, replace it with
`opts.ServiceLocationPolicy = ServiceLocationPolicy.AllowedButWarn;`.

<!-- Every 7.0 default flip adds a row here. `Restore test` names the test class proving that RestoreV6Defaults()
     puts the 6.x value back; CoreTests.restore_v6_defaults_tests checks every row against it. -->

| Setting | 6.x | 7.0 | Opt-out | Restore test |
|---|---|---|---|---|
| `WolverineHttpOptions.RejectUnparseableQueryValues` | `false`: an unparseable query string value binds the parameter's default | `true`: it answers 400 with ProblemDetails | `opts.RejectUnparseableQueryValues = false` in `MapWolverineEndpoints()` | `restore_v6_http_defaults` |
| `WolverineHttpOptions.MapConcurrencyFailuresToConflict()` | off: a concurrency failure escapes as a 500 | on for the transactional endpoints: 409 with ProblemDetails, advertised in OpenAPI (under Marten 9.x, the exclusive-lock failure only with `MapMartenConcurrencyFailuresToConflict()`). From 7.2 every endpoint answers 409, see `AnswerConcurrencyFailuresOnEveryEndpoint` | `opts.DoNotMapConcurrencyFailuresToConflict()` in `MapWolverineEndpoints()` | `restore_v6_http_defaults` |
| `WolverineHttpOptions.MapUnknownTenantToNotFound()` | off: `UnknownTenantIdException` escapes as a 500 | on for the tenanted endpoints: 404 with ProblemDetails, advertised in OpenAPI | `opts.DoNotMapUnknownTenantToNotFound()` in `MapWolverineEndpoints()` | `restore_v6_http_defaults` |
| `WolverineHttpOptions.ApplyCorrelationIdHeaderToAllEndpoints` | `false` | `true`: the `X-Correlation-ID` header reaches every endpoint, and the events it appends | `opts.ApplyCorrelationIdHeaderToAllEndpoints = false` in `MapWolverineEndpoints()` | `restore_v6_http_defaults` |
| `WolverineHttpOptions.RejectUnparseableHeaderValues` | `false`: an unparseable `[FromHeader]` value binds the parameter's default | `true`: it answers 400 with ProblemDetails, matching `RejectUnparseableQueryValues` | `opts.RejectUnparseableHeaderValues = false` in `MapWolverineEndpoints()` | `restore_v6_http_defaults` |
| `WolverineHttpOptions.RejectNullRequestBodies` | `false`: a non-nullable body sent as JSON `null` binds null and the endpoint runs | `true`: it answers 400 with ProblemDetails, as an empty body does (422 from 7.2) | `opts.RejectNullRequestBodies = false` in `MapWolverineEndpoints()` | `restore_v6_http_defaults` |
| `WolverineHttpOptions.InvalidRequestBodyStatusCode` | `400`: a malformed, empty or wrong-typed JSON body answers 400 with ProblemDetails | `422` from 7.2 (400 in 7.0 and 7.1), described in OpenAPI on every endpoint that reads a JSON body | `opts.InvalidRequestBodyStatusCode = 400` in `MapWolverineEndpoints()` | `http_status_defaults_6619` |
| `WolverineHttpOptions.ApplyGlobalErrorPolicies` | off: the application-wide `opts.Policies.OnException()` rules never apply to an HTTP endpoint | `true` from 7.2 (GH-6575): they apply to every endpoint after the HTTP-specific ones, within its `RetryBudget`, so a global retry rule now retries a request | `opts.ApplyGlobalErrorPolicies = false` in `MapWolverineEndpoints()` | `restore_v6_global_error_policies_6772` |
| `WolverineHttpOptions.OpenApiNaming` | `GeneratedFileNames`: the generated code file name (`POST_orders`) is the OpenAPI `operationId`, `summary` and `description` of an endpoint that names none of them, and the class's full name its default tag | `HandlerNames`: the `operationId` comes from the handler method (`Search`, `PlaceOrderEndpoint_Post`), there is no summary or description unless the endpoint supplies one, and the default tag is the class name. Only the OpenAPI document changes | `opts.OpenApiNaming = OpenApiNamingStyle.GeneratedFileNames` in `MapWolverineEndpoints()` | `restore_v6_openapi_names` |
| FluentValidation ProblemDetails for HTTP (`WolverineFx.Http.FluentValidation`) | off unless `UseFluentValidationProblemDetailMiddleware()` is called as well as `UseFluentValidation()` | on wherever `UseFluentValidation()` is called: a failed validator answers 400 with `ValidationProblemDetails`. `UseFluentValidationProblemDetailMiddleware()` still works and is no longer needed | `opts.DoNotUseFluentValidationProblemDetailMiddleware()` in `MapWolverineEndpoints()` | `restore_v6_http_defaults` |
| `WolverineOptions.EnableRelayOfUserName` | `false` | `true`: the authenticated HTTP user is relayed onto the message context, the outboxed Marten, Polecat or Fisher session, and **the `user-name` header of every message sent, to every transport**. `WolverineHttpOptions.UserNameClaimType` names the claim when `Identity.Name` is null | `opts.EnableRelayOfUserName = false` | `restore_v6_defaults_tests` |
| `PushReceiverOptions.DeduplicateWithInbox` | `false` | `true` when the application has a message store | `o.DeduplicateWithInbox = false` in `MapWolverinePushReceiver()` | `push_receiver_5016` |
| `BrokerTransport.TenantedIdBehavior` (RabbitMQ, Azure Service Bus, SQS, SNS, Kafka, GCP Pub/Sub, Redis, NATS; also MQTT, MQTT 5 and Pulsar) | `FallbackToDefault`: a message for an unregistered tenant id goes to the default broker, and one received with an unregistered tenant id is handled as that tenant | `DeadLetterUnknownTenants`: it goes to dead letter storage and is sent nowhere, and one received with an unregistered tenant id is dead lettered | `.TenantIdBehavior(TenantedIdBehavior.FallbackToDefault)` (`ConfigureMultiTenancy(...)` on Redis and NATS) | `restore_v6_broker_tenancy_defaults` |
| `NatsTransportConfiguration.TrustTenantIdHeader` | `true`: a tenant-aware listener takes the tenant from the `tenant-id` header | not trusted: the tenant comes from the connection or subject prefix the message arrived on | `nats.TrustTenantIdHeader = true` | `NatsTenantIdHeaderTests` |
| `WolverineGrpcOptions.TrustTenantIdHeader` (`WolverineFx.Grpc`) | trusted: with no tenant detection configured, the server takes the tenant from the client's `tenant-id` metadata header, in the propagation interceptor and in the generated service wrappers | not trusted: with no detection configured the header is ignored. Configure detection explicitly (`grpc.TenantId.IsRequestHeaderValue("tenant-id")` with `AssertExists()`, or `IsClaimTypeNamed(...)`) | `grpc.TrustTenantIdHeader = true` in `AddWolverineGrpc()` | `tenant_detection_codegen_tests` |
| `DurabilitySettings.MessageDeduplicationMode` | `None`: no deduplication table | `CompareByHash`: every message store provisions `wolverine_deduplication_hashed` and its cleanup job | `opts.Durability.MessageDeduplicationMode = MessageDeduplicationMode.None` | `restore_v6_defaults_tests` |
| `DurabilitySettings.EnableDeduplicatedResponses` | `false` | `true`: every message store provisions `wolverine_deduplicated_responses` and its cleanup job | `opts.Durability.EnableDeduplicatedResponses = false` | `restore_v6_defaults_tests` |
| `DurabilitySettings.AlwaysProvisionOptionalSchemaObjects` | not there (new in 7.0; `EnableOutgoingTimestampIndex` is removed): the inbox/outbox `timestamp` columns only exist with `InboxStaleTime`/`OutboxStaleTime`, `wolverine_nodes.load_factor` only with `CapacityAwareAssignment`, and the outbox stale index only with `EnableOutgoingTimestampIndex` | `true`: the relational stores always create all four, a one-time additive migration on first start; reading and writing them stays opt-in | `opts.Durability.AlwaysProvisionOptionalSchemaObjects = false` | `restore_v6_defaults_tests` |
| `DurabilitySettings.CompressAgentCommands` | `false`: agent commands travel under the plain intrinsic content type | `true`: agent commands are gzipped under `binary/wolverine+gzip`. **Every node in the cluster must run 6.44 or later before the first 7.0 node starts**; a node older than 6.44 rejects the command and stops taking agent assignments | `opts.Durability.CompressAgentCommands = false` | `restore_v6_defaults_tests` |
| `BatchingOptions.GroupByGroupId()` for a batched message type in a partitioned topology | off unless the batch executes on the topology's local slots: a batch envelope has no group id and draws a random slot downstream | on whenever the element type is in a partitioned topology (`GlobalPartitioned`, `PublishToPartitionedLocalMessaging` or a sharded listener topology), including with `ExecuteOnDedicatedLocalQueue()` or a named queue. Non-partitioned batching and a custom `IMessageBatcher` are unchanged | `batching.DoNotGroupByGroupId()` in `BatchMessagesOf<T>()` | `core_default_flips_5200` |
| `AmazonSqsQueue.ExtendVisibilityWhileHandling` (SQS `ProcessInline()` listeners) | `false`: the visibility timeout is set once on receive, and the later messages of a batch that outlives it are redelivered while still being handled | `true`: the visibility of every unsettled message in the batch is extended every half `VisibilityTimeout`. Needs the `sqs:ChangeMessageVisibility` IAM permission | `.DoNotExtendVisibilityWhileHandling()` on the listener | `inline_visibility_heartbeat_4019` |
| `KafkaProducerOptions.EnableIdempotence` | off: Confluent.Kafka producers were not idempotent unless `UseIdempotentProducer()` | on: Dekaf's idempotent producer (`acks=all`). `Acks.None` or `Acks.Leader` stops the host unless idempotence is off | `kafka.DisableIdempotentProducer()`, or `.DisableIdempotentProducer()` on a topic | `kafka_idempotent_producer_default_5201` |
| `KafkaProducerOptions.Partitioner` | librdkafka's `consistent_random`: CRC32 of the key | Dekaf's default: murmur2 of the key, as the Java client does. **Most keys land on a different partition after the upgrade**; see [Kafka behaviour changes](#kafka-behaviour-changes) | `kafka.ConfigureProducers(p => p.Partitioner = PartitionerType.ConsistentRandom)` | `kafka_client_builders_5999_6000_6001` |
| `RabbitMqQueue.DrainWaitForPrefetch` | `false`: a stopping listener cancels without waiting, and the broker redelivers its prefetched deliveries | `true`: the listener waits for its prefetched deliveries, bounded by `DrainTimeout`, before closing the channel | `.DoNotDrainWaitForPrefetch()` on the listener | `drain_wait_for_prefetch_turned_off` |
| `EnableDeterministicQueueOrdering` (PostgreSQL, SQL Server, MySQL, Oracle and SQLite transports) | off: new queue tables are dequeued in timestamp order alone | on for **new** queue tables: a `queue_order` identity column and indexes (an index over the rowid on SQLite) break timestamp ties. Existing tables keep their layout; see [queue tables](#new-queue-tables-get-deterministic-ordering-and-sql-server-s-throughput-layout) | `.DisableDeterministicQueueOrdering()` on the persistence registration | `queue_tables_new_only` |
| `SqlServerTransport.OptimizeQueueThroughput` | off: new SQL Server queue tables get the classic layout | on for **new** queue tables: the throughput layout, a clustered `seq` identity. Existing tables keep their layout | `.UseClassicQueueLayout()` on the persistence registration (explicit, so it also rebuilds existing throughput tables) | `queue_tables_new_only` |
| `JasperFxOptions.Production.GeneratedCodeMode` / `AssertAllPreGeneratedTypesExist` (Wolverine hosts) | `Dynamic` / `false`: a Production application compiles its handlers and HTTP endpoints at runtime, which needs `WolverineFx.RuntimeCompilation` | `Static` / `true`: a Production application loads pre-generated code, and fails at startup naming any type that is missing. Only when `UseWolverine()` is present, and not in a process with a test framework loaded; JasperFx's own default, and so a Marten, Polecat or Fisher application without Wolverine, is unchanged. See [deploying 7.0 to production](#deploying-7-0-to-production) | `services.CritterStackDefaults(x => x.Production.GeneratedCodeMode = TypeLoadMode.Dynamic)` | `restore_v6_defaults_tests` |
| `DurabilitySettings.AlwaysMakeScheduledMessagesDurable` | `false`: a message scheduled to a buffered (non-durable) local queue waits in the in-process scheduler and is lost on restart | `true`: with a message store it is stored in the inbox as Scheduled and run by the scheduled message poller. Without a message store nothing changes and nothing is logged. See [durability defaults](#scheduled-messages-dead-letter-expiration-and-stale-times-in-7-0) | `opts.Durability.AlwaysMakeScheduledMessagesDurable = false` | `restore_v6_defaults_tests` |
| `DurabilitySettings.DeadLetterQueueExpirationEnabled` | `false`: database dead letters are kept until replayed or deleted | `true`: a dead letter expires `DeadLetterQueueExpiration` (10 days) after it is stored. The relational stores add the dead letter `expires` column and its index, an additive migration | `opts.Durability.DeadLetterQueueExpirationEnabled = false` | `restore_v6_defaults_tests` |
| `DurabilitySettings.InboxStaleTime` / `OutboxStaleTime` | `null` (except under `ServerlessWithOutbox`: 5 minutes / 60 seconds) | 1 hour each outside `ServerlessWithOutbox`, which keeps its own values | `opts.Durability.InboxStaleTime = null;` and `opts.Durability.OutboxStaleTime = null;` | `restore_v6_defaults_tests` |
| `DurabilitySettings.ScheduledJobMaxBatchesPerPoll` | not there: a scheduled job poll promotes one batch of `RecoveryBatchSize` due messages and waits for the next `ScheduledJobPollingTime` tick, about 20 a second per message store at the defaults | `100`: a poll keeps taking batches while each comes back full, until it runs out of due messages, batches or `ScheduledJobPollingTime`, or a local queue it fed is full. See [draining a burst of due messages](/guide/durability/leadership-and-troubleshooting#draining-a-burst-of-due-messages) | `opts.Durability.ScheduledJobMaxBatchesPerPoll = 1;` | `restore_v6_defaults_tests` |
| `DurabilitySettings.OutboxRecoveryMaxPagesPerPass` | not there (new in 7.3): outbox recovery sends one page of `RecoveryBatchSize` envelopes per destination and waits for the next `ScheduledJobPollingTime` tick, about 20 a second per destination at the defaults | `100`: a pass keeps taking pages while each comes back full, until it runs out of pages, of `ScheduledJobPollingTime`, or the sending agent latches; it waits while the agent holds `OutboxRecoveryMaxInFlight` (1,000) envelopes. See [draining a recovery backlog](/guide/durability/leadership-and-troubleshooting#draining-a-recovery-backlog) | `opts.Durability.OutboxRecoveryMaxPagesPerPass = 1;` | `restore_v6_defaults_tests` |
| `DurabilitySettings.InboxRecoveryMaxPagesPerPass` | not there (new in 7.3): the relational stores (and Marten, Polecat, Fisher, EF Core) took inbox pages while the listener had room, up to the count their poll saw, with no page limit, and stopped as soon as the listener was full until the next `ScheduledJobPollingTime` tick; RavenDB and CosmosDB took one page per pass | `1000`: a pass keeps taking pages while each comes back full, waiting within `ScheduledJobPollingTime` for a full listener to come down to its `BufferingLimits.Restart`, for every store. See [draining a recovery backlog](/guide/durability/leadership-and-troubleshooting#draining-a-recovery-backlog) | `RestoreV6Defaults()` reads `null` (no page limit) for the relational stores and one page per pass for RavenDB and CosmosDB; set `opts.Durability.InboxRecoveryMaxPagesPerPass` to choose for every store | `restore_v6_defaults_tests` |
| `DurabilitySettings.ProvisionInboxStaleTimeIndex` | not there (new in 7.4): no index on the inbox's stale clock, so each page of a `ServerlessWithOutbox` durability pass's inbox recovery, and its count, read the whole inbox | `true` under `ServerlessWithOutbox` from 7.4: PostgreSQL, SQL Server and SQLite add `idx_wolverine_incoming_envelopes_stale`, a schema migration on first start. `false` in every other mode, and MySQL and Oracle get no index. See [the inbox stale index](/guide/serverless#the-inbox-stale-index) | `opts.Durability.ProvisionInboxStaleTimeIndex = false;` (`RestoreV6Defaults()` turns it off unless you set it). Turning it off never drops an index that already exists | `inbox_stale_time_index_defaults_6894` |

### Deploying 7.0 to production

In 7.0 a Wolverine application in the `Production` profile (any environment that isn't `Development`, unless you
changed `DevelopmentEnvironmentName`) loads **pre-generated code** by default: `TypeLoadMode.Static` with
`AssertAllPreGeneratedTypesExist = true` (GH-5523, from #5344). It covers every chain Wolverine generates code for:
message handlers, HTTP endpoints, gRPC services and the Marten, Polecat and Fisher aggregate and saga chains. The
`Development` profile still compiles at runtime.

Wolverine sets this on JasperFx's `Production` profile only when `UseWolverine()` is present. The shared JasperFx
default is unchanged, so a Marten, Polecat or Fisher application that doesn't use Wolverine behaves exactly as before.
Any value you set yourself wins, whether with [`CritterStackDefaults()`](https://shared-libs.jasperfx.net/configuration/critter-stack-defaults)
or on `opts.CodeGeneration.TypeLoadMode`. See [Static mode](https://shared-libs.jasperfx.net/codegen/cli#static) in the
JasperFx documentation for how pre-generated code is loaded.

**Before the first 7.0 deploy**, generate the code as part of the build and compile it into the application:

```bash
dotnet run -- codegen write
```

Commit the output (by default under `Internal/Generated`) or run the command in CI before `dotnet publish`. Static mode
doesn't need Roslyn, so a production build can drop `WolverineFx.RuntimeCompilation`. See
[working with code generation](/guide/codegen).

If a type is missing, because the command wasn't run or the code is stale, the application **fails at startup** with a
`MissingPreBuiltTypesException`. The error names every missing handler type or HTTP route and tells you how to fix it.
In 6.x the same deploy started and compiled the code at runtime.

To keep compiling at runtime in production instead, do either of these:

```csharp
// Everything 6.x did, including this
builder.Host.UseWolverine(opts => opts.RestoreV6Defaults());

// Or just this setting
builder.Services.CritterStackDefaults(x => x.Production.GeneratedCodeMode = TypeLoadMode.Dynamic);
```

Either way, keep the `WolverineFx.RuntimeCompilation` package reference.

::: tip Test hosts are left alone
`Host.CreateDefaultBuilder()` without `DOTNET_ENVIRONMENT` runs in the Production environment, which is where most
integration tests build their hosts. So Wolverine doesn't apply this default in a process that has a test framework
loaded (xUnit, NUnit, MSTest, TUnit or Microsoft.Testing.Platform), and it logs that at startup. Tests keep compiling at
runtime as they did in 6.x. To test the pre-generated code itself, set the mode explicitly in that test host.
:::

<!-- Jeremy to review -->
The command line is affected too. A plain `dotnet run -- describe` (or `saga-flow`, or `capabilities`) in a project
with no `launchSettings.json` runs in Production, so it stops with `MissingPreBuiltTypesException` until the code has
been generated. Run those diagnostics with `--environment Development`. `help`, `codegen`, `wolverine-diagnostics`,
`event-model`, `describe-event-model`, `scaffold` and `openapi` don't need the generated code. See
[running the commands outside Development](/guide/command-line#running-the-commands-outside-development).

### Runtime-async and ReadyToRun on .NET 11 <Badge type="tip" text="7.1" />

On `net11.0`, Wolverine's own assemblies are compiled with the C# *runtime-async* feature, and so is the handler code
Wolverine compiles at runtime (`opts.CodeGeneration.UseRuntimeAsync` is `true`). See
[runtime-async on .NET 11](/guide/codegen#runtime-async-on-net-11). Nothing changes on `net10.0`.

JasperFx, Marten 10, Polecat 6 and Fisher 2 ship their `net11.0` assemblies **without** runtime-async, because crossgen2
failed on their runtime-async methods when an application published with `PublishReadyToRun=true` (JasperFx/jasperfx#1338,
JasperFx/marten#6222). Wolverine's assemblies were checked for 7.1 (GH-6393) and crossgen2 compiles them, so Wolverine
keeps runtime-async on. A ReadyToRun publish of a `net11.0` Wolverine application works with no extra settings, and
Wolverine's CI publishes a ReadyToRun smoke application on every change to keep it that way.

If a future SDK's crossgen2 does reject an assembly, the publish fails with an error that names a method in it. Leave that
one assembly out of ReadyToRun compilation; it is still JIT compiled at runtime and works as before:

```xml
<ItemGroup>
  <!-- Leave one assembly out of ReadyToRun if crossgen2 fails on it -->
  <PublishReadyToRunExclude Include="Wolverine.dll" />
</ItemGroup>
```

If you build Wolverine from source, `-p:WolverineRuntimeAsync=false` compiles its `net11.0` assemblies without
runtime-async, as the stores do. The generated handler code has its own switch, `opts.CodeGeneration.UseRuntimeAsync`.
It only affects code compiled at runtime, so it has nothing to do with ReadyToRun.

### Wolverine.Http defaults that changed in 7.0

Eleven Wolverine.Http defaults flipped in 7.x (GH-5195, GH-5520, GH-5976, GH-6291, GH-6575, GH-6619). They are the rows
of the table above that name `WolverineHttpOptions`, `PushReceiverOptions` or FluentValidation ProblemDetails, and
`RestoreV6Defaults()` puts back all eleven. The user name relay, a core setting, is [below](#the-user-name-travels-with-every-message-by-default).

- **Strict query string binding.** A query string value that is present but cannot be parsed, such as `?page=abc` on an
  `int page` parameter, now answers 400 with a ProblemDetails naming the parameter, as MVC and minimal APIs do. In 6.x it
  bound the parameter's default value and the request went ahead. A missing value still binds the default in both
  modes. See [query string binding](/guide/http/querystring). Before 7.3, F# code generation did not support strict
  binding, so an application that pre-generated F# code for an endpoint with a parsed query string parameter had to set
  `RejectUnparseableQueryValues = false`. From 7.3 the generated F# answers 400 the same way.
- **Strict header binding.** A `[FromHeader]` value that is present but cannot be parsed, such as `x-count: abc` on
  an `int` parameter, now answers 400 with a ProblemDetails naming the header, matching query string binding. In 6.x it
  bound the parameter's default value. A missing header still binds the default, and `string` headers are never
  rejected. Before 7.3, an application that pre-generated F# code for an endpoint with a parsed header parameter had to
  set `RejectUnparseableHeaderValues = false`; from 7.3 the generated F# answers 400 too. See [headers](/guide/http/headers).
- **A JSON `null` body is refused.** A non-nullable body parameter, or a non-nullable `[FromBody]` member of an
  `[AsParameters]` type, sent as the JSON literal `null` now answers 400 (422 from 7.2) with ProblemDetails, as an empty body already
  did and as minimal APIs and MVC do. In 6.x the endpoint ran with a null body, and the validation middleware threw on
  it. A nullable body still binds null, and so does a body declared where nullable reference types are disabled. See
  [optional request bodies](/guide/http/json#optional-request-bodies).
- **FluentValidation ProblemDetails is automatic.** With `WolverineFx.Http.FluentValidation` referenced, calling
  `UseFluentValidation()` now also applies the HTTP validation middleware, so an endpoint whose request type has a
  validator answers 400 with `ValidationProblemDetails` when it fails. `UseFluentValidationProblemDetailMiddleware()`
  is no longer needed; it still works, and the middleware is applied once either way. With
  `ExtensionDiscovery.ManualOnly`, call `UseFluentValidationProblemDetail()` in `UseWolverine()` as before. See
  [validation](/guide/http/validation).
- **Concurrency failures answer 409.** The commit-time concurrency failures (`JasperFx.ConcurrencyException` and
  everything deriving from it, which since JasperFx 3.0 includes `JasperFx.Events.StreamLockedException`, plus
  `JasperFx.Events.ExistingStreamIdCollisionException` from a `StartStream` whose id is already taken) on a
  transactional endpoint, including one a policy such as `AutoApplyTransactions()` makes transactional (GH-5985), now
  answer 409 with ProblemDetails instead of escaping as a 500, and the OpenAPI document
  advertises the 409. If you call `MapConcurrencyFailuresToConflict()`, `MapMartenConcurrencyFailuresToConflict()` or
  `MapPolecatConcurrencyFailuresToConflict()` yourself, your call replaces the default, so a custom filter or
  ProblemDetails factory still applies. Marten 10, Polecat 6 and Fisher 2 all throw the shared JasperFx.Events types,
  so the default covers every store with one mapping. See [exception handling](/guide/http/exception-handling).
- **An unknown tenant answers 404.** An `UnknownTenantIdException` on an endpoint marked `[RequiresTenant]` or
  `[MaybeTenanted]` now answers 404 with ProblemDetails instead of escaping as a 500. A *missing* tenant id still
  answers 400.
- **The correlation id reaches every endpoint.** The request's `X-Correlation-ID` header is now applied wherever an
  endpoint's message context is created, so the events an endpoint appends record the caller's correlation id, not
  just the messages it sends. See [middleware](/guide/http/middleware).
- **OpenAPI names come from the handler.** See [below](#openapi-operation-ids-summaries-and-tags-in-7-0).
- **Push receivers deduplicate with the inbox.** When the application has a message store, a push receiver now claims
  each message id in the durable inbox, so a redelivery is recognized instead of run again. See
  [serverless](/guide/serverless).
- **A bad request body answers 422.** From 7.2 a malformed, empty or wrong-typed JSON body answers 422 with
  ProblemDetails instead of 400 (GH-6619). See [exception handling](/guide/http/exception-handling).
- **Global error policies apply to HTTP endpoints.** From 7.2 the application-wide `opts.Policies.OnException()` rules
  apply to every HTTP endpoint too, after its HTTP-specific ones (GH-6575). In 6.x they only applied to message handlers,
  so a global rule such as `opts.Policies.OnException<TimeoutException>().RetryTimes(3)` now retries the HTTP request as
  well. To keep the 6.x behaviour, set `opts.ApplyGlobalErrorPolicies = false` in `MapWolverineEndpoints()`, or call
  `RestoreV6Defaults()`. See [error policies on HTTP endpoints](/guide/http/exception-handling#error-policies-on-http-endpoints).

Three more changes in Wolverine.Http are not covered by `RestoreV6Defaults()`. A `[DeduplicatedWithResponse]` endpoint on Marten that
returns `UpdatedAggregate` or `UpdatedAggregate<T>` and claims inside its transaction, with `ClaimInTransaction = true`
or through `DefaultClaimInTransaction`, now does claim inside the transaction (GH-5721). Wolverine builds the aggregate
before the commit with Marten's `ProjectLatestForCommit()`. In 6.x the endpoint fell back to claim-and-release, or
failed under `ThrowWhenClaimInTransactionFallsBack`. Under `EventAppendMode.Quick` it still falls back. See
[returning the updated aggregate](/guide/http/deduplication#returning-the-updated-aggregate).

A stream that does not exist answers 404 on an HTTP endpoint whatever the expected version (GH-5983). An endpoint of
the aggregate handler workflow that carries an expected version now loads the stream without it and checks the
version after its missing aggregate handling, so a required aggregate whose stream does not exist answers 404 (or what
its `OnMissing` asks for). In 6.x the load failed first with a `ConcurrencyException`, which answered 500, or 409
with `MapConcurrencyFailuresToConflict()`. An existing stream at another version still answers 409, and message handlers
still fail with a `ConcurrencyException`. 6.66 shipped this as an opt-in,
`opts.EntityDefaults.CheckExpectedVersionAfterMissingAggregate = true`; 7.0 has no such setting, so delete the line.
See [overriding version discovery](/guide/http/marten#overriding-version-discovery).

On .NET 11, form data, file upload and multipart endpoints require antiforgery validation by default (GH-5147), as
Minimal API's do. ASP.NET Core 11 brings its own CSRF protection middleware, so this needs no setup and no tokens:
same-origin browser requests and non-browser clients go through, and a cross-site browser request answers 400 with
ProblemDetails. On .NET 10 nothing changes. To keep the 6.x behaviour, call `opts.DisableAutoAntiforgeryOnFormEndpoints()`
in `MapWolverineEndpoints()`; `RestoreV6Defaults()` doesn't. See [antiforgery](/guide/http/antiforgery#net-11-on-by-default-for-form-endpoints).

On .NET 10 and .NET 11 alike, a request that fails antiforgery validation is now answered with a 400 ProblemDetails <!-- Jeremy to review -->
before anything is bound (GH-5147). In 6.x a form endpoint got an unhandled exception from reading the form (a 500),
and a JSON `[ValidateAntiforgery]` endpoint ran anyway. `[DisableAntiforgery]` wins over `RequireAntiforgeryOnAll()`,
and a `[ShortCircuit]` endpoint that requires antiforgery validation is refused at startup. See
[antiforgery](/guide/http/antiforgery).

### OpenAPI operation ids, summaries and tags in 7.0 <Badge type="tip" text="7.0" /> {#openapi-operation-ids-summaries-and-tags-in-7-0}

<!-- Jeremy to review -->

Wolverine.Http names its endpoints differently in the OpenAPI document (GH-6291), through both Microsoft.AspNetCore.OpenApi
and Swashbuckle. In 6.x an endpoint that named nothing was described like this:

```json
"post": {
  "tags": [ "OrdersApi.PlaceOrderEndpoint" ],
  "summary": "POST_orders",
  "description": "POST_orders",
  "operationId": "POST_orders"
}
```

The generated code file name was the `operationId`, the `summary` and the `description`, and an `[AcceptsContentType]`
endpoint's even carried the content type (`PUT_orders_id_receipt_application_pdf`). Client generators that name methods
after the `operationId`, such as NSwag and Refitter, generated `POST_ordersAsync()`, and Kiota put `/// POST_orders` on
every method. In 7.0 the same endpoint is:

```json
"post": {
  "tags": [ "PlaceOrderEndpoint" ],
  "operationId": "PlaceOrderEndpoint_Post"
}
```

* The `operationId` is the handler method's name (`Search`) when no other endpoint has a method of that name and it is
  more than an HTTP verb or a handler convention, otherwise the class and method names (`PlaceOrderEndpoint_Post`), with
  the namespace in front when even that collides. It is unique across the application. See
  [operation ids](/guide/http/metadata#operation-id) for the rules.
* There is no `summary` or `description` unless the endpoint supplies one, through the route attribute,
  `[EndpointSummary]`, `[EndpointDescription]` or XML comments.
* The default tag is the class name without its namespace.
* A name you chose wins, as before: `OperationId` on the route attribute, `WithName()`, `[EndpointName]` and `[Tags]`.
* The endpoint name ASP.NET Core's `LinkGenerator` resolves is **not** changed. An endpoint you did not name is still
  found by its generated code file name (`GET_orders_id`), so `LinkGenerator.GetPathByName()` calls keep working. Only the
  OpenAPI document reads the new names.

**What to do:** regenerate any client built from the document, since a generator that names its methods after the
`operationId` renames them. `HttpChain.OperationId` keeps its 6.x value (`OrdersApi.PlaceOrderEndpoint.Post`), so a
Swashbuckle `IOperationFilter` that copies it into the document, like the `WolverineOperationFilter` sample, still writes
that. To keep the 6.x names, call `opts.RestoreV6Defaults()`, or set just this:

```cs
app.MapWolverineEndpoints(opts =>
{
    opts.OpenApiNaming = OpenApiNamingStyle.GeneratedFileNames;
});
```

### The user name travels with every message by default

`WolverineOptions.EnableRelayOfUserName` is `true` from 7.0 (GH-5520); it was `false` throughout 6.x. On every HTTP
endpoint with a message context, Wolverine now copies the authenticated user (`ClaimsPrincipal.Identity.Name`) onto
`IMessageContext.UserName`, onto the outboxed Marten, Polecat or Fisher session (`LastModifiedBy` or `CurrentUserName`)
and onto the `enduser.id` tag of the request's span.

**That means the user name now travels in the `user-name` header of every message the request sends, to every
transport** (RabbitMQ, Azure Service Bus, SQS, SNS, Kafka, the database queues and the rest), and is stored with it in
the durable outbox. Downstream services see it too. If the user name is personal data that should not leave the
service, turn the relay off:

```csharp
builder.Host.UseWolverine(opts =>
{
    opts.EnableRelayOfUserName = false;
});
```

`opts.RestoreV6Defaults()` turns it off as well, and an explicit setting wins over both.

`Identity.Name` is null for some tokens, Auth0 access tokens among them, and then nothing is relayed. Name the claim
that identifies the user with `WolverineHttpOptions.UserNameClaimType`, for example `opts.UserNameClaimType = "sub";` in
`MapWolverineEndpoints()`. See [tracking the user name](/guide/http/security#tracking-user-name).

Two related behaviors need no action. `DefaultClaimInTransaction` stays opt-in. And since 6.51.2, a query string, header
or form value that is omitted binds the parameter's declared default (`int limit = 50` binds 50, not 0); that change
shipped without a flag, so there is nothing for `RestoreV6Defaults()` to restore (GH-5099).

### Broker-per-tenant tenancy is strict in 7.0

A broker is a trust boundary in 7.0 (GH-5196), and so is a gRPC call. These defaults flipped, and `RestoreV6Defaults()` puts back all of them:

- **An unknown tenant id is dead lettered, not sent to the default broker.** With tenants registered on a transport
  (`AddTenant()`), a message with no tenant id still goes to the default broker and a message for a registered tenant
  goes to that tenant's broker only. A message for a tenant id that no registered tenant matches is moved to dead
  letter storage with an `UnknownBrokerTenantException` naming the tenant id, the message type and the endpoint, and
  is sent nowhere: not to the default broker, not to another tenant's. The exception derives from
  `UnknownTenantIdException`. The dead letter goes to the **main** message store (there is no tenant database for a
  tenant nobody registered) and keeps the envelope's tenant id. With the durable outbox, a message the outbox already
  holds is removed from it once its dead letter is written, so the durability agent never sends it. With **no message
  store** there is nowhere to dead letter it, so the send throws `UnknownBrokerTenantException` instead. Tenant ids
  match exactly (ordinal, case sensitive, no trimming). Explicit `FallbackToDefault`, `TenantIdRequired` and
  `IgnoreUnknownTenants` behave as they did in 6.x. `ConfigureMultiTenancy()` on Redis and NATS no longer pins
  `FallbackToDefault` when called without an argument.
- **A received message for an unknown tenant is dead lettered too.** A tenant-aware listener stamps each tenant's own
  messages with that tenant's id, but a message that reaches the default broker can carry any tenant id in its
  header, for example from a 6.x node or from anything else that can publish there. When no registered tenant
  matches that id, the message is moved to the endpoint's dead letter queue with an `UnknownBrokerTenantException`
  of the same shape as the sending side's, instead of being handled as a tenant nobody registered. A message with no
  tenant id, or the default tenant's id, is handled as before. Tracked sessions record it as moved to the error
  queue. On NATS, with the `tenant-id` header not trusted (below), the tenant comes from the subject, and a subject
  prefix that no tenant registered arrives with no tenant id.
- **NATS does not trust the `tenant-id` header.** A tenant-aware NATS listener takes the tenant from the tenant's own
  connection, or from the subject's tenant prefix, so a producer with publish rights on tenant A's subjects can no
  longer stamp a message as tenant B. `NatsTransportConfiguration.TrustTenantIdHeader` is now a `bool?`; null means
  the default. The unused `NatsTransportConfiguration.TenantIdResolver` property and `ITenantIdResolver` interface
  were removed.
- **gRPC does not trust the `tenant-id` header either.** With no tenant detection configured on
  `WolverineGrpcOptions.TenantId`, a 6.x server took the tenant from whatever `tenant-id` metadata header the client
  sent, so any caller could choose its tenant. In 7.0 the header is ignored unless you configure detection
  explicitly, for example `grpc.TenantId.IsRequestHeaderValue("tenant-id")` with `grpc.TenantId.AssertExists()`, or a
  claim of the authenticated principal with `grpc.TenantId.IsClaimTypeNamed(...)`. Set
  `WolverineGrpcOptions.TrustTenantIdHeader = true` to trust it again, for example between your own services on a
  private network. See [gRPC multi-tenancy](/guide/grpc/multi-tenancy#trusting-the-tenant-id-header).

During a rolling upgrade, 6.x nodes in the same cluster still send unknown tenant ids to the default broker until they
are upgraded, and a 7.0 node that receives one of those messages dead letters it. Register every tenant on every node
before the first 7.0 node starts, or keep `FallbackToDefault` until the upgrade is done.

### Deduplication storage is on by default; `EnableMessageDeduplication` removed (BREAKING)

`Durability.MessageDeduplicationMode` now defaults to `CompareByHash` (it was `None`), and
`Durability.EnableDeduplicatedResponses` now defaults to `true` (it was `false`). So every message store, in every
role and tenant database, provisions the `wolverine_deduplication_hashed` and `wolverine_deduplicated_responses` tables
on the first deploy of 7.0, each with a cleanup job that runs every five minutes. Storage alone deduplicates nothing:
handlers and endpoints still opt in with `[Deduplicated]`, `[DeduplicatedWithResponse]` or
`Policies.RequireDeduplicationId()`. A `[Deduplicated]` handler now works without any extra configuration.

To keep the 6.x schema, turn either one off or call `opts.RestoreV6Defaults()`, which turns both off:

```csharp
opts.Durability.MessageDeduplicationMode = MessageDeduplicationMode.None;
opts.Durability.EnableDeduplicatedResponses = false;
```

If you provision the schema yourself (`AutoBuildMessageStorageOnStartup = AutoCreate.None`), Wolverine will not create
these tables for you. Before you deploy 7.0, run `resources setup` or `db-apply` (or call `IHost.SetupResources()`)
against every message database, including each tenant database. Otherwise, opt out as shown above. If you do
neither, the startup check still passes, because it only looks for the envelope and node tables. But the cleanup jobs,
and any handler or endpoint that uses deduplication, will then fail against the missing tables.

An explicit setting wins over both the 7.0 default and `RestoreV6Defaults()`, in either order. Registering a recurring
message still turns deduplication on, even after `RestoreV6Defaults()`, because the recurring agent relies on it.

The obsolete `Durability.EnableMessageDeduplication` flag is gone. Replace `EnableMessageDeduplication = true` with
`MessageDeduplicationMode = MessageDeduplicationMode.CompareByHash` (or just delete the line), and `false` with
`MessageDeduplicationMode = MessageDeduplicationMode.None`.

Why defaults rather than creating the tables only when something uses them (GH-5194): we checked first whether
Wolverine knows which handlers and endpoints use deduplication before it builds the storage, and it does not. A message
store decides which tables it owns when it is constructed and initialized, before handler discovery runs at startup.
The `resources setup` and `db-apply` commands build the schema without discovering handlers at all. And an HTTP
endpoint mapped from a `Startup` class can be discovered after the storage has already migrated. Creating the tables
on use would have left a pre-provisioned database without the table a `[Deduplicated]` handler needs.

### Optional message storage schema objects are always created in 7.0

Wolverine 7 always creates a handful of small, additive schema objects in the relational message stores
(PostgreSQL, SQL Server, MySQL, Oracle and SQLite), whether or not you use the feature that reads them:

* the `timestamp` column on the incoming envelope table (used by `DurabilitySettings.InboxStaleTime`)
* the `timestamp` column on the outgoing envelope table (used by `DurabilitySettings.OutboxStaleTime`)
* the index on the outgoing `timestamp` column for the `ServerlessWithOutbox` durability pass
* the nullable `load_factor` column on `wolverine_nodes` (used by `DurabilitySettings.CapacityAwareAssignment`)

Only the schema changed. Nothing reads or writes these objects unless its own setting is on, so the behavior stays
opt-in. What you get is that turning on one of those settings later is a configuration change, not a schema migration.

`DurabilitySettings.EnableOutgoingTimestampIndex` is gone, because the index is always there now. Remove the line.

What to watch for on the upgrade:

* The first Wolverine 7 node migrates the message storage. If you run with
  `AutoBuildMessageStorageOnStartup = AutoCreate.None`, apply the migration with `dotnet run -- resources setup` (or
  your own migration process) as part of the deployment, and expect a schema check to report these objects as missing
  until you do.
* Every 6.x release through 6.67.0 drops these columns again when it migrates the store on startup. Upgrade every 6.x
  node that shares the store to 6.67.1 or later before the first 7.0 node starts, or keep the older ones off the
  migration; see [6.x and 7.0 nodes on one store](#_6-x-and-7-0-nodes-on-one-store).
* On PostgreSQL the outgoing `timestamp` column defaults to `clock_timestamp()`, which is volatile, so adding it to an
  existing table rewrites that table under an exclusive lock. That's quick for a typical outbox, but if yours has a
  large backlog, migrate while it is drained.

To keep the 6.x layout, call `opts.RestoreV6Defaults()` or set
`opts.Durability.AlwaysProvisionOptionalSchemaObjects = false`. Each column is then only created when its setting is
on, and the outgoing timestamp index isn't created.

### New queue tables get deterministic ordering and SQL Server's throughput layout

The database transports (PostgreSQL, SQL Server, MySQL, Oracle and SQLite) create **new** queue tables with
deterministic ordering in 7.0 (GH-5192). On PostgreSQL, MySQL, Oracle and SQL Server that is a `queue_order` identity
column plus composite indexes. On SQLite it is an index over the rowid, with no new column. On SQL Server, new tables
also get the [throughput layout](/guide/durability/sqlserver#optimizing-queue-throughput): a clustered `seq` identity
with a unique non-clustered index on the message id.

**Existing queue tables keep the layout they have.** No migration path adds the identity column or rebuilds an existing
table: not queue setup, not `resources setup` or `db-apply`, and not the schema check. Each listener reads the layout
of the table it actually finds, per database and per tenant database. So a tenant database created before the upgrade
and one created after it work side by side. The one exception is SQLite, where existing tables gain the two indexes on
the next migration, without a rebuild.

An explicit setting still behaves as it did in 6.x, so it **does** change existing tables:

* `EnableDeterministicQueueOrdering()` adds the identity column to existing tables. On PostgreSQL and MySQL that
  rewrites the table under an exclusive lock, and on SQL Server it numbers every row.
* `OptimizeQueueThroughput()` and `UseClassicQueueLayout()` on SQL Server rebuild an existing table that is on the
  other layout, under an exclusive lock. SQL Server's layout-switch rebuild (GH-4989) now only fires when you set the
  layout explicitly, which ends the rebuild ping-pong between two applications that disagree about the default.

To keep the 6.x layout for new tables too, call `opts.RestoreV6Defaults()` (GH-5511). It turns both defaults off on
every database transport, and like the 7.0 default it never touches an existing table: one that already has the column
or the throughput layout keeps it. An explicit `EnableDeterministicQueueOrdering()` or `OptimizeQueueThroughput()` still
wins over `RestoreV6Defaults()`, in either order.

You can also turn them off one at a time: call `DisableDeterministicQueueOrdering()` on the persistence registration
(`PersistMessagesWithPostgresql(...)`, `PersistMessagesWithSqlServer(...)` and so on). Tables that already have the
column keep it. On SQL Server, `UseClassicQueueLayout()` also keeps new tables on the classic layout. Because that one
is explicit, it rebuilds any existing throughput-layout table back to classic, so drain the queues first.

To convert an existing table on purpose, follow "Converting an existing queue table" on the page for your database,
for example [SQL Server](/guide/durability/sqlserver#converting-an-existing-queue-table). Every application that
shares the queue tables has to be configured the same way.

### Agent command compression and batch grouping are on in 7.0

Two core defaults that were opt-in through 6.x are on in 7.0 (GH-5200). `RestoreV6Defaults()` turns both off
again, and an explicit setting wins either way.

**Agent commands are compressed.** `opts.Durability.CompressAgentCommands` is `true`, so the leader's agent commands
(lists of agent URIs, often thousands long) are gzipped under the `binary/wolverine+gzip` content type. Every node has
been able to read that content type since 6.44, whatever the setting, so the one rule is:

::: warning Every node must run 6.44 or later before the first 7.0 node starts
A node older than 6.44 doesn't know the compressed content type. It rejects the command rather than misreading it, and
it stops receiving agent assignments until it is upgraded. If a rolling deploy has to go straight from an older 6.x to
7.0, set `opts.Durability.CompressAgentCommands = false` until every node is on 7.0, then remove the setting.
:::

CritterWatch's agent doesn't use this wire path and isn't affected.

**Batches in a partitioned topology are grouped by group id.** When the element type of `BatchMessagesOf<T>()` belongs
to a partitioned topology (`GlobalPartitioned`, `PublishToPartitionedLocalMessaging` or a sharded listener topology),
Wolverine now calls `GroupByGroupId()` for you. Without it a batch envelope carries no group id, lands on a random
slot, and silently gives up the ordering guarantee the unbatched messages of the same type keep. 6.25 already did this
when the batch executed on the topology's local slots; 7.0 also does it when you named the execution queue, called
`ExecuteOnDedicatedLocalQueue()`, or the topology runs over an external transport. Batching outside a partitioned
topology is unchanged, and so is a batch with your own `IMessageBatcher`. To keep the tenant-only batcher, call
`batching.DoNotGroupByGroupId()`. A batch that executes on the topology's slots is still grouped, because it can only be
placed on a slot when it belongs to one group.

**The in-memory idempotency guard stays opt-in, including on `ProcessInParallelWithNativeAcks()` listeners.**
An early 7.0 build turned `WithInMemoryIdempotency()` on for native-ack listeners by default. It was taken back out
before release, because the guard acknowledges a redelivery of a message that is still being handled, and on a
broker like Pulsar that settles the message while its first delivery is in flight, so a draining node can lose it
(GH-5533). 7.0 fixes that: on a native-ack listener the guard now holds a redelivery of an in-flight message
unsettled and settles it with the original's outcome, and only acknowledges a redelivery of a message that was
already processed (see [In flight versus already processed](/guide/messaging/listeners#in-flight-versus-already-processed)).
Whether 7.x turns the guard on by default again is a separate decision.

### Scheduled messages, dead letter expiration and stale times in 7.0

Three durability settings that were opt-in through 6.x are on in 7.0 (GH-5519, from GH-5344). `RestoreV6Defaults()` puts
back all three, and an explicit setting wins over both, whichever order the two are in. A fourth, PostgreSQL inbox
partitioning, was on in the 7.0 previews and is an opt-in again in 7.0, as in 6.x; see
[PostgreSQL inbox partitioning](#postgresql-inbox-partitioning-stays-opt-in).

**Scheduled local messages are durable when there is a message store.** `AlwaysMakeScheduledMessagesDurable` is on, so
a message scheduled to a buffered local queue is stored in the inbox as Scheduled, survives a restart and is run by the
scheduled message poller instead of the in-process scheduler. The poller checks every `ScheduledJobPollingTime`, so a
message can run up to that long after its scheduled time. An application without a message store keeps in-process
scheduling, and the startup warning about a missing store is only written when you call
`opts.Policies.AlwaysMakeScheduledMessagesDurable()` (or set the property) yourself.

**Dead letters expire.** `DeadLetterQueueExpirationEnabled` is on, so a dead letter in database storage is deleted
`DeadLetterQueueExpiration` (10 days by default) after it is stored, or at its `DeliverBy` time if it has one. The
relational stores add a nullable `expires` column and an index on it to the dead letter table on the first 7.0 start.
Dead letters stored before then have no expiration and are kept. Set `DeadLetterQueueExpiration` for a longer window,
or turn the setting off to keep dead letters until they are replayed or deleted.

**Inbox and outbox stale times are 1 hour.** `InboxStaleTime` and `OutboxStaleTime` are a backstop for rows a live node
owns and has lost track of; rows of a node that died are recovered without them. Once a row is older than the stale
time, any node may take it over. 1 hour is deliberately long:

- The outbox has no heartbeat, so `OutboxStaleTime` has to be longer than any time a live node legitimately holds an
  outgoing row, such as a sender latched through a broker outage, or the message is sent twice.
- The relational stores restart the inbox clock of every row a node holds three times per `InboxStaleTime` (every 20
  minutes at 1 hour), so a long handler is not released underneath itself. A shorter value costs more of those writes.

Under `ServerlessWithOutbox` the two keep that mode's defaults of 5 minutes and 60 seconds. The `timestamp` columns
they read are already always created in 7.0 ([optional schema objects](#optional-message-storage-schema-objects-are-always-created-in-7-0)).

#### PostgreSQL inbox partitioning stays opt-in

`EnableInboxPartitioning` is off by default in 7.0, as it was in 6.x, so upgrading leaves your PostgreSQL inbox as it is.
The 7.0 previews (through 7.0.0-rc.5) turned it on for the PostgreSQL message store (GH-5519), and GH-6176 turned it off
again before 7.0: in the pre-release performance round (GH-6093), a durable local queue on PostgreSQL with the
partitioned inbox fell behind its publishers under load, and the median time from publishing a message to its handler
went from about 1 ms to about 1.4 seconds. Marking a message handled in a partitioned inbox moves its row from the
`incoming` partition to the `handled` one, which costs more than the in-place update of an unpartitioned inbox.

Partitioning is still there for an inbox that keeps a large handled history (a long `KeepAfterMessageHandling`), where
keeping those rows out of the `incoming` partition is worth that cost. See
[optimizing the message store](/guide/durability/postgresql#optimizing-the-message-store) for what turning it on
involves.

**If you ran a 7.0 preview on PostgreSQL**, its inbox was partitioned. Without `EnableInboxPartitioning = true`, the
first 7.0 start rebuilds it unpartitioned again: it copies the table aside, drops it, creates it again and copies the
rows back, in one transaction that takes an `ACCESS EXCLUSIVE` lock on the inbox first, so **every read and write of the
inbox waits until the rebuild commits**. Where one message is stored more than once, it keeps the row that supersedes
the others: the Handled row, then the Incoming one, then the Scheduled one. To keep the partitioned inbox instead, set
`opts.Durability.EnableInboxPartitioning = true`.

### Scheduling reads the registered `TimeProvider`

When the container has a `TimeProvider` registered, Wolverine 7.0 uses it as the application's clock for scheduling
(GH-6174, GH-6181). With none registered, which is the usual production setup, nothing changes. Wolverine 7.0 also
registers `TimeProvider.System` itself with `TryAddSingleton` (GH-6449), so a handler can take a `TimeProvider`
argument without the application registering one; a `TimeProvider` the application registers still wins.

- Whether a message is scheduled for later, and when a delay (`ScheduleAsync(message, delay)`, `DelayedFor()`) comes due,
  is decided on that clock.
- The scheduled message poller of every message store (PostgreSQL, SQL Server, MySQL, Oracle, SQLite, RavenDB,
  Cosmos DB, and Marten, Polecat, Fisher and EF Core through them) and of the database queues compares stored times
  with that clock, passing it to the database as a parameter rather than using the database's own `now()`.
- The retries Wolverine schedules itself (`ScheduleRetry()`, `RetryWithCooldown()` ending in a scheduled retry, a rate
  limit's pause, redelivery after a dead letter write failed) are timed from that clock.

- Recurring schedules (`opts.Schedules`) compute their occurrences from that clock, on both the scheduled-message
  path and the timer path, and their agents wait on it between occurrences (GH-6185). So a pre-scheduled occurrence
  comes due on the same clock the poller reads.

Stale times, expiration, leases, heartbeats and the other housekeeping timers stay on the real clock. This matters
mostly to tests: an application that registers a `FakeTimeProvider` frozen at a date in the past no longer sees a
durable scheduled message or scheduled retry run at the next poll; it runs once the test moves the clock past its
time. A test that froze the clock and relied on a durable scheduled retry, or a recurring schedule, firing in real
time has to advance the clock now: a recurring schedule's next occurrence only comes due, and its agent only wakes,
when the registered clock moves. A production application that registers a `TimeProvider` which is not the system
clock gets its scheduled work on that clock too.

### Cancelling and rescheduling scheduled messages

7.0 adds `IMessageBus.CancelScheduledAsync()`, `RescheduleScheduledAsync()` and `ScheduleWithCancellationAsync()`,
the `CancelScheduled` and `RescheduleScheduled` side effects, and `DisableNativeScheduledSend()` on subscribers (GH-6187,
GH-5602). They're all new API, so nothing needs to change. A few existing behaviours did change along the way:

- Without a message store, `IMessageStore.ScheduledMessages` now works on Wolverine's in-memory scheduler. Before 7.0
  its `CancelAsync()` and `RescheduleAsync()` did nothing, and the message still ran.
- A message in the in-memory scheduler can no longer run after a cancel that reported it cancelled. Firing and
  cancelling race on the scheduled job's own state, and exactly one of them wins.
- A message scheduled for an endpoint without native scheduling is held in the store inside a wrapper envelope. The
  wrapper's id used to be a new random id. It's now derived from the id of the envelope you scheduled, so cancelling by
  that id finds it. Wrappers stored by 6.x keep their random ids, so cancel those by the id
  `IScheduledMessages.QueryAsync()` reports for them, or by an execution time window. Not by `GroupId`: see
  [scheduled messages from 6.x](#scheduled-messages-from-6-x-have-no-group-id).
- `IScheduledMessages` has two new default interface methods, `TryCancelAsync()` and `TryRescheduleAsync()`, that
  report what they changed. A custom message store gets a working default and only needs to override them to do the
  work in one statement.
- Azure Service Bus can cancel and reschedule the messages it scheduled natively with the new, opt-in
  `EnableNativeScheduledCancellation()` (GH-3475). Turning it on adds a `wolverine_native_scheduled` table to the main
  relational message store on the next migration, and sends each scheduled message to Azure Service Bus on its own
  instead of in a batch. Nothing changes if you don't turn it on. `IMessageStore` has a new default interface member,
  `NativeScheduledMessages`, that a custom message store doesn't need to implement.

See [Cancelling and Rescheduling Scheduled Messages](/guide/messaging/scheduled-cancellation).

### Dead and obsolete flags removed (BREAKING)

7.0 deletes a handful of settings and types that were `[Obsolete]`, or that nothing in Wolverine read any more
(GH-5198). They were removed rather than changed, so there's no default for `RestoreV6Defaults()` to put back. If your
code used one of them, it won't compile against 7.0 until you make the change below:

| Removed | What to do instead |
|---|---|
| `opts.UseAutomaticForwarderDiscovery()` | Register each `IForwardsTo<T>` type with `opts.RegisterMessageForwarder<TFrom, TTo>()` or `opts.RegisterMessageForwarder<TFrom>()`. See [`IForwardsTo<T>` discovery is now explicit](#iforwardsto-t-discovery-is-now-explicit-breaking) |
| `WolverineOptions.EnableMessageCausationTracking` | `opts.Tracking.EnableMessageCausationTracking`. The old property just forwarded to it |
| `opts.Policies.PublishAgentEvents` | Delete the line. Nothing read it |
| `AgentAssignmentsChanged` | Nothing published it after GH-5078. Wrap the runtime's `Observer` and handle `IWolverineObserver.AssignmentsChanged(AssignmentGrid, AgentCommands)` instead |
| `WolverineOptions.EnableAutomaticFailureAcks` | Delete the line. It has been `false` by default since 4.6, and 7.0 behaves as if it were always `false`: moving a message to the error queue never sends a failure acknowledgement to the sender (GH-5521). If you had turned it on, a remote `InvokeAsync()` or `InvokeAsync<T>()` whose handler moves the message to the error queue now ends in a `TimeoutException` on the caller instead of a `WolverineRequestReplyException`. Failure replies for a missing handler or a missing response are still sent |
| `DurabilitySettings.EnableRecurringMessages` | Delete the line. It is internal now (GH-5521): registering a recurring schedule through `opts.Schedules` sets it, which was always the only supported way to turn it on |
| `ChainDeduplicationExtensions.ApplyDeduplication(this IChain)` | Call `ApplyDeduplication(rules, container)`, so a store that can write the deduplication claim inside its own transaction gets to |
| `FisherIntegration.TransportSchemaName` | `FisherIntegration.PrefixName`. In 6.x setting `TransportSchemaName` set `PrefixName`, so set `PrefixName` to the same value to keep your queue table names |
| `MqttEnvelope.ShouldRequeue` | Delete it. Nothing read it, so setting it never requeued anything |

### The leadership lock probe is asynchronous (BREAKING)

Each database store answers "does this node still hold the leadership lock?" by pinging the database session that
holds the lock, because PostgreSQL, SQL Server and MySQL drop a session-level lock the moment that session ends, and
the client can't tell until it uses the connection. In 6.x that ping was blocking I/O on the leadership health check.
7.0 makes it asynchronous (GH-5135):

- `INodeAgentPersistence.HasLeadershipLock()` is replaced by `Task<bool> HasLeadershipLockAsync(CancellationToken)`.
  Only code that implements `INodeAgentPersistence` itself, or stubs it in tests, has to change.
- `IMessageDatabase.AdvisoryLock` is now an `IWolverineAdvisoryLock`, which adds
  `HasLockAsync(int lockId, CancellationToken)` to JasperFx's `IAdvisoryLock`. The synchronous `HasLock` is still
  there, because `IAdvisoryLock` requires it.

The cancellation token only bounds the wait for the lock's own connection, and cancelling it never counts as losing
the lock. On PostgreSQL the ping still runs on the lock's dedicated connection and never inside a transaction, so the
session keeps reading as idle with no open transaction, as Marten's async daemon needs.

### SQS inline heartbeat, Kafka idempotent producers and RabbitMQ prefetch drain are on in 7.0

Three transport defaults that were opt-in through 6.x are on in 7.0 (GH-5201). `RestoreV6Defaults()` turns all three
off again, wherever in your configuration you call it, and an explicit setting wins either way.

**SQS inline listeners extend visibility while handling.** A `ProcessInline()` listener works through the up to ten
messages of a receive one at a time, so the last one ages against the visibility timeout through every handler before
it. In 6.x a batch that outlived the timeout had its later messages redelivered, and executed a second time, while
they were still being handled. 7.0 turns on `ExtendVisibilityWhileHandling()`: every half `VisibilityTimeout`,
Wolverine extends the visibility of every message of the batch that is still unsettled, for at most 12 hours. A batch
that finishes inside half the timeout costs nothing extra. One that doesn't makes `ChangeMessageVisibilityBatch` calls,
which SQS bills, and each one needs the **`sqs:ChangeMessageVisibility`** IAM permission. A
`ProcessInParallelWithNativeAcks()` listener already needed that permission in 6.x, because it always renews. An
inline listener needs it now too. Without it the calls fail, Wolverine logs a warning, and the messages are redelivered
at their visibility timeout as they were in 6.x. Buffered and durable listeners delete the message before the handler
runs and don't renew anything. To turn it off on one listener, call `.DoNotExtendVisibilityWhileHandling()`.

**Kafka producers are idempotent.** Wolverine 7's Kafka transport runs on Dekaf, whose producers are idempotent
(`enable.idempotence = true`, which implies `acks=all`), and Wolverine keeps that default. Java clients have defaulted to
it since Kafka 3.0. Idempotent writes need no extra broker permission on the Kafka 4.0+ brokers Wolverine 7 requires.
Brokers older than 2.8 also wanted the `IdempotentWrite` ACL. A producer that sets `Acks.None` or `Acks.Leader` with
idempotence on stops the host at startup, with a message that names the opt-out. Use
`opts.UseKafka(...).DisableIdempotentProducer()` for every producer, or `.DisableIdempotentProducer()` on one topic's
publishing configuration, which is also where a topic with its own `ConfigureProducer(...)` options has to opt out.
`RestoreV6Defaults()` turns idempotence off on every producer that doesn't set `EnableIdempotence` itself, so 6.x
`Acks.Leader` configurations keep working.

**RabbitMQ listeners wait for prefetched deliveries when they stop.** In 6.x a stopping, pausing or restarting listener
cancelled its consumer without waiting, and the broker redelivered everything still in the client's prefetch buffer,
counting each one against a Rabbit MQ 4 quorum queue's delivery limit. 7.0 turns on `DrainWaitForPrefetch()`: the
listener waits for the broker's cancel confirmation, so those deliveries reach the listener and, for a durable
listener, the inbox before the channel closes. The wait is bounded by `opts.Durability.DrainTimeout`, but it does slow
the drain. On Kubernetes, check that the pod's `terminationGracePeriodSeconds` (30 seconds by default) covers it. To
turn it off on one listener, call `.DoNotDrainWaitForPrefetch()`.

### One handler chain per handler type (BREAKING)

In 6.x, when several handler classes handled the same message type, Wolverine combined them by default
(`MultipleHandlerBehavior.ClassicCombineIntoOneLogicalHandler`) into one handler chain, run in one transaction. In 7.0
there is always **one handler chain per handler type**, which is what `MultipleHandlerBehavior.Separated` did in 6.x
(GH-5136, GH-5137, GH-5138). There is no way back to combined handlers, and `RestoreV6Defaults()` doesn't change this.
`WolverineOptions.MultipleHandlerBehavior` and the `MultipleHandlerBehavior` enum are removed (GH-5139), so delete the
line. In 6.52 and later, `opts.AssertNoCombinedHandlers()` lists the message types that 6.x still combines, so run it on
6.x first to see what will change. In 7.0 it is an `[Obsolete]` no-op, kept for one major version so the rehearsal still
compiles; remove the call after upgrading.

A message type with a single handler class is not affected by anything in this section.

**Each handler type runs on its own.** Every chain gets its own service scope, transaction, error policies and
deduplication scope. Handlers of the same message no longer commit together, and one failing no longer rolls back the
others.

**Sagas:**

* One saga type's `Start`, `Handle` and `NotFound` methods for a message are still one saga chain.
* A saga and a plain handler for the same message are two chains. In 6.x the plain handler could be silently dropped.
* Several saga types for one message no longer need any opt-in.

**New startup errors:**

* Two methods on one non-saga handler class for the same message type. Merge them into one method or move one to
  another class.
* Two handler types sticky to the same endpoint for one message type.

**Sticky handlers always apply.** 6.x only honoured `[StickyHandler]` (and the other ways of making a handler sticky)
when a message type had more than one handler. A lone sticky handler is now bound only to its endpoint as well.

**Local queues.** When a message type has more than one handler type, each non-sticky chain gets its own local queue
named after the handler type, `local://{handler type's full name, lower case}`. Publishing the message puts one copy
on each of those queues. A message arriving from a broker on an endpoint with no chain bound to it is relayed to every
handler type's local queue. If no chain can take a message at an endpoint, Wolverine throws
`NoHandlerForEndpointException`, naming where each handler type runs. A message type with one handler type keeps its
message-type queue, as before.

`LocalQueueFor<T>()` or `[LocalQueue]` on a message type with several handler types still creates that queue, but only
so it can drain rows persisted to it under 6.x, which it relays to every handler type's queue. Nothing routes to it any
more, and Wolverine logs a warning at startup saying so. **Settings you put on that queue (parallelism, durability,
ordering) no longer apply**, so move them to the handler types' queues, for example with
`opts.LocalQueue("{handler type's full name, lower case}")`.

With conventional broker routing, a listener for such a message type is now named for the handler type, as it was with
`Separated` in 6.x, so expect new broker queues or subscriptions.

To name the local queue of every handler type by the handler type, even when a message type has only one, use
`opts.Policies.ConfigureConventionalLocalRouting().NameQueuesByHandlerType()` (GH-5518). It's off by default, and it
doesn't change broker queue names. See [naming local queues by handler type](/guide/messaging/transports/local#naming-local-queues-by-handler-type).

**Message identity is unchanged.** `DurabilitySettings.MessageIdentity` still defaults to `MessageIdentity.IdOnly`, so
the inbox and dead letter tables keep their 6.x primary keys. If a broker can deliver one message to more than one of a
message type's durable listening endpoints in the same process, every copy has the same envelope id, and under `IdOnly`
the durable inbox rejects all but the first as a duplicate. Wolverine logs a warning at startup naming the message types
and endpoints where that can happen. Opt in to `opts.Durability.MessageIdentity = MessageIdentity.IdAndDestination` for
that setup, as in 6.x; it changes the primary key of the inbox table.

**Batching.** A `BatchMessagesOf<T>()` batch is now one more subscriber of `T` next to its handler chains, and its
queue name (`{queue}-batch`) is unchanged. `opts.AssertNoBatchHandlerConflicts()` and the 6.x startup warning about a
batch shadowed by a direct handler are removed, because both now run.

#### InvokeAsync and StreamAsync with several handler types

* **`InvokeAsync(message)`** runs every chain inline, one after another in discovery order, each with its own envelope,
  scope, transaction and error handling. The first failure stops the run and is rethrown as
  `Wolverine.Runtime.Handlers.HandlerInvocationException` (with `MessageType` and `HandlerType`). Its message lists the
  handler types that already completed and committed, and those that did not run. **The chains that ran before the
  failing one are not rolled back.**
* **`InvokeAsync<T>(message)`** and **`StreamAsync<T>(message)`** run only the one chain whose handler returns `T`
  (`Task<T>`, `ValueTask<T>`, a tuple containing `T`, or `IAsyncEnumerable<T>` for streaming). The other chains do not
  run. If no chain or more than one chain returns `T`, they throw `AmbiguousHandlerChainException`.
* The HTTP transport's invoke endpoint used to answer 400 for these message types. A request that asks for a reply now
  runs the one chain that produces it, and any other request runs every chain.

#### Generated code and handler graph APIs

A message type with one handler class keeps its generated type name. With several handler classes, the 6.x combined
chain's class (named for the message type) disappears and each chain gets a class named for its handler type, falling
back to `{Message}_{HandlerType}Handler` when two names collide. **If you pre-generate code (`codegen write`,
`TypeLoadMode.Static`), regenerate it** after upgrading.

For code that inspects the handler graph:

* `HandlerGraph.ChainFor(Type)` and `ChainFor<T>()` throw `AmbiguousHandlerChainException` when a message type has
  several chains. Use `ChainsFor(Type)` / `ChainsFor<T>()` for every chain of a message type, or
  `ChainFor(messageType, handlerType)` / `ChainFor<TMessage, THandler>()` for one of them.
* A chain's `Handlers` holds the calls of one handler type only. A test that asserted several handler classes on one
  chain should look each chain up with `ChainFor(messageType, handlerType)` instead.
* `MessageHandlerDescriptor` (the handler description CritterWatch reads from a service) has a new `HandlerType`
  property, the one handler type of the chain.
* `HandlerGraph.Chains` and `AllChains()` are one flat list of every chain. There are no more per-endpoint child chains,
  and `HandlerChain.ByEndpoint` is gone.

### Store integrations share one implementation in 7.0

Wolverine.Marten, Wolverine.Polecat and Wolverine.Fisher (and their HTTP packages) now run on one shared
implementation in Wolverine's core for their outbox, event forwarding, aggregate handling, saga diagnostics and
`[DocumentExists]` code (GH-5141 to GH-5145). The public types you use keep their names and namespaces. What
changed is what they do:

* **The observer hears about appended events only after the commit.** Polecat and Fisher used to report appended events
  to `IWolverineObserver.EventsAppended` (which CritterWatch listens to) before the commit, so a failed commit was still
  reported. All three stores now report after the commit, as Marten already did.
* **The saga explorer works on Polecat and Fisher.** It used to read relational saga tables those stores never write
  to, so it showed nothing.
* **Polecat refuses `Solo` or `HotCold` daemon modes combined with Wolverine-managed event subscription distribution**
  at startup instead of hanging, as Marten already did.
* **Projection side effects on an ancillary Polecat or Fisher store** enlist in that store's own message store, not the
  main one.
* **Scoped subscription runners** (`SubscribeToEventsWithServices`) set the tenant, and Marten's keeps its service scope
  until the after-commit flush.
* **A string-keyed ancillary store next to a Guid-keyed main store** now builds its chains, and Fisher unwraps nullable
  aggregate and saga ids as Polecat already did.
* **`[DocumentExists]` / `[DocumentDoesNotExist]`** check the chain's own store, so a chain routed to an ancillary Marten
  store no longer asks the main `IDocumentStore`.
* **One 409 mapping for every store** (GH-5459). `MapConcurrencyFailuresToConflict()` maps `JasperFx.ConcurrencyException`
  (including `JasperFx.Events.StreamLockedException`) and `JasperFx.Events.ExistingStreamIdCollisionException` to 409,
  which covers Marten's, Polecat's and Fisher's exceptions alike. The `MartenStreamLockedMiddleware` and
  `PolecatStreamLockedMiddleware` classes are **removed**; they were no longer registered by anything. Remove any
  `AddMiddleware(typeof(MartenStreamLockedMiddleware))` of your own, since the core mapping already catches that type
  (see the [Wolverine.Http defaults](#wolverine-http-defaults-that-changed-in-7-0)).
* New store-agnostic side effects on `Storage`: `Storage.DeleteById<T>(id)`, `Storage.DeleteWhere<T>(filter)`,
  `Storage.ArchiveStream(id)` and `Storage.TombstoneStream(id)`.

### Natural keys in the aggregate handler workflow

7.0 brings natural keys in the aggregate handler workflow closer to stream ids: reads by key, mapped and nullable
keys, naming the key type, batching and exclusive loads (see [Natural Keys](/guide/durability/marten/event-sourcing#natural-keys)).
It needs the JasperFx and Marten releases that ship the same work. Several things that used to pass now behave
differently:

* **A version is checked on a write by natural key (BREAKING).** A command with a `Version` member loaded by its
  natural key now fails with a `ConcurrencyException` when the stream has moved on, as a load by stream id always
  has. This comes from the shared store code, so it applies to Polecat and Fisher too.
* **An unknown natural key on a write finds no aggregate on every store.** Marten always handed back a new, empty
  stream for a key no stream has, so a required load stopped the handler and an HTTP endpoint answered 404. Polecat
  6.0.0-rc.3 and Fisher 2.0.0-rc.3 do the same now, where they used to throw and answer 500. As on Marten, an unknown key
  with a non-zero expected version fails with a `ConcurrencyException` in a message handler, because the new stream is
  at version 0. An HTTP endpoint answers 404 for it, as for any [stream that does not exist](#wolverine-http-defaults-that-changed-in-7-0).
* **An exclusive load by natural key locks the stream (BREAKING).** With `LoadStyle = ModelConcurrencyStyle.Exclusive`,
  a load by natural key now calls `FetchForExclusiveWriting<T, TKey>` and can fail with a `StreamLockedException`.
  Marten and Polecat take a row lock, and Fisher locks the SQLite file. Polecat 6 no longer locks on an ordinary
  (optimistic) load by natural key, only on an exclusive one.
* **`[Identity]` on a natural key member needs the key type (BREAKING).** On `[WriteAggregate]` and `[WriteModel]`, a
  member of one of the aggregate's natural key types marked with `[Identity]` used to be read as the stream id. It is
  now refused when the handler is generated, unless the attribute names the key type, as in
  `[WriteAggregate<OrderNumber>]`, or names the stream id itself.
* **The decider workflow loads by natural key (BREAKING).** `[AggregateHandler]`, `[ConsistentAggregateHandler]` and
  `[DeciderFunction]` find a natural key on the command the way `[WriteAggregate]` does: the stream id first, then
  the aggregate's own natural key, then its mapped keys. A command with only a natural key used to be refused with
  "Unable to determine the aggregate id", and an `[Identity]` member of a natural key type had its value passed to
  the store as a stream id. Both now load by the natural key. A command with members for two different natural keys
  needs `[Identity]` on the one to load by.
* **A write with no identity answers 400 over HTTP (BREAKING).** A write endpoint whose stream id or natural key is
  missing from the request (null, an empty string, an empty `Guid`, or a strong typed identifier or key wrapping one
  of those) answers 400 with a `ProblemDetails` before anything is loaded. It used to fail inside the load and answer
  500. This is for stream ids as well as natural keys, and those endpoints now declare the 400 in their OpenAPI
  metadata. Reads still answer 404, and message handlers still throw from the load.
* **A route value named like a natural key loads by it (BREAKING).** For an aggregate with natural keys, a route value
  whose name matches a key member or key type, like `{code}` for a `Code` key, is now the natural key even when the
  attribute names no key type. It used to be parsed as the stream id. A `Guid` parameter of the endpoint or a
  `{code:guid}` constraint keeps it a stream id. A message carrying two members of the key type now loads by the one
  named like the aggregate's key member, and one carrying the aggregate's own key and a mapped key loads by its own key;
  both used to be refused.
* **Naming two natural key types is refused.** A type argument together with a different `NaturalKey`, as in
  `[WriteAggregate<OrderNumber>(NaturalKey = typeof(CustomerCode))]`, used to load by `NaturalKey` without a word. It
  is now refused when the handler is generated. The same type twice is fine.
* **Telemetry.** On a load by natural key, the `wolverine.stream.id` span tag used to carry the key. The key is now
  tagged as `wolverine.stream.natural_key` before the load, and `wolverine.stream.id` is the stream's real id, set
  once the aggregate is loaded.
* **The null key's `ParamName`.** The `ArgumentOutOfRangeException` for a null natural key on a write names the
  command member, as in `Number`, rather than the generated expression that reads it.
* **`DuplicateNaturalKeyException` answers 409.** `MapConcurrencyFailuresToConflict()` maps it to a conflict, also
  when the commit wraps it in an `AggregateException`.
* **`UpdatedAggregate` after a load by natural key** reads the stream the handler wrote to. It used to read the key's
  value as a stream id, which found nothing or another aggregate, and a nullable key member did not compile.
* **Build-time diagnostics.** JasperFx's `JFXEVT016` and `JFXEVT017` report a key type in `[WriteAggregate<TKey>]`,
  `[ReadAggregate<TKey>]`, `[WriteModel<TKey>]`, `[ReadModel<TKey>]` or `NaturalKey = typeof(TKey)` that the aggregate
  doesn't have, or that is `TKey?`. They are errors.
* **Custom event store integrations.** `IEventSourcingFrameProvider` has two new members,
  `BuildFetchLatestByNaturalKeyFrame` and `DetermineMappedNaturalKeyTypes`. Both have default implementations
  (no natural key reads, no mapped keys), so an existing provider still compiles.
* **Custom chain types.** `IChain` has a new member, `BuildMissingIdentityStopCondition`, with a default
  implementation that builds nothing, so an existing chain type still compiles.

Polecat and Fisher read by natural key and have `[WriteAggregate<TKey>]`, `[ReadAggregate<TKey>]` and HTTP
`[Aggregate<TKey>]` in 7.0 as well, and both have mapped natural keys. See
[What Each Store Supports](/guide/durability/marten/event-sourcing#what-each-store-supports).

### `Saga.LastModified` is set by every saga store

The base `Wolverine.Saga` type has a new `public DateTimeOffset LastModified { get; set; }` next to `Version`
(GH-5345). Wolverine sets it to `DateTimeOffset.UtcNow` every time it inserts or updates a saga, in the generated
saga code, so it means the same thing on every store and is the property to order by, or filter on, when you look
for saga instances that have sat untouched for a long time. A value your own code assigns is overwritten on the
next save.

What each store needs from you:

| Store | Schema change | Sagas saved before 7.0 |
|---|---|---|
| Marten | none; the property is also mapped to Marten's own `mt_last_modified` column | loaded with their `mt_last_modified` value |
| Lightweight saga tables (PostgreSQL, SQL Server, MySQL, SQLite, Oracle) | none; every table already had a `last_modified` column. It is now written with the property's value | PostgreSQL, SQL Server, MySQL and SQLite load the column into the property. Oracle reads `default(DateTimeOffset)` until the saga's next update |
| EF Core | **yes**: the base-class property becomes a mapped column in your `DbContext`. With `UseEntityFrameworkCoreWolverineManagedMigrations()`, Wolverine adds the column to the existing table at startup. With EF Core migrations, add a migration for it, or `modelBuilder.Entity<MySaga>().Ignore(x => x.LastModified)` to keep the old schema (the property is still set in memory) | `DateTimeOffset.MinValue`, the column's default, until the saga's next update |
| Polecat, Fisher, RavenDb, CosmosDb, Redis, Azure Blob Storage, Amazon S3, in-memory | none; the value is saved with the rest of the saga | `default(DateTimeOffset)` until the saga's next update |

On EF Core, Wolverine gives the mapped `LastModified` column a default of `DateTimeOffset.MinValue` (unless you
configured a default yourself), so the column can be added to a table that already has rows (GH-5636). Your next EF
Core migration picks that default up.

On EF Core, a saga that is loaded and saved again is now always written: setting `LastModified` makes the entity
`Modified`, which also increments `Version`. Before 7.0, a message that changed nothing on the saga left the row and
its version alone.

If a saga type of yours already declares its own `LastModified`, it now hides the base property (compiler warning
CS0108). Wolverine still sets the base `Saga.LastModified`; rename or remove your own property.

### A saga that handles `Fault<T>` gets the fault back without a routing rule

In 7.0 a saga that declares a handler for `Fault<T>` asks for the fault of every `T` it sends, with a
`wolverine.fault.reply-to` header (GH-5553), and a 7.0 receiver sends the fault there when `T` is dead lettered,
whether or not it has `PublishFaultEvents()` on. See
[Hearing About Failed Steps](/guide/durability/sagas#hearing-about-failed-steps).

If your saga's service already gets `Fault<T>` delivered through its own routing -- it has a routing rule for
`Fault<T>` to anything other than a local queue, or a listener with `DefaultIncomingMessage<Fault<T>>()` -- nothing
changes. Wolverine sees that when the application starts, and the saga doesn't ask for that fault, so it still hears it
exactly once, through your routing. An explicit `FaultTo()` or `ReturnFaultToSender()` on `DeliveryOptions` always
asks.

A `Saga` that declares only `NotFound` (or the new `IdNotProvided`) for a message type now loads the saga for that
message like any other, and calls `NotFound` when it is missing. Before 7.0 such a message never reached `NotFound`:
it created and saved a new, empty saga instead.

### Saga compensation, terminal failures and faults written with the dead letter

These are new in 7.0 and change nothing for an application that doesn't use them, with two exceptions:

* An exception type marked `[TerminalFailure]` or `ITerminalFailure` is no longer retried. Both were declared in the
  7.0 alphas without any effect.
* On a durable endpoint, the faults of a dead letter going to a durable destination are now written in the same
  transaction as the dead-letter move (GH-5554), on PostgreSQL, SQL Server, MySQL, SQLite and RavenDB. Before, they were
  published right after the move. See
  [When the fault is written with its dead letter](/guide/handlers/error-handling#when-the-fault-is-written-with-its-dead-letter).

The `ICompensatingSaga` interface of the 7.0 alphas is gone: derive from `CompensatingSaga` instead. See
[Compensating Failed Steps](/guide/durability/sagas#compensating-failed-steps).

### `Saga.CompletedAt` and retaining completed sagas

7.0 can keep completed sagas for a while instead of deleting them (GH-5572), with `[RetainWhenCompleted]` on a saga
type or `opts.Policies.RetainCompletedSagas()` for all of them. See [keeping completed sagas](/guide/durability/sagas#keeping-completed-sagas).
It is off by default, and with it off completed sagas are deleted as before. Whether or not you use it, the base `Saga`
type has a new `public DateTimeOffset? CompletedAt { get; set; }`, and:

| Store | Schema change |
|---|---|
| Lightweight saga tables (PostgreSQL, SQL Server, MySQL, SQLite, Oracle) | a nullable `completed_at` column on every saga table, added by the usual migration |
| EF Core | **yes**: the base-class property becomes a mapped column in your `DbContext`. Add an EF Core migration for it, or `Ignore(x => x.CompletedAt)` if you will not retain that saga type |
| Marten, Polecat, Fisher, RavenDb, CosmosDb, Redis, Azure Blob Storage, Amazon S3, in-memory | none; the value is saved with the rest of the saga |

If a saga type of yours already declares its own `CompletedAt`, it now hides the base property (compiler warning
CS0108). Rename yours before retaining that saga type.

### Event-sourced sagas

New in 7.0 (GH-5415): derive a saga from `EventSourcedSaga` to keep its state as its own event stream in Marten,
Polecat or Fisher. See [Event-Sourced Sagas](/guide/durability/event-sourced-sagas). Nothing changes for existing sagas.
An event store that keeps an event-sourced saga registers Wolverine's own event types under `wolverine_`-prefixed
aliases (`wolverine_saga_completed`, `wolverine_saga_compensating`, `wolverine_saga_compensated`,
`wolverine_saga_compensation_failed`, `wolverine_saga_timeout_scheduled`, `wolverine_saga_undo_pushed`,
`wolverine_saga_undo_confirmed`, `wolverine_saga_undo_sent`, `wolverine_saga_undo_completed` and
`wolverine_saga_undo_failed`); a store with no event-sourced sagas is left exactly as it was.

### Actors ship in the `WolverineFx.Actors` package

<!-- Jeremy to review -->
[Actors](/guide/durability/actors) are new in 7.0, so a 6.x application has nothing to migrate. They ship in their own
package, `WolverineFx.Actors`, so that an application that doesn't use actors doesn't carry their runtime:

```bash
dotnet add package WolverineFx.Actors
```

**If you used actors on 7.0.0-rc.9**, which shipped them in core `WolverineFx`, add that package reference. Nothing
else in your code changes:

* The namespaces are the same: `Wolverine.Actor`, `Wolverine.EventSourcedActor` and `Wolverine.Actors`.
* `opts.UseActors(...)` is now an extension method in the `Wolverine` namespace instead of a method on
  `WolverineOptions`, so a call to it compiles as before once the package is referenced. Code compiled against rc.9
  must be recompiled.
* The `wolverine_actors` and `wolverine_actor_reminders` tables are unchanged: they are still created by the main
  message store when `UseActors()` is called.
* Regenerate any pre-generated code (`dotnet run -- codegen write`). Generated actor handlers now call
  `Wolverine.Actors.ActorMemory.TakeInMemory<T>()`, which was `ActorExecution.TakeInMemory<T>()` in rc.9.

Without the package, an actor type cannot compile at all, since its base class lives there. With the package but no
`UseActors()` call, startup still fails with an `InvalidActorException` that tells you to call it.

### Obsolete in 7.0

Wolverine.Marten, Wolverine.Polecat and Wolverine.Fisher each shipped their own copy of a few public types. 7.0 adds one
core type for each and marks the per-store copies `[Obsolete]` (GH-5514). The old types still work exactly as before
and are removed in 8.0.

| Obsolete in 7.0 | Use instead |
|---|---|
| `Wolverine.Marten.Requirements.DocumentExistsAttribute<T>`, `Wolverine.Polecat.Requirements.DocumentExistsAttribute<T>`, `Wolverine.Fisher.Requirements.DocumentExistsAttribute<T>` | `Wolverine.Persistence.Requirements.DocumentExistsAttribute<T>` |
| `Wolverine.Marten.Requirements.DocumentDoesNotExistAttribute<T>`, and the Polecat and Fisher copies | `Wolverine.Persistence.Requirements.DocumentDoesNotExistAttribute<T>` |
| `Wolverine.Marten.IEventForwarding`, `Wolverine.Polecat.IEventForwarding`, `Wolverine.Fisher.IEventForwarding` | `Wolverine.Persistence.EventSourcing.Forwarding.IEventForwarding` |
| `Wolverine.Marten.EventForwardingTransform<T>`, and the Polecat and Fisher copies | `Wolverine.Persistence.EventSourcing.Forwarding.EventForwardingTransform<T>` |

* **The core attributes keep the old names.** To migrate, swap `using Wolverine.Marten.Requirements;` (or the Polecat or Fisher
  one) for `using Wolverine.Persistence.Requirements;`. They work with all three stores. A chain routed to an ancillary
  store with `[Storage]` or `[MartenStore]` checks that store. If more than one document store is integrated, route
  the chain with `[Storage(typeof(...))]`: otherwise the attribute refuses at code generation rather than guess. Do not import both namespaces into one file, or `[DocumentExists<T>]` is ambiguous.
  That means a file that also uses `IMartenDataRequirement` (from `Wolverine.Marten.Requirements`) should spell the
  attribute's full name.
* **Event forwarding.** `MartenIntegration`, `PolecatIntegration` and `FisherIntegration` implement the core
  `IEventForwarding`. Their public `SubscribeToEvent<T>()` keeps its signature until 8.0, and what it returns is already a
  core `EventForwardingTransform<T>`. Code that never names these types (`x.SubscribeToEvent<T>().TransformedTo(...)`)
  needs no change. Code that names the interface should alias it,
  `using IEventForwarding = Wolverine.Persistence.EventSourcing.Forwarding.IEventForwarding;`, because `Wolverine.Marten`
  still carries the obsolete name.
* The `DocumentStore()` extension methods (`Wolverine.Polecat.TestingExtensions`, `Wolverine.Fisher.TestingExtensions`
  and Marten's own) are **not** obsolete and stay as they are.
* The `MartenOps`, `PolecatOps` and `FisherOps` facades are not obsolete in 7.0.

### MQTT transport runs on MQTTnet 5; `WolverineFx.Mqtt5` retired (BREAKING)

In 6.x the MQTT transport came in two packages that shared one `Wolverine.MQTT` namespace: `WolverineFx.MQTT` on MQTTnet 4
(through `MQTTnet.Extensions.ManagedClient`, whose last release is 4.3.7) and `WolverineFx.Mqtt5` on MQTTnet 5. In 7.0 there is
one package:

- **`WolverineFx.MQTT` is built on MQTTnet 5** (and `MQTTnet.Server` for `LocalMqttBroker`).
- **`WolverineFx.Mqtt5` is retired.** It is not published for 7.0; its last versions are the 6.x releases
  (6.64.0 when this was written). If you referenced it, reference `WolverineFx.MQTT` instead. The namespace, the types and
  `UseMqtt(...)` are the same, so that is the whole migration.

`UseMqtt(...)`, `UseMqttWithLocalBroker(...)`, the topic configuration and the `IManagedMqttClient` /
`ManagedMqttClientOptionsBuilder` types keep their shape. MQTTnet 5 has no managed client, so Wolverine ships its own in the
same `MQTTnet.Extensions.ManagedClient` namespace. It reconnects after `AutoReconnectDelay` (5 seconds by default) when the
connection drops, re-subscribes to its topics on reconnect, and queues outgoing messages while disconnected, up to
`MaxPendingMessages`. MQTT keep-alive is MQTTnet 5's own (`WithKeepAlivePeriod(...)` on the client options).

Wolverine's managed client is smaller than MQTTnet 4's:

- `ManagedMqttClientOptionsBuilder` has `WithClientOptions(...)`, `WithAutoReconnectDelay(...)` and
  `WithMaxPendingMessages(...)`. MQTTnet 4's other builder methods (`WithStorage(...)`,
  `WithPendingMessagesOverflowStrategy(...)` and the rest) are gone; remove the calls.
- `WithClientOptions(...)` replaces the whole client options each time it is called, so configure the client in one call.
- When `MaxPendingMessages` messages are already queued, enqueuing another throws `InvalidOperationException`. MQTTnet 4
  dropped the new message by default.

If you moved from `WolverineFx.MQTT` 6.x, code that touches MQTTnet types directly needs MQTTnet 5's names. In
particular:

| MQTTnet 4 | MQTTnet 5 |
|---|---|
| `using MQTTnet.Client;` (client options, builders, event args) | `using MQTTnet;` |
| `new MqttFactory()` | `new MqttClientFactory()` (clients), `new MqttServerFactory()` (servers) |
| `MqttApplicationMessage.PayloadSegment` (read) in a custom `IMqttEnvelopeMapper` | `Payload` (a `ReadOnlySequence<byte>`; `Payload.ToArray()` with `using System.Buffers;`) |
| `new MqttClientTcpOptions { Server = "host", Port = 1883 }` | `new MqttClientTcpOptions { RemoteEndpoint = new DnsEndPoint("host", 1883) }`, or `WithTcpServer("host", 1883)` on the builder |
| `MqttExtendedAuthenticationExchangeData`, `SendExtendedAuthenticationExchangeDataAsync` | `MqttEnhancedAuthenticationExchangeData`, `SendEnhancedAuthenticationExchangeDataAsync` |
| `MQTTnet.Diagnostics` (`IMqttNetLogger`) | `MQTTnet.Diagnostics.Logger` |

The wire format is unchanged: a 6.x node on either package and a 7.0 node exchange messages through the same broker.

### Dependency major versions in 7.0 (BREAKING)

Wolverine 7 is part of the Critter Stack .NET 11 release, and its packages depend on the new majors of the rest of the
stack. Upgrade them together; mixing a Wolverine 7 package with Marten 9 or Weasel 9 does not work.

Wolverine 7.0.0 itself is built against JasperFx 3.24.1, Weasel 10.0.2, Marten 10.0.1, Polecat 6.0.0 and Fisher 2.0.0, <!-- Jeremy to review -->
so those are the minimum versions NuGet resolves.

| Package | Wolverine 6.x | Wolverine 7.0 |
|---|---|---|
| JasperFx, JasperFx.Events | 2.x | 3.0 |
| JasperFx.RuntimeCompiler (used by `WolverineFx.RuntimeCompilation`) | 5.x | 6.0 |
| Weasel | 9.x | 10.0 |
| Marten | 9.x | 10.0 |
| Polecat | 5.x | 6.0 |
| Fisher | 1.x | 2.0 |
| Microsoft.Extensions.*, EF Core, ASP.NET Core OpenAPI | 9.x / 10.x | 10.x on net10.0, 11.x on net11.0 |
| Npgsql | 9.x | 11.x |
| Microsoft.Data.SqlClient | 6.x | 7.x |
| Swashbuckle.AspNetCore (Wolverine.Http samples and tests) | 6.x | 10.x on net10.0, 11.x on net11.0 |
| OpenTelemetry | 1.15 | 1.20 |
| Kafka client | Confluent.Kafka | Dekaf (see [above](#kafka-transport-now-runs-on-dekaf-breaking)) |
| MQTT client (`WolverineFx.MQTT`) | MQTTnet 4.3 + MQTTnet.Extensions.ManagedClient | MQTTnet 5 (see [below](#mqtt-transport-runs-on-mqttnet-5-wolverinefx-mqtt5-retired-breaking)) |
| NATS client (`WolverineFx.Nats`, `WolverineFx.ClaimCheck.Nats`) | NATS.Net 2.x | NATS.Net 3.x (see [below](#nats-transport-runs-on-nats-net-3)) |

The JasperFx, Marten, Polecat and Fisher majors have their own migration guides; read them alongside this one. The
JasperFx 3.0 guide is [here](https://shared-libs.jasperfx.net/migration-guide). The RabbitMQ,
Azure Service Bus, SQS/SNS, GCP Pub/Sub, Pulsar, Redis and Cosmos DB client libraries are unchanged.

#### Marten 10 changes you can hit through Wolverine

- **Storing a loaded saga again.** Marten 10 checks the revision of a revisioned document passed to `Store()`: a
  non-zero `Version` is the revision the document has to become, so it must be greater than the stored one, or
  `SaveChangesAsync()` throws `ConcurrencyException`. Wolverine maps `Saga.Version` as the revision of every saga.
  Wolverine's own saga handling already stores the next revision, but a handler that loads a saga itself and stores it
  again (`MartenOps.Store(saga)`, `Storage.Store(saga)` or `session.Store(saga)`) now has to bump `Version` first, or set
  it to 0 to skip the check.
- **A Serializable session factory.** Marten 10 only opens a Serializable session that opens its own connection
  asynchronously, and Wolverine opens a handler's session synchronously. A `SessionFactoryBase` whose `BuildOptions()`
  asks for `IsolationLevel.Serializable` now fails when a handler's session is opened, with a `NotSupportedException`
  that says so. Use a weaker isolation level there, or open the session in the handler with
  `IDocumentStore.LightweightSerializableSessionAsync()` and enroll it in the outbox with `IMartenOutbox.Enroll()`.
- **A failing async projection parks instead of skipping.** Marten 10 (and Polecat 6 and Fisher 2) park the one
  identity whose events failed and keep the rest of the shard running, where Marten 9 skipped the event and
  dead-lettered it. A projection that can't park pauses its shard instead. See
  [When a Projection Fails](/guide/durability/marten/distribution#when-a-projection-fails) for what that means
  for a Wolverine-distributed projection, and [Turning it on](https://shared-libs.jasperfx.net/events/parked-identities#turning-it-on)
  in the JasperFx documentation. `StoreOptions.RestoreV9Defaults()` (`RestoreV5Defaults()` in Polecat,
  `RestoreV1Defaults()` in Fisher) puts skipping back.

#### NATS transport runs on NATS.Net 3

`WolverineFx.Nats` and `WolverineFx.ClaimCheck.Nats` move from NATS.Net 2.x to 3.x. No Wolverine NATS API changed
shape: the NATS.Net types Wolverine's public surface takes or exposes keep their names and namespaces in 3.x, and now
come from the 3.x assemblies. They are `NatsOpts` (`ConfigureNatsOpts`), `NatsAuthCred` (`AuthCallback`),
`NatsJSPubOpts` (`ConfigureJetStreamPublish`), `StreamConfigRetention` / `StreamConfigStorage` /
`StreamConfigDiscard` / `StreamSource` / `Placement` (`StreamConfiguration`), `ConsumerConfigDeliverPolicy` (`DeliverFrom`),
`NatsConnection` / `INatsJSContext` (`NatsTransport.Connection` / `JetStreamContext`),
`NatsMsg<byte[]>` / `INatsJSMsg<byte[]>` (`NatsEnvelope`), and `INatsConnection` / `INatsObjContext`
(`NatsObjectStoreClaimCheckStore`). Code that uses them compiles unchanged, but an application that also references
NATS.Net directly must move to 3.x with Wolverine. Behaviour that differs, from the NATS.Net 3 upgrade notes:

- A core NATS subscription's pending channel holds 16,384 messages before it drops the newest, up from 1,024. Set
  `SubPendingChannelCapacity` through `ConfigureNatsOpts()` to keep the old bound.
- NATS.Net's own request-reply defaults to `NatsRequestReplyMode.Direct`. Wolverine's request-reply does not use it;
  your own `RequestAsync` calls on Wolverine's connection do.
- `NatsOpts.SkipSubjectValidation` is `[Obsolete]`.

### Schema changes when the first 7.0 node starts

Several 7.0 defaults add schema objects to an existing message database. With the default
`AutoBuildMessageStorageOnStartup = AutoCreate.CreateOrUpdate`, **the first 7.0 node to start runs that DDL** against
the main message database and every tenant database. Everything it adds is additive:

* the nullable inbox `group_id` column and `idx_wolverine_incoming_envelopes_group_id`, partial on the `Scheduled`
  rows on PostgreSQL, SQL Server and SQLite, so scheduled messages can be found, cancelled and rescheduled by
  `GroupId` ([cancelling and rescheduling](#cancelling-and-rescheduling-scheduled-messages)). Not behind a flag, and
  building the index scans the whole inbox ([the cost on a large inbox](#the-cost-of-the-migration-on-a-large-inbox))
* the `wolverine_deduplication_hashed` and `wolverine_deduplicated_responses` tables
  ([deduplication storage](#deduplication-storage-is-on-by-default-enablemessagededuplication-removed-breaking))
* the inbox/outbox `timestamp` columns, the outbox stale index and `wolverine_nodes.load_factor`
  ([optional schema objects](#optional-message-storage-schema-objects-are-always-created-in-7-0))
* the ordering indexes on existing SQLite queue tables
  ([queue tables](#new-queue-tables-get-deterministic-ordering-and-sql-server-s-throughput-layout))
* the dead letter `expires` column and its index
  ([dead letter expiration](#scheduled-messages-dead-letter-expiration-and-stale-times-in-7-0))
* an index on `last_modified` for every lightweight saga table (PostgreSQL, SQL Server, MySQL, SQLite, Oracle)
* a nullable `completed_at` column on every lightweight saga table
  ([retaining completed sagas](#saga-completedat-and-retaining-completed-sagas))
* the nullable dead letter `saga_id` column and its index
  ([saga ids on dead letters](/guide/durability/dead-letter-storage#finding-a-saga-s-dead-letters)). This one is
  not behind a flag, so `RestoreV6Defaults()` does not avoid it
* the nullable dead letter `tag` column and its index
  ([dead letter tags](/guide/durability/dead-letter-storage#dead-letter-tags)). Not behind a flag either

Before the first 7.0 node starts:

* **Upgrade every 6.x node to 6.67.1 or later.** A 6.x node through 6.67.0 drops everything 7.0 added when it migrates
  the store on startup. Run any older 6.x node with `AutoCreate.None` instead. See
  [6.x and 7.0 nodes on one store](#_6-x-and-7-0-nodes-on-one-store).
* **If you run with `AutoCreate.None`**, apply the migration yourself (`dotnet run -- resources setup`, `db-apply`, or
  your own migration process) against every message database, including each tenant database.
* **On PostgreSQL**, adding the outgoing `timestamp` column rewrites the outbox table under an exclusive lock. Migrate
  while a large outbox is drained.

`RestoreV6Defaults()` turns off the deduplication tables, the optional schema objects and the dead letter expiration
column, so it avoids all of this except the inbox `group_id` column and its index, the SQLite queue indexes, the saga
`last_modified` indexes, the saga `completed_at` column and the dead letter `saga_id` and `tag` columns.

### Upgrading a 6.x message store

Wolverine's upgrade tests (`src/Persistence/MessageStoreUpgrade`) build a message store with the published 6.67.0
packages, leave scheduled, incoming, outgoing, dead letter and node rows in it, and then start 7.0 against it. They also
start 6.67.0 and 6.67.1 nodes against the upgraded store. They run on PostgreSQL, Marten, SQL Server, MySQL, Oracle and
SQLite. This section is what they found.

#### What the first 7.0 node adds

With the default `AutoBuildMessageStorageOnStartup = AutoCreate.CreateOrUpdate`, the first 7.0 node adds these to a 6.x
store. It drops nothing and changes no existing column or index.

| Table | Added |
|---|---|
| `wolverine_incoming_envelopes` | nullable `group_id`, `idx_wolverine_incoming_envelopes_group_id`, `timestamp` |
| `wolverine_outgoing_envelopes` | `timestamp`, `idx_wolverine_outgoing_envelopes_stale` |
| `wolverine_dead_letters` | nullable `saga_id`, `tag` and `expires`, with an index on each |
| `wolverine_nodes` | nullable `load_factor` |
| new tables | `wolverine_deduplication_hashed` and `wolverine_deduplicated_responses` (not on Oracle) |
| new table, only with `EnableNativeScheduledCancellation()` | `wolverine_native_scheduled` (not on Oracle) |

The `group_id` index is partial on the `Scheduled` rows on PostgreSQL, SQL Server and SQLite, and covers the whole
column on MySQL and Oracle. The inbox keeps its primary key on `id` alone, because 7.0 keeps `MessageIdentity.IdOnly` as
the default. On PostgreSQL the migration doesn't rewrite the inbox. On SQLite it rebuilds the inbox and the outbox,
because SQLite can't add the `timestamp` column with its `datetime('now')` default any other way: it copies each table
into the new shape, rows and indexes included (GH-6210).

On SQL Server the migration also replaces the body of the `uspDiscardAndReassignOutgoing` stored procedure, with
`CREATE OR ALTER PROCEDURE`. Its name and parameters don't change. The new body claims an outbox row for a node only
while no node owns it, so two nodes recovering the same destination at once can't both send a row. The other stores
make the same change in code, with no schema change (GH-6215).

The rows 6.x left keep working under 7.0:

* unowned incoming envelopes are recovered and handled
* unowned outgoing envelopes are sent
* scheduled messages run when they come due, under 7.0's scheduled message poller
* dead letters can be read, queried and replayed
* the 6.x node registrations can still be read

#### Scheduled messages from 6.x have no group id

6.x keeps `DeliveryOptions.GroupId` only inside the stored envelope. The migration adds the `group_id` column as null for
every row already in the inbox, and the scheduled message queries match on that column. So querying, cancelling and
rescheduling by `GroupId` only finds the messages 7.0 scheduled, even when a 6.x message was scheduled with the same
group id. The messages 6.x scheduled can still be found, cancelled and rescheduled by envelope id, by message type and
by execution time window:

```cs
// By envelope id
await bus.CancelScheduledAsync(envelopeId);
await bus.RescheduleScheduledAsync(envelopeId, DateTimeOffset.UtcNow.AddDays(1));

// By message type
await bus.CancelScheduledAsync(new ScheduledMessageQuery { MessageType = typeof(PaymentReminder).FullName });

// By when they are due
await bus.RescheduleScheduledAsync(new ScheduledMessageQuery
{
    ExecutionTimeFrom = windowStart,
    ExecutionTimeTo = windowEnd
}, DateTimeOffset.UtcNow.AddDays(2));
```

A 6.x message scheduled for an endpoint without native scheduling is stored as a wrapper envelope with a random id. Use
the id `IScheduledMessages.QueryAsync()` reports for it, or a time window. Once the 6.x scheduled messages have run or
been cancelled, everything left in the inbox has its group id.

#### The cost of the migration on a large inbox

Most of the migration is small, metadata-only changes. Building the `group_id` index scans the whole inbox, handled rows
included, and some of the `timestamp` columns copy their table. Here is what the upgrade tests measured on an inbox of
one million rows (one in ten Scheduled, the rest Handled), on the Docker images Wolverine's tests use, with another
connection inserting into the inbox the whole time:

| Store | 7.0 migration | Slowest concurrent insert | Building `group_id` ahead of time | Slowest insert meanwhile |
|---|---|---|---|---|
| PostgreSQL | 0.9 s | 0.2 s | 0.1 s (`CREATE INDEX CONCURRENTLY`) | 3 ms |
| SQL Server | 0.6 s | 0.4 s | 0.5 s (`ONLINE = ON`) | 0.2 s |
| MySQL | 7.3 s | 4.2 s | 2.4 s (`ALGORITHM = INPLACE, LOCK = NONE`) | 18 ms |
| Oracle | 0.4 s | 0.1 s | 0.2 s (`ONLINE`) | 22 ms |
| SQLite | 1.5 s | 1.3 s | not useful, see below | |

Your numbers will scale with the size of your inbox and your hardware, so treat these as orders of magnitude.

* On **MySQL**, the expensive part is not the index but the inbox `timestamp` column. Its default is an expression,
  `(UTC_TIMESTAMP(6))`, and MySQL adds such a column by copying the table, which holds up writes to the inbox for the
  copy (4.1 seconds of the 7.3 for a million rows). Trim the handled rows (`KeepAfterMessageHandling`) before the
  upgrade, or add the columns ahead of time with an online schema change tool.
* On **PostgreSQL**, `CREATE INDEX` without `CONCURRENTLY` holds up writes to the inbox while the index builds. The
  outbox `timestamp` column defaults to `clock_timestamp()`, which rewrites the outbox, so migrate while a large outbox
  is drained.
* On **SQLite**, the first 7.0 start copies the inbox and the outbox into their new shape, and SQLite has one writer at
  a time.

Wolverine 7.0 builds the index the ordinary way. If that pause matters to you, build the column and the index before
the first 7.0 node starts, while the 6.x nodes keep running. The 7.0 migration finds them and leaves them as they are,
as long as the column type, the index name and the index definition match exactly what's below. Put your schema name
in place of `wolverine`.

```sql
-- PostgreSQL. CONCURRENTLY can't run inside a transaction
alter table wolverine.wolverine_incoming_envelopes add column if not exists group_id varchar;
create index concurrently if not exists idx_wolverine_incoming_envelopes_group_id
    on wolverine.wolverine_incoming_envelopes (group_id) where status = 'Scheduled';

-- SQL Server. ONLINE = ON needs Enterprise or Developer edition, or Azure SQL
alter table [wolverine].[wolverine_incoming_envelopes] add group_id varchar(500) null;
create index idx_wolverine_incoming_envelopes_group_id on [wolverine].[wolverine_incoming_envelopes] (group_id)
    where [status]='Scheduled' with (online = on);

-- MySQL (the schema is the database)
alter table `wolverine`.`wolverine_incoming_envelopes` add column group_id varchar(500) null, algorithm = instant;
create index idx_wolverine_incoming_envelopes_group_id on `wolverine`.`wolverine_incoming_envelopes` (group_id)
    algorithm = inplace lock = none;

-- Oracle (the schema is the user). ONLINE needs Enterprise Edition
alter table WOLVERINE.WOLVERINE_INCOMING_ENVELOPES add (group_id varchar2(500));
create index WOLVERINE.IDX_WOLVERINE_INCOMING_ENVELOPES_GROUP_ID on WOLVERINE.WOLVERINE_INCOMING_ENVELOPES (group_id) online;
```

A 6.x node ignores the extra column and index. On SQLite there's nothing to gain, because the first 7.0 start rebuilds
the inbox and every index on it anyway.

#### 6.x and 7.0 nodes on one store

7.0 only ever adds to the message store (GH-6137), so a 7.0 node never drops anything a 6.x node uses, and a 6.x node
reads and writes an upgraded store without trouble.

The other direction needs a recent 6.x release. Every 6.x release through 6.67.0 migrates the store on startup with
`AutoCreate.CreateOrUpdate`, and that migration drops the columns and indexes it doesn't know about. So a 6.67.0 or older
node that starts after the first 7.0 node, as old instances do during a rolling deployment, drops everything in the
table above, including the group id of every message 7.0 scheduled. On MySQL its migration then fails part way, and the
6.x node doesn't start. The next 7.0 node to start adds the objects again, but the group ids are gone (GH-6211). The
same goes for `dotnet run -- resources setup` or `AddResourceSetupOnStartup()` run by such an application.

6.67.1 fixes that: its message store migrations only ever add (GH-6137), so a 6.67.1 node leaves what 7.0 added alone,
on every store. Before the first 7.0 node starts, do one of these in every 6.x application that shares the store:

* **Upgrade it to 6.67.1 or later.** That's the simple path, and nothing else changes.
* **Or turn its migration off**, and leave it off until the last of its nodes is gone:

```cs
builder.Host.UseWolverine(opts =>
{
    // Wolverine 6.67.0 or older, while it shares the message store with Wolverine 7.0
    opts.AutoBuildMessageStorageOnStartup = AutoCreate.None;
});
```

A 6.67.0 node set up this way keeps working against the upgraded store, and what it schedules is there for 7.0 (with no
group id, as above).

On SQL Server, a 6.x node that migrates the store on startup, 6.67.1 included, writes its own body of the
`uspDiscardAndReassignOutgoing` stored procedure back, because the add-only rule covers tables, not procedures. Every
node keeps working, but until the next 7.0 node starts, a 7.0 node's outbox recovery claims rows unconditionally, as 6.x
does.

### Transport timestamp headers are written in round-trip ISO 8601

The transport envelope mappers now write the `sent-at`, `time-to-send` and `deliver-by` headers as invariant
round-trip (`"o"`) timestamps in UTC instead of Wolverine's own `yyyy-MM-dd HH:mm:ss:ffffff Z` format
([GH-3645](https://github.com/JasperFx/wolverine/issues/3645)). Standard date parsers in any language can read the
new values, and all seven fractional-second digits survive. Wolverine still reads the old format, so messages already
sitting in a broker, in durable storage or in a dead letter queue keep their scheduled time and expiration. There is
no database schema change.

A receiver that only understands the old format silently drops the scheduled time and expiration of a message sent
in the new one, so check what reads the messages before the first 7.0 node starts sending:

* **Wolverine 6.x** reads both formats (6.23.0 and later, [#3656](https://github.com/JasperFx/wolverine/pull/3656)).
* **Wolverine 5.x** nodes running beside 7.0 nodes need **WolverineFx 5.41.1 or later**, the first 5.x release with
  the same reader ([#4583](https://github.com/JasperFx/wolverine/pull/4583)).
* **Non-Wolverine consumers** that parse these headers themselves need to accept ISO 8601.

A custom envelope mapper that writes these headers itself keeps whatever format it writes.

### OpenTelemetry meter and metric names (BREAKING)

Wolverine's metrics move to the OpenTelemetry naming conventions in 7.0 (GH-5128):

* **The `Meter` is named exactly `Wolverine`**, the same as Wolverine's `ActivitySource`. It used to be
  `Wolverine:{ServiceName}`, so `AddMeter("Wolverine")` matched nothing and the Aspire dashboard listed one meter
  per application. `AddMeter("Wolverine")` now collects every Wolverine metric; `AddMeter("Wolverine*")` still works
  and also collects the separate `Wolverine.AI` and `Wolverine.CritterWatch` meters. A `MeterListener` or a view that
  compared the meter name to `"Wolverine:" + serviceName` has to compare it to `"Wolverine"`
  (`MetricsConstants.MeterName`). Several Wolverine hosts in one process now share one meter name, so tell them
  apart by the `source` tag, or by the `IWolverineRuntime.Meter` instance in a test.
* **The service is identified by the resource, not the meter name.** The OpenTelemetry SDK takes the resource's
  `service.name` from `OTEL_SERVICE_NAME`, and every Wolverine measurement still carries the `source` tag with
  `WolverineOptions.ServiceName`.
* **`WolverineOptions.ServiceName` defaults from `OTEL_SERVICE_NAME`** when it is set (an Aspire AppHost sets it for
  every project resource), and otherwise from the entry assembly as before. An explicit `opts.ServiceName`, or a
  `JasperFxOptions.ServiceName` set through `CritterStackDefaults()`, still wins.
  The name is also what node records, CritterWatch and the Event Model use, so if a service ran with
  `OTEL_SERVICE_NAME` set to something other than its assembly name, set `opts.ServiceName` explicitly to keep the
  old name.
* **Instrument names are dotted.** Backends that keep OpenTelemetry names as they are (OTLP into the Aspire
  dashboard, Honeycomb, Datadog and so on) see the new names, so rename those series in dashboards, alerts and
  queries. Only the separators changed, so a Prometheus exporter, which turns both `-` and `.` into `_`, produces the
  same `wolverine_messages_sent` style names as before. Units are unchanged.
* **The message type tag is `wolverine.message.type`** (GH-5450), where it was the bare `message.type`
  (`MetricsConstants.MessageTypeKey`). `message.type` is an old OpenTelemetry RPC semantic-convention attribute, so
  backends that migrate old semantic-convention names on ingest (Dash0 by default) renamed Wolverine's tag to
  `rpc_message_type`, and anything grouping by message type found nothing. Unlike the instrument names, this one
  changes under a Prometheus exporter too: `message_type` becomes `wolverine_message_type`, so update every
  `by (message_type, ...)` grouping and `{message_type="..."}` selector in dashboards, alerts and queries. The other
  tag keys (`message.destination`, `tenant.id`, `source`, `schedule.name`, `exception.type`) are unchanged, and so
  is the tracing tag `messaging.message_type`. There is no `RestoreV6Defaults()` switch for this, the same as for
  the instrument names.

| 6.x instrument | 7.0 instrument |
|---|---|
| `wolverine-messages-sent` | `wolverine.messages.sent` |
| `wolverine-execution-time` | `wolverine.execution.time` |
| `wolverine-messages-succeeded` | `wolverine.messages.succeeded` |
| `wolverine-dead-letter-queue` | `wolverine.dead_letter_queue` |
| `wolverine-fault-publish-failures` | `wolverine.fault_publish.failures` |
| `wolverine-effective-time` | `wolverine.effective.time` |
| `wolverine-inbox-count` | `wolverine.inbox.count` |
| `wolverine-outbox-count` | `wolverine.outbox.count` |
| `wolverine-scheduled-count` | `wolverine.scheduled.count` |
| `wolverine-database-connection-count` | `wolverine.database.connection.count` |
| `wolverine-database-connection-budget` | `wolverine.database.connection.budget` |
| `wolverine-leases-renewed` | `wolverine.leases.renewed` |
| `wolverine-leases-lost` | `wolverine.leases.lost` |
| `wolverine-lease-ceiling-reached` | `wolverine.lease.ceiling_reached` |
| `wolverine-duplicates-suppressed` | `wolverine.duplicates.suppressed` |
| `wolverine-idempotency-early-rotation` | `wolverine.idempotency.early_rotation` |
| `wolverine-messages-received` | `wolverine.messages.received` |
| `wolverine-execution-failure` | `wolverine.execution.failure` |
| `wolverine-recurring-occurrences-skipped` | `wolverine.recurring.occurrences_skipped` |

| 6.x tag key | 7.0 tag key | Prometheus label (6.x → 7.0) |
|---|---|---|
| `message.type` | `wolverine.message.type` | `message_type` → `wolverine_message_type` |

### Node workloads: HTTP-only, messaging and durability nodes

New in 7.0, and off unless you set it: `opts.Durability.Workloads` lets one build of your application run as an
HTTP tier, a messaging tier and the nodes that hold the durability agents. See [Node Roles](/guide/durability/node-roles).
The default is `All`, which is exactly what every node did in 6.x, and a node from 6.x reads as `All` to a 7.0 leader.

Upgrade every node to 7.0 before any node runs less than `All`. During a rolling upgrade a 6.x leader can still send
listeners to an HTTP-only node, because its even spread doesn't look at capabilities. The HTTP-only node refuses to
start them, so nothing runs where it shouldn't, but the leader keeps reassigning them until the leader is on 7.0.

The sweep that deletes [retained completed sagas](/guide/durability/sagas#keeping-completed-sagas), also new in 7.0,
runs only on a node with the `Durability` workload, like the rest of the storage housekeeping.

`DisableAllExternalListeners` now covers the listeners the cluster starts as agents. It used to stop only the listeners
a host starts with, so a process that set it still started an exclusive, leader-pinned, dynamic or sticky PostgreSQL
queue listener whenever it was given one, or gave itself one as the leader. It now refuses them, and the refusal is
logged as a failed agent start (GH-6242). In Balanced mode, a process that should take no part in the cluster's work
should also call `Durability.RunAsHttpOnlyNode()`.

### Exceptions in tracked session stages fail the session

<!-- Jeremy to review -->
A tracked session's secondary stages, added with `AddStage()` and used by `PauseThenCatchUpOnMartenDaemonActivity()`,
`PauseThenCatchUpOnAllMartenDaemonActivity()` and the Polecat and Fisher equivalents, used to drop any exception a
handler threw while the stage ran: only the stage's message history reached the session. In 7.0 those exceptions count
against the session like the main action's do, so a test whose catch-up stage hits a failing handler now fails with an
`AggregateException` (GH-6386). `DoNotAssertOnExceptionsDetected()` and the session's ignore rules apply to them as
they do to everything else. To keep the 6.x behaviour for a session, call `IgnoreExceptionsInStages()`:

```csharp
await host.TrackActivity()
    .PauseThenCatchUpOnMartenDaemonActivity()
    .IgnoreExceptionsInStages()
    .InvokeMessageAndWaitAsync(command);
```

See [exceptions in a stage fail the session](/guide/testing#exceptions-in-a-stage-fail-the-session).

### Changed during 6.x without a flag

These changed in 6.x minor releases, so `RestoreV6Defaults()` doesn't put them back. If you are coming from an early
6.x release, check each one:

| Change | Shipped in | What to do |
|---|---|---|
| **Successful message processing is logged at `Debug`** (GH-3490), where it was logged at `Information`. A per-message `Information` log was a real throughput cost on busy listeners | 6.21 | Nothing, unless you rely on that log line: then call `opts.Policies.MessageSuccessLogLevel(LogLevel.Information)`. See [logging](/guide/logging) |
| **Kafka `CommitMode` default** became `StoreThenAutoFlush` (GH-3150): offsets are stored per finished message and committed by the client's background committer, where earlier releases committed synchronously after every message | 6.13 | Nothing, unless you need strict per-message commits: then call `.CommitOffsets(CommitMode.PerMessage)`. See [Kafka behaviour changes](#kafka-behaviour-changes) for how commits run on Dekaf |
| **GCP Pub/Sub competing consumers share one subscription** (GH-4615), named after the topic, where each node used to create its own `{subscription}.{node number}` and handle every message | 6.41 | Let the old nodes drain their per-node subscriptions, then delete them by hand; Wolverine doesn't. Expect duplicates during a rolling deploy unless the listener is durable. `.SubscriptionPerNode()` on a listener keeps the old behaviour. See [GCP Pub/Sub listening](/guide/messaging/transports/gcp-pubsub/listening) |
| **NATS named consumers are created or updated on startup**: an existing JetStream consumer is brought in line with the listener's ack, `AckWait`, `MaxDeliver`, filter subject and `MaxAckPending` settings, where it used to be reused as it was | 6.47 | If you manage consumers outside the application, call `.Provisioning(NatsProvisioning.CreateOnly)` on `UseNats(...)`. See [NATS](/guide/messaging/transports/nats) |
| **SQL Server-ordered envelope ids** (GH-4902): when every message store is SQL Server (including the SQL Server transport, EF Core on SQL Server and Polecat) and `EnvelopeIdGeneration` isn't set, Wolverine switches to `NewIdSqlServerOrder` at startup | 6.49 | Nothing; no schema change. Set `EnvelopeIdGeneration` yourself, or pass `optimizeEnvelopeIdsForSqlServer: false`, to opt out. See [envelope IDs for SQL Server](/guide/messages#envelope-ids-for-sql-server) |
| **Cosmos DB inbox documents are partitioned by message identity** (GH-5059) under `MessageIdentity.IdOnly`, where they were partitioned by destination, so the same id arriving at two addresses is now recognized as a duplicate | 6.51 | Nothing; the container and partition key path are unchanged, and documents written by older versions still drain. Until they have, a redelivery of one of them isn't rejected. See [Cosmos DB](/guide/durability/cosmosdb) |
| **Omitted HTTP values bind the declared default** (GH-5099): an omitted query string, header or form value binds the parameter's default (`int limit = 50` binds 50, not 0) | 6.51.2 | Nothing; see [Wolverine.Http defaults](#wolverine-http-defaults-that-changed-in-7-0) |
| **gRPC status codes for concurrency and missing data** (GH-5983): a `JasperFx.ConcurrencyException` (including `StreamLockedException`) answers `Aborted`, an `ExistingStreamIdCollisionException` `AlreadyExists` and a `RequiredDataMissingException` `NotFound`, where all three answered `Internal`. The client maps `Aborted` back to a `ConcurrencyException` | 6.66 | Check gRPC clients that matched on `StatusCode.Internal` for these failures. See [gRPC errors](/guide/grpc/errors) |
| <!-- Jeremy to review --> **`UseX()` after a named broker configures the default broker** (GH-6065): with no broker name, `TransportCollection.GetOrCreate<T>()`, which `UseRabbitMq()`, `UseAzureServiceBus()` and the other `UseX()` methods call, returns the transport's default broker, where it returned the first broker of that type registered under any name. So `AddNamedRabbitMqBroker(new BrokerName("b"), ...)` followed by `UseRabbitMq()` used to configure broker `b` and never create the default | 6.67 | If an application registers only a named broker and then calls `UseX()`, it now gets a second, default broker. Configure the named broker through its own `AddNamed...Broker()` call instead. See [multiple brokers](/guide/messaging/transports/rabbitmq/multiple-brokers) |
| <!-- Jeremy to review --> **Tracked session stages run under the session's `Timeout()`** (GH-6376): a stage added with `AddStage()` or `PauseThenCatchUpOnMartenDaemonActivity()` kept the 5 second default whatever `Timeout()` said, and asserted on a timeout even under `DoNotAssertOnTimeout()` | 6.68.2 | Nothing; drop any workaround that ran a catch-up as the main action. See [timeouts](/guide/testing#timeouts-govern-the-whole-session) |
| **`[FromForm(Name = ...)]` arrays and `IFormFile` arguments read the declared name** (GH-6320, GH-6322): `[FromForm(Name = "tag-ids")] string[] tags` was read from the form field `tags`, and an `IFormFile` argument ignored `Name` <!-- Jeremy to review --> | 6.68 | A client that posted the parameter name must send the declared name. See [form field names](/guide/http/forms#form-field-names) |

### `.NET 9.0` support dropped (BREAKING)

Wolverine 7.0 targets **net10.0 and net11.0**. Move your application to .NET 10 or later, or stay on the latest
Wolverine 6.x release, which still targets net9.0.

Wolverine's own background services (the heartbeat publisher, the claim check sweeper and the broker dead letter queue
listeners) catch everything except cancellation, so none of them faults. .NET 11's `IHost.RunAsync()` and
`IHost.StopAsync()` now throw when *any* `BackgroundService` in the host has faulted, so a faulted service of your own
will surface there where earlier frameworks swallowed it; Wolverine still stops cleanly either way.

## Key Changes in 6.0

::: warning
6.0 is currently in active development on the `main` branch. Items below describe the
state of `main` as the 6.0 work proceeds -- the released 6.0 may add to or refine this
list. Bug fixes for the 5.x line continue to ship from the [`5.0` maintenance branch](https://github.com/JasperFx/wolverine/tree/5.0).
:::

### At a glance: settings & APIs that changed in 6.0

The table below is the **complete inventory** of changed defaults, removed APIs, and moved namespaces in 6.0. Anything not in this table is either backward-compatible (new property added with a sensible default) or an internal change with no observable surface. Each row links into the long-form explanation below; the `Migration action` column is the one-line summary if you only have time to skim.

| Setting / API | 5.x | 6.0 | Migration action |
|---|---|---|---|
| `WolverineOptions.ServiceLocationPolicy` | `AllowedButWarn` | **`NotAllowed`** *(BREAKING)* | Restructure registrations or [allow-list per type](#servicelocationpolicy-notallowed-is-the-default-breaking); or set `ServiceLocationPolicy.AllowedButWarn` (`opts.RestoreV5Defaults()` did this in 6.x and was removed in 7.0) |
| `WolverineOptions.UseNewtonsoftForSerialization(...)` | instance method on core `WolverineFx` | extension method in `WolverineFx.Newtonsoft` *(BREAKING)* | Install `WolverineFx.Newtonsoft`; add `using Wolverine.Newtonsoft;` |
| `IEndpointConfiguration<T>.CustomNewtonsoftJsonSerialization(...)` | instance method on the interface | extension method in `WolverineFx.Newtonsoft` *(BREAKING)* | Same |
| `IMassTransitInterop.UseNewtonsoftForSerialization(...)` | interface method | extension method in `WolverineFx.Newtonsoft` *(BREAKING)* | Same |
| `NewtonsoftSerializer` type | `Wolverine.Runtime.Serialization` namespace | `Wolverine.Newtonsoft` namespace *(BREAKING)* | Update `using` |
| `Subscription.Scope` JSON converter attribute | `[StringEnumConverter]` (Newtonsoft) | `[JsonStringEnumConverter]` (STJ) | Wire format unchanged; if you serialize `Subscription` yourself with Newtonsoft and rely on string-named scopes, configure `StringEnumConverter` on your own settings |
| `WolverineHttpOptions.UseNewtonsoftJsonForSerialization(...)` | instance method on core `WolverineFx.Http` | extension method in `WolverineFx.Http.Newtonsoft` *(BREAKING)* | Install `WolverineFx.Http.Newtonsoft`; call `services.AddWolverineHttpNewtonsoft();` alongside `AddWolverineHttp()`; add `using Wolverine.Http.Newtonsoft;` |
| `NewtonsoftHttpSerialization` type | `Wolverine.Http` namespace in core `WolverineFx.Http` | `Wolverine.Http.Newtonsoft` namespace in `WolverineFx.Http.Newtonsoft` *(BREAKING)* | Update `using` |
| `ProblemDetailsContinuationPolicy.WriteProblems` diagnostic logger dump | `JsonConvert.SerializeObject` (Newtonsoft) | `JsonSerializer.Serialize` (STJ) | None -- diagnostic-only log line; output shape unchanged |
| `SnapshotLifecycle` namespace | `Marten.Events.Projections` | `JasperFx.Events.Projections` *(BREAKING)* | Add `using JasperFx.Events.Projections;` |
| `OperationRole` namespace | `Marten.Internal.Operations` | `Weasel.Core` *(BREAKING)* | Add `using Weasel.Core;` |
| `DatabaseSagaSchema<,>` / `OracleSagaSchema<,>` namespace | `Wolverine.<Store>.Sagas`, and **the global namespace** for PostgreSQL | `Wolverine.<Store>.Internals` *(BREAKING)* | Add `using Wolverine.<Store>.Internals;`. These are "publinternal" -- public only so generated code can name them -- and are not a supported API |
| Lightweight relational saga serialization | `JsonSerializerOptions.Default`, not configurable | configurable via `UseSagaSerializerOptions(...)` | None unless publishing Native AOT, where it is now **required** -- see [below](#sagas-work-under-native-aot) |
| Target framework | `net8.0;net9.0;net10.0` | `net9.0;net10.0` *(BREAKING)* | Move to .NET 9+ or pin Wolverine 5.x |
| Critter-stack package versions | 1.x line | 2.0-alpha line | Bump in lockstep across JasperFx, Marten, Polecat -- full table below |
| `IForwardsTo<T>` discovery | implicit assembly scan at startup | **explicit `opts.RegisterMessageForwarder<TFrom, TTo>()`** *(BREAKING)* | Register each forwarder explicitly; in 6.x you could temporarily call [`opts.UseAutomaticForwarderDiscovery()`](#iforwardsto-t-discovery-is-now-explicit-breaking) (`[Obsolete]`, removed in 7.0) |
| `MartenConfigurationExpression.EventForwardingToWolverine(...)` | extension method on the Marten configuration expression *(both overloads `[Obsolete]` since 3.x)* | **removed** *(BREAKING)* | Move the flag into the `IntegrateWithWolverine` callback: [`IntegrateWithWolverine(x => x.UseFastEventForwarding = true)`](#eventforwardingtowolverine-removed-breaking) |
| `RedisTransport.BuildRedisStreamUri(...)` | static helper on `RedisTransport` *(`[Obsolete]`)* | **removed** *(BREAKING)* | Call [`RedisEndpointUri.Stream(...)`](#redistransport-buildredisstreamuri-removed-breaking) -- identical signature, drop the helper |
| `PulsarEndpoint.UriFor(...)` | static helpers on `PulsarEndpoint` *(both overloads `[Obsolete]`)* | **removed** *(BREAKING)* | For the Wolverine-URI form, call [`PulsarEndpointUri.Topic(...)`](#pulsarendpoint-urifor-removed-breaking); the native-topic-path form (`persistent://...`) was an internal-only seam now covered by `PulsarEndpoint.NativeTopicPath` |
| Runtime code generation (Roslyn) | bundled in core `WolverineFx` (via `JasperFx.RuntimeCompiler`) | **moved to the opt-in `WolverineFx.RuntimeCompilation` package** *(BREAKING for `TypeLoadMode.Dynamic`/`Auto`)* | Reference [`WolverineFx.RuntimeCompilation`](#runtime-code-generation-moved-to-the-wolverinefx-runtimecompilation-package-breaking) (it auto-registers), or pre-generate with `TypeLoadMode.Static` |
| **One-line full revert** | n/a | [`opts.RestoreV5Defaults()`](#one-line-revert-restorev5defaults-removed-in-7-0) *(removed in 7.0)* | Flip every runtime default this method covers back to its 5.x value |

::: tip
If you just want to adopt the 6.0 API surface and bug fixes without simultaneously adopting the new runtime defaults, call [`opts.RestoreV5Defaults()`](#one-line-revert-restorev5defaults-removed-in-7-0) once at the top of your `UseWolverine` lambda. Then opt into each new default at your own pace.
:::

---

### `.NET 8.0` support dropped (BREAKING)

Wolverine 6.0 requires **.NET 9.0 or .NET 10.0**. The JasperFx 2.0-alpha line that the rest of 6.0 builds on no longer targets net8.0, so neither does Wolverine.

If you're on .NET 8 LTS and aren't ready to move:

- Pin to the latest Wolverine 5.x release.
- Bug fixes for the 5.x line continue to ship from the [`5.0` maintenance branch](https://github.com/JasperFx/wolverine/tree/5.0) -- open issues / PRs that target that branch the same way you do for `main`.

### Critter-stack 2.0-alpha dependency line (BREAKING)

The whole critter-stack moved to a coordinated 2.0-alpha set of packages built on JasperFx 2.0. Wolverine 6.0 pins:

| Package | 5.x line | 6.0 |
|---|---|---|
| JasperFx | 1.31.x | 2.0.0-alpha.10 |
| JasperFx.Events | 1.36.x | 2.0.0-alpha.3 |
| JasperFx.RuntimeCompiler | 4.5.x | 2.0.0-alpha.2 |
| JasperFx.SourceGeneration | 1.1.x | 2.0.0-alpha.2 |
| Marten | 8.35.x | 9.0.0-alpha.1 |
| Marten.AspNetCore | 8.35.x | 9.0.0-alpha.1 |
| Polecat | 2.1.x | 4.0.0-alpha.1 |

If you reference any of these directly from your own project, bump in lockstep with Wolverine.

### `SnapshotLifecycle` moved to `JasperFx.Events.Projections` (BREAKING)

`Marten.Events.Projections.SnapshotLifecycle` no longer exists in Marten 9. The same type now lives at `JasperFx.Events.Projections.SnapshotLifecycle` and is consumed by both Marten and Polecat.

If you import `using Marten.Events.Projections;` and reference `SnapshotLifecycle.Inline` / `SnapshotLifecycle.Async`, add `using JasperFx.Events.Projections;` alongside it. Marten's `Snapshot<T>(...)` overload still accepts the type from this new namespace.

There is no Wolverine documentation page for `SnapshotLifecycle` itself -- it's a Marten projection-configuration type. The Marten 9 projection docs cover its full semantics; the only Wolverine-visible change is the `using` directive.

### `OperationRole` moved to `Weasel.Core` (BREAKING)

If you write custom `IStorageOperation` implementations (rare but supported), `OperationRole` now lives in `Weasel.Core` instead of `Marten.Internal.Operations`. Add `using Weasel.Core;`.

No Wolverine documentation page covers this directly -- `IStorageOperation` is Marten internals territory. The only Wolverine-visible change is the `using` directive.

### Relational saga schema types moved to `Internals` (BREAKING)

The lightweight relational saga schema types moved out of `Wolverine.<Store>.Sagas` and into
`Wolverine.<Store>.Internals`:

| Package | 5.x namespace | 6.0 namespace |
|---|---|---|
| `WolverineFx.Postgresql` | **none -- the global namespace** | `Wolverine.Postgresql.Internals` |
| `WolverineFx.SqlServer` | `Wolverine.SqlServer.Sagas` | `Wolverine.SqlServer.Internals` |
| `WolverineFx.Sqlite` | `Wolverine.Sqlite.Sagas` | `Wolverine.Sqlite.Internals` |
| `WolverineFx.MySql` | `Wolverine.MySql.Sagas` | `Wolverine.MySql.Internals` |
| `WolverineFx.Oracle` | `Wolverine.Oracle.Sagas` | `Wolverine.Oracle.Internals` |

The PostgreSQL one is the reason this is worth your attention: its file carried no `namespace`
declaration at all, so a **public** type named `DatabaseSagaSchema<T, TId>` sat in the *global*
namespace of a shipped package -- visible unqualified in every file of every project that referenced
`WolverineFx.Postgresql`, and colliding by name with the four sibling packages' versions of the same
type.

These types are *publinternal*: technically public, deliberately not part of the supported surface.
They are public only because Wolverine's generated saga code has to name the closed type in order to
construct it, and a `typeof()` in generated code cannot see an `internal` type. The `Internals`
namespace says so. If you are referencing one directly, you are almost certainly reaching for
something that should be solved another way -- but the migration is just a `using`.

### Sagas work under Native AOT

Sagas could not run in a published Native AOT image at all before 6.0, for three separate reasons -- 
a generic virtual method ILC cannot dispatch, a rooting attribute that preserves metadata without
generating code, and saga JSON serialization with no configurable options. All three are fixed, and
CI now publishes and runs a real native image that drives a saga end to end.

One thing is **required of your application** if you publish Native AOT: `PublishAot` disables
reflection-based `System.Text.Json`, so you have to hand Wolverine a source-generated
`JsonSerializerContext` for your saga state types.

```csharp
[JsonSerializable(typeof(MySaga))]
internal partial class MySagaJsonContext : JsonSerializerContext;

// ...

opts.PersistMessagesWithPostgresql(connectionString)
    .UseSagaSerializerOptions(new JsonSerializerOptions
    {
        TypeInfoResolver = MySagaJsonContext.Default
    });
```

`UseSagaSerializerOptions(...)` is available on all five relational persistence builders and applies
to tenant databases as well as the main one. Leaving it unset preserves the previous behaviour
exactly, so it costs nothing if you are not publishing AOT.

### `ServiceLocationPolicy.NotAllowed` is the default (BREAKING)

In Wolverine 6.0, `WolverineOptions.ServiceLocationPolicy` defaults to `NotAllowed` (was `AllowedButWarn` in 5.x). Apps that previously relied on Wolverine's code generation falling back to service location at runtime now throw `InvalidServiceLocationException` on startup.

**Preferred upgrade path** -- change IoC registrations to forms Wolverine can see through:

- `AddScoped<TInterface, TImpl>()` instead of `AddScoped<TInterface>(sp => new TImpl(...))`
- Constructor injection into your handlers (Wolverine inlines that into generated code)

**Escape hatch** -- opt specific types into the allow-list:

```csharp
opts.CodeGeneration.AlwaysUseServiceLocationFor<IMyOpaqueService>();
```

Use this for services with genuinely opaque lambda factory registrations (Refit proxies, EF Core `DbContext` types with runtime configuration, etc.). The rest of the codegen stays inlined; only the listed types route through the service locator.

**To prepare while still on 5.x:**

1. Run your app with `Warning`-level (or lower) logging on the `Wolverine` category. Look for log messages starting with `Utilizing service location for ...`.
2. For each one, either restructure the registration (preferred) or opt the type in explicitly with `opts.CodeGeneration.AlwaysUseServiceLocationFor<T>()`.
3. Once the warnings are gone, set `opts.ServiceLocationPolicy = ServiceLocationPolicy.NotAllowed` on 5.x to assert the absence going forward -- on 6.0 this is the default, no explicit assignment needed.

See [Code Generation](/guide/codegen.html) for the full IoC + service-location story, including the LOUD callout at the top of that page.

### One-line revert: `RestoreV5Defaults()` (removed in 7.0)

::: warning
`RestoreV5Defaults()` was removed in Wolverine 7.0. Set `opts.ServiceLocationPolicy = ServiceLocationPolicy.AllowedButWarn;` instead, and see [`RestoreV6Defaults()`](#defaults-that-changed-in-7-0-restorev6defaults) for the 7.0 defaults.
:::

For applications that want to adopt Wolverine 6's API surface, NuGet line, target frameworks, and bug fixes -- without simultaneously adopting its new runtime defaults -- Wolverine 6.0 adds a one-line escape hatch:

```csharp
builder.Host.UseWolverine(opts =>
{
    opts.RestoreV5Defaults();
    // … the rest of your configuration
});
```

`RestoreV5Defaults()` flips every runtime default that changed between Wolverine 5.x and 6.x back to its 5.x value. Today that means **one** default: `ServiceLocationPolicy` flips from `NotAllowed` back to `AllowedButWarn`. As more defaults flip between 6.0 and 6.x patch releases, they get added to this method and to the [at-a-glance table above](#at-a-glance-settings-apis-that-changed-in-6-0).

**What this method does NOT do:**

- **It does not change the default JSON serializer.** System.Text.Json has been the Wolverine default since **5.0** (`UseSystemTextJsonForSerialization()` is wired in the `WolverineOptions` constructor). There is no 5.x Newtonsoft default to restore. If you want Newtonsoft as the default (the 4.x-and-earlier behavior), install [`WolverineFx.Newtonsoft`](#newtonsoft-json-moved-to-wolverinefx-newtonsoft-package-breaking) and call `opts.UseNewtonsoftForSerialization()` explicitly.
- **It does not change build-time things.** Dropping `net8.0` and moving to the JasperFx 2.0-alpha NuGet line are not runtime flags. Either move to net9+ or pin Wolverine 5.x.
- **It does not change package layout.** Newtonsoft moving to its own NuGet package is resolved by `dotnet add package WolverineFx.Newtonsoft`, not by a runtime call.

**Treat it as a temporary migration step.** The point of upgrading to 6.0 is to adopt the new defaults eventually; `RestoreV5Defaults()` exists so you can sequence the migration -- adopt 6.0's API + bug fixes today, then remove the call and opt into each new default at your own pace.

### Newtonsoft.Json moved to `WolverineFx.Newtonsoft` package (BREAKING)

The core `WolverineFx` NuGet package no longer depends on Newtonsoft.Json. All Newtonsoft integration moved to a separate `WolverineFx.Newtonsoft` package and is exposed as **extension methods** rather than instance methods on `WolverineOptions` / `IEndpointConfiguration` / `IMassTransitInterop`.

If you call any of the following 5.x APIs:

- `WolverineOptions.UseNewtonsoftForSerialization(...)`
- `IEndpointConfiguration<T>.CustomNewtonsoftJsonSerialization(...)`
- `IMassTransitInterop.UseNewtonsoftForSerialization(...)`
- `new NewtonsoftSerializer(...)` directly

you must:

1. **Install the new package**: `dotnet add package WolverineFx.Newtonsoft`
2. **Add `using Wolverine.Newtonsoft;`** to bring the extension methods (and the `NewtonsoftSerializer` type) into scope.

The call surface itself is unchanged -- `opts.UseNewtonsoftForSerialization(settings => …)` etc. work exactly as before, they're just extension methods now. See the [Newtonsoft.Json Serialization](/guide/messages.html#newtonsoft-json-serialization) section of the serialization docs.

Transports that pin a `NewtonsoftSerializer` internally for NServiceBus / MassTransit wire-compat (RabbitMQ's `UseNServiceBusInterop()`, the AWS SQS and SNS NServiceBus mappers, Azure Service Bus listeners) carry the `WolverineFx.Newtonsoft` dependency for you. You don't need to install it explicitly unless you call one of the Newtonsoft APIs from your own code.

In a related cleanup, `Subscription.Scope` no longer carries a `[Newtonsoft.Json.Converters.StringEnumConverter]` attribute -- it's now annotated with `[System.Text.Json.Serialization.JsonStringEnumConverter]`. Wire format is unchanged (still string-named scopes). If you serialize `Subscription` instances yourself with Newtonsoft and rely on the string-named scope shape, configure `StringEnumConverter` on your own settings explicitly.

### `Wolverine.Http` Newtonsoft moved to `WolverineFx.Http.Newtonsoft` package (BREAKING)

Mirrors the core extraction above: the `WolverineFx.Http` NuGet package no longer depends on Newtonsoft.Json. All Newtonsoft-flavored HTTP serialization moved to a separate `WolverineFx.Http.Newtonsoft` package and is exposed as an **extension method** rather than an instance method on `WolverineHttpOptions`.

If you call the following 5.x API:

- `WolverineHttpOptions.UseNewtonsoftJsonForSerialization(...)`
- `new NewtonsoftHttpSerialization(...)` directly (rare -- it was an internal-feeling singleton)

you must:

1. **Install the new package**: `dotnet add package WolverineFx.Http.Newtonsoft`
2. **Register the package's services** alongside `AddWolverineHttp()`:
   ```csharp
   builder.Services.AddWolverineHttp();
   builder.Services.AddWolverineHttpNewtonsoft();   // new
   ```
3. **Add `using Wolverine.Http.Newtonsoft;`** to bring the extension method (and the `NewtonsoftHttpSerialization` type) into scope.

The call surface itself is unchanged -- `opts.UseNewtonsoftJsonForSerialization(settings => …)` works exactly as before, it's just an extension method now. See the [HTTP JSON serialization docs](/guide/http/json.html#using-newtonsoft-json) for the full example.

Core `WolverineFx.Http` retains the `JsonUsage.NewtonsoftJson` enum value so the public switch shape doesn't change. The codegen path inside `JsonResourceWriterPolicy` / `JsonBodyParameterStrategy` now dispatches through an internal `INewtonsoftHttpCodeGen` seam implemented in the new package; selecting `JsonUsage.NewtonsoftJson` without the package installed throws an `InvalidOperationException` at codegen time pointing you at `dotnet add package WolverineFx.Http.Newtonsoft`.

In a related cleanup, `ProblemDetailsContinuationPolicy.WriteProblems` (which dumps the `ProblemDetails` payload into the log line for the "found problems with this message" diagnostic) switched from `Newtonsoft.Json.JsonConvert.SerializeObject` to `System.Text.Json.JsonSerializer.Serialize`. This is a logging dump only -- `ProblemDetails` round-trips cleanly through STJ; there is no observable output-format change.

### Runtime code generation moved to the `WolverineFx.RuntimeCompilation` package (BREAKING)

In 5.x, core `WolverineFx` referenced `JasperFx.RuntimeCompiler` (≈100 MB of Roslyn assemblies) and registered a default `IAssemblyGenerator`, so runtime code generation always "just worked." In 6.0 that dependency is **removed from core** and lives only in the opt-in **`WolverineFx.RuntimeCompilation`** package. This lets `TypeLoadMode.Static` / Native-AOT deployments ship without Roslyn -- smaller binaries, faster cold start -- but it is a breaking change for apps that compile at runtime.

**Who is affected:** any app running `TypeLoadMode.Dynamic` (the default) or `TypeLoadMode.Auto`. Such an app now fails fast at startup with an error telling you to add the package or switch to Static:

> Wolverine is running in TypeLoadMode.Dynamic, which compiles handler/middleware code at runtime, but no IAssemblyGenerator (Roslyn) is registered. Core WolverineFx no longer ships the runtime compiler. Either add the 'WolverineFx.RuntimeCompilation' NuGet package (it auto-registers when referenced, or call opts.UseRuntimeCompilation() in UseWolverine(...)), or pre-generate code with 'dotnet run -- codegen write' and set opts.CodeGeneration.TypeLoadMode = TypeLoadMode.Static.

**Migration -- pick one:**

1. **Keep runtime codegen (simplest).** Reference the package; that's all -- its `[WolverineModule]` auto-registers the Roslyn `IAssemblyGenerator` at bootstrap:
   ```sh
   dotnet add package WolverineFx.RuntimeCompilation
   ```
   If you've disabled extension auto-discovery (`ExtensionDiscovery.ManualOnly`), the module won't load automatically -- call `opts.UseRuntimeCompilation()` inside `UseWolverine(...)` instead.

2. **Go Roslyn-free in production (recommended for AOT / fast cold start).** Pre-generate code with `dotnet run -- codegen write`, commit `Internal/Generated`, and set `opts.CodeGeneration.TypeLoadMode = TypeLoadMode.Static`. Reference `WolverineFx.RuntimeCompilation` only as a dev/build-time dependency (for `codegen write`); production ships without Roslyn. See the [Code Generation guide](/guide/codegen).

`WolverineFx.RuntimeCompilation` is available from `6.0.0-rc.2` onward.

### `IForwardsTo<T>` discovery is now explicit (BREAKING)

Wolverine 5.x scanned the application assembly at handler-graph compile time for every concrete type that implemented `IForwardsTo<T>` and wired the source-type → target-type forwarding automatically. That scan walks `Assembly.ExportedTypes` and is **not trim/AOT-clean** -- so 6.0 removes it from the default startup path as part of the [AOT pillar](https://github.com/JasperFx/wolverine/issues/2746). Any application that relied on the implicit scan needs to opt in to one of two paths:

**Preferred upgrade path** -- register each `IForwardsTo<T>` pair explicitly in your `UseWolverine` lambda:

```csharp
opts.RegisterMessageForwarder<PersonBorn, PersonBornV2>();
```

There's also a single-type-argument overload that derives the target type from the `IForwardsTo<>` closure (handy for attribute-driven helpers):

```csharp
opts.RegisterMessageForwarder<PersonBorn>(); // resolves to <PersonBorn, PersonBornV2>
```

Both forms feed `WolverineOptions.ExplicitMessageForwarders`, which is drained inside `HandlerGraph.Compile` -- exactly where `Forwarders.FindForwards(Assembly)` used to run. The on-the-wire dispatch behavior (the older message type's `Transform()` builds the newer message, the newer message's handler runs) is unchanged.

**Escape hatch (6.x only) -- opt back into the legacy scan:**

```csharp
opts.UseAutomaticForwarderDiscovery();
```

This re-enables the 5.x assembly scan against `WolverineOptions.ApplicationAssembly`. It is marked `[Obsolete]` and `[RequiresUnreferencedCode]` because the underlying scan walks exported types and the trimmer cannot prove which forwarder types are reachable. It was a backward-compatibility escape valve for the 6.0 release cycle and **was removed in 7.0** -- see [obsolete flags removed in 7.0](#dead-and-obsolete-flags-removed-breaking).

If you don't use `IForwardsTo<T>` at all, no change is needed.

### `EventForwardingToWolverine()` removed (BREAKING)

Both `MartenConfigurationExpression.EventForwardingToWolverine(...)` extension method overloads (parameterless and the one taking `Action<IEventForwarding>`) were marked `[Obsolete]` in the 3.x line with a "will be removed in Wolverine 4.0" notice. They are now actually removed in 6.0.

The replacement has been available since 3.0: set `MartenIntegration.UseFastEventForwarding = true` inside the `IntegrateWithWolverine` configure callback. Event-subscription transformations (`SubscribeToEvent<T>().TransformedTo(...)`) live on the same `MartenIntegration` instance, so they move into the same callback.

**Before (5.x):**

```csharp
services.AddMarten(opts => opts.Connection(connString))
    .IntegrateWithWolverine()
    .EventForwardingToWolverine();
```

**After (6.0):**

```csharp
services.AddMarten(opts => opts.Connection(connString))
    .IntegrateWithWolverine(x => x.UseFastEventForwarding = true);
```

The `Action<IEventForwarding>` overload migrates to the same callback:

```csharp
services.AddMarten(opts => opts.Connection(connString))
    .IntegrateWithWolverine(x =>
    {
        x.UseFastEventForwarding = true;
        x.SubscribeToEvent<SecondEvent>()
            .TransformedTo(e => new SecondMessage(e.StreamId, e.Sequence));
    });
```

### `RedisTransport.BuildRedisStreamUri(...)` removed (BREAKING)

Both `RedisTransport.BuildRedisStreamUri(...)` overloads (the 2-param `(streamKey, databaseId)` form and the 3-param `(streamKey, databaseId, consumerGroup)` form) were marked `[Obsolete]` and were thin forwarders to `RedisEndpointUri.Stream(...)`. They're now removed in 6.0.

Replace any call to `RedisTransport.BuildRedisStreamUri(...)` with the identical-signature `RedisEndpointUri.Stream(...)`:

**Before:**

```csharp
var uri = RedisTransport.BuildRedisStreamUri("orders", databaseId: 3);
```

**After:**

```csharp
var uri = RedisEndpointUri.Stream("orders", databaseId: 3);
```

If you never called these helpers directly (most users don't -- Wolverine builds these URIs internally from `ListenToRedisStream(...)` / `PublishToRedisStream(...)`), no change is needed.
### `PulsarEndpoint.UriFor(...)` removed (BREAKING)

Both `PulsarEndpoint.UriFor(...)` overloads were `[Obsolete]` in the 5.x line and are now removed in 6.0:

- **`UriFor(string topicPath)`** -- was a thin forwarder to `PulsarEndpointUri.Topic(topicPath)`. Replace any caller with `PulsarEndpointUri.Topic(...)` directly. Same signature, same return shape.

- **`UriFor(bool persistent, string tenant, string @namespace, string topicName)`** -- returned a Pulsar-*native* topic path of the form `persistent://{tenant}/{ns}/{topic}` for hand-off to the native Pulsar client. That is NOT a Wolverine endpoint URI (`pulsar://...`); the two forms are deliberately not interchangeable. The internal Pulsar transport now uses a renamed helper `PulsarEndpoint.NativeTopicPath(...)` (also `internal`, same signature). External callers of the old `UriFor(bool, ...)` overload were rare-to-nonexistent -- if you need this form for your own native-Pulsar interop, construct it directly:

  ```csharp
  var scheme = persistent ? "persistent" : "non-persistent";
  var nativePath = new Uri($"{scheme}://{tenant}/{@namespace}/{topicName}");
  ```

If you only ever called `UriFor(string)`, this is a one-line `using`-already-imported rename.

### Performance: per-endpoint serializer cache pre-population

The `Endpoint._serializers` cache that used to fill on first-miss at runtime is now pre-populated during `Endpoint.Compile()` with every globally-registered serializer. Effect for users: zero behavioral change; the hot-path serializer lookup is now a pure read.

Side note for users who register an `IMessageSerializer` *after* host startup: the post-Compile registration is still picked up via fallback to the global serializer registry on miss, but it's no longer cached on the endpoint. Either register the serializer before `StartAsync()` (the documented path) or use the endpoint-level `RegisterSerializer(...)` API on the specific endpoint that should see it.

### Performance conventions for contributors

Wolverine's hot-path dictionary lookups stay on `ImHashMap<TKey, TValue>` -- this is now codified in [the contributors' CLAUDE.md](https://github.com/JasperFx/wolverine/blob/main/CLAUDE.md#performance-conventions). If you're contributing a perf PR and feel the urge to swap `ImHashMap` for `FrozenDictionary`, read that section first. The right fix for hot-path mutation is bootstrap-time pre-population in the relevant `Compile()` path, not a data-structure swap.

### Stale `DefaultSerializer` XmlDoc fixed

A long-standing XmlDoc on `WolverineOptions.DefaultSerializer` claimed Newtonsoft.Json as the default. System.Text.Json has actually been the default since Wolverine **5.0** (`UseSystemTextJsonForSerialization()` is wired in the default constructor). The XmlDoc was finally corrected in 6.0; no behavior change.

## Key Changes in 5.0

5.0 had very few breaking changes in the public API, but some in "publinternals" types most users would never touch. The
biggest change in the internals is the replacement of the venerable [TPL DataFlow library](https://learn.microsoft.com/en-us/dotnet/standard/parallel-programming/dataflow-task-parallel-library) 
with the [System.Threading.Channels library](https://learn.microsoft.com/en-us/dotnet/core/extensions/channels)
in every place that Wolverine uses in memory queueing. The only change this caused to the public API was the removal of
the option for direct configuration of the TPL DataFlow `ExecutionOptions`. Endpoint ordering and parallelization options
are unchanged otherwise in the public fluent interface for configuration. 

The `IntegrateWithWolverine()` syntax for ["ancillary stores"](/guide/durability/marten/ancillary-stores) changed to a [nested closure](https://martinfowler.com/dslCatalog/nestedClosure.html) syntax to be more consistent
with the syntax for the main [Marten](https://martendb.io) store. The [Wolverine managed distribution of Marten projections and subscriptions](/guide/durability/marten/distribution)
now applies to the ancillary stores as well. 

The new [Partitioned Sequential Messaging](/guide/messaging/partitioning) feature is a potentially huge step forward for
building a Wolverine system that can efficiently and resiliently handle concurrent access to sensitive resources.

The [Aggregate Handler Workflow](/guide/durability/marten/event-sourcing) feature with Marten now supports strong typed identifiers.

The declarative data access features with Marten (`[Aggregate]`, `[ReadAggregate]`, `[Entity]` or `[Document]`) can utilize
Marten batch querying for better efficiency when a handler or HTTP endpoint uses more than one declaration for data loading.

Better control over how [Wolverine generates code with respect to IoC container usage](/guide/codegen.html#wolverine-code-generation-and-ioc).

`IServiceContainer` moved to the `JasperFx` namespace.

By and large, we've *tried* to replace any API nomenclature using "master" with "main."

## Key Changes in 4.0

* Wolverine dropped all support for .NET 6/7
* The previous dependencies on Oakton, JasperFx.Core, and JasperFx.CodeGeneration were all combined into a single [JasperFx](https://github.com/jasperfx/jasperfx) library. There are shims for any method with "Oakton" in its name, but these are marked as `[Obsolete]`. You can pretty well do a find and replace for "Oakton" to "JasperFx". If your Oakton command classes live in a different project than the runnable application, add this to that project's `Properties/AssemblyInfo.cs` file:
  ```cs
  using JasperFx;

  [assembly: JasperFxAssembly]
  ```
  This attribute replaces the older Oakton assembly attribute:
  ```cs
  using Oakton;

  [assembly: OaktonCommandAssembly]
  ```
* Internally, the full "Critter Stack" is trying to use `Uri` values to identify databases when targeting multiple databases in either a modular monolith approach or with multi-tenancy
* Many of the internal dependencies like Marten or AWS SQS SDK Nugets were updated
* The signature of the Kafka `IKafkaEnvelopeMapper` changed somewhat to be more efficient in message serialization
* Wolverine now supports [multi-tenancy through separate databases for EF Core](/guide/durability/efcore/multi-tenancy)
* The Open Telemetry span names for executing a message are now the [Wolverine message type name](/guide/messages.html#message-type-name-or-alias)

## Key Changes in 3.0

The 3.0 release did not have any breaking changes to the public API, but does come with some significant internal
changes.

### Built-in IoC Container

The biggest change is that Wolverine no longer automatically replaces the built in `ServiceProvider` and
uses the .NET conforming container directly. At this point it is theoretically possible to use Wolverine with
any IoC library that fully supports the ASP.Net Core DI conformance behavior, but Wolverine has only been
tested against the default `ServiceProvider`.

Do be aware that `ServiceProvider` is stricter than some third-party containers about service resolution and
lifetime scoping, so there might be some hiccups. See the [Configuration Guide](/guide/configuration) for more
information. Wolverine uses the IoC configuration to generate code that inlines dependency creation in a way
that's more efficient than resolving through an IoC tool at runtime when it can.

::: tip
If you have any issues with Wolverine's code generation about your message handlers or HTTP endpoints after
upgrading, please open a GitHub issue with Wolverine.
:::

Wolverine 3.0 can now be bootstrapped with the `HostApplicationBuilder` or any standard .NET bootstrapping mechanism through
`IServiceCollection.AddWolverine()`. The limitation of having to use `IHostBuilder` is gone.

### Marten Integration

The Marten/Wolverine `IntegrateWithWolverine()` integration syntax changed from a *lot* of optional arguments to a single
call with a nested lambda registration like this:

<!-- snippet: sample_using_integrate_with_wolverine_with_multiple_options -->
<a id='snippet-sample_using_integrate_with_wolverine_with_multiple_options'></a>
```cs
services.AddMarten(opts =>
    {
        opts.Connection(Servers.PostgresConnectionString);
        opts.DisableNpgsqlLogging = true;
    })
    .IntegrateWithWolverine(w =>
    {
        w.MessageStorageSchemaName = "public";
        w.TransportSchemaName = "public";
    })
    .ApplyAllDatabaseChangesOnStartup();
```
<sup><a href='https://github.com/JasperFx/wolverine/blob/main/src/Persistence/DuplicateMessageSending/Program.cs#L50-L63' title='Snippet source file'>snippet source</a> | <a href='#snippet-sample_using_integrate_with_wolverine_with_multiple_options' title='Start of snippet'>anchor</a></sup>
<!-- endSnippet -->

All Marten/Wolverine integration options are available by this one syntax call now, with the exception of event subscriptions.

### Wolverine.RabbitMq

The RabbitMq transport received a significant overhaul for 3.0.

#### RabbitMq Client v7

The RabbitMq .NET client has been updated to v7, bringing with it an internal rewrite to support async I/O and vastly improved memory usage & throughput. This version also supports OTEL out of the box.

::: warning
RabbitMq v7 is newly released. If you use another RabbitMQ wrapper/bus in your application, hold off on upgrading until it also supports v7.
:::

#### Conventional Routing Improvements
- Queue bindings can now be manually overridden on a per-message basis via `BindToExchange`, this is useful for scenarios where you wish to use conventional naming between different applications but need other exchange types apart from `FanOut`. This should make conventional routing the default usage in the majority of situations. See [Conventional Routing](/guide/messaging/transports/rabbitmq/conventional-routing) for more information.
- Conventional routing entity creation has been split between the sender and receive side. Previously the sender would generate all exchange and queue bindings, but now if the sender has no handlers for a specific message, the queues will not be created.

#### General RabbitMQ Improvements
- Added support for Headers exchange
- Queues now apply bindings instead of exchanges. This is an internal change and shouldn't result in any obvious differences for users.
- The configuration model has expanded flexibility with Queues now bindable to Exchanges, alongside the existing model of Exchanges binding to Queues.
- The previous `BindExchange()` syntax was renamed to `DeclareExchange()` to better reflect Rabbit MQ operations

### Sagas

Wolverine 3.0 added optimistic concurrency support to the stateful `Saga` support. This will potentially cause database
migrations for any Marten-backed `Saga` types as it will now require the numeric version storage.

### Leader Election

The leader election functionality in Wolverine has been largely rewritten and *should* eliminate the issues with poor 
behavior in clusters or local debugging time usage where nodes do not gracefully shut down. Internal testing has shown
a significant improvement in Wolverine's ability to detect node changes and rollover the leadership election.

### Wolverine.PostgresSql

The PostgreSQL transport option requires you to explicitly set the `transportSchema`, or Wolverine will fall through to
using `wolverine_queues` as the schema for the database backed queues. Wolverine will no longer use the envelope storage
schema for the queues.

### Wolverine.Http

For [Wolverine.Http usage](/guide/http/), the Wolverine 3.0 usage of the built in `ServiceProvider`
necessitates the usage of this API to register necessary services for Wolverine.HTTP in addition to
adding the Wolverine endpoints:

<!-- snippet: sample_adding_http_services -->
<a id='snippet-sample_adding_http_services'></a>
```cs
var builder = WebApplication.CreateBuilder(args);

// Add services to the container.

// Necessary services for Wolverine HTTP
// And don't worry, if you forget this, Wolverine
// will assert this is missing on startup:(
builder.Services.AddWolverineHttp();
```
<sup><a href='https://github.com/JasperFx/wolverine/blob/main/src/Http/WolverineWebApi/Program.cs#L45-L55' title='Snippet source file'>snippet source</a> | <a href='#snippet-sample_adding_http_services' title='Start of snippet'>anchor</a></sup>
<!-- endSnippet -->

Also for Wolverine.Http users, the `[Document]` attribute behavior in the Marten integration is now "required by default."

### Azure Service Bus

The Azure Service Bus will now "sanitize" any queue/subscription names to be all lower case. This may impact your usage of
conventional routing. Please report any problems with this to GitHub.

### Messaging

The behavior of `IMessageBus.InvokeAsync<T>(message)` changed in 3.0 such that the `T` response **is not also published as a 
message** at the same time when the initial message is sent with request/response semantics. Wolverine has gone back and forth
in this behavior in its life, but at this point, the Wolverine thinks that this is the least confusing behavioral rule. 

You can selectively override this behavior and tell Wolverine to publish the response as a message no matter what
by using the new 3.0 `[AlwaysPublishResponse]` attribute like this:

<!-- snippet: sample_using_alwayspublishresponse -->
<a id='snippet-sample_using_alwayspublishresponse'></a>
```cs
public class CreateItemCommandHandler
{
    // Using this attribute will force Wolverine to also publish the ItemCreated event even if
    // this is called by IMessageBus.InvokeAsync<ItemCreated>()
    [AlwaysPublishResponse]
    public async Task<(ItemCreated, SecondItemCreated)> Handle(CreateItemCommand command, IDocumentSession session)
    {
        var item = new Item
        {
            Id = Guid.NewGuid(),
            Name = command.Name
        };

        session.Store(item);

        return (new ItemCreated(item.Id, item.Name), new SecondItemCreated(item.Id, item.Name));
    }
}
```
<sup><a href='https://github.com/JasperFx/wolverine/blob/main/src/Persistence/MartenTests/Bugs/Bug_305_invoke_async_with_return_not_publishing_with_tuple_return_value.cs#L77-L97' title='Snippet source file'>snippet source</a> | <a href='#snippet-sample_using_alwayspublishresponse' title='Start of snippet'>anchor</a></sup>
<!-- endSnippet -->
