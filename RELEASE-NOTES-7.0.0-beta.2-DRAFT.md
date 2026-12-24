Wolverine 7.0.0-beta.2 is the second 7.0 beta. Most of it is a transport-wide audit that grew out of two SQS bug reports: a requeue, defer or dead-letter move used to settle the original message with the broker before its copy was safely sent. If the copy then failed, the message was lost. Every transport now sends or confirms the copy first, and settles the original after. The beta also has a batch of fixes from contributors and from the 7.0 milestone.

## Transports: no more lost messages on requeue, defer or dead letter

- **Amazon SQS** (#5752, #5753): a requeue sends its copy before it deletes the original. A copy that can't be sent leaves the original to SQS's own redelivery. On a FIFO queue, the copy keeps its message group and gets a fresh deduplication id. Thanks to @mkusaka for both reports.
- **SQS and SNS** (#5774): the name sanitizers treat only a trailing `.fifo` as the FIFO suffix.
- **Azure Service Bus**:
  - A requeue sends its copy before it completes the original (#5767).
  - A tenant subscription's requeue goes to the retry queue in the tenant's own namespace (#5827).
  - A startup warning when a subscription requeue would fan out through its topic to every subscription (#5809).
- **RabbitMQ**:
  - The broker confirms a requeue copy before the original is acked (#5781).
  - The broker confirms an interop-friendly dead-letter copy before the original is acked (#5797).
- **Kafka**:
  - Raw JSON copies keep their record key (#5772).
  - User topics named `*.retry.*` get retry tiers (#5772).
  - A raw JSON record recovered from the durable inbox keeps its key on its dead-letter and retry copies (#5803).
- **GCP Pub/Sub**:
  - An inline requeue acks the original only after its copy is published (#5771).
  - A dead-letter move, Inline (#5802) or NativeAck (#5843), acks the original only after its copy is published. The copy gets a bounded inline retry. If every attempt fails, the original is nacked so Pub/Sub keeps it.
  - A listener on an existing subscription requeues to the subscription's real topic (#5822) and uses the subscription name exactly as given (#5842).
  - A listener outside NativeAck warns at startup that a requeue fans out to every subscription (#5810).
- **Pulsar**:
  - A requeue, or a retry or DLQ move, sends its copy before it acks the original (#5768).
  - Retry-letter requeues return to their source topic, and native redelivery no longer races the Buffered ack (#5813).
  - Under deduplication, a listener's requeue producer takes its own name (#5812).
  - A producer that Pulsar refuses because of its name now fails fast.
  - New `ProducerNamePerInstance()` lets several instances of one service run with deduplication (#5847).
- **Redis Streams**:
  - A requeue adds its copy before it acknowledges the original (#5769).
  - A requeued message is handled only by the consumer group that requeued it (#5811).
- **NATS** (#5773): a core NATS requeue counts as one attempt, however many times its publish is retried.
- **MQTT**:
  - A deferred message stays unacknowledged until it is handled (#5770).
  - A persistent session's backlog that arrives before its listener is held and handed to the listener (#5790).
  - A QoS 0 listener warns at startup that requeue, defer and shutdown can lose its messages (#5823).
- **NServiceBus SQL Server and PostgreSQL queues**:
  - A deferred message is no longer lost when its re-insert fails (#5775).
  - Queue lookups keep the queue name's case (#5814).
  - A requeued message keeps its attempt count, so attempt-bounded error policies stop where they should (#5830).
  - New, opt-in: an Inline listener can hold its message in a receive transaction (#5815).
- **Buffered endpoints** (#5806): fall back to dead-letter storage when their native dead-letter queue can't be reached.
- **Claim check and encryption headers** (#5889): an outgoing envelope is serialized before its headers are mapped.
  - **What was wrong:** the claim-check token and the encryption key id are only added when the body is serialized. On the non-durable senders that map headers first, they never reached the broker. Those senders are RabbitMQ, inline Azure Service Bus, NATS, Pulsar, inline Redis and inline GCP Pub/Sub. Before this fix, an auto-offloaded body arrived empty.
  - Thanks to @YvesBandi for the report and the diagnosis.

## Durability, persistence and sagas

- **#5886**: a message published after a handler commits its own session is now sent. The pipeline's own end-of-chain flush always sends what is still outstanding. `MultiFlushMode.OnlyOnce` now only governs explicit `FlushOutgoingMessagesAsync()` calls.
- **#5893**: stopping a SQL Server or PostgreSQL queue listener waits for its scheduled-message worker.
- **#5840**: a running node can deregister a removed tenant's message store and stop its durability agent.
- **#5817**: a tenanted database queue runs one listener per database, even when several tenants share it. Thanks to @MinaKadis.
- **#5750**: new: a separate polling interval for the database queues' scheduled-message loop. Thanks to @Hulkstance.
- **#5799**: saga diagnostics read the sagas in an ancillary store from that store.
- **#5839**: new: saga diagnostics can complete one saga instance from outside its handlers, for operator tools. See "Completing a Saga from Outside its Handlers" in the saga docs.
- **`[Deduplicated]`** (by @esond):
  - #5832 counts how each deduplicated message and request ended.
  - On Polecat and Fisher, a claim (#5867) and an envelope row (#5882) are each written once when the session is saved more than once.
  - On Marten, a request or message that committed its own claim is no longer treated as a duplicate of itself (#5868).
- From #5759:
  - `IRevisioned` sagas on Polecat and Fisher.
  - SQS `AutoPurgeOnStartup` on first send.

## Handlers and HTTP

- **#5821**: Wolverine now refuses to start with two endpoints whose names differ only in case. On 6.x this is only a warning.
- **#5695**: a partitioned message is no longer relayed back and forth between its slot and its handler queues. Thanks to @adamzalesak.
- **#5754**: a closed generic handler type gets a valid, distinct local queue name.
- **#5751**: runtime discovery excludes now apply to the pre-generated HTTP endpoint registry. Thanks to @uniquelau.
- **#5890**: a member of an `[AsParameters]` type's `[FromBody]` body can be audited. Thanks to @uniquelau for the fix.
- **#5892**: a synchronous endpoint whose `[AsParameters]` type has a `[FromBody]` constructor parameter now generates an async handler, so it compiles. Thanks to @uniquelau.

## Docs, build and tests

- Docs on node health checks, ejection and hosts that pause (#5851). Thanks to @uniquelau.
- CI flake fixes: #5804, #5844, #5846, #5906 and #5909.
- The `tests.yml` plan job: a pull request runs only the matrix targets its change reaches (#5791).

Full list of `main` pull requests since 7.0.0-beta.1: #5757, #5759, #5761, #5763, #5765, #5776, #5778, #5779, #5780, #5782, #5783, #5786, #5791, #5792, #5794, #5798, #5804, #5816, #5818, #5819, #5820, #5832, #5833, #5844, #5845, #5846, #5848, #5849, #5850, #5851, #5852, #5854, #5855, #5858, #5859, #5860, #5861, #5862, #5863, #5865, #5867, #5868, #5876, #5877, #5882, #5883, #5885, #5891, #5894, #5898, #5902, #5903, #5904, #5906, #5907, #5908, #5909, #5910.
