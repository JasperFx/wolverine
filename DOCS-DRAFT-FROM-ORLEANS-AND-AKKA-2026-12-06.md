<!--
DRAFT for Jeremy's review (2026-12-06). Not in docs/ yet and not in the sidebar.
Target: docs/introduction/from-orleans-and-akka.md, sidebar entry after "Wolverine for MediatR Users".
Lines starting with "JEREMY:" are decisions or wording for you. The two code samples are illustrative and
would become real mdsnippets from a tested sample before this ships.
-->

# Wolverine for Orleans and Akka.NET Users <Badge type="tip" text="7.0" />

We get asked fairly often whether Wolverine "does actors," usually by folks who are comparing Wolverine against
[Microsoft Orleans](https://learn.microsoft.com/en-us/dotnet/orleans/overview) or [Akka.NET](https://getakka.net/)
for a new system, or who have an existing actor system and are wondering what it would look like with the Critter
Stack. The honest answer is "mostly, but not the way you might expect." Wolverine doesn't have an actor programming
model, but it does have most of the *machinery* that actor frameworks give you, and for many of the reasons teams
reach for actors, Wolverine already has a first class answer.

This page goes through the common use cases for actor frameworks one at a time and shows you what we'd use in
Wolverine instead. It also tells you plainly where we think an actor framework is the better tool.

::: info
If you've read the [durability docs](/guide/durability/), you may have noticed us describing Wolverine's agent
assignment as its "virtual actor capability." That's the part of Wolverine that places one thing on exactly one node
in your cluster and moves it somewhere else when that node dies. Wolverine uses it today for Marten and Polecat
projections, exclusive listeners, global partitioning and your own agents.
:::

## The Short Version

People use actor frameworks for a small handful of things, but the big one is **lots of small, independent units of
state addressed by a key**: a device, a phone call, a chat session, a shopping cart, a player. Each unit processes
one message at a time, and the framework makes sure only one node in the cluster owns that key at any time.

Wolverine has the routing half of that story:

* [Partitioned sequential messaging](/guide/messaging/partitioning) makes sure messages for the same key are
  processed one at a time
* [Global partitioning](/guide/messaging/partitioning#global-partitioning) gives each key exactly one owning node in
  the cluster, with failover
* [Sagas](/guide/durability/sagas) and the [aggregate handler workflow](/guide/durability/marten/event-sourcing) give
  you durable state per key, with timeouts and compensation
* [Agents](/tutorials/leader-election) give you cluster singletons and sharded background work placed by the leader

What Wolverine doesn't have is the in-memory half. A Wolverine handler loads its state from the database for each
message, and nothing keeps that state "warm" between messages or evicts it when the key goes idle. For most business
systems that's a feature, because your state is always durable and always queryable. For high frequency, low
latency work like multiplayer games or presence tracking, it's a real limitation.

## Use Case by Use Case

| Use case | Typical actor approach | Wolverine approach |
|---|---|---|
| Carts, accounts, inventory | A grain or persistent actor per entity | [Aggregate handler workflow](#per-entity-state-carts-accounts-and-inventory) |
| Orders, subscriptions, approvals | An actor plus a reminder, or a durable workflow | [Sagas](#long-lived-workflows-and-process-managers) |
| "Wake this entity up at time T" | Orleans reminders, Akka.Reminders, Dapr reminders | [Scheduled messages and saga timeouts](#reminders-and-timers-per-entity) |
| Devices, calls, chat and AI sessions | One actor per key, routed by cluster sharding | [Partitioning by key, global partitioning across nodes](#one-thing-per-key-devices-sessions-and-conversations) |
| Cluster singletons, sharded workers | Cluster singleton, grain services | [Agents](#singletons-and-sharded-background-work) |
| Imports, backfills, anything too long for one message | An actor that streams the work and answers status messages | [Actors](#long-running-work) (coming in 7.1) |
| Throttling calls to an external API | A token bucket actor | [Rate limiting](#rate-limiting) |
| Presence, multiplayer games | An actor per player, game or lobby | [Not a good fit for Wolverine](#whats-not-here) |

## Per-Entity State: Carts, Accounts and Inventory

The shopping cart and the bank account are the "hello world" samples for every actor framework (see Orleans'
[ShoppingCart](https://github.com/dotnet/orleans/tree/main/samples/ShoppingCart) and
[BankAccount](https://github.com/dotnet/orleans/tree/main/samples/BankAccount) samples, or Petabridge's
[sharding-sqlserver](https://github.com/petabridge/akkadotnet-code-samples/tree/master/src/clustering/sharding-sqlserver)
sample for Akka.NET). The actor gives you a single writer per cart, so you never have to think about two requests
changing the same cart at the same time.

In Wolverine, you'd use the [aggregate handler workflow](/guide/durability/marten/event-sourcing) with Marten,
Polecat or Fisher instead. You get the same "one consistent change at a time" guarantee through optimistic
concurrency, your events and outgoing messages are committed together through the transactional outbox, and the state
of every cart is sitting in the database where you can query it. There's no actor runtime to host, and no in-memory
state to lose.

::: tip
If the same aggregate is loaded more than once while handling one message, turn on
`opts.Events.UseIdentityMapForAggregates` so Marten doesn't reload it each time.
:::

If you're getting a lot of concurrency exceptions because many messages hit the same cart at once, that's the time to
reach for [partitioned sequential messaging](/guide/messaging/partitioning) with
`UseInferredMessageGrouping()`, which processes the messages for one aggregate one at a time, just like an actor
would.

## Long-Lived Workflows and Process Managers

A workflow that waits days or months for messages and timers (an order, a subscription, an approval) is usually
hosted by an actor plus a reminder in Orleans or Akka.NET, or by a durable workflow engine like Temporal, Dapr
Workflow or the new Orleans Durable Tasks.

In Wolverine this is what [sagas](/guide/durability/sagas) are for. As of 7.0, sagas also have
[compensation and an undo stack](/guide/durability/sagas#compensating-failed-steps),
[replacing earlier timeouts](/guide/durability/sagas#replacing-earlier-timeouts),
[finding idle sagas](/guide/durability/sagas#finding-idle-sagas),
[message history](/guide/durability/sagas#recording-a-sagas-message-history) and
[event-sourced sagas](/guide/durability/event-sourced-sagas).

We rebuilt eight sample applications from Temporal, Restate, Dapr and Durable Functions as ordinary Wolverine sagas
in [CritterStackSamples](https://github.com/JasperFx/CritterStackSamples/tree/main/SagasVsDurableWorkflows), and
honestly, nothing those workflows did was out of a saga's reach.

::: warning
If a saga sends out a lot of work at once and the replies all come back at the same time (fan-out / fan-in), the
replies will fight over the saga's stored state. Use [global partitioning](/guide/messaging/partitioning#global-partitioning)
with `UseInferredMessageGrouping()` so the replies for one saga are processed one at a time. See
[Saga Concurrency](/guide/durability/sagas#saga-concurrency).
:::

<!-- JEREMY: link the #5666 saga tutorial / patterns pages here once they exist. -->

## Reminders and Timers per Entity

Every actor framework has some way to say "wake this entity up at time T," and that's probably the actor feature
people miss the most when they leave. Orleans has
[reminders](https://learn.microsoft.com/en-us/dotnet/orleans/grains/timers-and-reminders), Akka.NET has
[Akka.Reminders](https://petabridge.com/blog/akka-reminders-v1/), and Dapr has actor reminders.

In Wolverine, you've got a couple different options:

* Inside a saga, a [`TimeoutMessage`](/guide/durability/sagas#timeout-messages) is a reminder that belongs to that
  saga, and [`[ReplacesEarlierTimeouts]`](/guide/durability/sagas#replacing-earlier-timeouts) makes a new one replace
  the old one
* Outside of a saga, [schedule a message](/guide/messaging/message-bus#scheduling-message-delivery-or-execution) with
  the entity's identity as its `GroupId`, and then
  [find, reschedule or cancel](/guide/messaging/message-bus#finding-rescheduling-and-cancelling-scheduled-messages-by-groupid)
  that entity's scheduled messages later
* For things that happen on a fixed cadence, use [recurring messages](/guide/messaging/recurring)

Here's a sketch of a per-device reminder outside of a saga:

```cs
// JEREMY: illustrative, becomes a tested sample before shipping
public static async Task Handle(DeviceWentQuiet quiet, IMessageBus bus, IMessageStore store, CancellationToken token)
{
    var groupId = $"device/{quiet.DeviceId}";

    // Drop any earlier "check on this device" reminder...
    await store.ScheduledMessages.CancelAsync(new ScheduledMessageQuery { GroupId = groupId }, token);

    // ...and schedule a new one
    await bus.ScheduleAsync(new CheckDevice(quiet.DeviceId), 15.Minutes(), new DeliveryOptions { GroupId = groupId });
}
```

::: info
Cancelling by `GroupId` runs on its own database connection, so it isn't part of the handler's transaction. If you
need "replace the earlier reminder" to be atomic, use a saga timeout with `[ReplacesEarlierTimeouts]` for now.
:::

<!-- JEREMY: decision 4 (keyed upsert + runtime per-entity recurring) may change this section. -->

## One Thing per Key: Devices, Sessions and Conversations

This is the classic actor use case: one live object per device, per phone call, per chat session or per AI agent
conversation. Tesla's Virtual Power Plant models its batteries and meters as Akka actors, and
[Luware](https://petabridge.com/blog/luware-akkadotnet-case-study/) runs one Akka.NET actor per Microsoft Teams call.
Orleans has its [GPSTracker](https://github.com/dotnet/orleans/tree/main/samples/GPSTracker) sample.

What the actor framework is really doing for you here is making sure every message for one key goes to the same
place, one at a time, and that some other node takes over if that place goes away. Wolverine does exactly that with
[global partitioning](/guide/messaging/partitioning#global-partitioning):

```cs
// JEREMY: illustrative, becomes a tested sample before shipping
opts.MessagePartitioning
    // Every message for one device gets the same group id
    .ByMessage<IDeviceMessage>(x => x.DeviceId.ToString())
    .GlobalPartitioned(topology =>
    {
        // 8 slots, each owned by exactly one node at a time, with failover
        topology.UseShardedRabbitQueues("devices", 8);
        topology.MessagesImplementing<IDeviceMessage>();
    });
```

The handler itself is just a normal Wolverine handler, usually against a saga, an event-sourced aggregate or a
document for that device or session. The AI agent loop sample in
[CritterStackSamples](https://github.com/JasperFx/CritterStackSamples/tree/main/SagasVsDurableWorkflows) is built
exactly this way.

::: warning
The difference from an actor is that Wolverine loads that state from the database for every message. That's
perfectly fine at the volumes most business systems see, and it means you never lose state when a node dies. If you
need thousands of messages a second for a single key, with the state held in memory between messages, an actor
framework is the better fit today.
:::

<!-- JEREMY: decision 2 (a warm per-key cache on partitioned handlers) would change this warning. -->

## Singletons and Sharded Background Work

"Exactly one of these runs in the cluster" is Akka's cluster singleton or an Orleans grain service. In Wolverine
that's an [agent](/tutorials/leader-election). Use [`SingularAgent`](/tutorials/leader-election#singular-agent) for
the simple case, or [write your own agent family](/tutorials/leader-election#writing-your-own-agent-family) when you
want several agents spread across the cluster. Wolverine's leader assigns agents to nodes, moves them when a node
goes away, and lets you pause or pin them. Wolverine already uses the same mechanism for Marten and Polecat
projections and subscriptions, and for [exclusive node processing](/guide/messaging/exclusive-node-processing).

## Long-Running Work

Work that's too long for one message, like a big file import, a backfill or a data migration, is usually hosted in an
actor so it can stream through the work and still answer "how far along are you?" and "please stop." See Petabridge's
[long-running-tasks](https://github.com/petabridge/akkadotnet-code-samples/tree/master/src/async/long-running-tasks)
sample.

<!-- JEREMY: actors are 7.1 (decided 12/7). Keep this "coming soon" pointer, or drop it until 7.1 ships? -->
::: info
Wolverine 7.1 is planned to add actors: a stateful flavor of saga that is kept in memory on exactly one node, moves to
another node if that one goes away, and processes its own messages one at a time without holding up any other actor.
Long-running work like file imports will be built as actors that report their progress and can be paused or stopped.
:::

## Rate Limiting

A token bucket per partner or per API key is another common actor sample (Restate has a good one). Wolverine has
[distributed rate limiting](/guide/handlers/rate-limiting) built in for a message type or a whole listening endpoint,
which covers the most common case of "don't call that external API more than 900 times a minute across all of our
nodes." Wolverine doesn't have a rate limit per key out of the box.

## What's Not Here

We'd rather be upfront about where Wolverine isn't the right tool:

* **Presence.** "Who's online right now" is high churn, short lived state kept alive by heartbeats. LinkedIn's presence
  platform and Discord's sessions are built on Akka and Elixir processes for a reason. Writing that through a durable
  message bus and a database is a waste.
* **Multiplayer games and lobbies.** Games want millisecond request/reply against a small, hot object in memory, which
  is where Orleans has been proven at scale, all the way back to Halo.
* **Request/reply to an entity held in memory.** Wolverine can do request/reply, but it goes through a handler and
  the database, not to an object already sitting in memory.

If those are your main use cases, use Orleans or Akka.NET for that part of the system. Wolverine and Marten work well
next to an actor framework for everything around it: the durable workflows, the event store, and the messaging to and
from other services.

## A Note on Orleans "Durable Jobs"

Orleans' new `Orleans.Durable` work (prerelease at the time of writing) includes a feature called "Durable Jobs." Those
are one-time, scheduled callbacks to a grain, which in Wolverine terms is a
[scheduled message](/guide/messaging/message-bus#scheduling-message-delivery-or-execution), not a long-running import
or backfill.
