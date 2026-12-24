Wolverine 6.65.0 is a minor release on the 6.x maintenance line (the `6.0` branch). Most of it is a transport-wide audit that grew out of two SQS bug reports. A requeue, defer or dead-letter move used to settle the original message with the broker before its copy was safely sent. If the copy then failed, the message was lost. Every transport now sends or confirms the copy first and settles the original after. The release also has a batch of contributor bug fixes and a few small, opt-in additions. Nothing in it is a breaking change.

## Transports: no more lost messages on requeue, defer or dead letter

- **Amazon SQS** (#5752, #5753): a requeue sends its copy before it deletes the original. A copy that can't be sent leaves the original to SQS's own redelivery. On a FIFO queue, the copy keeps its message group and gets a fresh deduplication id. Thanks to @mkusaka for both reports.
- **SQS / SNS** (#5774): the name sanitizers treat only a trailing `.fifo` as the FIFO suffix.
- **Azure Service Bus**:
  - A requeue sends its copy before it completes the original (#5767).
  - A tenant subscription's requeue goes to the retry queue in the tenant's own namespace (#5827).
  - At startup, Wolverine now warns when a subscription requeue would fan out through its topic to every subscription. That happens when system queues are disabled, which also means no request/reply (#5809).
- **RabbitMQ**:
  - A requeue copy is confirmed by the broker before the original is acked (#5781).
  - An interop-friendly dead-letter copy is confirmed before the original is acked (#5797).
- **Kafka**:
  - Raw JSON copies keep their record key (#5772).
  - User topics named `*.retry.*` get retry tiers (#5772).
  - A raw JSON record recovered from the durable inbox keeps its key on dead-letter and retry copies (#5803).
- **GCP Pub/Sub**:
  - An inline requeue acks the original only after its copy is published (#5771).
  - A listener on an existing subscription requeues to the subscription's real topic (#5822).
  - That listener also uses the subscription name exactly as given, without `IdentifierPrefix` (#5842).
  - A listener outside `NativeAck` warns at startup that a requeue fans out to every subscription (#5810).
- **Pulsar**:
  - A requeue or a retry/DLQ move sends its copy before it acks the original (#5768).
  - Retry-letter requeues go back to their source topic (#5813).
  - Native redelivery and the Buffered ack no longer race (#5813).
  - Under deduplication, a listener's requeue producer takes its own name (#5812).
  - A producer refused for its name now fails fast. New `ProducerNamePerInstance()` gives each running instance its own producer names, so several instances of one service can run with `EnableDeduplication` (#5847).
- **Redis Streams**:
  - A requeue adds its copy before it acknowledges the original (#5769).
  - The requeued message is handled only by the consumer group that requeued it (#5811).
- **NATS** (#5773): a core NATS requeue counts one attempt, however many times its publish is retried.
- **MQTT**:
  - A deferred message stays unacknowledged until it is handled (#5770).
  - A persistent session's backlog that arrives before its listener is held and handed to the listener (#5790).
  - A listener at QoS 0 warns at startup that requeue, defer and shutdown can lose its messages (#5823).
- **NServiceBus SQL Server / PostgreSQL queues**:
  - A deferred message is not lost when its re-insert fails (#5775).
  - The queue lookups keep the queue name's case, so replies to a mixed-case endpoint reach the right table (#5814).
  - The attempt count survives a requeue (#5830).
  - New, opt-in: an Inline listener can hold its message in a receive transaction instead of deleting it up front. The default is unchanged (#5815).
- **Claim check and encryption headers** (#5889): an outgoing envelope is serialized before its headers are mapped. A claim-check token and an encryption key id now reach the broker on the non-durable senders that map headers first: RabbitMQ, inline Azure Service Bus, NATS, Pulsar, inline Redis and inline GCP Pub/Sub. Before this fix, an auto-offloaded body arrived empty. Thanks to @YvesBandi for the report and the diagnosis.
- **Buffered endpoints** (#5806): a buffered endpoint falls back to dead-letter storage when its native dead-letter queue can't be reached.

## Durability and persistence

- **#5731, #5732, #5733, #5735**: inbox and outbox rows stay in the ancillary store that holds them. Thanks to @MinaKadis.
- **#5817**: a tenanted database queue runs one listener per database, even when several tenants share that database. Thanks to @MinaKadis.
- **#5840**: a running node can deregister a removed tenant's message store. Its durability agent and database queue listeners stop, and nothing starts again through that store. A PostgreSQL queue listener also now waits for its scheduled-message worker when it stops.
- **#5699**: a message sent by address to a durable local queue inside a transaction is written to the inbox as Incoming.
- **#5586**: a publish to a full durable local queue no longer blocks the publisher after the commit. Thanks to @danielwinkler.
- **#5587**: available destinations keep moving while others are slow to take their messages, both in `MessageContext` flushes and in durable recovery.
- **#5750**: new: a separate polling interval for the database queues' scheduled-message loop. Thanks to @Hulkstance.
- **#5737, #5719**: new: a configurable idle delay for polling listeners. An empty dead-letter body now reads back quietly. Thanks to @peak-cb and @matee-9.
- **#5738**: the durable receiver runs `IDeadLetterInterceptor` before it writes a dead letter to its inbox. Thanks to @uniquelau. Follow-ups:
  - Interceptors are skipped for an envelope with no message.
  - A throwing interceptor or a failed dead-letter write hands back the original body.
- **#5725**: the removed Npgsql multiplexing options are read through the connection string (backport of #5726 by @lahma). Thanks to @AwkEng.
- **#5661**: the requeue/reschedule log line uses the chain's `FailureLogLevel`. Thanks to @Migra93.
- **#5579**: new: `runtime.LocallyOwnedDatabases()`, and `Contains(IDatabase)` in Wolverine.Marten. Thanks to @erdtsieck.

## Handlers, sagas and HTTP

- **#5695**: a partitioned message is no longer relayed back and forth between its slot and its separated handler queues. Thanks to @adamzalesak.
- **#5754**: a closed generic handler type gets a valid, distinct Separated local queue name.
- **#5821**: two endpoints whose names differ only in case now get a startup warning. 7.0 refuses them; 6.x only warns.
- **#5799**: saga diagnostics read the sagas in an ancillary Marten store from that store.
- **#5839**: new: saga diagnostics can complete one saga instance from outside its handlers, for operator tools. On 6.x this always deletes the saga. See "Completing a Saga from Outside its Handlers" in the saga docs. It also fixes reading a saga instance from Oracle through saga diagnostics, which used the wrong parameter prefix.
- **#5890**: a member of an `[AsParameters]` type's `[FromBody]` body can be audited. Thanks to @uniquelau for the fix.
- **#5892**: a synchronous endpoint whose `[AsParameters]` type has a `[FromBody]` constructor parameter generates an async handler that compiles. Thanks to @uniquelau.
- **#5751**: runtime discovery excludes now apply to the pre-generated HTTP endpoint registry. Thanks to @uniquelau.
- **#5584**: new: `StoreBody` on `[DeduplicatedWithResponse]`, so a one-time secret isn't kept in the stored response. Thanks to @esond.
- **#5577**: new: `WaitForMessageToBeDeadLettered<T>()` and `WaitForMessageToBeRequeued<T>()` on tracked sessions. Thanks to @erdtsieck.
- From #5687:
  - HTTP endpoints that return a collection of side effects execute them.
  - The RavenDB session opened for middleware is enlisted in the outbox.
  - A value created by an earlier middleware frame is never inferred as the JSON body.
  - Azure Service Bus creates a configured subscription rule that is missing.
  - A compiled handler gets its chain before it is published.
  - Fixes for RabbitMQ sends racing a channel open, and invariant-culture names in MQTT, NATS, ASB and RabbitMQ.
  - New: an opt-in `OnTransientPostgresFailure()` rule.

## Build and tests

- **#5607**: the NuGet publish fails when a package push fails. Thanks to @jcd1991.
- Test-suite isolation and flake fixes: #5635, #5807, #5808, #5536, Bug_1594.

Full list of 6.0 pull requests since 6.64.2: #5614, #5629, #5648, #5657, #5687, #5693, #5694, #5706, #5727, #5741, #5742, #5746, #5758, #5762, #5764, #5766, #5777, #5784, #5785, #5787, #5788, #5789, #5793, #5796, #5800, #5801, #5805, #5824, #5825, #5826, #5828, #5829, #5836, #5837, #5838, #5841, #5853, #5856, #5857, #5864, #5869, #5870, #5871, #5872, #5873, #5874, #5875, #5878, #5879, #5880, #5881, #5884, #5887, #5888, #5895, #5896, #5899.
