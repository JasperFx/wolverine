# Batch Message Processing <Badge type="tip" text="3.0" />

Sometimes you might want to process a stream of incoming messages in batches rather than one at a time. This might
be for performance reasons, or maybe there's some kind of business logic that makes more sense to calculate for batches,
or maybe you want a logical ["debounce"](https://medium.com/@jamischarles/what-is-debouncing-2505c0648ff1) in how your system responds to the incoming messages. 

::: info
The batching is supported both for messages published in process to local queues and from incoming messages from
external transports.
:::

Regardless, Wolverine has a mechanism to locally batch incoming messages and forward them to a batch handler. First,
let's say that you have a message type called `Item`:

<!-- snippet: sample_batch_processing_item -->
<a id='snippet-sample_batch_processing_item'></a>
```cs
public record Item(string Name);
```
<sup><a href='https://github.com/JasperFx/wolverine/blob/main/src/Testing/CoreTests/Acceptance/batch_processing.cs#L158-L161' title='Snippet source file'>snippet source</a> | <a href='#snippet-sample_batch_processing_item' title='Start of snippet'>anchor</a></sup>
<!-- endSnippet -->

And for whatever reason, we need to process these messages in batches. To do that, we first need to have 
a message handler for an array of `Item` like so:

<!-- snippet: sample_batch_processing_handler -->
<a id='snippet-sample_batch_processing_handler'></a>
```cs
public static class ItemHandler
{
    public static void Handle(Item[] items)
    {
        // Handle this just like a normal message handler,
        // just that the message type is Item[]
    }
}
```
<sup><a href='https://github.com/JasperFx/wolverine/blob/main/src/Testing/CoreTests/Acceptance/batch_processing.cs#L163-L173' title='Snippet source file'>snippet source</a> | <a href='#snippet-sample_batch_processing_handler' title='Start of snippet'>anchor</a></sup>
<!-- endSnippet -->

::: warning
At this point, Wolverine **only** supports an array of the message type for the batched handler
:::

::: tip
Batch message handlers are just like any other message handler and have no special rules about their
capabilities
:::

With that in our system, now we need to tell Wolverine to group `Item` messages, and we do that with the following
syntax:

<!-- snippet: sample_configuring_batch_processing -->
<a id='snippet-sample_configuring_batch_processing'></a>
```cs
theHost = await Host.CreateDefaultBuilder()
    .UseWolverine(opts =>
    {
        opts.BatchMessagesOf<Item>(batching =>
        {
            // Really the maximum batch size
            batching.BatchSize = 500;
            
            // You can alternatively override the local queue
            // for the batch publishing. 
            batching.LocalExecutionQueueName = "items";

            // We can tell Wolverine to wait longer for incoming
            // messages before kicking out a batch if there
            // are fewer waiting messages than the maximum
            // batch size
            batching.TriggerTime = 1.Seconds();
            
        })
            
            // The object returned here is the local queue configuration that
            // will handle the batched messages. This may be useful for fine
            // tuning the behavior of the batch processing
            .Sequential();
    }).StartAsync();
```
<sup><a href='https://github.com/JasperFx/wolverine/blob/main/src/Testing/CoreTests/Acceptance/batch_processing.cs#L19-L46' title='Snippet source file'>snippet source</a> | <a href='#snippet-sample_configuring_batch_processing' title='Start of snippet'>anchor</a></sup>
<!-- endSnippet -->

And that's that! Just to bring this a little more into focus, here's an end to end test from the Wolverine
codebase:

<!-- snippet: sample_send_end_to_end_with_batch -->
<a id='snippet-sample_send_end_to_end_with_batch'></a>
```cs
[Fact]
public async Task send_end_to_end_with_batch()
{
    // Items to publish
    var item1 = new Item("one");
    var item2 = new Item("two");
    var item3 = new Item("three");
    var item4 = new Item("four");

    Func<IMessageContext, Task> publish = async c =>
    {
        // I'm publishing the 4 items in sequence
        await c.PublishAsync(item1);
        await c.PublishAsync(item2);
        await c.PublishAsync(item3);
        await c.PublishAsync(item4);
    };

    // This is the "act" part of the test
    var session = await theHost.TrackActivity()
        
        // Wolverine testing helper to "wait" until
        // the tracking receives a message of Item[]
        .WaitForMessageToBeReceivedAt<Item[]>(theHost)
        .ExecuteAndWaitAsync(publish);

    // The four Item messages should be processed as a single 
    // batch message
    var items = session.Executed.SingleMessage<Item[]>();

    items.Length.ShouldBe(4);
    items.ShouldContain(item1);
    items.ShouldContain(item2);
    items.ShouldContain(item3);
    items.ShouldContain(item4);
}
```
<sup><a href='https://github.com/JasperFx/wolverine/blob/main/src/Testing/CoreTests/Acceptance/batch_processing.cs#L97-L135' title='Snippet source file'>snippet source</a> | <a href='#snippet-sample_send_end_to_end_with_batch' title='Start of snippet'>anchor</a></sup>
<!-- endSnippet -->

Alright, with all that being said, here's a few more facts about the batch messaging support:

1. There is absolutely no need to create a specific message handler for the `Item` message. If you do declare one
   alongside the batch, both run (see [Combining a direct handler with batching](#combining-a-direct-handler-with-batching) below)
2. The message batching is able to group the message batches by tenant id *if* your Wolverine system uses multi-tenancy

## Combining a direct handler with batching

A `BatchMessagesOf<Item>()` batch is one more subscriber of `Item`, next to any handler chains for `Item`. If you *also*
declare a direct `Handle(Item)` handler, Wolverine treats the per-message handler and the batched handler as two
independent consumers of `Item`, so **both** run for every `Item`:

```csharp
opts.BatchMessagesOf<Item>();

// Direct, per-message handler
public static class ItemAuditHandler
{
    public static void Handle(Item item) { /* runs once per message */ }
}

// Batched handler
public static class ItemHandler
{
    public static void Handle(Item[] items) { /* runs once per assembled batch */ }
}
```

To make this work, Wolverine moves the batch onto its own dedicated local queue (the element type's queue name with a
`-batch` suffix) so it no longer collides with the direct handler's queue, and fans every `Item` out to both queues.
This applies to messages published in-process *and* to `Item` messages arriving from an external transport listener.

::: info
In Wolverine 6.x's default `ClassicCombineIntoOneLogicalHandler` mode the direct handler won and the batch was silently
shadowed, so Wolverine logged a warning and `AssertNoBatchHandlerConflicts()` could make that an error. 7.0 removed
both, because there is no conflict any more.
:::

### Multiple batched handlers

You can register **more than one** batched handler for the same element type -- for example one handler that
publishes an integration event for the batch and another that archives it:

```csharp
opts.BatchMessagesOf<Item>();

public static class ItemPublisher
{
    public static void Handle(Item[] items) { /* publish an integration event */ }
}

public static class ItemArchiver
{
    public static void Handle(Item[] items) { /* archive the batch */ }
}
```

Each `Handle(Item[])` handler type is its own handler chain with its own queue, so Wolverine fans the assembled batch
out to every one of them and each runs independently.

## Durability and message settlement

::: warning
**A durable (persistent) listener is required for guaranteed delivery of batched processing.** With an
inline, native-ack or buffered listener, the individual messages are settled (acknowledged / marked handled) *before*
the batch they belong to actually runs, so a process crash while a batch is still accumulating loses those
messages. If you cannot afford to lose messages, batch behind a [durable inbox](/guide/durability/).
:::

Batching accumulates incoming messages in memory before forwarding them to your batch handler as a single
`T[]` (or custom batch) message. The important question is *when the original member messages are settled*
with the inbox or the broker, because anything accumulated but not yet run is only as safe as that settlement
timing. This differs by [endpoint mode](/guide/messaging/listeners):

| Endpoint mode | When the member messages are settled | Crash while a batch is accumulating |
|---|---|---|
| **Durable** | *After* the batch succeeds -- members are held `InBatch` and only marked handled in the message store once the batch message completes | Members are recovered from the inbox and reprocessed -- **no loss** |
| **Inline** | The moment each message is absorbed into the batcher -- *before* the batch runs | Accumulated members are already settled and are **lost** |
| **NativeAck** | The moment each message is absorbed into the batcher -- *before* the batch runs | Accumulated members are already settled and are **lost** |
| **Buffered** | At receipt -- *before* the batch runs | Accumulated members are already settled and are **lost** |

In other words, deferred settlement is exactly what makes batching loss-proof, and the durable inbox is the
*only* mode that provides it. This is a deliberate design choice: holding a broker lease open across an entire
accumulation window (with per-transport lock renewal) is inherently transport-specific, whereas the durable
inbox already solves the loss problem uniformly across every transport.

The mechanics: a batched member is flagged `Envelope.InBatch = true` when it enters the batcher. On a durable
listener, `DurableReceiver.CompleteAsync` early-returns for any `InBatch` envelope, so the member stays
un-settled in the message store; only when the assembled batch message completes are all of its members marked
handled together. On inline, native-ack and buffered listeners there is no inbox to defer to, so the member is settled
no later than when the batching handler absorbs it.

It's the listener the messages arrive on that matters here, not the local queue the batches run on. If your
messages come in through a durable listener but the batches execute on the default, buffered local queue for
the batched message type, each member still keeps its own row in the inbox, and Wolverine marks those rows as
handled when the batch finishes.

The item isolation features further down this page don't change any of this either. When an
`ApplyItemException` or `IsolateBatchMembers()` re-runs some of the members as a smaller batch, those are the
very same messages with the very same inbox rows, and each one is only marked as handled once the smaller batch
it's re-run in finishes. If your node shuts down before that replay gets its turn, the messages are still
sitting in the inbox and will be picked up again. And if a poison message can't be moved to the dead letter
queue because the database is having a bad moment, Wolverine doesn't mark it as handled and lose it. That one
message is handed back to the inbox to be tried again a little later, and the rest of the batch carries on.

Until its batch is finished with it, a member also stays in the hands of the durable listener it arrived on. Pausing
or restarting that listener doesn't hand the member's row back to the cluster while the batch is still pending, and
if you're using `InboxStaleTime`, the row's clock keeps running for as long as the batch takes. If the batch's own
queue is paused or stopped with a batch retry still waiting, the members' rows are handed back so another pass can
pick them up rather than leaving them stuck on a live node.

### How many messages wait in batches <Badge type="tip" text="7.5" /> {#how-many-messages-wait-in-batches}

The endpoint the messages arrive on limits how many of them can be in batches at once, from when a message enters its
batch until that batch is finished. The limit is the listener's `BufferingLimits` (1,000 / 500 by default).

| Endpoint mode | At the limit |
|---|---|
| **Durable**, **Buffered** | The listener stops receiving, and goes on when it is down to `BufferingLimits.Restart` |
| **Inline**, **NativeAck** | The next message waits in front of its batch, still unacknowledged, until a batch is finished. The broker then stops sending when its own limit on unacknowledged messages is reached |
| **Buffered** on SignalR | The next message waits in front of its batch, see [Batching Messages from Clients](/guide/messaging/transports/signalr#batching-messages-from-clients) |
| Local queues | There is no limit |

<Badge type="tip" text="7.6" /> On a database queue with a database per tenant (PostgreSQL, SQL Server, MySQL, Oracle and
SQLite), the messages that wait in batches count towards the queue's `BufferingLimits` together, whichever tenant's
database they came from. Before 7.6 they didn't count at all.

::: warning
On a named Amazon SQS broker with an account per tenant, messages that wait in batches don't count towards
`BufferingLimits` yet, so nothing limits them.
:::

A few things to know for an inline or native-ack listener:

- **Other messages wait too.** A message that waits holds its place in the listener, so messages of other types behind it
  on the same listener wait as well. Give the batched messages a listener of their own if that is a problem.
- **The limit is never smaller than your batches.** If the batch sizes of the message types that a listener batches add
  up to more than `BufferingLimits.Maximum`, that sum is the limit. A batch can always fill up. For good throughput
  allow several batches: with a large `BatchSize`, raise `BufferingLimits`.
- **The limit follows a change of `BufferingLimits`** <Badge type="tip" text="7.6" />. If you change the endpoint's
  `BufferingLimits` while the application runs, a higher limit makes room at once. A lower one takes nothing away from the
  batches that are running: new messages wait until enough of them are finished. Before 7.6 the limit stayed as it was
  when the first batched message arrived.
- **Locks are renewed while a native-ack message waits.** An inline message that waits is protected as it is during a
  slow handler, such as by `ExtendVisibilityWhileHandling()` on Amazon SQS.
- **A stop ends the wait at once.** The message goes back to the broker unacknowledged, and no attempt is counted.
  SignalR, gRPC and core NATS can't deliver a message a second time, so there a message that is waiting when the listener
  stops is lost.
- **Don't wait in a batch handler for a reply that comes in through the same listener.** At the limit, the reply can't
  get past the messages that wait for this batch, so the handler waits until its timeout.

To raise the limits:

```csharp
opts.ListenToRabbitQueue("readings")
    .ProcessInParallelWithNativeAcks(new BufferingLimits(5000, 2500));
```

For an inline listener, call `BufferedInMemory(new BufferingLimits(5000, 2500))` and then `ProcessInline()`. The last call
that sets the mode wins.

## What about durable messaging ("inbox")?

The durable inbox behaves just a little bit differently for message batching. Wolverine will technically
"handle" the individual messages, but does not mark them as handled in the message store until a batch message
that refers to the original message is completely processed. See [Durability and message
settlement](#durability-and-message-settlement) above for the full settlement model and why a durable listener
is required for guaranteed delivery.

### Plain SQL batches in one transaction <Badge type="tip" text="7.4" />

A batch handler that takes a `DbConnection` and `DbTransaction`, or the provider's own types, under
`AutoApplySqlTransactions()` or `[SqlTransaction]` writes the whole batch in one transaction on Wolverine's relational
message database. The "handled" mark of every member's inbox row commits in that transaction too, so the batch's work
and the members' settlement can't come apart. See
[Batched Handlers](/guide/durability/postgresql#batched-handlers-in-one-transaction).

## Waiting for batches to finish <Badge type="tip" text="6.36" />

Let's say you've got an integration test that causes some batched messages, and before the next test resets
the database you want to be sure every one of those batches has actually run. Otherwise a batch sitting out its
`TriggerTime` can fire *after* the reset and fail against data that's no longer there.

Wolverine keeps a running count of every member message that's somewhere inside a batching pipeline -- waiting
to be batched, sitting in an assembled batch, or executing in your batch handler -- and you can ask for it through
`BatchingPendingCounts` on the Wolverine runtime:

```csharp
var counts = host.GetRuntime().BatchingPendingCounts;

// Members of BatchMessagesOf<Item>() that haven't finished yet, however they arrived
var pending = counts.PendingForBatchedMessage<Item>();

// Or across every batching pipeline in the application
var total = counts.TotalPendingBatchMembers;
```

A member is released when the batch it belongs to reaches its terminal, success or failure, so a count of
zero means the batch handler has finished (including committing its transaction if you're using transactional
middleware).

::: warning
A member is only counted once the batching processor picks it up from the element type's local queue. Right after
you publish, the count can still read zero because the message hasn't gotten there yet, so wait for the count to
go up before you wait for it to come back down -- or just use a [tracked session](/guide/testing), which handles
all of this for you.
:::

::: info
`BatchingPendingCounts.PendingFor(Uri)` is a different number. It only counts members that arrived through a
specific transport listener, because it exists to feed that listener's back-pressure. Members you publish
in-process, including cascading messages, never show up there.
:::

## Message expiration (`DeliverBy` / `DeliverWithin`) <Badge type="tip" text="6.26" />

Batched messages honor member-level [message expiration](/guide/messages) the same way unbatched messages do,
just at two different points in the batching pipeline:

1. **At batch assembly** -- any member whose `DeliverBy` elapsed while it waited in the batching channel is shed
   individually and never becomes part of the batch message. Only the still-live members are handed to the
   batch handler. Each shed member is logged with the same "discarded expired envelope" log event a normal
   expired message gets, and its inbox/back-pressure bookkeeping is settled exactly as if its batch had
   completed.
2. **At batch execution** -- the assembled batch envelope carries the *latest* member expiry as its own
   `DeliverBy` (only when *every* member has one; a single member with no expiration keeps the batch alive
   forever). If the batch then sits on the local execution queue long enough for that latest expiry to pass,
   every member is by definition expired, so the whole batch is discarded without invoking the handler and all
   members settle normally. Keying on the latest member expiry means the whole-batch check can never
   over-shed a live member.

Members of one batch may carry different `DeliverBy` values (or none). A member that expires *after* assembly
but before the batch executes will still be processed if any of its batch-mates are unexpired -- per-member
precision inside an already-built batch message isn't possible generically. If stale members must never reach
your handler, check each item's staleness in the batch handler itself.

## De-duplicating a batch with `CoalesceBy`

A very common batching workload is a "trigger storm": a bulk operation fires hundreds or thousands of
"recalculate" messages that actually concern only a few dozen distinct entities. Batching already collapses
those into one handler invocation, but the handler still sees every duplicate and recomputes the same entity
many times. `CoalesceBy` de-duplicates the batch by a key so the handler sees **one message per distinct key,
last message wins**:

```csharp
opts.BatchMessagesOf<RecalculateScores>(batching =>
{
    batching.BatchSize = 500;
    batching.TriggerTime = 10.Seconds();

    // The handler sees at most one RecalculateScores per AggregateId (the latest one)
    batching.CoalesceBy((RecalculateScores x) => x.AggregateId);
});
```

::: tip
The key selector's lambda parameter must be **explicitly typed** to the batched element type (e.g.
`(RecalculateScores x) => ...`) so both the message and key type arguments can be inferred.
:::

`CoalesceBy` is just sugar over the [`IMessageBatcher`](#custom-batching-strategies) seam -- it installs a
built-in `CoalescingMessageBatcher<T, TKey>` instead of the default batcher. Like the default it first groups
by tenant id, then de-duplicates within each tenant group.

Crucially, coalescing only changes **what the handler sees** -- never what gets acknowledged. Every original
member message still rides on the batch, so the transactional inbox/outbox tracking and dead-lettering behave
exactly as they do for a normal (non-coalesced) batch. If you drop from 1,000 messages to 40 distinct keys,
the handler runs once over 40 items, but all 1,000 member messages are settled with that batch.

## Batching by group id with `GroupByGroupId` <Badge type="tip" text="6.25" />

The default batcher groups only by tenant id, so one batch envelope can span many
[message group ids](/guide/messaging/partitioning) -- and therefore carries none of its own. That is fine until
batching has to coexist with [partitioned sequential processing](/guide/messaging/partitioning), because an
envelope with no group id is **not** treated as "unpartitioned". It is assigned a *randomly chosen* slot:

```csharp
// PartitionedMessagingExtensions.SlotForProcessing
var groupId = rules.DetermineGroupId(envelope);

// Pick one at random, and has to be zero based
if (groupId == null) return Random.Shared.Next(1, numberOfSlots) - 1;
```

So a batched handler on a partitioned endpoint silently draws a different slot on every trigger, and successive
batches for the *same* entity can run concurrently. There is no configuration error and nothing in the logs.

`GroupByGroupId()` opts into a batcher that groups by `(tenant id, group id)` and stamps that group id onto every
batch envelope it produces, so the batch itself is a member of exactly one group:

```csharp
opts.MessagePartitioning
    .ByMessage<ScoreEvent>(x => x.AggregateId);

opts.BatchMessagesOf<ScoreEvent>(batching =>
{
    batching.BatchSize = 500;
    batching.TriggerTime = 1.Seconds();

    // Group the batches by the message group id, and stamp that group id
    // onto the batch envelope
    batching.GroupByGroupId();
})
    // BatchMessagesOf() returns the local queue configuration for the batched
    // messages, and that queue is a listening endpoint like any other -- so the
    // stamped group id can be used to shard its execution
    .PartitionProcessingByGroupId(PartitionSlots.Five);
```

::: tip Automatic for partitioned message types in 7.0
As of Wolverine 7.0, when the batched message type belongs to a partitioned topology (`GlobalPartitioned`,
`PublishToPartitionedLocalMessaging` or a sharded listener topology), Wolverine calls `GroupByGroupId()` for you unless
you supplied your own `IMessageBatcher`. Call `batching.DoNotGroupByGroupId()` to keep the tenant-only batcher, or
`opts.RestoreV6Defaults()` to go back to the 6.x behavior everywhere. A batch that executes on the topology's own slots
(see below) is grouped either way.
:::

The group id is resolved from the envelope first (a listener already using `PartitionProcessingByGroupId` has
stamped it upstream), falling back to your `MessagePartitioning` rules. A few deliberate behaviors:

- **The key is `(tenant, group)`, never the group id alone.** Wolverine settles a batch's members against the batch
  envelope, so merging tenants into one batch would lose the tenant each member arrived under. Two tenants sharing
  a group id still produce two batches.
- **Envelopes with no determinable group id are batched together and left ungrouped.** The batcher does not invent
  an identity for them, so they behave exactly as they do under the default batcher.
- Like `CoalesceBy`, this only changes how the batch is *assembled and slotted* -- every original member message
  still rides on the batch, so inbox/outbox tracking and dead-lettering are unaffected.

## Batching inside a partitioned topology <Badge type="tip" text="6.25" />

The section above stamps a group id onto the batch. The other half of the problem is *where the batch runs*.

If the batched element type already belongs to a [`GlobalPartitioned`](/guide/messaging/partitioning#global-partitioning)
or [`PublishToPartitionedLocalMessaging`](/guide/messaging/partitioning#partitioned-publishing-locally) topology, then
the **unbatched** handlers for a given group id are being sequenced onto one slot of that topology, while the assembled
batch used to be enqueued to the batch's own dedicated local queue -- a different execution block. The batched handler
therefore raced the very handlers the topology had just sequenced.

Wolverine now picks the batch's queue from the batch's own group id, so it lands on the same slot as everything else in
that group. **This is automatic**; there is nothing to configure:

```csharp
opts.MessagePartitioning
    .ByMessage<IOrderCommand>(x => x.OrderId)
    .GlobalPartitioned(topology =>
    {
        topology.MessagesImplementing<IOrderCommand>();
        // ... external transport slots ...
    });

// OrderPlaced is part of that topology, so its batches execute on the topology slot
// for each batch's group id -- sequenced against the unbatched IOrderCommand handlers
// for the same OrderId, cluster-wide.
opts.BatchMessagesOf<OrderPlaced>(batching =>
{
    batching.TriggerTime = 1.Seconds();
});
```

Two consequences of this being automatic:

- **The batcher is swapped for you.** Slotting a batch only makes sense if the batch belongs to exactly one group, so
  when a partitioned topology is in play and you have not supplied your own `IMessageBatcher`, Wolverine installs the
  `GroupByGroupId()` batcher. A batcher you registered yourself is left alone; any batch it produces without a group id
  falls back to the dedicated queue rather than drawing a random slot.
- **Naming a queue opts out.** Setting `LocalExecutionQueueName` is read as a deliberate choice of where batches run,
  and so is `ExecuteOnDedicatedLocalQueue()`:

  ```csharp
  opts.BatchMessagesOf<OrderPlaced>(batching =>
  {
      // Run the batches on their own queue, concurrently with the unbatched
      // handlers for the same group id
      batching.ExecuteOnDedicatedLocalQueue();
  });
  ```
- **The element type can have an ordinary handler as well.** Under `PublishToPartitionedLocalMessaging`, Wolverine
  sends the batch its own copy of every published message, so both run. `GlobalPartitioned` refuses that combination
  at startup for now. See
  [Partitioned Processing with Batched Handlers](/guide/messaging/partitioning#partitioned-processing-with-batched-handlers)
  and [GH-5917](https://github.com/JasperFx/wolverine/issues/5917).

::: warning
This covers the configurations where the unbatched handlers run on a **local queue** -- `GlobalPartitioned` and
`PublishToPartitionedLocalMessaging`. It does not cover a plain external listener that only has
`PartitionProcessingByGroupId` applied to it: there the unbatched handlers execute inside the listener's own execution
block, which is not a queue and cannot be enqueued to. For that case, use one of the two topologies above if you need
the batched and unbatched handlers for a group id to be sequenced against each other. See
[GH-3867](https://github.com/JasperFx/wolverine/issues/3867).
:::

### Wolverine tells you when it could not sequence them <Badge type="tip" text="6.29" />

When a batched element type also has unbatched handlers and Wolverine could **not** point the batch at a shared
partitioned topology, it logs a warning at startup naming the message type, the queue the batch landed on, and the fix.
Two independent writers to one entity is otherwise invisible until it isn't -- it surfaces as intermittent concurrency
or stream-version collisions under load, and only in the deployments that lack a partitioned topology.

That asymmetry is the real hazard: a defect can be unreachable in the configuration your tests use and reachable in the
one that ships. To make it a startup failure instead of a load-dependent one:

```csharp
opts.AssertBatchExecutionIsSequenced();
```

Note that `Sequential()` on the batch queue does **not** close this. It serializes the batch against itself, and
against nothing else. See [GH-3973](https://github.com/JasperFx/wolverine/issues/3973).

## Batch identity with `IBatchContext`

A batched handler can inject `IBatchContext` to get read-only information about the batch it is processing -- 
useful for correlating log entries, emitting batch-level metrics, or making per-batch decisions:

```csharp
public static void Handle(Item[] items, IBatchContext batch)
{
    // batch.BatchId is a stable id for this assembled batch (correlate your logs with it)
    // batch.Members describes each original member message: MessageId, Attempts, SentAt
    logger.LogInformation("Processing batch {BatchId} of {Count} members", batch.BatchId, batch.Members.Count);
}
```

`IBatchContext` is purely informational; reading it never changes what is acknowledged or how the batch is
settled. When combined with `CoalesceBy`, `Members` still lists **every** original member message (all the
ones that settle with the batch), even though the `items` array the handler sees was de-duplicated.

## Isolating poison items with `ApplyItemException`

By default a failed batch is retried and dead-lettered **as a unit** -- one poison message takes every other
message in the batch to the dead-letter queue with it. When your batch handler already knows *which* item is
bad (a validation failure, a specific row a bulk API rejected), it can throw [`ApplyItemException`](/errors/apply-item-exception) to isolate
just that item instead. Wolverine dead-letters only the named item(s) and dispositions the survivors, so the
healthy messages are not collateral damage:

```csharp
public static void Handle(Order[] orders)
{
    foreach (var order in orders)
    {
        if (!IsValid(order))
        {
            // Dead-letter this one order, re-run the batch handler over the rest
            throw ApplyItemException.DeadLetterAndReplayOthers(order);
        }
        // ... process order ...
    }
}
```

The static factories make the intent explicit at the call site:

```csharp
throw ApplyItemException.DeadLetterAndReplayOthers(badOrder);            // DLQ it, re-run the rest
throw ApplyItemException.DeadLetterAndAckOthers(bad1, bad2);             // DLQ them, ack the rest as-is
throw ApplyItemException.DeadLetter(poison: bads, ackItems: committed);  // DLQ bads, ack what I committed, replay the remainder
```

- **`DeadLetterAndReplayOthers`** -- dead-letter the poison item(s), then re-run the batch handler over the
  remaining items as a fresh, reduced batch. Use it when the handler had not yet committed anything.
- **`DeadLetterAndAckOthers`** -- dead-letter the poison item(s) and acknowledge every other item as-is (no
  re-run). Use it when the handler already committed the good items in the same transaction.
- **`DeadLetter(poison, ackItems)`** -- dead-letter the poison item(s), acknowledge the items you explicitly
  committed, and replay the remainder.

Throwing the exception *is* the opt-in -- there is no configuration to enable. The items are matched back to
their original messages by reference identity, so throw the factory with the actual object(s) handed to your
handler.

When combined with [`CoalesceBy`](#de-duplicating-a-batch-with-coalesceby), flagging a coalesced item
poisons **every** original message that collapsed into that key -- the handler only sees one message per key,
but all the de-duplicated members for a poisoned key are dead-lettered together.

`ApplyItemException` is for failures the handler can *name*. For **opaque** failures -- where the handler
throws but cannot tell which item was the culprit -- use the `IsolateBatchMembers()` error policy below.

## Isolating an opaque batch failure with `IsolateBatchMembers`

When a batch handler throws an exception it can't attribute to a specific item, you can still avoid
dead-lettering the whole batch by isolating the failing member. The `IsolateBatchMembers()` error policy,
keyed on an exception type, re-runs each member of the failed batch as its own size-1 batch -- so only the
member that actually reproduces the failure is dead-lettered, and every healthy member succeeds:

```csharp
// A deterministic error isolates the offending member...
opts.Policies.OnException<ValidationException>().IsolateBatchMembers();

// ...while a transient error still retries the whole batch (the two policies compose by exception type).
opts.Policies.OnException<SqlException>().RetryWithCooldown(100.Milliseconds(), 1.Seconds());
```

Because it is matched by exception type, it composes with the ordinary retry verbs: a transient
`SqlException` retries the whole batch with a cooldown, while a deterministic `ValidationException` isolates
the bad member. The isolation is bounded and one-time -- a member that has already been reduced to a size-1
batch is simply dead-lettered rather than probed again. On a message type that is **not** batched,
`IsolateBatchMembers()` behaves like a plain move-to-error-queue (there is nothing to isolate).

### Probing after N whole-batch failures

When you don't have a specific exception type to key on -- the batch just fails and you can't tell whether it's
transient or a poison item -- configure a **count-based** probe directly on the batch. `ProbeIndividuallyAfter(N)`
retries the whole batch `N` times and *only then* falls back to isolating each member individually:

```csharp
opts.BatchMessagesOf<Order>(b =>
{
    b.BatchSize = 500;
    b.TriggerTime = 10.Seconds();

    // Retry the whole batch 3 times (in case the failure was transient); if it still fails, re-run each
    // member on its own so only the genuinely bad one dead-letters.
    b.ProbeIndividuallyAfter(attempts: 3);
});
```

This gives transient failures a chance to clear on retry before paying for the per-member probe, and like
`IsolateBatchMembers` it is bounded and one-time -- once reduced to a size-1 batch, a failing member is
dead-lettered rather than probed again.

## Custom Batching Strategies

::: info
This feature was originally added for a [JasperFx Software](https://jasperfx.net) customer who needed to batch messages by a logical saga id.
:::

By default, Wolverine is simply batching messages of type `Item` into a message of type `Item[]`. But what if you need
to do something a little more custom? Like batching messages by a logical saga id or some kind of entity identity?

As an example, let's say that you are building some kind of task tracking system where you might easily have dozens of
sub tasks for each parent task that could be getting marked complete in rapid succession. That's maybe a good example 
of where batching would be handy. Let's say that we have two message types for the individual item message and a custom
task for the batched message like so:

<!-- snippet: sample_subtask_completed_messages -->
<a id='snippet-sample_subtask_completed_messages'></a>
```cs
// Messages at the granular level that might be streaming in
// very quickly
public record SubTaskCompleted(string TaskId, string SubTaskId);

// A custom message type for processing a batch of sub task
// completed messages. Note that it's batched by the TaskId
public record SubTaskCompletedBatch(string TaskId, string[] SubTaskIdList);
```
<sup><a href='https://github.com/JasperFx/wolverine/blob/main/src/Testing/CoreTests/Acceptance/batch_processing.cs#L177-L187' title='Snippet source file'>snippet source</a> | <a href='#snippet-sample_subtask_completed_messages' title='Start of snippet'>anchor</a></sup>
<!-- endSnippet -->

To teach Wolverine how to batch up our `SubTaskCompleted` messages into our custom batch message, we need to supply our own implementation of Wolverine's built in `Wolverine.Runtime.Batching.IMessageBatcher`
type:

<!-- snippet: sample_imessagebatcher -->
<a id='snippet-sample_imessagebatcher'></a>
```cs
/// <summary>
/// Plugin strategy for creating custom grouping of messages
/// </summary>
public interface IMessageBatcher
{
    /// <summary>
    /// Main method that batches items
    /// </summary>
    /// <param name="envelopes"></param>
    /// <returns></returns>
    IEnumerable<Envelope> Group(IReadOnlyList<Envelope> envelopes);
    
    /// <summary>
    /// The actual message type being built that is assumed to contain
    /// all the batched items
    /// </summary>
    Type BatchMessageType { get; }
}
```
<sup><a href='https://github.com/JasperFx/wolverine/blob/main/src/Wolverine/Runtime/Batching/IMessageBatcher.cs#L5-L25' title='Snippet source file'>snippet source</a> | <a href='#snippet-sample_imessagebatcher' title='Start of snippet'>anchor</a></sup>
<!-- endSnippet -->

A custom implementation of that interface in this case would look like this:

<!-- snippet: sample_subtaskcompletedbatcher -->
<a id='snippet-sample_subtaskcompletedbatcher'></a>
```cs
public class SubTaskCompletedBatcher : IMessageBatcher
{
    public IEnumerable<Envelope> Group(IReadOnlyList<Envelope> envelopes)
    {
        var groups = envelopes
            // You can trust that the message will be a non-null SubTaskCompleted here
            .GroupBy(x => x.Message!.As<SubTaskCompleted>().TaskId)
            .ToArray();
        
        foreach (var group in groups)
        {
            var subTaskIdList = group
                .Select(x => x.Message)
                .OfType<SubTaskCompleted>()
                .Select(x => x.SubTaskId)
                .ToArray();
            
            var message = new SubTaskCompletedBatch(group.Key,
                subTaskIdList);

            // It's important here to pass along the group of envelopes that make up 
            // this batched message for Wolverine's transactional inbox/outbox
            // tracking
            yield return new Envelope(message, group);
        }
    }

    public Type BatchMessageType => typeof(SubTaskCompletedBatch);
}
```
<sup><a href='https://github.com/JasperFx/wolverine/blob/main/src/Testing/CoreTests/Acceptance/batch_processing.cs#L189-L220' title='Snippet source file'>snippet source</a> | <a href='#snippet-sample_subtaskcompletedbatcher' title='Start of snippet'>anchor</a></sup>
<!-- endSnippet -->

::: tip
`BatchMessageType` is a free-form `Type` -- a custom batcher does **not** have to produce `T[]`, and Wolverine
deliberately leaves an application-supplied `IMessageBatcher` alone so it can assemble whatever shape it likes.

That means tooling cannot infer "how is this element type handled?" from the batch handler's parameter being
an array. Ask Wolverine instead:

```csharp
if (options.TryFindBatchMessageType(typeof(SubTaskCompleted), out var batchMessageType))
{
    // batchMessageType is SubTaskCompletedBatch here, not SubTaskCompleted[]
}

// or enumerate every mapping
foreach (var mapping in options.BatchMappings)
{
    Console.WriteLine($"{mapping.ElementType.Name} is handled as {mapping.BatchMessageType.Name}");
}
```
:::

And of course, this doesn't work without a matching message handler for our custom message type:

<!-- snippet: sample_subtaskcompletedbatchhandler -->
<a id='snippet-sample_subtaskcompletedbatchhandler'></a>
```cs
public static class SubTaskCompletedBatchHandler
{
    public static Task<TrackedTask> LoadAsync(SubTaskCompletedBatch batch, ITrackedTaskRepository repository)
    {
        return repository.LoadAsync(batch.TaskId);
    }

    public static Task Handle(SubTaskCompletedBatch batch)
    {
        // actually do something here....

        return Task.CompletedTask;
    }
}
```
<sup><a href='https://github.com/JasperFx/wolverine/blob/main/src/Testing/CoreTests/Acceptance/batch_processing.cs#L235-L251' title='Snippet source file'>snippet source</a> | <a href='#snippet-sample_subtaskcompletedbatchhandler' title='Start of snippet'>anchor</a></sup>
<!-- endSnippet -->

And finally, we need to tell Wolverine about the batching and the strategy for batching the `SubTaskCompleted`
message type:

<!-- snippet: sample_registering_a_custom_message_batcher -->
<a id='snippet-sample_registering_a_custom_message_batcher'></a>
```cs
using var host = await Host.CreateDefaultBuilder()
    .UseWolverine(opts =>
    {
        opts.BatchMessagesOf<SubTaskCompleted>(x =>
        {
            // We just have to let Wolverine know about our custom
            // message batcher
            x.Batcher = new SubTaskCompletedBatcher();
        });
    }).StartAsync();
```
<sup><a href='https://github.com/JasperFx/wolverine/blob/main/src/Testing/CoreTests/Acceptance/batch_processing.cs#L140-L152' title='Snippet source file'>snippet source</a> | <a href='#snippet-sample_registering_a_custom_message_batcher' title='Start of snippet'>anchor</a></sup>
<!-- endSnippet -->



