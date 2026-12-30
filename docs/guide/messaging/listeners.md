# Listening Endpoints

::: tip
Unlike some other .NET messaging frameworks, Wolverine does not require specific message handlers to be registered
at a certain listening endpoint like a Rabbit MQ queue or Kafka topic.
:::

A vital piece of Wolverine is defining or configuring endpoints where Wolverine "listens" for incoming messages to 
pass to the Wolverine message handlers. 

Examples of endpoints supported by Wolverine that can listen for messages include:

* TCP endpoints with Wolverine's built in socket based transport
* Rabbit MQ queues
* Azure Service Bus subscriptions or queues
* Azure Event Hubs event hubs
* Kafka topics
* Pulsar topics
* AWS SQS queues

Listening endpoints with Wolverine come in three flavors as shown below:

<!-- snippet: sample_configuring_listener_types -->
<a id='snippet-sample_configuring_listener_types'></a>
```cs
using var host = await Host.CreateDefaultBuilder()
    .UseWolverine(opts =>
    {
        // The Rabbit MQ transport supports all three types of listeners
        opts.UseRabbitMq();

        // The durable mode requires some sort of envelope storage
        opts.PersistMessagesWithPostgresql("some connection string");

        opts.ListenToRabbitQueue("inline")
            // Process inline, default is with one listener
            .ProcessInline()

            // But, you can use multiple, parallel listeners
            .ListenerCount(5);

        opts.ListenToRabbitQueue("buffered")
            // Buffer the messages in memory for increased throughput
            .BufferedInMemory(new BufferingLimits(1000, 500));

        opts.ListenToRabbitQueue("durable")
            // Opt into durable inbox mechanics
            .UseDurableInbox(new BufferingLimits(1000, 500));

    }).StartAsync();
```
<sup><a href='https://github.com/JasperFx/wolverine/blob/main/src/Samples/DocumentationSamples/ListenerTypes.cs#L13-L40' title='Snippet source file'>snippet source</a> | <a href='#snippet-sample_configuring_listener_types' title='Start of snippet'>anchor</a></sup>
<!-- endSnippet -->

## Inline Endpoints

With `Inline` endpoints, the basic processing of messages is:

1. A message is received by the listener
2. The listener passes the message directly to Wolverine for handling
3. Depending on whether the message execution succeeds or fails, the message is either "ack-ed" or "nack-ed"
   to the underlying transport broker

Use the `Inline` mode if you care about message ordering or if you do not want guaranteed delivery
without having to use any kind of message persistence.

