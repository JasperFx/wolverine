# Partitioned Sequential Messaging <Badge type="tip" text="5.0" />

::: tip
Concurrency can be hard, especially anytime there is any element of a system like
the storage for an entity or event stream or saga that is sensitive to simultaneous writes. I won't tell
you *not* to worry about this because you absolutely should be concerned with concurrency, but fortunately
Wolverine has [some helpful functionality to help you manage concurrency in your system](/tutorials/concurrency).
:::

"Partitioned Sequential Messaging" is a feature in Wolverine that tries to guarantee sequential processing
*within* groups of messages related to some sort of business domain entity within your system while also allowing
work to be processed in parallel for better throughput *between* groups of messages.

At this point, Wolverine supports this feature for:

1. Purely local processing within the current process
2. "Partitioning" the publishing of messages to external transports like Rabbit MQ or Amazon SQS over a range of queues where we have built
   specific support for this feature
3. "Partitioning" the processing of messages received from any external transport within a single process

[Ordered Messaging Without the Locks: Wolverine's Global Partitioning and Re-Sequencer](https://jasperfx.net/news/ordered-messaging-without-the-locks-wolverine-global-partitioning-and-re-sequencer) introduces the model, and [Yes, You Can Have Ordered Messaging in a Cluster](https://jasperfx.net/news/wolverine-ordered-messaging-across-the-cluster) compares it with Wolverine's other ordering options.

## How It Works

Let's jump right to a concrete example. Let's say your building an order management system, so you're processing 
plenty of command messages against a single `Order`. You also expect -- or already know from testing or production issues 
-- that in normal operation you can expect your system to receive messages simultaneously that impact the same
`Order` and that when that happens your system either throws up from concurrent writes to the same entity or event stream 
or even worse, you possibly get incorrect or incomplete system state when changes from one command are overwritten by
changes from another command against the same `Order`.

With all of that being said, let's utilize Wolverine's "Partitioned Sequential Messaging" feature to alleviate the concurrent
access to any single `Order`, while hopefully allowing work against different `Order` entities to happily proceed in parallel.

First though, just to make this easy, let's make a little marker interface for our internal message types that will
make it easy for Wolverine to know which `Order` a given command relates to:

<!-- snippet: sample_order_commands_for_partitioning -->
<a id='snippet-sample_order_commands_for_partitioning'></a>
```cs
public interface IOrderCommand
{
    public string OrderId { get; }
}

public record ApproveOrder(string OrderId) : IOrderCommand;
public record CancelOrder(string OrderId) : IOrderCommand;
```
<sup><a href='https://github.com/JasperFx/wolverine/blob/main/src/Samples/DocumentationSamples/PartitioningSamples.cs#L285-L294' title='Snippet source file'>snippet source</a> | <a href='#snippet-sample_order_commands_for_partitioning' title='Start of snippet'>anchor</a></sup>
<!-- endSnippet -->

If we were only running our system on a single node so we only care about a single process, we can do this:

<!-- snippet: sample_opting_into_local_partitioned_routing -->
<a id='snippet-sample_opting_into_local_partitioned_routing'></a>
```cs
var builder = Host.CreateApplicationBuilder();
builder.UseWolverine(opts =>
{
    opts.MessagePartitioning
        // First, we're going to tell Wolverine how to determine the 
        // message group id 
        .ByMessage<IOrderCommand>(x => x.OrderId)

        // Next we're setting up a publishing rule to local queues 
        .PublishToPartitionedLocalMessaging("orders", 4, topology =>
        {
            topology.MessagesImplementing<IOrderCommand>();
            
            
            // this feature exists
            topology.MaxDegreeOfParallelism = PartitionSlots.Five;
            
            // Just showing you how to make additional Wolverine configuration
            // for all the local queues built from this usage
            topology.ConfigureQueues(queue =>
            {
                queue.TelemetryEnabled(true);
            });
        });
});
```
<sup><a href='https://github.com/JasperFx/wolverine/blob/main/src/Samples/DocumentationSamples/PartitioningSamples.cs#L44-L71' title='Snippet source file'>snippet source</a> | <a href='#snippet-sample_opting_into_local_partitioned_routing' title='Start of snippet'>anchor</a></sup>
<!-- endSnippet -->

So let's talk about what we set up in the code above. First, we've taught Wolverine how to determine the group
id of any message that implements the `IOrderCommand` interface. Next we've told Wolverine to publish any message
implementing our `IOrderCommand` interface to one of four [local queues](/guide/messaging/transports/local) named "orders1", "orders2", "orders3", and "orders4."
At runtime, when you publish an `IOrderCommand` within the system, Wolverine will determine the group id of the new message through the `IOrderCommand.OrderId` rule we created 
(it does get written to `Envelope.GroupId`). Once Wolverine has that `GroupId`, it needs to determine which of the "orders#"
queues to send the message, and the easiest way to explain this is really just to show the internal code:

<!-- snippet: sample_slotforsending -->
<a id='snippet-sample_slotforsending'></a>
```cs
/// <summary>
/// Uses a combination of message grouping id rules and a deterministic hash
/// to predictably assign envelopes to a slot to help "shard" message publishing.
/// </summary>
/// <param name="envelope"></param>
/// <param name="numberOfSlots"></param>
/// <param name="rules"></param>
/// <returns></returns>
public static int SlotForSending(this Envelope envelope, int numberOfSlots, MessagePartitioningRules rules)
{
    // This is where Wolverine determines the GroupId for the message
    // Note that you can also explicitly set the GroupId
    var groupId = rules.DetermineGroupId(envelope);
    
    // Pick one at random if we can't determine a group id, and has to be zero based
    if (groupId == null) return Random.Shared.Next(numberOfSlots);

    // Deterministically choose a slot based on the GroupId, but try
    // to more or less evenly distribute groups to the different
    // slots
    return Math.Abs(groupId.GetDeterministicHashCode() % numberOfSlots);
}
```
<sup><a href='https://github.com/JasperFx/wolverine/blob/main/src/Wolverine/Runtime/Partitioning/PartitionedMessagingExtensions.cs#L17-L41' title='Snippet source file'>snippet source</a> | <a href='#snippet-sample_slotforsending' title='Start of snippet'>anchor</a></sup>
<!-- endSnippet -->

The code above manages publishing between the "orders1", "orders2", "orders3", and "orders4" queues. Inside of each of the 
local queues Wolverine is also using yet another round of grouped message segregation with a slightly different mechanism sorting 
mechanism to sort messages by their group id into separate, strictly ordered Channels. The `PartitionSlots` enum controls 
the number of parallel channels processing messages within a single listener. 

::: info
From our early testing, we quickly found out that the second level of partitioning within listeners only distributed messages
relatively evenly when you had an odd number of slots within the listener, so we opted for an enum to limit the values here rather than trying to assert
on invalid even numbers. 
:::

Then end result is that you do create some parallelism between message processing while guaranteeing that messages from
within a single group id will be executed sequentially.

In the end, you really need just 2-3 things:

1. Some way for Wolverine to determine the group id of a message, assuming you aren't explicitly passing that to Wolverine
2. Potentially a publishing rule for partitioned sending
3. Potentially a rule on each listening endpoint to use partitioned handling

## When a Message in a Group Fails

The ordering guarantee is about messages that succeed. Here's what happens today when one message in a group
fails:

* **Inline retries hold the group.** `RetryTimes()` or `RetryWithCooldown()` retry the message in place, and the
  next message for the same group id waits until the failing one either succeeds or gives up.
* **Dead lettering releases the group.** Once the failing message is moved to the dead letter queue (or
  discarded), the next message for the same group id runs. Wolverine does *not* park the rest of the group behind
  the dead letter, so a later message can be handled even though an earlier one in its group never was.
* **Scheduled retries let later messages run first.** `ScheduleRetry()` takes the message out of line, so the next
  messages in its group are handled before its next attempt.

Messages in other groups are never held up by any of this.

If a handler can't tolerate a gap in a group's history, check for it in the handler or saga -- a version or
sequence number on the message is the usual way -- and make sure someone looks at the dead letter queue. Replaying
a dead lettered message later puts it *after* whatever its group did in the meantime.

The same is true for [event subscriptions processed in strict order](/guide/durability/marten/subscriptions#process-events-as-messages-in-strict-order):
an event that is dead lettered there doesn't stop the later events from the same stream.

## Inferred Grouping for Event Streams or Sagas

There are some built in message group id rules that you can opt into as shown below:

<!-- snippet: sample_inferred_message_group_id -->
<a id='snippet-sample_inferred_message_group_id'></a>
```cs
// Telling Wolverine how to assign a GroupId to a message, that we'll use
// to predictably sort into "slots" in the processing
opts.MessagePartitioning
        
    // This tells Wolverine to use the Saga identity as the group id for any message
    // that impacts a Saga or the stream id of any command that is part of the "aggregate handler workflow"
    // integration with Marten
    .UseInferredMessageGrouping()
    
    .PublishToPartitionedLocalMessaging("letters", 4, topology =>
    {
        topology.MessagesImplementing<ILetterMessage>();
        topology.MaxDegreeOfParallelism = PartitionSlots.Five;
        
        topology.ConfigureQueues(queue =>
        {
            queue.BufferedInMemory();
        });
    });
```
<sup><a href='https://github.com/JasperFx/wolverine/blob/main/src/Persistence/MartenTests/concurrency_resilient_sharded_processing.cs#L114-L135' title='Snippet source file'>snippet source</a> | <a href='#snippet-sample_inferred_message_group_id' title='Start of snippet'>anchor</a></sup>
<!-- endSnippet -->

The built in rules *at this point* include:

* Using the saga identity of a message that is handled by a [Stateful Saga](/guide/durability/sagas)
* Using the stream/aggregate id of messages that are part of the [Aggregate Handler Workflow](/guide/durability/marten/event-sourcing) integration with Marten
* Using the `Order` property of messages that implement the `SequencedMessage` interface (used by [ResequencerSaga](/guide/durability/sagas#resequencer-saga)). Messages with a `null` order value receive a random group id so they are distributed independently

## Specifying Grouping Rules

Internally, Wolverine is using a list of implementations of this interface:

<!-- snippet: sample_igroupingrule -->
<a id='snippet-sample_igroupingrule'></a>
```cs
/// <summary>
/// Strategy for determining the GroupId of a message
/// </summary>
public interface IGroupingRule
{
    bool TryFindIdentity(Envelope envelope, out string groupId);
}
```
<sup><a href='https://github.com/JasperFx/wolverine/blob/main/src/Wolverine/Runtime/Partitioning/IGroupingRule.cs#L3-L12' title='Snippet source file'>snippet source</a> | <a href='#snippet-sample_igroupingrule' title='Start of snippet'>anchor</a></sup>
<!-- endSnippet -->

Definitely note that these rules are fall through, and the order you declare the rules
are important.

::: warning
These rules are one list for the whole application, no matter which `PublishToPartitionedLocalMessaging()`
call you chain them onto, and the first rule that matches wins. `ByTenantId()` matches every message that carries a
tenant id, so in a multi-tenant application no rule declared after it is ever reached -- and extensions that each
configure their own topology append to that same list in registration order. To give one topology its own grouping,
see [Grouping Rules Scoped to a Topology](#grouping-rules-scoped-to-a-topology).
:::

Also note that when you call into this syntax below it's combinatorial (just meaning that you
don't start over if you call into it multiple times):

<!-- snippet: sample_configuring_message_grouping_rules -->
<a id='snippet-sample_configuring_message_grouping_rules'></a>
```cs
var builder = Host.CreateApplicationBuilder();
builder.UseWolverine(opts =>
{
    opts.MessagePartitioning
        // Use saga identity or aggregate handler workflow identity
        // from messages as the group id
        .UseInferredMessageGrouping()

        // First, we're going to tell Wolverine how to determine the 
        // message group id for any message type that can be 
        // cast to this interface. Also works for concrete types too
        .ByMessage<IOrderCommand>(x => x.OrderId)

        // Use the Envelope.TenantId as the message group id
        // this could be valuable to partition work by tenant
        .ByTenantId()

        // Use a custom rule implementing IGroupingRULE with explicit code to determine
        // the group id
        .ByRule(new MySpecialGroupingRule());
});
```
<sup><a href='https://github.com/JasperFx/wolverine/blob/main/src/Samples/DocumentationSamples/PartitioningSamples.cs#L113-L136' title='Snippet source file'>snippet source</a> | <a href='#snippet-sample_configuring_message_grouping_rules' title='Start of snippet'>anchor</a></sup>
<!-- endSnippet -->

## Grouping by Property Name <Badge type="tip" text="5.17" />

If your message contracts are auto-generated (e.g. from `.proto` files) and you cannot add a marker interface,
you can use the `ByPropertyNamed()` rule to look for a property by name on any message type. This is a built-in
`IGroupingRule` that inspects the incoming message type at runtime for a property matching one of the specified names
and uses its value as the `GroupId`.

The first matching property name wins, and property values of any type are converted to `string` via `ToString()`.
Null property values result in `string.Empty`. If no matching property is found on a message type, the rule falls
through to the next rule in the chain.

The property accessor is compiled via `LambdaBuilder` and memoized per message type for performance.

<!-- snippet: sample_configuring_by_property_name -->
<a id='snippet-sample_configuring_by_property_name'></a>
```cs
var builder = Host.CreateApplicationBuilder();
builder.UseWolverine(opts =>
{
    opts.MessagePartitioning
        // Look for a property named "StreamId" or "Id" on the message type
        // and use its value as the GroupId for partitioned processing.
        // The first matching property name wins.
        // This is particularly useful when message types are auto-generated
        // (e.g. from .proto files) and cannot implement a marker interface.
        .ByPropertyNamed("StreamId", "Id");
});
```
<sup><a href='https://github.com/JasperFx/wolverine/blob/main/src/Samples/DocumentationSamples/PartitioningSamples.cs#L141-L154' title='Snippet source file'>snippet source</a> | <a href='#snippet-sample_configuring_by_property_name' title='Start of snippet'>anchor</a></sup>
<!-- endSnippet -->

## Explicit Group Ids

::: tip
Any explicitly specified group id will take precedence over the grouping rules in the previous section
:::

You can also explicitly specify a group id for a message when you send or publish it through
`IMessageBus` like this:

<!-- snippet: sample_send_message_with_group_id -->
<a id='snippet-sample_send_message_with_group_id'></a>
```cs
public static async Task SendMessageToGroup(IMessageBus bus)
{
    await bus.PublishAsync(
        new ApproveInvoice("AAA"),
        new() { GroupId = "agroup" });
}
```
<sup><a href='https://github.com/JasperFx/wolverine/blob/main/src/Samples/DocumentationSamples/PartitioningSamples.cs#L157-L165' title='Snippet source file'>snippet source</a> | <a href='#snippet-sample_send_message_with_group_id' title='Start of snippet'>anchor</a></sup>
<!-- endSnippet -->

If you are using [cascaded messages](/guide/handlers/cascading) from your message handlers, there's an extension method helper
just as a convenience like this:

<!-- snippet: sample_using_with_group_id_as_cascading_message -->
<a id='snippet-sample_using_with_group_id_as_cascading_message'></a>
```cs
public static IEnumerable<object> Handle(ApproveInvoice command)
{
    yield return new PayInvoice(command.Id).WithGroupId("aaa");
}
```
<sup><a href='https://github.com/JasperFx/wolverine/blob/main/src/Samples/DocumentationSamples/PartitioningSamples.cs#L274-L280' title='Snippet source file'>snippet source</a> | <a href='#snippet-sample_using_with_group_id_as_cascading_message' title='Start of snippet'>anchor</a></sup>
<!-- endSnippet -->

## Partitioned Publishing Locally

::: tip
You will also need to set up message grouping rules for the message partitioning to function
:::

If you need to use the partitioned sequential messaging just within a single process, the
`PublishToPartitionedLocalMessaging()` method shown below will set up both a publishing rule for multiple local queues and 
partitioned processing for those local queues. 

<!-- snippet: sample_opting_into_local_partitioned_routing -->
<a id='snippet-sample_opting_into_local_partitioned_routing'></a>
```cs
var builder = Host.CreateApplicationBuilder();
builder.UseWolverine(opts =>
{
    opts.MessagePartitioning
        // First, we're going to tell Wolverine how to determine the 
        // message group id 
        .ByMessage<IOrderCommand>(x => x.OrderId)

        // Next we're setting up a publishing rule to local queues 
        .PublishToPartitionedLocalMessaging("orders", 4, topology =>
        {
            topology.MessagesImplementing<IOrderCommand>();
            
            
            // this feature exists
            topology.MaxDegreeOfParallelism = PartitionSlots.Five;
            
            // Just showing you how to make additional Wolverine configuration
            // for all the local queues built from this usage
            topology.ConfigureQueues(queue =>
            {
                queue.TelemetryEnabled(true);
            });
        });
});
```
<sup><a href='https://github.com/JasperFx/wolverine/blob/main/src/Samples/DocumentationSamples/PartitioningSamples.cs#L44-L71' title='Snippet source file'>snippet source</a> | <a href='#snippet-sample_opting_into_local_partitioned_routing' title='Start of snippet'>anchor</a></sup>
<!-- endSnippet -->

A message type in the topology can have more than one handler type. See
[Several Handler Types for One Message Type](#several-handler-types-for-one-message-type) for how Wolverine keeps a
group's messages in order across all of them.

## Several Handler Types for One Message Type <Badge type="tip" text="7.0" />

Since 7.0, every handler type of a message type gets its own handler chain, and by default its own local queue.
That's great for isolation, but it's a problem for a partitioned topology. If the topology's slot simply relayed the
message to each handler type's own queue, nothing would keep the messages of one group in order across them.

Instead, when a slot of a `PublishToPartitionedLocalMessaging()` topology, or of an external sharded topology like
`PublishToShardedRabbitQueues()`, receives a message whose type has more than one handler type, Wolverine:

1. Expands the message into one copy per handler type, right there in the slot's execution lane
2. Runs the copies one after the other, in handler discovery order -- the same order `IMessageBus.InvokeAsync()`
   runs several handler types in
3. Finishes every copy before the lane takes the next message

A lane only ever runs one message at a time, so the copies of message 1 always run before any copy of message 2 in
the same group, no matter how many publishers there are. Messages from other applications, older nodes during a
rolling deploy, and messages relayed in from an external listener all arrive as a single message and get expanded
the very same way.

Each copy is a real envelope of its own:

* It gets its own envelope id, derived from the original envelope id and the handler type, so expanding the same
  message again always produces the same ids
* It carries a `wolverine-handler-type` header with the full name of the handler type it runs, and the original
  envelope id as its `ParentId`
* It keeps the group id, tenant id, saga id, correlation id and conversation id of the original

There's nothing to configure. This is the default for both buffered and durable slots. A native ack slot still
refuses a message type with more than one handler type at startup for now, and so does an external sharded topology
that also batches the message type with `BatchMessagesOf<T>()`.

::: tip
The original message and every copy show up in a tracked session and in Wolverine's message metrics, so a message
with three handler types is recorded as four envelopes.
:::

### Durable slots

On a durable slot, the copies are real inbox rows. Before any copy runs, Wolverine writes every copy to the inbox as
an ordinary incoming row owned by the current node, and then marks the original message as handled. From there each
copy is retried, rescheduled, dead lettered, or recovered through its own row, exactly like any other durable
message.

Those are two separate writes, and that's on purpose. If the node dies right between them, the original is
recovered later still sitting beside its copies. Because the copy ids are derived from the original id, expanding
the recovered original again runs into the copies that are already there. Wolverine takes that as "already
expanded": it marks the original handled, and leaves each copy to its own row, so no handler type runs twice. This
works the same whether the inbox identifies messages by id alone or by id and destination, and it doesn't need
anything new from the message store.

::: info
Inbox recovery doesn't load rows in any particular order, so the order of a group's messages after a crash is best
effort. That's true for any partitioned message, not just this.
:::

### Ordering and failures

Each copy runs in its own handler chain, with its own scope, its own transaction, and its own error handling, just
as it would on its own queue. The rules from [When a Message in a Group Fails](#when-a-message-in-a-group-fails)
apply to each copy:

* **An inline retry holds the group.** The next copy, and the group's next message, wait until the failing copy
  succeeds or gives up
* **A dead lettered copy lets the next one run.** Only that handler type's copy goes to the dead letter queue, so
  replaying it later runs just that one handler type
* **A scheduled retry or a requeue takes the copy out of line**, so the group's next messages run in that handler
  type first
* **Each handler type commits on its own.** If the second handler type fails, the first one's work and its cascaded
  messages have already been committed and sent. That's different from the Wolverine 6 days of combining every
  handler into one chain, where one failure rolled back everything and a replay ran every handler again

A copy that names a handler type the slot doesn't run -- usually a handler type that was renamed or removed after
the copy was dead lettered -- is moved to the dead letter queue with an
[`UnknownPartitionedHandlerTypeException`](/errors/unknown-partitioned-handler-type-exception).

### Sticky handlers

A [sticky handler](/guide/handlers/sticky) keeps running on its own endpoint, so it is *not* sequenced with the
message type's other handler types. The slot still relays the message to it. If you want a sticky handler sequenced
on the slot with the rest, opt in with the `[RunOnPartitionSlot]` attribute:

```cs
[StickyHandler("shipping")]
[RunOnPartitionSlot]
public class ShippingOrderPlacedHandler
{
    public void Handle(OrderPlaced message)
    {
        // runs on the partitioned topology's slot, in order with
        // OrderPlaced's other handler types
    }
}
```

A handler type running on the slot uses the slot's settings, not the settings of its sticky endpoint.

### Several topologies

When more than one partitioned topology publishes the message type, each topology runs only the handler types it
declares with `HandledBy()`, as described in
[One Message Type in Several Topologies](#one-message-type-in-several-topologies). A topology that declares several
handler types for the message runs all of them on its slots, one after the other, exactly as above.

## Grouping Rules Scoped to a Topology <Badge type="tip" text="6.41" />

A partitioned topology can declare its own grouping rules with `GroupByTenantId()`, `GroupBy<T>()` or
`GroupBy(IGroupingRule)`. Those rules reach only the message types that topology publishes, and they are tried
**before** the application-wide `MessagePartitioning` rules -- so a topology rule wins for its own messages no
matter what order the two were declared in:

<!-- snippet: sample_topology_scoped_grouping -->
<a id='snippet-sample_topology_scoped_grouping'></a>
```cs
var builder = Host.CreateApplicationBuilder();
builder.UseWolverine(opts =>
{
    // Invoices of one tenant share that tenant's invoice number series,
    // so the invoice messages -- and only those -- are grouped by tenant
    opts.MessagePartitioning.PublishToPartitionedLocalMessaging("invoices", 4, topology =>
    {
        topology.MessagesImplementing<IInvoiceCommand>();
        topology.GroupByTenantId();
    });

    // The tenant rule above cannot reach these, whatever order the two are declared in
    opts.MessagePartitioning.PublishToPartitionedLocalMessaging("orders", 4, topology =>
    {
        topology.MessagesImplementing<IOrderCommand>();
        topology.GroupBy<IOrderCommand>(x => x.OrderId);
    });

    // Still reached by both topologies for any message their own rules don't match --
    // the topology rules narrow the grouping, they don't replace this
    opts.MessagePartitioning.UseInferredMessageGrouping();
});
```
<sup><a href='https://github.com/JasperFx/wolverine/blob/main/src/Samples/DocumentationSamples/PartitioningSamples.cs#L76-L100' title='Snippet source file'>snippet source</a> | <a href='#snippet-sample_topology_scoped_grouping' title='Start of snippet'>anchor</a></sup>
<!-- endSnippet -->

Rules on one topology are evaluated in the order they are declared. An explicit `GroupId` on the envelope still wins.
The same methods exist on a global partitioned topology.

The rules are **additive, not authoritative**. A topology's own rules go first, and when none of them matches the
message in hand, the application-wide rules still get their say. So the full order for any message is:

1. An explicit `GroupId` on the envelope or `DeliveryOptions`
2. The rules of the topology publishing it, in declaration order
3. The application-wide `MessagePartitioning` rules, in declaration order

::: tip
Falling through matters most for `UseInferredMessageGrouping()`. The saga and aggregate identities it infers land
in the application-wide list, so they stay available to every topology. Giving one topology a narrower rule -- say
`GroupByTenantId()` for messages that carry a tenant id -- never costs its other messages the inferred identity they
would otherwise have been grouped by.
:::

A message type can be published to more than one partitioned topology, but an envelope has only one `GroupId`, so
at most one of those topologies may declare grouping rules for it -- otherwise which topology goes first at step 2
would matter, which is the very thing this feature exists to remove. Wolverine checks this for every handled message
type at startup and refuses to start otherwise; a type the application only publishes fails on its first send instead.

## Partitioned Processing at any Endpoint

You can add partitioned processing to any listening endpoint like this:

<!-- snippet: sample_configuring_partitioned_processing_on_any_listener -->
<a id='snippet-sample_configuring_partitioned_processing_on_any_listener'></a>
```cs
var builder = Host.CreateApplicationBuilder();
builder.UseWolverine(opts =>
{
    opts.UseRabbitMq();

    // You still need rules for determining the message group id
    // of incoming messages!
    opts.MessagePartitioning
        .ByMessage<IOrderCommand>(x => x.OrderId);
    
    // We're going to listen
    opts.ListenToRabbitQueue("incoming")
        // To really keep our system from processing Order related
        // messages for the same order id concurrently, we'll
        // make it so that only one node actively processes messages
        // from this queue
        .ExclusiveNodeWithParallelism()

        // We're going to partition the message processing internally
        // based on the message group id while allowing up to 7 parallel
        // messages to be executed at once
        .PartitionProcessingByGroupId(PartitionSlots.Seven);
});
```
<sup><a href='https://github.com/JasperFx/wolverine/blob/main/src/Samples/DocumentationSamples/PartitioningSamples.cs#L14-L39' title='Snippet source file'>snippet source</a> | <a href='#snippet-sample_configuring_partitioned_processing_on_any_listener' title='Start of snippet'>anchor</a></sup>
<!-- endSnippet -->

::: tip Partitioned processing without the database <Badge type="tip" text="6.30" />
The example above uses the listener's default mode. Note what each mode costs you here:

* **Durable** gives you no-loss partitioned processing, but every message pays an inbox insert and a
  mark-as-handled update.
* **BufferedInMemory** removes the database cost, but acknowledges each message to the broker *before* the
  handler runs -- so a node that dies mid-flight loses whatever was buffered.
* **`ProcessInParallelWithNativeAcks()`** gives you partitioned processing with neither cost: the broker
  delivery is held unacknowledged until the handler succeeds, so a dying node loses nothing and no database is
  involved. See [Native Ack Endpoints](/guide/messaging/listeners#native-ack-endpoints).
* **`ProcessInline()`** cannot do partitioned processing at all, and Wolverine now **throws at startup** rather
  than silently ignoring `PartitionProcessingByGroupId()` on an inline endpoint.

The ordering guarantee is the same in every mode that supports it: messages sharing a group id never execute
concurrently. Strict processing in original delivery order is *not* promised under failure or redelivery in any
non-durable mode.

Everything above is per *listener*. The cluster-wide equivalent -- one consumer per slot across every node,
with the same database-free ack behaviour -- is
[native ack global partitioning](#native-ack-global-partitioning).
:::

## Exempting Message Types from Partitioned Processing <Badge type="tip" text="6.26" />

`PartitionProcessingByGroupId()` routes **every** message on the listener through a GroupId-keyed slot. That's
exactly right for the message types that need per-group ordering, but when one GroupId dominates the traffic, the
whole listener collapses toward sequential processing for *all* message types -- including high-volume types
(metrics, telemetry, counters) that never needed any ordering at all.

You can exempt those message types from partitioned processing. Exempted types skip the GroupId slots entirely and
execute on the endpoint's normal parallel execution lane (its `MaxDegreeOfParallelism`), while every other message
type keeps its strict per-GroupId sequencing:

<!-- snippet: sample_exempting_message_types_from_partitioned_processing -->
<a id='snippet-sample_exempting_message_types_from_partitioned_processing'></a>
```cs
var builder = Host.CreateApplicationBuilder();
builder.UseWolverine(opts =>
{
    opts.UseRabbitMq();

    // Group all order-related messages by their order id...
    opts.MessagePartitioning
        .ByMessage<IOrderCommand>(x => x.OrderId)

        // ...but order telemetry needs no ordering guarantees at all, so
        // exempt it from partitioned processing. Exempted message types
        // execute at the endpoint's normal MaxDegreeOfParallelism instead
        // of being serialized behind a GroupId slot, so one dominant
        // GroupId can't collapse the whole listener to sequential
        // processing for messages that never asked for ordering.
        // There is also an overload taking a Func<Type, bool> filter.
        .ExemptFromPartitionedProcessing<OrderTelemetry>();

    opts.ListenToRabbitQueue("incoming")
        .PartitionProcessingByGroupId(PartitionSlots.Seven);
});
```
<sup><a href='https://github.com/JasperFx/wolverine/blob/main/src/Samples/DocumentationSamples/PartitioningSamples.cs#L169-L192' title='Snippet source file'>snippet source</a> | <a href='#snippet-sample_exempting_message_types_from_partitioned_processing' title='Start of snippet'>anchor</a></sup>
<!-- endSnippet -->

The generic overload matches any message type that can be cast to the given type, so a marker interface or common
base class works. A `Func<Type, bool>` overload is available for predicate-based matching, and exemptions are
additive.

Two things to be aware of:

* This changes **only the in-process execution lane**. Durable inbox/outbox handling, message routing, sender-side
  queue sharding, and GroupId stamping are all unaffected -- an exempted message on a durable endpoint is persisted
  to the inbox before execution exactly as before.
* An exempted message may execute concurrently with a non-exempted message carrying the same GroupId. Only exempt
  message types that truly require no ordering relative to the partitioned types.

## Partitioned Processing with Batched Handlers <Badge type="tip" text="6.25" />

::: warning
A [batched handler](/guide/handlers/batching) needs help to participate in partitioned sequential processing, and
without it the failure is silent. The default batcher groups only by tenant id, so the assembled batch envelope
carries no group id -- and as `SlotForProcessing` above shows, a missing group id means *a randomly chosen slot*,
not "leave this unpartitioned". Successive batches for the same entity land on different slots and run
concurrently.
:::

**When the batched message type belongs to a partitioned topology, this is handled for you.** If the element type
matches a `PublishToPartitionedLocalMessaging` or [`GlobalPartitioned`](#global-partitioning) topology, Wolverine
groups the batches by group id and runs each batch on that group's topology slot -- the same slot the unbatched
messages for that group are being sequenced onto, so the batched handler is one more writer in the same queue rather
than a concurrent one beside it:

```csharp
opts.MessagePartitioning
    .ByMessage<IOrderCommand>(x => x.OrderId)
    .PublishToPartitionedLocalMessaging("orders", 4, topology =>
    {
        topology.MessagesImplementing<IOrderCommand>();
    });

// OrderPlaced is an IOrderCommand, so its batches land on the "orders{n}" slot for
// each batch's OrderId -- sequenced against the unbatched IOrderCommand handlers
// for that same OrderId.
opts.BatchMessagesOf<OrderPlaced>(batching => batching.TriggerTime = 1.Seconds());
```

Setting `LocalExecutionQueueName`, or calling `ExecuteOnDedicatedLocalQueue()`, opts back out and runs the batches
on their own queue.

A message type can have an ordinary handler *and* a `BatchMessagesOf<T>()` batch. With a
`PublishToPartitionedLocalMessaging` topology, Wolverine sends the batch its own copy of each published message, just
like it does without a topology, so the ordinary handler runs on the slot for the message's group id and the batch
gets every message too. The assembled batches still run on the topology slots by group id. Just know that a batch
waits for its trigger time or batch size, so it is sequenced on the slot, but not in publish order against the
ordinary handler.

A [`GlobalPartitioned`](#global-partitioning) topology can't do that today, because the copy would be batched on the
publishing node rather than on the node that owns the group's slot. Wolverine refuses that combination at startup
instead of silently never running the batch. Handle the message in the batch handler alone, take it out of the
topology with `Except<T>()`, or drop the batch. See [GH-5917](https://github.com/JasperFx/wolverine/issues/5917).

The same goes for a sharded topology over an external transport, like `PublishToShardedRabbitQueues()`, when the
message type's ordinary handler isn't sticky to a queue of its own. The slot can't run the handler and also feed the
batch, so Wolverine refuses that combination at startup too. See
[GH-5920](https://github.com/JasperFx/wolverine/issues/5920).

Outside a topology -- a plain listener with only `PartitionProcessingByGroupId` applied -- there is no queue to
place the batch on, because the unbatched handlers execute inside the listener's own execution block. The most you
can get there is sequencing the batches for a group id against *each other*, by stamping the group id and sharding
the batching queue:

```csharp
opts.BatchMessagesOf<OrderPlaced>(batching =>
{
    // Group by the message group id, and stamp it onto the batch envelope
    batching.GroupByGroupId();
})
    // The local queue that runs the batched handler is a listening endpoint
    // like any other
    .PartitionProcessingByGroupId(PartitionSlots.Five);
```

See [Batching inside a partitioned topology](/guide/handlers/batching#batching-inside-a-partitioned-topology) and
[GH-3867](https://github.com/JasperFx/wolverine/issues/3867) for the details.

## Partitioned Publishing to External Transports

::: info
Wolverine supports the Azure Service Bus concept of [session identifiers](/guide/messaging/transports/azureservicebus/session-identifiers) that effectively provides the same
benefits as this feature.
:::

::: tip
Even if your system is not messaging to any other systems, using this mechanism will help distribute work across an
application cluster while guaranteeing that messages within a group id are processed sequentially and still allowing for
parallelism between message groups.
:::

Wolverine has direct support for partitioned routing to all ten of the transports that support the
[global partitioning](#global-partitioning) topology through a `PublishToSharded*()` companion to each
`UseSharded*()` extension method:

| Transport | Extension Method |
|-----------|-----------------|
| RabbitMQ | `PublishToShardedRabbitQueues()` |
| Kafka | `PublishToShardedKafkaTopics()` |
| Amazon SQS | `PublishToShardedAmazonSqsQueues()` |
| Pulsar | `PublishToShardedPulsarTopics()` |
| Azure Service Bus | `PublishToShardedAzureServiceBusQueues()` |
| GCP Pub/Sub | `PublishToShardedPubsubTopics()` |
| NATS | `PublishToShardedNatsSubjects()` |
| Redis Streams | `PublishToShardedRedisStreams()` |
| PostgreSQL | `PublishToShardedPostgresqlQueues()` |
| Sql Server | `PublishToShardedSqlServerQueues()` |

For RabbitMQ and GCP Pub/Sub, `PublishToShardedRabbitQueuesOnNamedBroker()` and
`PublishToShardedPubsubTopicsOnNamedBroker()` take a `BrokerName` first and shard across a
named broker ([RabbitMQ](/guide/messaging/transports/rabbitmq/multiple-brokers),
[Pub/Sub](/guide/messaging/transports/gcp-pubsub/#multiple-named-brokers)) instead of the default one.

Note that in both of the following examples, Wolverine is both setting up publishing rules out to these queues, and also configuring
listeners for the queues. Beyond that, Wolverine is making each queue be "exclusive," meaning that only one node
within a cluster is actively listening and processing messages from each partitioned queue at any one time.

For Rabbit MQ:

<!-- snippet: sample_defining_partitioned_routing_for_rabbitmq -->
<a id='snippet-sample_defining_partitioned_routing_for_rabbitmq'></a>
```cs
// opts is the WolverineOptions from within an Add/UseWolverine() call

// Telling Wolverine how to assign a GroupId to a message, that we'll use
// to predictably sort into "slots" in the processing
opts.MessagePartitioning.ByMessage<ILetterMessage>(x => x.Id.ToString());

// This is creating Rabbit MQ queues named "letters1" etc. 
opts.MessagePartitioning.PublishToShardedRabbitQueues("letters", 4, topology =>
{
    topology.MessagesImplementing<ILetterMessage>();
    topology.MaxDegreeOfParallelism = PartitionSlots.Five;
    
    topology.ConfigureSender(x =>
    {
        // just to show that you can do this...
        x.DeliverWithin(5.Minutes());
    });
    topology.ConfigureListening(x => x.BufferedInMemory());
});
```
<sup><a href='https://github.com/JasperFx/wolverine/blob/main/src/Transports/RabbitMQ/Wolverine.RabbitMQ.Tests/concurrency_resilient_sharded_processing.cs#L69-L90' title='Snippet source file'>snippet source</a> | <a href='#snippet-sample_defining_partitioned_routing_for_rabbitmq' title='Start of snippet'>anchor</a></sup>
<!-- endSnippet -->

And for Amazon SQS:

<!-- snippet: sample_partitioned_publishing_through_amazon_sqs -->
<a id='snippet-sample_partitioned_publishing_through_amazon_sqs'></a>
```cs
// Telling Wolverine how to assign a GroupId to a message, that we'll use
// to predictably sort into "slots" in the processing
opts.MessagePartitioning.ByMessage<ILetterMessage>(x => x.Id.ToString());

opts.MessagePartitioning.PublishToShardedAmazonSqsQueues("letters", 4, topology =>
{
    topology.MessagesImplementing<ILetterMessage>();
    topology.MaxDegreeOfParallelism = PartitionSlots.Five;
    
    topology.ConfigureListening(x => x.BufferedInMemory().MessageBatchSize(10));

});
```
<sup><a href='https://github.com/JasperFx/wolverine/blob/main/src/Transports/AWS/Wolverine.AmazonSqs.Tests/concurrency_resilient_sharded_processing.cs#L73-L87' title='Snippet source file'>snippet source</a> | <a href='#snippet-sample_partitioned_publishing_through_amazon_sqs' title='Start of snippet'>anchor</a></sup>
<!-- endSnippet -->

## Propagating GroupId to PartitionKey <Badge type="tip" text="5.17" />

When using Kafka (or any transport that uses `PartitionKey`), you may want cascaded messages from a handler to
automatically inherit the originating message's `GroupId` as their `PartitionKey`. This ensures that cascaded messages
land on the same Kafka partition as the originating message without manually specifying `DeliveryOptions` on every
outgoing message.

This is especially useful when you have a chain of message handlers where the first message arrives at a Kafka topic
with a consumer group id, and you want all downstream cascaded messages to be published to the same partition.

<!-- snippet: sample_propagate_group_id_to_partition_key -->
<a id='snippet-sample_propagate_group_id_to_partition_key'></a>
```cs
var builder = Host.CreateApplicationBuilder();
builder.UseWolverine(opts =>
{
    // Automatically propagate the originating message's GroupId
    // to the PartitionKey of all cascaded outgoing messages.
    // This is particularly useful with Kafka where you want
    // cascaded messages to land on the same partition as the
    // originating message without manually specifying
    // DeliveryOptions on every outgoing message.
    opts.Policies.PropagateGroupIdToPartitionKey();
});
```
<sup><a href='https://github.com/JasperFx/wolverine/blob/main/src/Samples/DocumentationSamples/PartitioningSamples.cs#L197-L210' title='Snippet source file'>snippet source</a> | <a href='#snippet-sample_propagate_group_id_to_partition_key' title='Start of snippet'>anchor</a></sup>
<!-- endSnippet -->

::: tip
The rule will not override an explicitly set `PartitionKey` on an outgoing envelope. If you set `PartitionKey` via
`DeliveryOptions`, that value takes precedence.
:::

## Global Partitioning

Global partitioning extends the [partitioned publishing](#partitioned-publishing-to-external-transports) concept to support multi-node deployments where messages must be processed sequentially by group id across the entire cluster, not just within a single node.

### How It Works

When you configure global partitioning, Wolverine:

1. **Links local queues to external transport queues** -- Each external transport endpoint (e.g., a RabbitMQ queue or Kafka topic) gets a companion local queue. The external queue acts as the coordination point across nodes, while the local queue handles the actual sequential processing within a node.

2. **Smart routing based on listener ownership** -- When a message is published, Wolverine checks whether the current node owns the exclusive listener for the target shard. If it does, the message is routed directly to the companion local queue (avoiding unnecessary network hops). If the shard is owned by another node, the message is sent through the external transport so it reaches the correct node.

3. **Support for modular monoliths** -- Each module can have its own global partitioning topology with its own set of sharded queues and routing rules, even for the same message type. When more than one topology publishes a message type, each topology runs only the handler types it declares with `HandledBy()`, so every handler runs exactly once per message, sequenced on its own module's topology. See [One Message Type in Several Topologies](#one-message-type-in-several-topologies).

::: tip
In single-node mode, global partitioning automatically shortcuts all messages to the companion local queues since the current node owns all listeners. The shortcut is disabled under
[`ProcessInParallelWithNativeAcks()`](#native-ack-global-partitioning), which has no companion local queues and where the broker delivery *is* the durability story -- every send goes through the broker even when this node owns the slot.
:::

### When a Slot Moves <Badge type="tip" text="7.5" />

<!-- Jeremy to review -->
A slot moves to another node when its owner stops or dies, or when the leader rebalances the cluster. Messages for the
slot's groups may still be waiting at that moment: in the slot's queue, sent while another node owned the slot, and in
what the old owner had taken off the queue and handed back when it stopped. If the new owner took the shortcut to its
companion local queue at once, a message it sends next would run ahead of the earlier messages of the same group.

On the **PostgreSQL, SQL Server, MySQL and Oracle database queues** (`UseShardedPostgresqlQueues()`, `UseShardedSqlServerQueues()`,
`UseShardedMySqlQueues()` <Badge type="tip" text="7.5" />, `UseShardedOracleQueues()` <Badge type="tip" text="7.5" />),
the node that takes a slot first **catches up**. Until it has, it sends the slot's messages through the slot's queue,
as a node that does not own the slot does, behind everything already waiting there. It turns the shortcut on once
both of these are true:

1. Its first inbox recovery of the slot, which picks up what the old owner handed back, finds nothing more.
2. A read of the slot's queue that started after this node's last send to it comes back empty, and nothing this node
   routed through the queue is still on its way there.

When nothing is waiting, as on most starts, the node finds that out as it starts listening to the slot, and takes the
shortcut from its first message.

While it catches up, the node doesn't wait a polling interval for either of them: after a
recovery pass that picked messages up, the next pass follows at once, and the listener reads the queue again as soon as
the catch-up begins. The conditions for catching up are the ones above.

<Badge type="tip" text="7.5" /> The old owner can also hand its messages back **late**: a hand-back that failed is tried
again in the background, and one that waits for a handler still running on the old node waits for it to finish. Until
then the messages still belong to the old node, so there is nothing for the new owner to recover yet. So before anything
else, the new owner asks the inbox whether another **live** node still owns messages of the slot. While one does, the
new owner runs none of the slot's messages: its listener reads nothing from the slot's queue, nothing is recovered, and
what it sends to the slot's groups goes through the queue. Once the old owner has handed everything back, the new owner
recovers those messages first, then reads the queue, and catches up as above. Other slots are never held up by this.

The wait is bounded by `DurabilitySettings.StaleNodeTimeout`, the time after which the old node would count as gone
anyway. If the old node still holds messages of the slot by then, the new owner goes on without them and logs a warning
naming the slot and the node; those messages run once they are handed back, and can run after newer messages of their
group. A node that already counts as gone, whose heartbeat is older than `StaleNodeTimeout`, is not waited for.

So a group's messages from **one sender** keep the order they were sent in when their slot moves, on a clean stop and
on a rebalance alike. The node logs `Caught up with global partition slot ...` when it switches over. A node resuming a
slot after back pressure catches up the same way, since what was sent meanwhile went through the queue too.

A few things this does not cover:

* Messages from **several senders** have no order between them to keep, before or after a move.
* After a node **dies** rather than stops, its in-flight messages come back only once the cluster has found it stale
  and released them, which can be after the new owner caught up. Those messages are recovered and run, but can run
  after newer messages of their group.
* An old owner that is still alive but holds messages of the slot for longer than `StaleNodeTimeout` (a handler that
  never finishes, a database it can't reach) holds the new owner back only that long, as described above.
* A message this node routed through the queue but never wrote there, because its transaction rolled back, stops
  holding the catch-up back after two minutes.

<Badge type="tip" text="7.5" /> A **message broker** can't say whether the slot's queue is empty. Where the queue hands
its messages to the slot's one consumer in the order they were sent, the new owner catches up by a **round trip**
instead. Those queues are:

* a RabbitMQ queue
* a Kafka topic with one partition, which is the broker's default for the topics Wolverine creates
* a NATS JetStream stream
* a Pulsar topic with an exclusive or failover subscription, which is Wolverine's default
* a Redis stream
* an Azure Service Bus queue or subscription with sessions
* an Amazon SQS FIFO queue

Until a message the node sent through the slot's queue has come back through its own listener, and every other one it
sent since then has too, it keeps sending the slot's messages through the queue, behind everything already waiting
there. The first message that comes back proves that what waited ahead of it has been received, and the node switches
to the shortcut. The inbox recovery and the wait for the old owner described above apply to these queues as well.

This happens on **every start** of a slot's listener on the node that owns it: when the slot moves to the node, when
the listener resumes after a [pause for an unavailable inbox](#when-the-inbox-is-unavailable), and after back pressure.
What it costs:

* After each start, the node's messages for the slot go through the broker until the first one is back: one trip
  through the broker, as a node that does not own the slot pays for every message. A slot that nothing is sent to
  meanwhile just stays on the broker path until something is.
* A message that never comes back (it expired, the broker dead-lettered it, or its transaction rolled back) stops
  holding the switch back after two minutes, once a later message has come back. Wolverine then logs a warning naming
  the slot, because messages still waiting in the queue can run after newer messages of their groups.

Everywhere else there is no catch-up, and the new owner takes the shortcut as soon as it listens to the slot: an SQS
standard queue, Service Bus without sessions, a Kafka topic with several partitions, Google Cloud Pub/Sub, MQTT, the
SQLite queues, and the PostgreSQL, SQL Server, MySQL and Oracle queues with a database per tenant. A round trip
wouldn't prove anything there, so the order of a group's messages is **best effort** around the moment its slot moves
or resumes. Use one of the queues above, or the PostgreSQL, SQL Server, MySQL or Oracle queues without tenant
databases, if a group must keep its order through a move.

### When the Inbox Is Unavailable <Badge type="tip" text="7.5" />

<!-- Jeremy to review -->
A slot's messages are written to the inbox of the main message store before they run. If that store can't take them, the
slot's listener [pauses](/guide/durability/#a-main-store-failure-pauses-the-listener), and the messages wait in the slot's
queue. Wolverine probes the database, and the listener starts again by itself once the database answers. This holds for
every slot listener, the listen-only slots included, and for every outage.

During the pause:

* The node still owns the slot. No other node starts listening to it because of the pause.
* Messages that were already in the inbox keep running from the companion local queue.
* What this node sends to the slot's groups goes through the slot's queue, because the listener isn't receiving.
* If the slot moves to another node, the paused listener stops for good on the old node and the companion queue is
  drained, as in any other move. That includes a pause that ends while an agent restriction holds the listener: the
  listener stays held, and its companion queue is still drained when the slot moves.

What happens to the messages the listener had received but couldn't store depends on the transport:

| Slots on | What happens |
|----------|--------------|
| RabbitMQ | They stay unacknowledged until the listener closes, and RabbitMQ puts them back in their old place in the queue. Each group keeps its order through the pause. |
| Kafka | Their offsets aren't committed, so the listener reads them again, in order. |
| Azure Service Bus, Amazon SQS, NATS, Pulsar, Redis, Google Cloud Pub/Sub | They are handed back to the broker the way that transport requeues any message, so the order within a group is best effort. |
| Database queues | Nothing goes back and forth. Taking a message off the queue and writing it to the inbox is one transaction, so while the database is down the listener simply can't take anything. It doesn't pause, and tries again after a short delay. |

<Badge type="tip" text="7.5" /> After the pause, the node catches up before it takes the shortcut to the companion local
queue again, as it does when a slot moves to it (see [When a Slot Moves](#when-a-slot-moves)): on a broker queue that
delivers in order, its messages for the slot go through the slot's queue until one of them has come back through the
listener, so a message it sends right after the pause runs after the messages of its group that waited in the broker's
queue. (Before 7.5, it could take the shortcut and run ahead of them.) On the other brokers the order is best effort
after a pause too.

::: tip
A slot in `BufferedInMemory` mode has no inbox, so an unavailable database doesn't pause it.
:::

::: warning
RabbitMQ counts each return to a quorum queue, and by default drops a message on its 21st. A pause costs each message that
was in flight one return, however long the outage lasts. If the database answers the probe but keeps refusing the writes, Wolverine
switches after three pauses in a row to sending copies to the end of the queue. No message reaches the limit that way,
but the order within a group is then best effort.
:::

### When the Companion Queue Is Paused <Badge type="tip" text="7.5" />

<!-- Jeremy to review -->
A message sent on the node that owns its slot goes straight to the companion local queue. If it fails, and an error policy
with a pause (`AndPauseProcessing()`, `PauseThenRequeue()`) or a circuit breaker on that local queue reacts, only the
companion queue is paused. The slot's listener goes on receiving.

What arrives through the listener during that pause is held in memory, and runs in the order it arrived once the pause is over:

* A broker's messages stay unacknowledged meanwhile, so the broker stops at the listener's prefetch limit. If a broker
  delivers a message again because the pause took longer than its lock or visibility timeout, the inbox discards the second copy.
* A database queue's messages are in the inbox already. The held messages count toward the slot's
  [buffering limits](/guide/messaging/listeners), so back pressure stops the listener if they pile up.
* If the slot moves to another node, the held messages go with it, back to the broker or through the inbox.
* If the slot moves to another node during the pause, the move waits for a message that was already running in the
  companion queue when the pause began, and the end of the pause doesn't start the queue again on the old node.

::: warning A circuit breaker belongs on the companion queue <Badge type="tip" text="7.5" />
The slot's messages run in its companion local queue, so a `CircuitBreaker()` configured on the slot's own listener never
counts a failure and never pauses anything. Wolverine logs a warning at startup when it finds one, naming the companion
queue. Configure the circuit breaker on the companion queues instead, for example
`opts.LocalQueue("global-orders1").CircuitBreaker(...)` for the first slot of a topology named "orders". A topology with
`ProcessInParallelWithNativeAcks()` has no companion queues: there the slot handles its own messages, and a circuit
breaker on it works.
:::

### Configuration

Global partitioning is configured through `MessagePartitioningRules.GlobalPartitioned()`. You need to:

1. Set up a message partitioning strategy (e.g., `ByMessage<T>()` or `UseInferredMessageGrouping()`)
2. Configure the external transport topology (sharded queues/topics)
3. Specify which message types participate in global partitioning

The external and local topologies are automatically created with matching shard counts. The local queues are named with a `global-` prefix followed by the base name (e.g., `global-orders1`, `global-orders2`, etc.).

### Transport-Specific Configuration

Each supported transport has its own extension method for configuring the external topology:

| Transport | Extension Method | Documentation |
|-----------|-----------------|---------------|
| RabbitMQ | `UseShardedRabbitQueues()` | [RabbitMQ Global Partitioning](/guide/messaging/transports/rabbitmq/#global-partitioning) |
| Kafka | `UseShardedKafkaTopics()` | [Kafka Global Partitioning](/guide/messaging/transports/kafka#global-partitioning) |
| Amazon SQS | `UseShardedAmazonSqsQueues()` | [SQS Global Partitioning](/guide/messaging/transports/sqs/#global-partitioning) |
| Pulsar | `UseShardedPulsarTopics()` | [Pulsar Global Partitioning](/guide/messaging/transports/pulsar#global-partitioning) |
| Azure Service Bus | `UseShardedAzureServiceBusQueues()` | [Azure Service Bus Global Partitioning](/guide/messaging/transports/azureservicebus/#global-partitioning) |
| GCP Pub/Sub | `UseShardedPubsubTopics()` | [GCP Pub/Sub Global Partitioning](/guide/messaging/transports/gcp-pubsub/#global-partitioning) |
| NATS | `UseShardedNatsSubjects()` | [NATS Global Partitioning](/guide/messaging/transports/nats#global-partitioning) |
| Redis Streams | `UseShardedRedisStreams()` | [Redis Global Partitioning](/guide/messaging/transports/redis#global-partitioning) |
| PostgreSQL | `UseShardedPostgresqlQueues()` | [PostgreSQL Global Partitioning](/guide/durability/postgresql#global-partitioning) |
| Sql Server | `UseShardedSqlServerQueues()` | [Sql Server Global Partitioning](/guide/durability/sqlserver#global-partitioning) |
| MySQL <Badge type="tip" text="7.5" /> | `UseShardedMySqlQueues()` | [MySQL Global Partitioning](/guide/durability/mysql#global-partitioning) |
| Oracle <Badge type="tip" text="7.5" /> | `UseShardedOracleQueues()` | [Oracle Global Partitioning](/guide/durability/oracle#global-partitioning) |

All twelve extension methods share the same signature, `(string baseName, int numberOfEndpoints)`, and create endpoints named `baseName1`, `baseName2`, and so on, with matching companion local queues. Swap the RabbitMQ call in the example below for any of the others to use a different transport, for example `topology.UseShardedAzureServiceBusQueues("sequenced", 5)` or `topology.UseShardedNatsSubjects("sequenced", 5)`.

To put the slots on a named broker ([RabbitMQ](/guide/messaging/transports/rabbitmq/multiple-brokers), [Pub/Sub](/guide/messaging/transports/gcp-pubsub/#multiple-named-brokers)) instead of the default one, use `UseShardedRabbitQueuesOnNamedBroker()` or `UseShardedPubsubTopicsOnNamedBroker()`, which take the `BrokerName` first:

```csharp
topology.UseShardedRabbitQueuesOnNamedBroker(new BrokerName("internal"), "sequenced", 5);
```

A couple of transport-specific notes:

* **Kafka** -- all nodes listening to the sharded topics share a single Kafka consumer group named after the base name so that Kafka assigns each topic's partitions exclusively to one consumer at a time. Wolverine stamps that consumer group id onto the `GroupId` of incoming envelopes by default, which you can turn off per listener with `DisableConsumerGroupIdStamping()` when the consumer group name is not meaningful as envelope metadata (e.g. when combined with `PropagateGroupIdToPartitionKey()`).
* **Azure Service Bus** -- the broker's native [session identifiers](/guide/messaging/transports/azureservicebus/session-identifiers) provide strictly ordered, per-session processing with a single queue and may be a simpler alternative if you are exclusively on Azure Service Bus. Global partitioning is the transport-agnostic option that behaves the same way across every broker in the table above.
* **PostgreSQL / Sql Server** -- the database queues need no extra infrastructure at all; each shard is just another pair of tables in the database you already have. They are inherently durable, which suits global partitioning since the topology defaults every slot to `EndpointMode.Durable`. The Sql Server shard queues additionally opt into the [`seq`-clustered high-throughput table layout](/guide/durability/sqlserver#optimizing-queue-throughput) by default. The leader's assignment is what keeps a slot on one node; to have the database enforce that too, so a hung node cannot go on polling a slot the leader has moved, see [fencing exclusive database queues](/guide/messaging/exclusive-node-processing#fencing-exclusive-database-queues). <!-- Jeremy to review -->

### One Slot Transport per Topology <Badge type="tip" text="7.1" />

A global partitioned topology has exactly one slot transport that it publishes to: every message it publishes or
re-routes goes to that transport's slots. Calling a second `UseSharded...()` method on the same topology -- say
`UseShardedRabbitQueues()` and then `UseShardedAzureServiceBusQueues()` -- throws at configuration time, naming both
transports, unless the topology opts in to
[listening on more than one transport](#listening-on-more-than-one-transport). Before 7.1 the second call silently
replaced the first, so all traffic went to whichever transport was declared last while the first transport's slots
kept listening for messages nothing sent them.

To partition on more than one transport, declare one `GlobalPartitioned()` topology per transport, and give each
one the handler types it runs with `HandledBy()`, as in
[One Message Type in Several Topologies](#one-message-type-in-several-topologies):

```csharp
opts.MessagePartitioning.GlobalPartitioned(topology =>
{
    topology.UseShardedRabbitQueues("shipping", 4);
    topology.Message<OrderPlaced>();
    topology.HandledBy<ShippingHandler>();
});

opts.MessagePartitioning.GlobalPartitioned(topology =>
{
    topology.UseShardedAzureServiceBusQueues("billing", 4);
    topology.Message<OrderPlaced>();
    topology.HandledBy<BillingHandler>();
});
```

### Listening on More than One Transport <Badge type="tip" text="7.1.1" />

Sometimes an application has to *listen* on the slots of several transports while it only *publishes* to one. The
case this exists for is a monitoring console such as CritterWatch: each monitored service publishes straight to the
slots on its own broker, so the console listens on the RabbitMQ, Amazon SQS and Azure Service Bus slots at once,
runs the same handlers whichever transport a message arrived on, and publishes and re-routes to just one of them.

Call `AllowListenOnlySlots()` on the topology **before** the second `UseSharded...()` call. Every earlier slot set
then becomes **listen-only**, and the **last** call is the slot set the topology publishes and re-routes to:

```csharp
opts.MessagePartitioning.GlobalPartitioned(topology =>
{
    topology.MessagesImplementing<ITelemetryMessage>();

    topology.AllowListenOnlySlots();

    // Listen-only: services on these brokers publish straight to these slots
    topology.UseShardedRabbitQueues("critterwatch", 5);
    topology.UseShardedAzureServiceBusQueues("critterwatch", 5);

    // Declared last, so this is where the console publishes and re-routes
    topology.UseShardedAmazonSqsQueues("critterwatch", 5);
});
```

A listen-only slot set:

* **listens on the same node as the publish target's slots.** Ownership is per slot *index*: only the publish
  target's slots have exclusive-listener agents, and the node the leader gives slot *i* to listens on slot *i* of
  every transport. A handoff moves all of them together. Slot *i* of every transport is bridged into the same
  companion local queue *i*, so a group's messages run in one partition, on one node, whichever transport they
  arrived on.
* **is never published or re-routed to.** Messages the application publishes, and messages
  [re-routed](#bounding-re-routes) from a listener outside the topology, go only to the last set's slots. The
  re-route cool-down applies to that transport.
* **is drained with the publish target's slot.** When a node gives up slot *i*, the listen-only slots stop taking in
  messages first, then the publish target's slot stops and drains the companion queue. The drain releases what it
  did not finish at the companion queue's address, at the publish target's slot address and at every listen-only
  slot's address. A message that arrived through a listen-only slot is stored at that slot's address, so it is
  handed over too. Which listener happens to start first or last makes no difference to these addresses.

Every slot set must have the **same number of slots**, because slot *i* of each one is partition *i*. A mismatch
throws at configuration time, naming both slot sets, and so does declaring the same slot set twice.

With [native acks](#native-ack-global-partitioning) there is no companion local queue to bridge into, so each
listen-only slot does what the publish target's slots do: it shards by group id right there and settles its own
broker deliveries. They still follow the publish target's slot with their index onto one node, so a group is never
processed on two nodes at once. The slot counts must still match. Call `ProcessInParallelWithNativeAcks()` before or
after the `UseSharded...()` calls.

If each transport's messages need *different* handlers, declare one topology per transport with `HandledBy()`
instead, as shown above.

### Example with RabbitMQ

<!-- snippet: sample_global_partitioned_with_rabbit_mq -->
<a id='snippet-sample_global_partitioned_with_rabbit_mq'></a>
```cs
using var host = await Host.CreateDefaultBuilder()
    .UseWolverine(opts =>
    {
        opts.UseRabbitMq();

        // Do something to add Saga storage too!

        opts
            .MessagePartitioning

            // This tells Wolverine to "just" use implied
            // message grouping based on Saga identity among other things
            .UseInferredMessageGrouping()

            .GlobalPartitioned(topology =>
            {
                // Creates 5 sharded RabbitMQ queues named "sequenced1" through "sequenced5"
                // with matching companion local queues for sequential processing
                topology.UseShardedRabbitQueues("sequenced", 5);
                topology.MessagesImplementing<MySequencedCommand>();

            });
    }).StartAsync();
```
<sup><a href='https://github.com/JasperFx/wolverine/blob/main/src/Transports/RabbitMQ/Wolverine.RabbitMQ.Tests/Samples.cs#L811-L837' title='Snippet source file'>snippet source</a> | <a href='#snippet-sample_global_partitioned_with_rabbit_mq' title='Start of snippet'>anchor</a></sup>
<!-- endSnippet -->

### Native Ack Global Partitioning <Badge type="tip" text="6.30" />

By default every slot in a global partitioned topology is `EndpointMode.Durable`, and the external listener
is bridged into a companion local queue that does the actual partitioned execution. That is a database write
per message on the way in (inbox insert) and another on the way out (mark handled), and the broker is
acknowledged as soon as the inbox row lands -- long before the handler runs.

`ProcessInParallelWithNativeAcks()` removes both the database and the bridge:

```csharp
opts.MessagePartitioning
    .ByMessage<WebhookEvent>(x => x.EntityId)
    .GlobalPartitioned(topology =>
    {
        topology.UseShardedRabbitQueues("webhooks", 5);
        topology.Message<WebhookEvent>();

        // Each slot listener settles its own broker deliveries and shards
        // into sequential lanes by group id in memory. No companion local
        // queues, no bridge, no inbox.
        topology.ProcessInParallelWithNativeAcks();
    });
```

Each slot listener now holds its broker delivery **unacknowledged** until the handler reaches a terminal, and
shards incoming messages into sequential lanes by group id inside its own receiver. The transport has to opt
in to `EndpointMode.NativeAck`; RabbitMQ does, as do the other brokers listed under Native Ack Endpoints, and a transport that does not will fail fast at bootstrap
naming the endpoint. See [Native Ack Endpoints](/guide/messaging/listeners#native-ack-endpoints).

#### The guarantee

**No two messages sharing a group id execute concurrently.** Within a node the sequential lane inside the
slot's receiver enforces it; across the cluster the exclusive slot listener enforces it, because exactly one
node consumes a given slot.

Delivery is **at-least-once**, owned by the broker rather than by the inbox: anything received but not yet
settled is redelivered if the node dies or the channel drops, so nothing is lost, and a handler may see a
duplicate. Ordering is **per-slot best effort, not per-group guaranteed** -- redelivery or requeue may
reorder. And the caveat from the durable topology still applies unchanged: the ordering unit is the **slot**,
not the group, so two group ids that hash to the same slot serialize against each other.

#### When to choose it over the durable default

Reach for it when the traffic is a flood that the database cannot absorb -- webhook storms, telemetry,
event fan-in -- and the handler's own work is what actually needs to be durable, not the transport hop.
Concretely you are trading:

| | Durable slots (default) | `ProcessInParallelWithNativeAcks()` |
|---|---|---|
| Database per message | inbox insert + mark handled | none |
| Broker ack timing | at inbox insert, before the handler | at handler completion |
| Loss on node death | none | none (redelivered) |
| Duplicates | suppressed by inbox dedup | possible; handlers must tolerate them |
| Outbox atomicity with handler side effects | yes | no |
| Recovery of stranded messages | inbox recovery | broker redelivery |
| Back pressure | in-process listener circuit | the broker's prefetch window, or [`BufferingLimits`](/guide/messaging/listeners#what-limits-how-many-messages-a-listener-holds) where it has none |

Because there is no inbox, there is also no inbox dedup and no outbox atomicity between a handler's database
work and the messages it publishes. Handlers must be idempotent.

#### Failover caveat

Slot failover is the one place where the cluster-wide half of the guarantee is actually load bearing. When a
slot moves nodes, the outgoing node stops **and drains** its listener -- it finishes the handlers already
running and settles them -- before the leader is allowed to start the slot anywhere else. Only then does the
incoming node begin pulling. That drain is what keeps a group from running in two places at once across a
handoff, and it is why a redelivery after failover lands on the new owner rather than alongside the old one.

The price is that a slot is briefly unconsumed during the handoff, and that in-flight messages the drain
could not finish inside `DurabilitySettings.DrainTimeout` are redelivered rather than completed. Both are
consistent with at-least-once; neither is consistent with "exactly once".

::: warning Slot ownership still needs somewhere to coordinate
The *messages* touch no database in this mode, but Wolverine's dynamic one-consumer-per-slot assignment is
done by the node agent framework, which needs a message store to persist node records and agent assignments
-- that is, `DurabilityMode.Balanced`. A host with no message store at all runs in `DurabilityMode.Solo`,
where *every* node starts *every* listener, so a multi-node storage-free deployment has to assign slots to
nodes itself (each node listening only to the slots it owns). Single-node deployments are unaffected.
:::

<!-- Jeremy to review -->
### Keeping the Slots to Some Nodes <Badge type="tip" text="7.5" />

The leader spreads a topology's slots over every live node. To keep them to the nodes that can do the work, give those
nodes a label and name it on the topology:

```cs
// On the nodes that can run this work
opts.Durability.NodeLabels.Add("imports");

opts.MessagePartitioning.GlobalPartitioned(t =>
{
    t.UseShardedPostgresqlQueues("imports", 4);
    t.OnlyOnNodesWith("imports");
    t.MessagesImplementing<IImportMessage>();
});
```

A node needs every label named. While no live node carries them the slots stay unassigned, are placed nowhere else, and
the leader logs a warning and reports them with `UnplacedReason.NoNodeWithLabels`. The details, and a pin that names a
label so it survives a restart, are on the actors page: [Keeping Slots to Some Nodes](/guide/durability/actors#keeping-slots-to-some-nodes).

### What a Re-Routed Message Keeps <Badge type="tip" text="7.5" />

A message that matches a global partitioned topology but arrives on a listener outside it is re-routed to its slot,
as described below. Wolverine routes it with everything that decides its slot, so it reaches the same slot as the
same message published inside the application:

* **Its group id**, when it came with one.
* **Its tenant id**, corrected through `TenantIdStyle`. A rule that groups by tenant id, and an actor's identity,
  both read it. A message that came without a tenant id stays without one.
* **The tenant of the listener's endpoint.** When the listener's endpoint has a `TenantId`, which tags every message
  the listener receives, the re-routed message takes that tenant, just as a message handled on that listener does.
* **Its saga id.** A message with no saga id member of its own is grouped by the saga id it was sent with (see
  [Inferred Grouping](#inferred-grouping-for-event-streams-or-sagas)), and a message for an
  [actor](/guide/durability/actors) with no actor id member finds its actor by it. All of one saga's or one actor's
  messages go to the same slot, wherever they arrived.

### Bounding Re-Routes <Badge type="tip" text="7.1" />

A message that matches a global partitioned topology but arrives on some *other* listener -- an ordinary queue, a
subscription, anything that is not one of the topology's own slots -- is re-routed: Wolverine publishes it on to
its slot and only then settles the original delivery. That re-route runs on the receiving listener's own receive
path, so while its send waits, the listener takes in nothing else.

The send is bounded by `ReRouteTimeout()`, **10 seconds by default**. When the send to the slot has not completed
in time, Wolverine:

1. defers the source message, so the broker redelivers it and nothing is lost (see
   [When a deferred source comes back](#when-a-deferred-source-comes-back) for when);
2. logs a warning that names the slot endpoint, its address and its transport, which is usually the first sign
   that the slot transport is unreachable;
3. defers later re-routes to **any slot on that transport** at once, without trying the send, for as long again as
   the timeout. A slot transport that does not answer is nearly always down as a whole, so it costs the listener
   one timeout rather than one per message or one per slot. Every listener in the application shares that
   cool-down, slots on other transports are not affected, and it ends early if the timed-out send completes after
   all.

```csharp
opts.MessagePartitioning
    .ByMessage<IOrderCommand>(x => x.OrderId)
    .GlobalPartitioned(topology =>
    {
        topology.UseShardedRabbitQueues("orders", 5);
        topology.MessagesImplementing<IOrderCommand>();

        // Give a slow slot transport longer before the source message is deferred
        topology.ReRouteTimeout(30.Seconds());

        // Or wait for the send however long it takes, as before 7.1
        // topology.ReRouteTimeout(Timeout.InfiniteTimeSpan);
    });
```

A send that **fails** is treated the same way: the source message is deferred, never acknowledged, and the error
is logged. Slots that send inline -- `ProcessInParallelWithNativeAcks()` slots, and inline endpoints generally --
used to hand a failed send to a background retry and acknowledge the source anyway, which left the only copy of
the message in memory. The re-route now sends once and defers the source when that send fails; durable slots
were never exposed, because the outbox holds the message before the source is settled.

::: warning A timed-out send is abandoned, not cancelled
Transports' sends cannot be cancelled once started, so a send that times out keeps running in the background. If
it completes later, the slot receives the message twice -- once from that send and once when the deferred source
is redelivered and re-routed. Delivery is at-least-once either way, and the handlers on a global partitioned
topology should already tolerate a duplicate. Wolverine logs it when an abandoned send completes.
:::

#### When a deferred source comes back

A source message deferred during a cool-down is not worth trying again before the cool-down ends, so where the
listener it arrived on can wait, Wolverine hands it back for then rather than at once:

| Listener | What happens to the deferred source |
|----------|-------------------------------------|
| Azure Service Bus, Redis streams, Pulsar with a retry letter topic | Natively scheduled for redelivery when the cool-down ends |
| RabbitMQ | Held unacknowledged until the cool-down ends, then deferred. The listener's prefetch bounds how many are held, so a listener whose prefetch is full of held messages takes in nothing else until they go back |
| Any other transport | Deferred at once, which for most brokers means it is redelivered at once |

On RabbitMQ a deferral used to put the message straight back on the queue, so while a slot transport was down a
re-routed message bounced between the broker and the listener, and was deferred over and over, until the cool-down
ended. A failed send starts no cool-down, so its source is still deferred at once. Check slot transports at startup
if you can, so an unreachable one is reported before messages are deferred at all.

### Excluding Message Types <Badge type="tip" text="6.25" />

`Except<T>()` carves a message type -- or a whole family, when given an interface or base class --
out of a topology, even when a broader rule like `MessagesImplementing<T>()` would otherwise match it.
Exclusions are checked first and win outright, so the result never depends on the order in which the
rules were declared.

```csharp
opts.MessagePartitioning
    .UseInferredMessageGrouping()
    .GlobalPartitioned(topology =>
    {
        topology.UseShardedRabbitQueues("sequenced", 5);
        topology.MessagesImplementing<IOrderCommand>();

        // ...but this one message type is re-published by this application
        // and must not re-enter the topology
        topology.Except<OrderStatusChanged>();
    });
```

The case this exists for is a message type that legitimately belongs to the topology *on the way in*,
but that the receiving application also re-publishes on its way somewhere else. Because each side
configures its own topology, excluding it on the **receiving** side keeps inbound partitioning intact
while stopping that application's own re-publish from re-entering the topology and arriving right back
at the handler that published it.

That loop is worth calling out, because it is invisible in configuration and shows up only as amplified
load. A handler ends with `bus.PublishAsync(message)` to forward the message to a UI over SignalR; the
message implements an interface that extends the marker the topology matches, so the re-publish draws
**two** routes -- the intended SignalR one, and the topology one that comes straight back to the same
handler. Note that Wolverine's route de-duplication does not catch this: it only removes explicit routes
to sticky-handler local queues.

::: tip
Excluding a type does **not** stop the application from *listening* for it on the topology's slots --
the companion-queue bridge is wired per endpoint, not per message type -- so inbound partitioning is
unaffected. That asymmetry is the whole point of the feature.
:::

### One Message Type in Several Topologies <Badge type="tip" text="7.0" />

In a modular monolith, it's perfectly normal for two modules to react to the same message, and for each module to
want its own global partitioning topology. Here's the catch though. Every topology's slots run *every* handler of
the message type, so before 7.0 a message type published through two topologies ran every one of its handlers
twice. Now you tell Wolverine which handler types belong to which topology with `HandledBy()`:

<!-- snippet: sample_global_partitioning_with_one_topology_per_module -->
<a id='snippet-sample_global_partitioning_with_one_topology_per_module'></a>
```cs
var builder = Host.CreateApplicationBuilder();
builder.UseWolverine(opts =>
{
    opts.UseRabbitMq();

    opts.MessagePartitioning.ByMessage<ParcelShipped>(x => x.OrderId);

    // The Shipping module's own topology
    opts.MessagePartitioning.GlobalPartitioned(topology =>
    {
        topology.UseShardedRabbitQueues("shipping", 4);
        topology.Message<ParcelShipped>();

        // ParcelShipped is also published through the Billing module's
        // topology below, so each topology says which handler types it runs
        topology.HandledBy<ShippingParcelShippedHandler>();
    });

    // The Billing module's own topology
    opts.MessagePartitioning.GlobalPartitioned(topology =>
    {
        topology.UseShardedRabbitQueues("billing", 4);
        topology.Message<ParcelShipped>();

        // Use the Type overload for a static handler class
        topology.HandledBy(typeof(BillingParcelShippedHandler));
    });
});
```
<sup><a href='https://github.com/JasperFx/wolverine/blob/main/src/Samples/DocumentationSamples/PartitioningSamples.cs#L215-L245' title='Snippet source file'>snippet source</a> | <a href='#snippet-sample_global_partitioning_with_one_topology_per_module' title='Start of snippet'>anchor</a></sup>
<!-- endSnippet -->

With that in place, Wolverine:

* Routes the message only through the topologies that declare one of its handler types
* Runs each handler type on the slots of the one topology that declares it, so it's sequenced by group id there
* Runs a declared handler right on the slot when the topology declares only one handler type for the message. When
  it declares several, a `PublishToPartitionedLocalMessaging()` or sharded external topology runs all of them on the
  slot, one after the other (see
  [Several Handler Types for One Message Type](#several-handler-types-for-one-message-type)), while a global topology
  relays the message to the handler types' own local queues

`HandledBy<THandler>()` takes the handler type as a generic argument, and `HandledBy(params Type[])` takes one or
more handler types, which is what you'll need for a `static` handler class. `PublishToPartitionedLocalMessaging()`
topologies and the sharded external topologies like `PublishToShardedRabbitQueues()` have the exact same
`HandledBy()` methods and follow the exact same rules.

A message type that only one topology publishes is not affected at all. All of its handlers run on that topology
whether or not you declared them, just like before.

Wolverine checks all of this at startup and throws an `InvalidOperationException` if:

* A message type is published through more than one topology and none of them declares any handler types. That's
  exactly the setup that used to run every handler twice, so no correct application is broken by this
* A handler of a message type that more than one topology publishes isn't declared on any of those topologies
* The same handler type is declared on more than one topology

A topology that only publishes, and never listens in this application, doesn't count toward any of these rules,
and a message type with no handlers in this application is still sent through every topology that matches it.

### A Message Type with Several Handler Types <Badge type="tip" text="7.0" />

::: warning
Today a global partitioning topology does **not** keep the messages of one group in order when the topology's
slots run more than one handler type for that message type.
:::

Since 7.0, every handler type gets its own handler chain and its own local queue. When a global topology's slot
receives a message type with more than one handler type, all it can do is relay the message to each handler type's
local queue and move right along to the next message. From there, two messages of the same group can run at the
same time, and out of order, in any one of those handler types. Applications that start and work with this setup
today -- like the sticky handler per module pattern -- keep working, so Wolverine doesn't refuse it. Instead,
Wolverine logs a warning at startup that names the message type, the topology, and the handler types.

To get per-group ordering back today, you can:

* Handle the message type in a single handler type
* Or, if more than one global topology publishes the message type, declare one handler type on each topology with
  `HandledBy()` as shown in [One Message Type in Several Topologies](#one-message-type-in-several-topologies). A
  topology that runs exactly one handler type for a message runs it right on its slots, sequenced by group id, and
  you won't get the warning

An opt-in for global topologies that runs every handler type of the message on the slot, one after the other, is
coming in a later release. See [GH-5695](https://github.com/JasperFx/wolverine/issues/5695) for the details.

### Validation

Wolverine validates global partitioning configuration at startup. It will throw an `InvalidOperationException` if:

- No message type matching policies are configured
- No external transport topology is configured
- The external and local topologies have different shard counts
- [Listen-only slot sets](#listening-on-more-than-one-transport) have a different number of slots from the
  publish target
- A message type published through more than one topology doesn't have each of its handler types declared on
  exactly one of them (see [One Message Type in Several Topologies](#one-message-type-in-several-topologies))

The last rule does not apply to a [native ack topology](#native-ack-global-partitioning), which deliberately
has no companion local topology at all. Calling `LocalQueues()` and `ProcessInParallelWithNativeAcks()`
together throws, as does `Mode(EndpointMode.NativeAck)` -- that would set the mode while leaving the bridge in
place, and a local queue has no broker delivery to settle.

### Native Per-Transport Alternatives

Global partitioning is the *portable* answer: it behaves identically on all ten transports because
Wolverine owns the slot assignment and the failover. Several brokers also ship a native primitive
that solves the same problem their own way, and on a single-broker system that can be the simpler
choice.

| Transport | Native primitive | How to use it |
|-----------|-----------------|---------------|
| Azure Service Bus | Sessions | [`RequireSessions()`](/guide/messaging/transports/azureservicebus/session-identifiers) with the session id set from your group id |
| Amazon SQS | FIFO `MessageGroupId` | A FIFO queue plus [`EnableFairQueueMessageGroups()`](/guide/messaging/transports/sqs/) |
| GCP Pub/Sub | Ordering keys | `EnableMessageOrdering`; Wolverine already maps the envelope's `GroupId` onto `OrderingKey` |
| Pulsar | `KeyShared` subscription | `SubscriptionType(SubscriptionType.KeyShared)` on the listener |
| Azure Event Hubs | Partitions + consumer group | One [event hub](/guide/messaging/transports/azureeventhubs/) with N partitions. Wolverine already uses the envelope's `GroupId` as the partition key |
| Kafka | Partitions + consumer group | One topic with N partitions plus [`PropagateGroupIdToPartitionKey()`](/guide/messaging/transports/kafka) |

The important difference is the **unit of ordering**:

* **Global partitioning orders per _slot_.** Two unrelated group ids that hash to the same slot are
  serialized against each other. That is stronger than you asked for -- it costs some parallelism,
  but the number of slots is fixed, so there is no resource that grows with your key count.
* **Most native primitives order per _key_.** Sessions, message groups, ordering keys and
  `KeyShared` all allow unrelated keys to proceed in parallel, which is usually what you actually
  wanted. The trade is that the broker carries state per *active key*, so a system that mints a
  fresh group id per message will accumulate sessions/groups until it hits a service limit.

The second difference is **poison-message behavior**. Under a native per-key primitive, a message
that keeps failing blocks its entire key until it dead-letters. Under global partitioning it only
occupies one slot's companion local queue, which continues draining other group ids up to its
`MaxDegreeOfParallelism`.

::: tip Which should I use?
Reach for the native primitive when you are committed to one broker, you want unrelated keys to run
in parallel, and your group ids come from a bounded set (tenants, accounts, streams). Reach for
global partitioning when you want the same behavior across brokers, when your group id cardinality
is unbounded, or when a single poison message must not stall a key.
:::