To improve throughput, you can direct Wolverine to use a number of parallel listeners, but the default is
just 1 per listening endpoint. Note that `ListenerCount()` -- and *not* `MaximumParallelMessages()` -- is the
throughput knob for an `Inline` endpoint, because an `Inline` endpoint has no local execution block for
`MaximumParallelMessages()` to size. See [Which settings apply in which mode](#which-settings-apply-in-which-mode)
below.

### Processing Inline While Draining

By default, when Wolverine begins draining an inline listener during graceful shutdown, any messages still queued
in the receiver are immediately deferred back to the transport broker. If you'd prefer that already-ingested messages
continue processing to completion before the receiver shuts down, you can enable the `ProcessInlineWhileDraining` option:

```cs
opts.ListenToRabbitQueue("inline")
    .ProcessInline()

    // Allow messages already received by the listener to finish
    // processing during graceful shutdown instead of being deferred
    // back to the broker immediately.
    .ProcessInlineWhileDraining();
```

With this flag enabled:

* Messages that have already been received by the listener will continue to be processed through the handler pipeline
  while the drain is in progress.
* Once the drain completes, any new messages that arrive will be deferred as usual.

This is useful when deferring partially-processed batches could lead to latency outliers.

## Native Ack Endpoints <Badge type="tip" text="6.30" />

`NativeAck` fills the cell the other three modes leave empty: **Buffered's throughput and partitioning with
Inline's no-loss guarantee, and no database involvement.**

| | Broker ack timing | Loss window | Parallelism | Group partitioning | DB cost |
| --- | --- | --- | --- | --- | --- |
| `Inline` | after handler success | none, except for [batched messages](/guide/handlers/batching#durability-and-message-settlement) | `ListenerCount` only | none | none |
| `NativeAck` | after handler success | none, except for [batched messages](/guide/handlers/batching#durability-and-message-settlement) | `MaximumParallelMessages` | ✔️ | none |
| `BufferedInMemory` | at receipt, **before** the handler | crash loses buffered messages | `MaximumParallelMessages` | ✔️ | none |
| `Durable` | after the inbox insert | none | `MaximumParallelMessages` | ✔️ | inbox insert + mark-handled |

```csharp
opts.ListenToRabbitQueue("webhooks")
    .ProcessInParallelWithNativeAcks()
    .PartitionProcessingByGroupId(PartitionSlots.Five)
    .MaximumParallelMessages(10);
```

The delivery is held unacknowledged while the message flows through an in-memory, optionally
group-partitioned execution block, and is settled natively from the completion continuation -- acked on
handler success, nacked or dead-lettered on terminal failure. Nothing is written to a database.

::: warning The guarantee, stated exactly
**Protection against intra-group concurrency is the hard guarantee. Strict sequential processing in original
delivery order is not.**

The sequential lane per group slot structurally guarantees that no two messages sharing a group id execute
concurrently on the owning node. Original-order processing is *not* guaranteed under failure, requeue, or
broker redelivery -- a failed or redelivered message re-enters its lane later, never concurrently. That is the
honest contract for native-ack retry semantics on every broker. If you need strict order under failure, use
the durable inbox.
:::

Three consequences follow from never acking at receipt, and all three are the point rather than side effects:

* **Back pressure is the broker's prefetch window, where the broker has one.** RabbitMQ, NATS JetStream, Google
  Cloud Pub/Sub and Azure Service Bus with prefetch stop delivering once the listener holds a set number of
  unacknowledged messages, so `BufferingLimits` are not used there. On RabbitMQ the prefetch default
  covers every lane that can be busy at once -- the partition slot count when group-partitioned, otherwise
  `MaximumParallelMessages` -- doubled so a lane never starves.
  <br/><Badge type="tip" text="7.5" /> Amazon SQS, Redis Streams, Pulsar and Azure Service Bus with
  `PrefetchCount(0)` have no such limit. On those, `BufferingLimits` apply: above 1,000 messages the listener stops
  receiving, and at 500 it goes on. It keeps its connection meanwhile, and goes on handling, acknowledging and
  renewing the messages it holds, so none of them is redelivered because of the pause. See
  [What limits how many messages a listener holds](#what-limits-how-many-messages-a-listener-holds).
* **A dying node loses nothing.** Anything queued but not yet completed is still unacknowledged, so closing
  the channel or crashing hands every one of those deliveries back to the broker. The exception is a message that
  waits in a [batch](/guide/handlers/batching#durability-and-message-settlement): it is acknowledged when it enters the
  batch, so a crash loses it. Use the durable inbox if you batch messages you can't lose.
* **Shutdown redelivers, but redelivery is not the same as duplicate execution.** Graceful drain finishes the
  handlers already running and settles them; whatever it never started is simply not settled, and the broker
  redelivers it. Those redeliveries are bounded by the prefetch window -- but almost all of them are messages
  that had not run yet, so they execute for the *first* time, and your handler cannot tell them from any other
  first delivery. A **duplicate execution** -- the same message running twice -- needs something narrower: a
  handler that finished while its acknowledgement was in flight, on a connection that died before the ack
  landed. See [What a redeployment actually costs](#what-a-redeployment-actually-costs) for the measured
  numbers.

**Transport support is opt-in and default-closed.** A transport must settle each delivery individually *and*
tolerate settling out of order, because the execution block completes messages in handler-completion order
rather than delivery order. RabbitMQ queues, [Pulsar](/guide/messaging/transports/pulsar.html#native-ack-processing)
topics, [Amazon SQS](/guide/messaging/transports/sqs/listening.html#native-ack-processing) queues,
[Azure Service Bus](/guide/messaging/transports/azureservicebus/performance.html#native-ack-endpoints) queues and
subscriptions, [NATS JetStream](/guide/messaging/transports/nats.html#native-acks-with-parallel-processing),
Google Cloud Pub/Sub subscriptions and [Redis Streams](/guide/messaging/transports/redis.html#native-acks-with-parallel-processing)
qualify and are supported today. Kafka and Azure Event Hubs cannot and are out of scope: a cumulative offset commit
or checkpoint has no way to express a gap. Calling `ProcessInParallelWithNativeAcks()` on a transport that has not opted in throws
at configuration time rather than degrading silently.

On a broker where an *unsettled* delivery is on a clock -- SQS's visibility timeout, Azure Service Bus's lock
duration, JetStream's `AckWait` -- Wolverine renews that clock for every delivery still sitting in a lane, for
as long as it sits there. This is unconditional under this mode and not something you opt into: lane queue time
is unbounded by design, so an un-renewed native-ack endpoint would be a duplicate-delivery generator by
construction rather than merely at risk under a slow handler. A transport that declares such a clock but does
not implement renewal is refused at startup.

A transport may also refuse the mode for a *particular* endpoint whose own settings contradict it, again at
bootstrap rather than at runtime. There are two examples today. Pulsar's acknowledgment strategy is
configurable, and `AcknowledgeCumulative()` reintroduces exactly the gap-less-commit problem that disqualifies
Kafka. And an [SQS FIFO queue](/guide/messaging/transports/sqs/listening.html#fifo-queues-do-not-support-native-acks)
exists to guarantee ordering within a message group, which native-ack lanes deliberately do not preserve -- and
which partitioning by group id does not rescue, because SQS blocks a message group behind its own in-flight
head. Both combinations are rejected by name.

### What a redeployment actually costs

Earlier versions of this page said a rolling deploy produced "duplicate deliveries bounded by the prefetch
depth." That was honest reasoning, but it was never measured, and measuring it showed the figure is the wrong
one to quote: it is the bound on *redeliveries*, and it overstates handler-visible duplicates by more than an
order of magnitude.

The numbers below come from `webhook_flood_native_ack_chaos` in `SlowTests` -- a five node cluster,
group-partitioned across five RabbitMQ slots, under a sustained flood deep enough that the broker was holding
a full unacked window at every disruption, with the broker's own `messages_unacknowledged` read at that
instant. The ranges are across four consecutive runs:

| Scenario | Unacked at disruption | Duplicate executions | Rate |
| --- | --- | --- | --- |
| Steady state, no disruption | 0 | **0** | 0% |
| Rolling deploy, all 5 nodes drained and replaced | 180 | **0** | 0% |
| One node killed outright mid-flood | 180 | **3–4** | ~0.1% |
| Two hard kills plus two rolling replacements | 180 | **7–9** | ~0.05% |

Two things follow, and both matter more than the headline percentage:

* **A graceful rolling deploy costs zero duplicate executions.** Draining settles the handlers that were
  already running, so nothing runs twice. The prefetch window is still redelivered -- it simply had not been
  executed yet, so those are first executions.
* **A hard kill costs about one duplicate per busy lane, not one per unacked message.** Only handlers that
  were *mid-flight* when the connection died can run twice, and that population is the number of lanes the
  endpoint runs, not the prefetch depth. On the group-partitioned endpoint measured here that is the partition
  slot count: three or four duplicates per killed node against an unacked window of 180 -- a factor of roughly
  45, and it barely moved between runs. On an **unpartitioned** `NativeAck` endpoint there are no slots, and
  the ceiling is `MaximumParallelMessages()` instead.

On a **group-partitioned** endpoint, none of this weakens the guarantee: every duplicate re-enters its group's
sequential lane, so a duplicate never runs concurrently with the original, and the intra-group concurrency
invariant held across every kill and every handoff in all of the runs above. That is a property of group
partitioning rather than of `NativeAck` itself -- an **unpartitioned** `NativeAck` endpoint has no such lanes,
and a redelivery can and will run alongside the original. Group partitioning is opt-in via
[`PartitionProcessingByGroupId()`](/guide/messaging/partitioning); it is never on by default.

Handlers must still be idempotent either way -- at-least-once is the contract,
and 0.1% of a flood is not a small number of messages -- but size that work against in-flight lanes rather than
against prefetch. The [in-memory idempotency guard](#in-memory-idempotency-guard) below removes the remainder
within a *running* process; it cannot help across a node's death, because the guard dies with it.

### Scheduled retries and a listener that is not running <Badge type="tip" text="7.0" />

<!-- Jeremy to review -->
With message persistence configured, a `ScheduleRetry()` on a native ack or inline listener puts the message in
the inbox as a scheduled message, at the address of the queue it came from. When the retry comes due, the
scheduled message poller hands it to this node's listener for that queue, and it runs there.

If this node listens to that queue but its listener is not running at that moment -- the transports are still
starting, or the listener failed to start -- the retry stays in the inbox. It is released to any node, and inbox
recovery runs it once a listener for the queue is accepting messages. Wolverine logs a warning when this happens.
It does not send the retry back to the broker from there: the sending side of a native ack or inline endpoint has
no outbox, so a send that failed (the broker refusing it, say) would have lost the message.

A node that does not listen to the queue at all still sends a due retry for it to the broker.

## In-Memory Idempotency Guard <Badge type="tip" text="6.30" />

The [durable inbox](/guide/durability/) deduplicates incoming messages on the primary key of its incoming
table: a redelivery of a message id it has already stored is acked back to the broker and never executed
again. `NativeAck`, `BufferedInMemory`, and `Inline` endpoints have no such table, and `NativeAck` in
particular is *at-least-once by design* -- every rolling deploy leaves whatever the drain could not finish
unsettled, and the broker redelivers it.

`WithInMemoryIdempotency()` is the non-durable analogue: an opt-in, bounded, in-memory set of the message ids
this process has already handled on this endpoint. A redelivery of one is settled with the broker and dropped
without ever reaching your handler -- the same outcome as the durable path, minus the database.

```csharp
opts.ListenToRabbitQueue("webhooks")
    .ProcessInParallelWithNativeAcks()
    .PartitionProcessingByGroupId(PartitionSlots.Five)

    // Opt in. Both arguments are optional; these are the defaults.
    .WithInMemoryIdempotency(window: 5.Minutes(), maxTracked: 100_000);
```

To turn it on everywhere rather than endpoint by endpoint, use a policy:

```csharp
opts.Policies.AllListeners(x => x.WithInMemoryIdempotency());
```

### In flight versus already processed <Badge type="tip" text="7.0" />

On a `ProcessInParallelWithNativeAcks()` listener the guard tells two kinds of duplicate apart, because they
need opposite settlements:

* **Already processed.** The message reached a terminal the broker will not undo. The redelivery is
  acknowledged and dropped, exactly as above.
* **Still in flight.** The same message is executing right now under its first delivery -- the broker
  redelivered it because a lease lapsed, a channel closed, or a consumer asked for its unacknowledged
  messages back on the way out. Acknowledging that redelivery would settle the message at the broker
  underneath the running handler, and a node that then drained or died would lose it. So it is **held,
  unsettled**: neither acked nor nacked. When the original succeeds, the held copy is acknowledged too,
  against its own delivery; if the original is handed back to the broker instead, so is the held copy; and if
  the node goes away first, nothing is settled and the broker redelivers to whoever is left.

Each delivery settles with its own handle, which is the one the broker honours after a redelivery: the new
RabbitMQ delivery tag on the new channel, the newest SQS receipt handle, the fresh Azure Service Bus lock, the
new Pub/Sub ack id. On SQS, Azure Service Bus and NATS JetStream the held copy is also the one whose lease
Wolverine keeps renewing while it waits, so the broker does not keep redelivering it -- or, on SQS and Azure
Service Bus, count those redeliveries towards dead-lettering a message that is being handled fine. Pulsar and
Redis Streams redeliver the same message id or stream entry, so acknowledging either copy settles both.

`Inline` and `BufferedInMemory` listeners still treat both kinds of duplicate the same way.

### What it does and does not promise

::: warning An in-memory guard does not survive a restart
The guard is **per process and in memory**. Three limits follow, and none of them is a bug:

* **A restart forgets everything.** The very deploy that produces the redelivery burst also empties the guard
  on the node that starts up. It protects a *running* process against a redelivery it saw itself.
* **A second node never knew.** With competing consumers, a redelivery can land on a different node than the
  original. With an exclusive listener (including the [partitioned topology](/guide/messaging/partitioning)
  story) redeliveries land on the node that owns the listener -- the same node whose guard saw the original -- 
  so the guard is effective in steady state, but a failover hands the queue to a node starting from empty.
* **Eviction is generational, not exact.** An id is remembered for at least half the window and at most the
  whole window, and less than that when a flood of unique ids hits `maxTracked` first.

The promise is **at-least-once delivery with best-effort deduplication**, not exactly-once. If you need hard
deduplication that holds across restarts and across nodes, use the durable inbox. Handlers should still be
written to tolerate a duplicate.
:::

Note that duplicate *processing* under `NativeAck` is a cost and liveness concern rather than a correctness
one for group ordering: even a duplicate that slips past the guard runs in its group's sequential lane, so
the intra-group concurrency guarantee holds either way.

### Bounding and tuning

Memory is bounded by construction, which matters because the workload `NativeAck` exists for is exactly the
one that would make an unbounded set of seen ids a leak. Two hash sets -- a current generation and the
previous one -- are kept and both are consulted on lookup. The pair rotates on whichever comes first:

| Trigger | Effect |
| --- | --- |
| `window / 2` elapsed | current generation becomes previous, previous is dropped |
| `maxTracked / 2` ids in the current generation | same rotation, early -- a flood of unique ids evicts by size rather than growing |

So the ceiling really is `maxTracked` ids, roughly single-digit megabytes at the 100,000 default, with no
per-entry timestamps and no LRU bookkeeping. Size the `window` to cover the redelivery burst you actually
expect -- for `NativeAck` that is the drain timeout plus the broker's redelivery latency, seconds rather than
minutes -- and leave `maxTracked` alone unless you are running a flood at a sustained rate where
`maxTracked / peak messages per second` would fall below that window.

### Where it applies

| Mode | Guard |
| --- | --- |
| `NativeAck` | ✔️ -- the primary use case |
| `BufferedInMemory` | ✔️ |
| `Inline` | ✔️ |
| `Durable` | ignored (warns at startup) -- the inbox already deduplicates, and does it better |
| Local queues | `NotSupportedException` -- nothing redelivers to a local queue |

A message that fails and is handed *back* to the broker -- nacked, requeued, or deferred during a drain -- is
deliberately **not** remembered, because remembering it would suppress its own retry and turn a failure into
a lost message. Only a delivery that reached a terminal the broker will not undo (handler success, or a
native dead-letter move) is recorded. Duplicate drops are logged at `Debug`, not `Error`: in a mode that
never settles at receipt, redelivery is expected operational noise rather than a sign that something is wrong.

Both are also metered <Badge type="tip" text="6.32" />, tagged by endpoint:

| Meter | Answers |
| --- | --- |
| `wolverine.duplicates.suppressed` | "Is my redelivery rate normal?" -- how many duplicate deliveries this guard has dropped |
| `wolverine.idempotency.early_rotation` | "Is my window big enough?" -- how often the `maxTracked` ceiling forced a rotation *before* the window elapsed |

The second is the one to alert on. A non-zero and rising count means the early-rotation row in the table
above is firing, so the effective suppression window is **shorter than the `window` you configured** -- the
guard is still bounded and still correct, but it is forgetting ids sooner than you asked it to. A deployment
doing that was previously indistinguishable from one that was not. Rotations the clock caused are deliberately
not counted, or every long-lived endpoint would report a shrinkage it does not have.

### Prefer broker-side deduplication where it exists

Some transports can deduplicate at the broker, which is strictly better than anything an in-process guard can
do -- it survives restarts and spans nodes:

* **NATS JetStream** -- a stream's `duplicate_window` deduplicates on the `Nats-Msg-Id` header.
* **SQS FIFO queues** -- `MessageDeduplicationId`, with a five-minute window.
* **Google Cloud Pub/Sub** -- subscription-level deduplication on a publisher-supplied `deduplication-id`.

Use those where they are available. This guard is chiefly for RabbitMQ classic and quorum queues, which have
nothing of the kind.

### Brokers that put a clock on an unsettled delivery

Some brokers expire an unsettled delivery on their own: Amazon SQS's visibility timeout, Azure Service Bus's
lock duration, GCP Pub/Sub's ack deadline, NATS JetStream's `AckWait`. RabbitMQ and Redis Streams do not -- an
unacked delivery there lives until the channel closes.

On a broker that does, Wolverine renews that lease for the whole time an envelope sits in an execution lane,
not merely while its handler runs -- the risk window opens the moment the envelope is *enqueued*. Renewal ticks
at half the lease, sends nothing while the lanes are empty, and stops at a configurable ceiling (on SQS,
`MaximumVisibilityExtension`, capped by the SQS limit of 12 hours). It is **not** opt-in for this mode:
lane depth is unbounded by design, so an un-renewed endpoint would be a duplicate generator by construction.
A NativeAck endpoint on such a broker whose listener cannot renew fails at startup rather than running.

::: warning What happens when a lease is lost anyway
If the broker refuses a renewal -- or no renewal succeeds for a full lease duration -- the broker owns that
delivery again and is going to redeliver it. Wolverine's response depends on where the envelope had got to:

* **Still queued, not yet executing.** The queued copy is **dropped: neither completed nor deferred.** That
  looks harsh and is the only non-amplifying option. Every transport's defer path *republishes a copy and
  settles the original* (as of 7.0 the brokers' requeue paths send or confirm that copy before they settle the original), so deferring after the lease is gone would put a second copy on the queue on top of the redelivery already
  coming. Dropping turns "handled twice" into "handled once, later".
* **Already executing.** A running handler cannot be un-run. This one stays at-least-once -- NativeAck's
  documented contract -- and Wolverine's only job is to not compound it, so its defer is suppressed too.

Both are metered. `wolverine.leases.lost` is tagged `lease.loss.stage` = `not-started` (duplication prevented)
or `executing` (duplication realized); `wolverine.leases.renewed` and `wolverine.lease.ceiling_reached` round
out the picture. A rising `executing` count means lane depth has outgrown the configured lease -- raise the
lease, raise the slot count, or lower the prefetch.
:::

## Monitoring a Native Ack or Partitioned Listener <Badge type="tip" text="6.32" />

`EndpointHealthSnapshot` is what a monitoring console reads, and three of its fields exist because the
ordinary ones are the wrong numbers on these two modes.

### The depth needs the right ceiling

`QueueCount` is real for `Inline` and `NativeAck` -- but `BufferLimit` is **null** on `Inline`, and on `NativeAck`
where the broker has a limit of its own. That is deliberate rather than missing. No `BackPressureAgent` is built
there, so nothing enforces `BufferingLimits` even if you set it; reporting it would render as `234 of 1,000` and
offer headroom that does not exist. A `NativeAck` listener on Amazon SQS, Redis Streams, Pulsar or Azure Service Bus
with `PrefetchCount(0)` does enforce `BufferingLimits`, so it reports `BufferLimit` <Badge type="tip" text="7.5" />.

The ceiling that bounds the others is the broker's prefetch window, reported as `InFlightLimit`:

| Transport | `InFlightLimit` |
| --- | --- |
| RabbitMQ | `PreFetchCount` -- a genuine cap on unacknowledged deliveries, applied with `BasicQosAsync` |
| Azure Service Bus | `PrefetchCount`, or null when prefetch is disabled |
| NATS JetStream <Badge type="tip" text="7.5" /> | `MaxAckPending`, when Wolverine or you set it. Nodes that share a consumer share this limit |
| Google Cloud Pub/Sub <Badge type="tip" text="7.5" /> | `MaxOutstandingMessages`, for `Inline` and `NativeAck` |
| Everything else | null |

Null means *this transport has no such ceiling*, which is a real answer. Render the depth without a
denominator rather than inventing one. Redis Streams reports null on purpose: its read batch is a per-read
size and not a cap on unacked entries, so publishing it would recreate exactly the false headroom this
avoids.

### On a partitioned listener, the total is the wrong number

`PartitionProcessingByGroupId()` gives you one sequential lane per slot, and the sum across those lanes
cannot see the failure the lanes exist to bound. 100 messages spread evenly over 10 lanes and 100 messages
piled into a single lane report the **identical** `QueueCount` -- and the second is a stalled listener while
the first is perfectly healthy. That is the "one dominant group id serializes everything behind it" case.

Three more fields make it visible:

| Field | Meaning |
| --- | --- |
| `LaneCount` | Number of partition slots, or null when the listener is not partitioned at all |
| `BusiestLaneCount` | Depth of the deepest single slot |
| `ExemptLaneCount` | Depth of the [exempt lane](/guide/messaging/partitioning.html#exempting-message-types-from-partitioned-processing), or null when there are no exemptions |

Compare `BusiestLaneCount` against `QueueCount / LaneCount`. Roughly even is a healthy listener; a busiest
lane holding most of the total is a hot group id, and the fix is a better group id rather than more slots.

`ExemptLaneCount` is reported separately and is **not** folded into `BusiestLaneCount`, because the exempt
lane runs at the endpoint's full parallelism rather than as a sequential slot. A healthy exempt lane holding
plenty of messages is not a hot partition, and folding the two together would report it as one.

A null `LaneCount` means the listener is not partitioned -- which is a different state from a listener
partitioned into a single lane.

## Buffered Endpoints

::: tip
Use `Buffered` endpoints where throughput is more important than delivery guarantees
:::

With `Buffered` endpoints, the basic processing of messages is:

1. A message -- or batch of messages for transports like AWS SQS or Azure Service Bus that support batching --
   arrives from the listener and is immediately "ack-ed" to the message broker
2. The message is placed into an in memory queue where it will be handled

With `Buffered` endpoints, you can:

* Specify the maximum number of parallel messages that can be handled at once
* Specify buffering limits on the maximum number of messages that can be held in memory to enforce back pressure rules
  that will stop and restart message listening when the number of in memory messages goes down to an 
  acceptable level

Requeue error actions just put the failed message back into the in memory queue at the back of the queue.

Because the broker ack happens at receipt, a `Buffered` endpoint sees a redelivery only when the broker itself
resends one (a closed channel with the ack still in flight, say). The
[in-memory idempotency guard](#in-memory-idempotency-guard) is available here too if that matters to you.

### When a Buffered Listener Stops <Badge type="tip" text="7.5" /> {#when-a-buffered-listener-stops}

A pause and a normal shutdown, and so every deployment, stop the listener and wait for the running handlers, but not for
the messages that still wait behind them in memory. The broker already has its acknowledgement for those, so Wolverine
has to put them back itself. Not every transport can do that, and on some of them other subscribers get the message a
second time:

| Transport | Messages still waiting in memory | Who can get a second copy |
|---|---|---|
| Rabbit MQ, Amazon SQS, Redis, database queues | Go back to the queue or stream | Nobody |
| Azure Service Bus queue | Go back to the queue | Nobody |
| Azure Service Bus subscription | Go to the [retry queue](/guide/messaging/transports/azureservicebus/listening#how-a-requeue-works), or to the topic if there is none | Without the retry queue, every other subscription on the topic |
| Google Cloud Pub/Sub | Go back to the topic. Lost if Wolverine [doesn't know the topic](/guide/messaging/transports/gcp-pubsub/listening#requeueing-a-message) of an existing subscription | Every other subscription on the topic |
| Pulsar | Lost by default, because the listener [deletes its subscription](/guide/messaging/transports/pulsar#subscription-behavior-when-closing-connection) when it stops. If you switch that off, they go back to the topic, unless a handler runs longer than `Durability.DrainTimeout` or you [disabled requeues](/guide/messaging/transports/pulsar#read-only-subscriptions) | Every other subscription on the topic |
| Core NATS with a queue group | Go to another member of the group. Lost if there is none at that moment | Every other queue group and every subscriber without a group |
| Core NATS without a queue group, JetStream | Lost | Nobody |
| MQTT | Kept for the listener that follows a pause. Lost at a shutdown | Nobody |
| Kafka, Azure Event Hubs | Read again, because these listeners commit their position after the handler | Nobody else, but this application can handle some messages again |
| SignalR, gRPC, TCP | Lost | Nobody |

Listeners for JetStream, core NATS without a queue group, SignalR, gRPC and TCP log one warning for the messages they
lose, with their number, message types and ids. A process that crashes puts nothing back, so it loses them on every
transport but Kafka and Event Hubs, and without a warning.

**Make your handlers idempotent**, so that handling the same message twice does no harm. If that isn't possible, let the
[durable inbox](/guide/durability/idempotency) of the subscriber discard the second copy. A copy keeps the envelope id of
the original, and the inbox remembers the ids it has handled for 5 minutes by default
(`Durability.KeepAfterMessageHandling`). Two cases need more than the inbox:

* A message that wasn't sent by Wolverine may have no envelope id of its own. Each subscription can then give it a
  different one, so another subscription doesn't recognize the copy.
* Core NATS has no durable inbox.

Use [logical message deduplication](/guide/durability/idempotency#logical-message-deduplication) there, with an id from
the message itself.

If you can't lose messages, don't use a buffered listener. Use a [durable](#durable-endpoints) one, or
[native acks](#native-ack-endpoints) where the transport supports them. Both keep a message until its handler has
finished. On Pulsar, combine native acks with [`UseNativeRedelivery()`](/guide/messaging/transports/pulsar#per-message-redelivery),
or a stop can send copies to the other subscriptions there too. SignalR and gRPC support neither mode, but with
`ProcessInline()` no message waits in memory.

## Durable Endpoints

`Durable` endpoints essentially work the same as `Buffered` endpoints, but utilize Wolverine's [transactional
inbox support](/guide/durability/) for guaranteed delivery and processing.

With `Durable` endpoints, the basic processing of messages is:

1. A message -- or batch of messages for transports like AWS SQS or Azure Service Bus that support batching --
   arrives from the listener
2. Each message -- or message batch -- is persisted to Wolverine's message storage, and only then "ack-ed" to
   the message broker
3. The message is placed into an in memory queue where it will be handled one at a time
4. When a message is successfully handled or moved to a dead letter queue, the message in the database
   is marked as "Handled"

The durable inbox keeps handled messages in the database for just a little while (5 minutes is the default)
to use for some built in idempotency on message id for incoming messages.

## Internal Architecture

If you're curious, here's a diagram of the types involved in listening to messages from 
a single `Endpoint`. Just know that `Endpoint` only models the configuration of the listener in
most transport types:

```mermaid
classDiagram

class Endpoint
class IListener
class ListeningAgent
class IReceiver

Endpoint-->IListener: Builds
ListeningAgent-->IListener: Stops or starts
ListeningAgent-->BackPressureAgent: potentially stops or restarts the listening
ListeningAgent-->Restarter: helps restart a paused listener
ListeningAgent-->IReceiver: delegates messages for execution
ListeningAgent-->CircuitBreaker: potentially stops the listening

```

* `Endpoint` is a configuration element that models how the listener should behave
* `IListener` is a specific service built by the `Endpoint` that does the actual work of listening to messages incoming
  from the messaging transport like a Rabbit MQ broker, and passes that information to Wolverine's message handlers
* `ListeningAgent` is a controller within Wolverine that governs the listener lifecycle including pauses and restarts depending
  on load or error conditions

## Maximum Parallel Messages

::: tip
Wolverine defaults the maximum number of parallel messages per endpoint to the greater of `Environment.ProcessorCount`
or 5. This ensures reasonable throughput even on low-core environments like containers or CI runners where `ProcessorCount`
may be as low as 1 or 2.
:::

You can override the default parallelism per endpoint:

```csharp
opts.ListenToRabbitQueue("high-throughput")
    .BufferedInMemory()
    .MaximumParallelMessages(20);
```

Or set a global default for all listening endpoints using a policy:

```csharp
opts.Policies.AllListeners(x => x.MaximumParallelMessages = 5);
```

## What limits how many messages a listener holds <Badge type="tip" text="7.5" /> {#what-limits-how-many-messages-a-listener-holds}

A listener that receives faster than its handlers work has to stop receiving at some point, or its messages fill the
memory. What stops it depends on the endpoint mode and, for `Inline` and `NativeAck`, on the broker.

| Mode | What limits it |
| --- | --- |
| `BufferedInMemory`, `Durable` | `BufferingLimits`, on every transport: receiving stops above `Maximum` (1,000) and goes on at `Restart` (500) |
| `Inline` | Each listener handles one message at a time, unless you raise the transport's own concurrency. The broker's client may hold more messages, such as RabbitMQ's prefetch |
| `NativeAck` | The broker's limit on unacknowledged messages, or else `BufferingLimits`. See the next table |

For a `NativeAck` listener:

| Transport | Limit | If you switch that limit off |
| --- | --- | --- |
| RabbitMQ | `PreFetchCount` | With 0 there is no limit but the memory block of 10,000 messages |
| NATS JetStream | `MaxAckPending` | With -1 there is no limit but the memory block of 10,000 messages |
| Google Cloud Pub/Sub | `MaxOutstandingMessages` and `MaxOutstandingByteCount`, whichever comes first | -- |
| Azure Service Bus | `PrefetchCount` | With 0 `BufferingLimits` apply |
| Amazon SQS, Redis Streams, Pulsar | `BufferingLimits` | -- |

With [message batching](/guide/handlers/batching), an `Inline` or `NativeAck` listener acknowledges a message when it
enters its batch, so the broker's limit doesn't see the messages that wait in batches. There `BufferingLimits` apply on
every transport: with 1,000 messages in batches, the next one waits, unacknowledged, until a batch is finished. See
[How many messages wait in batches](/guide/handlers/batching#how-many-messages-wait-in-batches).

`BufferingLimits` count messages, not bytes. Lower them if your messages are large. They are checked every two seconds,
so a fast listener can go over `Maximum` by what it receives in that time. Messages that wait in a
[batch](/guide/handlers/batching#how-many-messages-wait-in-batches) count too, except on queues with a database per tenant.

To set them for a `NativeAck` listener <Badge type="tip" text="7.5" />:

```csharp
opts.ListenToSqsQueue("webhooks")
    .ProcessInParallelWithNativeAcks(new BufferingLimits(5000, 2500));
```

If you call more than one of the methods that set the mode, the last one wins. Where the broker has a limit of its own
these numbers do nothing, and Wolverine logs a warning at startup. Set the broker's limit there instead. The warning is
left out when the application [batches messages](/guide/handlers/batching), because they limit those.

When `BufferingLimits` stop a `NativeAck` listener, or a buffered Kafka or Azure Event Hubs listener, it only pauses. It keeps its connection
and goes on settling what it holds. In every other case the listener is closed and started again later.

::: warning Core NATS loses messages while it is paused
Core NATS keeps nothing for a subscriber that is not there. When `BufferingLimits` stop a core NATS listener, the
messages published meanwhile are lost, unless another member of the same queue group receives them. Use JetStream if you
can't lose messages.
:::

## Which settings apply in which mode

Several listener settings only mean something for a mode that has a *local execution block* -- the in-memory
queue that `BufferedInMemory` and `Durable` endpoints put between the transport listener and your handlers.
An `Inline` endpoint has no such block: it executes each message directly on the transport's listening
callback. Settings that size or shard that block therefore do nothing on an `Inline` endpoint.

| Setting | `Inline` | `NativeAck` | `BufferedInMemory` | `Durable` |
| --- | --- | --- | --- | --- |
| `MaximumParallelMessages(n)` / `Sequential()` | ignored (warns) | ✔️ | ✔️ | ✔️ |
| `PartitionProcessingByGroupId(slots)` | **throws at startup** | ✔️ | ✔️ | ✔️ |
| `BufferedInMemory(limits)` / `UseDurableInbox(limits)` back pressure | only for [messages in batches](/guide/handlers/batching#how-many-messages-wait-in-batches), otherwise ignored (warns) | [only where the broker has no limit](#what-limits-how-many-messages-a-listener-holds) | ✔️ | ✔️ |
| `ListenerCount(n)` | ✔️ | ✔️ | ✔️ | ✔️ |
| `ListenWithStrictOrdering()` / `ListenOnlyAtLeader()` | ✔️ (exclusivity only) | ✔️ | ✔️ | ✔️ |
| `ExclusiveNodeWithParallelism(n)` | ✔️ exclusivity, parallelism ignored (warns) | ✔️ | ✔️ | ✔️ |
| `CircuitBreaker()` | ✔️ | ✔️ | ✔️ (a [local queue](/guide/messaging/transports/local#circuit-breakers-on-local-queues) **throws at startup**) | ✔️ |
| [`WithInMemoryIdempotency()`](#in-memory-idempotency-guard) | ✔️ | ✔️ | ✔️ | ignored (warns) |

As of Wolverine 6.30, these combinations are no longer silently accepted:

* `ProcessInline()` together with `PartitionProcessingByGroupId()` throws an
  [`InvalidListenerConfigurationException`](/errors/invalid-listener-configuration-exception) at bootstrap. Partitioned processing is a *guarantee* -- messages
  sharing a group id never run concurrently -- and an `Inline` endpoint cannot make it, so failing to start
  is preferable to quietly not honoring it.
* `ProcessInline()` together with an explicit parallelism or `BufferingLimits` logs a warning at startup, and
  Wolverine normalizes `MaxDegreeOfParallelism` to 1. The warning about `BufferingLimits` is left out when the
  application [batches messages](/guide/handlers/batching), because they limit those <Badge type="tip" text="7.5" />.
* `ProcessInline()` on a [local queue](/guide/messaging/transports/local) throws a `NotSupportedException`
  right where you call it, because a local queue has no transport listener to be inline with -- the queue
  itself *is* the local execution block. A local queue that reaches `Inline` through one of the lazily
  resolved configuration points (`LocalQueueFor<T>()`, `IConfigureLocalQueue`) throws an
  `InvalidListenerConfigurationException` at bootstrap instead.

As of Wolverine 6.36, `CircuitBreaker()` on a buffered (non-durable) local queue also throws an
`InvalidListenerConfigurationException` at bootstrap. Only a durable local queue can pause, so earlier versions
accepted the circuit breaker and then quietly kept processing every message. See
[circuit breakers on local queues](/guide/messaging/transports/local#circuit-breakers-on-local-queues).

That normalization also removes an order dependency: `.MaximumParallelMessages(20).ProcessInline()` and
`.ProcessInline().MaximumParallelMessages(20)` now leave the endpoint in exactly the same state. The
`describe` and `wolverine-diagnostics describe-routing --all` listener tables likewise print `n/a (Inline)` for parallelism
rather than a number the endpoint never reads.

How many messages an `Inline` listener actually handles at once is up to the transport's own listener -- for
example RabbitMQ's `ConsumerDispatchConcurrency` -- plus `ListenerCount()`.

::: warning
This most often bites with a [partitioned messaging topology](/guide/messaging/partitioning) on RabbitMQ,
because RabbitMQ queues are `Inline` by default. A topology built with `PublishToShardedRabbitQueues()` sets
the group id slots on its listeners, so unless you also opt those listeners into a mode that can honor them
Wolverine will now refuse to start:

```csharp
opts.MessagePartitioning.PublishToShardedRabbitQueues("letters", 4, topology =>
{
    topology.MessagesImplementing<ILetterMessage>();
    topology.MaxDegreeOfParallelism = PartitionSlots.Five;

    // Required -- RabbitMQ queues are Inline by default, and an Inline
    // listener cannot honor the group id ordering guarantee
    topology.ConfigureListening(x => x.BufferedInMemory());
});
```

Before this check that configuration started cleanly and simply did not partition anything.
:::

## Strictly Ordered Listeners <Badge type="tip" text="2.3" />

In the case where you need messages from a single endpoint to be processed in strict, global order across the entire application,
you have the `ListenWithStrictOrdering()` option:

<!-- snippet: sample_utilizing_listenwithstrictordering -->
<a id='snippet-sample_utilizing_listenwithstrictordering'></a>
```cs
var host = await Host.CreateDefaultBuilder().UseWolverine(opts =>
{
    opts.UseRabbitMq().EnableWolverineControlQueues();
    opts.PersistMessagesWithPostgresql(Servers.PostgresConnectionString, "listeners");

    opts.ListenToRabbitQueue("ordered")

        // This option is available on all types of Wolverine
        // endpoints that can be configured to be a listener
        .ListenWithStrictOrdering();
}).StartAsync();
```
<sup><a href='https://github.com/JasperFx/wolverine/blob/main/src/Transports/RabbitMQ/Wolverine.RabbitMQ.Tests/exclusive_listeners.cs#L32-L45' title='Snippet source file'>snippet source</a> | <a href='#snippet-sample_utilizing_listenwithstrictordering' title='Start of snippet'>anchor</a></sup>
<!-- endSnippet -->

This option does a couple things:

* Ensures that Wolverine will *only* listen for messages on this endpoint on a single running node
* Sets any local execution of the listener's internal, local queue to be strictly sequential and only process messages with
  a single thread

If the endpoint is also using the durable inbox, the node that currently holds the listener is the *only* node
that recovers that endpoint's dormant inbox messages -- the per-database durability agents deliberately leave
them alone. See [Inbox Recovery Ownership](/guide/messaging/exclusive-node-processing#inbox-recovery-ownership)
for the details. The same applies to `ListenOnlyAtLeader()`.

## Disposing Composite Listeners

`CompoundListener.DisposeAsync()` and `ParallelListener.DisposeAsync()` attempt to dispose every
child listener, even when an earlier child throws. Disposal remains sequential and awaits each
child before proceeding. A single failure is rethrown with its original identity and stack;
multiple failures are reported as an `AggregateException` in child order. A child whose disposal
does not complete can still prevent later children from being reached.

## Disabling All External Listeners

In some cases, you may want to disable all message processing for messages received from external
transports like Rabbit MQ or AWS SQS. To do that, simply set:

<!-- snippet: sample_disable_all_listeners -->
<a id='snippet-sample_disable_all_listeners'></a>
```cs
.UseWolverine(opts =>
{
    // This will disable all message listening to
    // external message brokers
    opts.DisableAllExternalListeners = true;
    
    opts.DisableConventionalDiscovery();

    // This could never, ever work
    opts.UseRabbitMq().AutoProvision();
    opts.ListenToRabbitQueue("incoming");
}).StartAsync(cancellationToken: TestContext.Current.CancellationToken);
```
<sup><a href='https://github.com/JasperFx/wolverine/blob/main/src/Transports/RabbitMQ/Wolverine.RabbitMQ.Tests/disable_external_listeners.cs#L16-L30' title='Snippet source file'>snippet source</a> | <a href='#snippet-sample_disable_all_listeners' title='Start of snippet'>anchor</a></sup>
<!-- endSnippet -->

The original use case for this flag was a command line tool that needed to publish messages to
a system through Rabbit MQ then exit. Having that process also trying to publish messages received
from Rabbit MQ kept the command line tool from quitting quickly as Wolverine had to "drain" ongoing
work. For that kind of tool, we recommend this setting.

The setting also covers the listeners that Wolverine starts later as agents of the cluster: exclusive listeners
(`ListenWithStrictOrdering()` and friends), `ListenOnlyAtLeader()` listeners, dynamic listeners and sticky PostgreSQL
queue listeners. A process with external listeners disabled refuses to start them, and the leader's attempt to start one
there is logged as a failure. <Badge type="tip" text="7.0" />

In `DurabilityMode.Balanced`, such a process still joins the cluster as a node. If it should take no part in the
cluster's work at all, also make it a node with no [workloads](/guide/durability/node-roles), so the leader never
assigns it anything and it never leads:

```cs
opts.DisableAllExternalListeners = true;
opts.Durability.RunAsHttpOnlyNode();
```

The Kafka `kafka-replay` command does both for you.

A process with external listeners disabled doesn't listen on its control endpoint either, so it never hears the
leader's agent commands. A Balanced node that sets `DisableAllExternalListeners` without `RunAsHttpOnlyNode()` logs a
warning at startup saying so, because the leader can still assign it agents and it can still become the leader.
<Badge type="tip" text="7.0" />
