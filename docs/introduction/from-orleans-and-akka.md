# Wolverine for Orleans and Akka.NET Users <Badge type="tip" text="7.0" />

We get asked fairly often whether Wolverine "does actors," usually by folks who are comparing Wolverine against
[Microsoft Orleans](https://learn.microsoft.com/en-us/dotnet/orleans/overview) or [Akka.NET](https://getakka.net/)
for a new system, or who have an existing actor system and are wondering what it would look like with the Critter
Stack. The answer is now "yes, and you'll recognize most of it," with a twist: a Wolverine [actor](/guide/durability/actors)
is a saga that Wolverine keeps in memory on exactly one node, so it's durable first and in memory second.

This page goes through the common use cases for actor frameworks one at a time and shows you what we'd use in
Wolverine instead. Actors are one of the answers, but for a lot of these use cases Wolverine already had a first class
answer before actors came along. It also tells you plainly where we think an actor framework is still the better tool.

::: info
If you've read the [durability docs](/guide/durability/), you may have noticed us describing Wolverine's agent
assignment as its "virtual actor capability." That's the part of Wolverine that places one thing on exactly one node
in your cluster and moves it somewhere else when that node dies. Wolverine uses it for Marten and Polecat projections,
exclusive listeners, global partitioning, your own agents, and the slots that actors live in.
:::

## The Short Version

People use actor frameworks for a small handful of things, but the big one is **lots of small, independent units of
state addressed by a key**: a device, a phone call, a chat session, a shopping cart, a player. Each unit processes one
message at a time, and the framework makes sure only one node in the cluster owns that key at any time.

Wolverine has both halves of that story now:

* [Partitioned sequential messaging](/guide/messaging/partitioning) makes sure messages for the same key are
  processed one at a time
* [Global partitioning](/guide/messaging/partitioning#global-partitioning) gives each key exactly one owning node in
  the cluster, with failover
* [Sagas](/guide/durability/sagas) and the [aggregate handler workflow](/guide/durability/marten/event-sourcing) give
  you durable state per key, with timeouts and compensation
* [Actors](/guide/durability/actors) keep that state in memory on its one owning node between messages, give every
  key its own mailbox, and add durable reminders and a registry. They ship in the `WolverineFx.Actors` package
* [Agents](/tutorials/leader-election) give you cluster singletons and sharded background work placed by the leader

The difference from Orleans and Akka.NET is that a Wolverine actor still saves its state on every message, through
the same saga storage and transactional outbox as everything else. You never lose an actor's state when a node dies,
and the state is always sitting in your database where you can query it. What you give up is raw speed for chatty,
low latency work, which is where Orleans and Akka.NET are still the better tools.

## Use Case by Use Case

| Use case | Typical actor approach | Wolverine approach |
|---|---|---|
| Carts, accounts, inventory | A grain or persistent actor per entity | [Aggregate handler workflow](#per-entity-state-carts-accounts-and-inventory) |
| Orders, subscriptions, approvals | An actor plus a reminder, or a durable workflow | [Sagas](#long-lived-workflows-and-process-managers) |
| "Wake this entity up at time T" | Orleans reminders, Akka.Reminders, Dapr reminders | [Actor reminders, scheduled messages and saga timeouts](#reminders-and-timers-per-entity) |
| Devices, calls, chat and AI sessions | One actor per key, routed by cluster sharding | [Actors](#one-thing-per-key-devices-sessions-and-conversations) |
| Cluster singletons, sharded workers | Cluster singleton, grain services | [Agents](#singletons-and-sharded-background-work) |
| Imports, backfills, anything too long for one message | An actor that streams the work and answers status messages | [Actors](#long-running-work) |
| Throttling calls to an external API | A token bucket actor | [Rate limiting](#rate-limiting) |
| Presence, multiplayer games | An actor per player, game or lobby | [Not a good fit for Wolverine](#what-s-not-here) |

## Per-Entity State: Carts, Accounts and Inventory

The shopping cart and the bank account are the "hello world" samples for every actor framework (see Orleans'
[ShoppingCart](https://github.com/dotnet/orleans/tree/main/samples/ShoppingCart) and
[BankAccount](https://github.com/dotnet/orleans/tree/main/samples/BankAccount) samples, or Petabridge's
[sharding-sqlserver](https://github.com/petabridge/akkadotnet-code-samples/tree/master/src/clustering/sharding-sqlserver)
sample for Akka.NET). The actor gives you a single writer per cart, so you never have to think about two requests
changing the same cart at the same time.

In Wolverine, you'd still usually reach for the [aggregate handler workflow](/guide/durability/marten/event-sourcing)
with Marten, Polecat or Fisher. You get the same "one consistent change at a time" guarantee through optimistic
concurrency, your events and outgoing messages are committed together through the transactional outbox, and the state
of every cart is sitting in the database where you can query it. There's nothing to keep in memory, and nothing to
place on a node.

::: tip
If the same aggregate is loaded more than once while handling one message, turn on
`opts.Events.UseIdentityMapForAggregates` so Marten doesn't reload it each time.
:::

If you're getting a lot of concurrency exceptions because many messages hit the same cart at once, that's the time to
reach for [partitioned sequential messaging](/guide/messaging/partitioning) with `UseInferredMessageGrouping()`, which
processes the messages for one aggregate one at a time, just like an actor would. If the same cart is busy all day
long, an [event-sourced actor](/guide/durability/actors#event-sourced-actors) gives that cart its own mailbox on its
own node.

## Long-Lived Workflows and Process Managers

A workflow that waits days or months for messages and timers (an order, a subscription, an approval) is usually hosted
by an actor plus a reminder in Orleans or Akka.NET, or by a durable workflow engine like Temporal, Dapr Workflow or the
new Orleans Durable Tasks.

In Wolverine this is what [sagas](/guide/durability/sagas) are for. As of 7.0, sagas also have
[compensation and an undo stack](/guide/durability/sagas#compensating-failed-steps),
[replacing earlier timeouts](/guide/durability/sagas#replacing-earlier-timeouts),
[finding idle sagas](/guide/durability/sagas#finding-idle-sagas),
[message history](/guide/durability/sagas#recording-a-saga-s-message-history) and
[event-sourced sagas](/guide/durability/event-sourced-sagas).

We rebuilt eight sample applications from Temporal, Restate, Dapr and Durable Functions as ordinary Wolverine sagas in
[CritterStackSamples](https://github.com/JasperFx/CritterStackSamples/tree/main/SagasVsDurableWorkflows), and
honestly, nothing those workflows did was out of a saga's reach.

::: warning
If a saga sends out a lot of work at once and the replies all come back at the same time (fan-out / fan-in), the
replies will fight over the saga's stored state. Either use [global partitioning](/guide/messaging/partitioning#global-partitioning)
with `UseInferredMessageGrouping()` so the replies for one saga are processed one at a time (see
[Saga Concurrency](/guide/durability/sagas#saga-concurrency)), or make the saga an [actor](/guide/durability/actors),
which processes its own messages one at a time with no partitioning setup at all.
:::

## Reminders and Timers per Entity

Every actor framework has some way to say "wake this entity up at time T," and that's probably the actor feature
people miss the most when they leave. Orleans has
[reminders](https://learn.microsoft.com/en-us/dotnet/orleans/grains/timers-and-reminders), Akka.NET has
[Akka.Reminders](https://petabridge.com/blog/akka-reminders-v1/), and Dapr has actor reminders.

In Wolverine, you've got a few different options:

* An [actor's reminders](/guide/durability/actors#reminders) are the closest match. They're durable, they're keyed by
  name so scheduling one again replaces it, they can be declared on the actor type to recur for every actor, and they
  always fire on the node that owns the actor
* Inside a saga, a [`TimeoutMessage`](/guide/durability/sagas#timeout-messages) is a reminder that belongs to that
  saga, and [`[ReplacesEarlierTimeouts]`](/guide/durability/sagas#replacing-earlier-timeouts) makes a new one replace
  the old one
* Outside of a saga or an actor, [schedule a message](/guide/messaging/message-bus#scheduling-message-delivery-or-execution)
  with the entity's identity as its `GroupId`, and then
  [find, reschedule or cancel](/guide/messaging/message-bus#finding-rescheduling-and-cancelling-scheduled-messages-by-groupid)
  that entity's scheduled messages later
* For things that happen on a fixed cadence for the whole system, use [recurring messages](/guide/messaging/recurring)

Here's a per-device reminder outside of an actor:

<!-- snippet: sample_keyed_reminder_outside_an_actor -->
<a id='snippet-sample_keyed_reminder_outside_an_actor'></a>
```cs
public static async Task Handle(DeviceWentQuietOutside quiet, IMessageBus bus, IMessageStore store,
    CancellationToken token)
{
    var groupId = $"device/{quiet.DeviceId}";

    // Drop any earlier "check on this device" reminder...
    await store.ScheduledMessages.CancelAsync(new ScheduledMessageQuery { GroupId = groupId }, token);

    // ...and schedule a new one
    await bus.ScheduleAsync(new CheckDevice(quiet.DeviceId), 15.Minutes(), new DeliveryOptions { GroupId = groupId });
}
```
<sup><a href='https://github.com/JasperFx/wolverine/blob/main/src/Samples/DocumentationSamples/ActorSamples.cs#L238-L252' title='Snippet source file'>snippet source</a> | <a href='#snippet-sample_keyed_reminder_outside_an_actor' title='Start of snippet'>anchor</a></sup>
<!-- endSnippet -->

::: info
Cancelling by `GroupId` runs on its own database connection, so it isn't part of the handler's transaction. If you
need "replace the earlier reminder" to be atomic, use an actor reminder or a saga timeout with
`[ReplacesEarlierTimeouts]`.
:::

## One Thing per Key: Devices, Sessions and Conversations

This is the classic actor use case: one live object per device, per phone call, per chat session or per AI agent
conversation. Tesla's Virtual Power Plant models its batteries and meters as Akka actors, and
[Luware](https://petabridge.com/blog/luware-akkadotnet-case-study/) runs one Akka.NET actor per Microsoft Teams call.
Orleans has its [GPSTracker](https://github.com/dotnet/orleans/tree/main/samples/GPSTracker) sample.

In Wolverine, that's an [actor](/guide/durability/actors). Here's a device that keeps its latest reading in memory,
marks itself offline if it goes quiet for 15 minutes, and runs a health check every minute:

<!-- snippet: sample_device_actor -->
<a id='snippet-sample_device_actor'></a>
```cs
[Actor("device")]
[ActorReminder("health-check", typeof(CheckDeviceHealth), IntervalSeconds = 60)]
public class DeviceActor : Actor
{
    public Guid Id { get; set; }
    public double LastReading { get; set; }
    public DateTimeOffset LastSeen { get; set; }
    public bool Offline { get; set; }

    public static DeviceActor Start(RegisterDevice command) => new() { Id = command.DeviceId };

    // Declares the reminder this method schedules, so saga-flow and describe-event-model can see it
    [Schedules(typeof(DeviceWentQuiet), Reminder = "went-quiet")]
    public void Handle(DeviceReading reading)
    {
        LastReading = reading.Value;
        LastSeen = DateTimeOffset.UtcNow;
        Offline = false;

        // One reminder per device under one name: scheduling it again replaces it
        ScheduleReminder("went-quiet", new DeviceWentQuiet(), DateTimeOffset.UtcNow.AddMinutes(15));
    }

    public void Handle(DeviceWentQuiet quiet) => Offline = true;

    public void Handle(CheckDeviceHealth check)
    {
        // Runs every minute on the node that owns this device
    }

    public void Handle(DecommissionDevice command) => MarkCompleted();
}

public record RegisterDevice(Guid DeviceId);

public record DeviceReading(Guid DeviceId, double Value);

public record DecommissionDevice(Guid DeviceId);

// A reminder's message is always for the actor whose reminder it is, so it needs no id of its own
public class DeviceWentQuiet;

public class CheckDeviceHealth;
```
<sup><a href='https://github.com/JasperFx/wolverine/blob/main/src/Samples/DocumentationSamples/ActorSamples.cs#L259-L305' title='Snippet source file'>snippet source</a> | <a href='#snippet-sample_device_actor' title='Start of snippet'>anchor</a></sup>
<!-- endSnippet -->

Every message for one device goes to the one node that owns it and waits in that device's own mailbox, so a slow
device never holds up the others. The device stays in memory between messages, its state is saved on every message,
and if its node goes away, another node takes over its slot and picks it back up from the database. The AI agent loop
sample in [CritterStackSamples](https://github.com/JasperFx/CritterStackSamples/tree/main/SagasVsDurableWorkflows) works
the same way as a plain saga on global partitioning, which is still a perfectly good choice when you don't need the
state held in memory.

If your grain builds something in `OnActivateAsync()`, or your Akka.NET actor in `PreStart()`, that isn't its state --
a cache, a parsed model, a connection -- a Wolverine actor does that in
[`OnActivated`](/guide/durability/actors#onactivated-and-onpassivating) <Badge type="tip" text="7.5" />. It runs each
time the actor comes into memory, before the next message it handles, and its parameters are services, like a
handler's. `OnPassivating` is where `OnDeactivateAsync()` or `PostStop()` code goes. Two things are different from
what you're used to. `OnActivated` can't send messages or change what's saved, because Wolverine repeats a load after
any failed message. And `OnPassivating` is best effort, as it really is everywhere: nothing runs when a process dies.

::: warning
Even an actor saves its state on every message. That's perfectly fine at the volumes most business systems see, and
it means you never lose state when a node dies. If you need many thousands of messages a second for a single key, or
request/reply to an object already sitting in memory, an actor framework is the better fit.
:::

## Singletons and Sharded Background Work

"Exactly one of these runs in the cluster" is Akka's cluster singleton or an Orleans grain service. In Wolverine that's
an [agent](/tutorials/leader-election). Use [`SingularAgent`](/tutorials/leader-election#singular-agent) for the simple
case, or [write your own agent family](/tutorials/leader-election#writing-your-own-agent-family) when you want several
agents spread across the cluster. Wolverine's leader assigns agents to nodes, moves them when a node goes away, and lets
you pause or pin them. Wolverine already uses the same mechanism for Marten and Polecat projections and subscriptions,
for [exclusive node processing](/guide/messaging/exclusive-node-processing), and for the slots that actors live in
(see [Pinning and Pausing a Slot](/guide/durability/actors#pinning-and-pausing-a-slot)).

## Long-Running Work

Work that's too long for one message, like a big file import, a backfill or a data migration, is usually hosted in an
actor so it can stream through the work and still answer "how far along are you?" and "please stop." See Petabridge's
[long-running-tasks](https://github.com/petabridge/akkadotnet-code-samples/tree/master/src/async/long-running-tasks)
sample.

That's exactly what Wolverine does too. An [actor can do long-running work](/guide/durability/actors#long-running-work)
either one chunk per message, with the cursor saved alongside each chunk and pause or status requests waiting in its
mailbox between steps, or in one long-running step that reports its progress while it runs and can be cancelled from
outside the mailbox. Make each run its own actor, and give heavy work slots of its own so a few big imports don't land on
the same node.

## Rate Limiting

A token bucket per partner or per API key is another common actor sample (Restate has a good one). Wolverine has
[distributed rate limiting](/guide/handlers/rate-limiting) built in for a message type or a whole listening endpoint,
which covers the most common case of "don't call that external API more than 900 times a minute across all of our
nodes." Wolverine doesn't have a rate limit per key out of the box, but an actor per key holding a token bucket is a
perfectly reasonable way to build one.

## What's Not Here

We'd rather be upfront about where Wolverine isn't the right tool:

* **Presence.** "Who's online right now" is high churn, short lived state kept alive by heartbeats. LinkedIn's presence
  platform and Discord's sessions are built on Akka and Elixir processes for a reason. Writing that through a durable
  message bus and a database on every heartbeat is a waste, actors or not.
* **Multiplayer games and lobbies.** Games want millisecond request/reply against a small, hot object in memory, which
  is where Orleans has been proven at scale, all the way back to Halo.
* **Request/reply to an entity held in memory.** Wolverine can do request/reply, but it goes through a handler and the
  database, not straight to an object already sitting in memory, and `InvokeAsync()` on an actor's message runs
  outside that actor's mailbox. <!-- Jeremy to review --> Since 7.5 you can
  [ask an actor through its mailbox](/guide/durability/actors#asking-an-actor-through-its-mailbox) and wait for the
  answer, and actors can talk to each other with
  [request, then continue](/guide/durability/actors#request-then-continue) without waiting at all. Both still go through
  the database. Reading an actor's saved state without a
  message, `IActorRegistry.StateAsync()`, is [already there](/guide/durability/actors#reading-an-actor-s-state).

<!-- Jeremy to review -->
For the first two, the open questions are tracked, and none of them is promised yet: committing many messages for one
hot actor in a single transaction ([#6956](https://github.com/JasperFx/wolverine/issues/6956)) and saving an actor's
state behind its messages instead of with each one ([#6959](https://github.com/JasperFx/wolverine/issues/6959)).

<!-- Jeremy to review -->
And two things you'll go looking for next that Wolverine actors don't have, with what to use instead:

* **Streams.** There's no counterpart to Orleans Streams or Akka Streams, which several of the well-known samples are
  built on (Orleans' Chirper and GPSTracker, Petabridge's crawler). In Wolverine, an actor that has something to tell
  the world publishes a message, and whoever cares subscribes to it through ordinary [message routing](/guide/messaging/subscriptions).
  If the actor's state is an [event stream](/guide/durability/actors#event-sourced-actors), a Marten
  [event subscription](/guide/durability/marten/subscriptions) reads everything it appended, in order, and pushing
  updates out to browsers is [SignalR through `WolverineFx.SignalR`](/guide/messaging/transports/signalr). <!-- Jeremy to review -->
  [Following an actor from a browser](/guide/durability/actor-recipes#following-an-actor-from-a-browser) shows an actor
  pushing its changes, and the progress of a long-running step, to the clients that follow it, and
  [callback tokens](/guide/durability/actor-recipes#callback-tokens) are how something outside Wolverine answers an
  actor later <Badge type="tip" text="7.5" />. Both are recipes built from existing pieces. <!-- Jeremy to review -->
* **Supervision.** There are no supervision trees, restart strategies or parent actors to escalate to. An actor that
  throws is handled by Wolverine's [error handling policies](/guide/handlers/error-handling) for that message: retry,
  retry with a cool-down, requeue, schedule a retry, or move it to the dead letter queue, and the actor's copy in memory
  is thrown away and loaded again from storage before the retry. That's a different way to design for failure. Rather
  than a parent deciding what to do with a crashed child, each message type says what to do when it fails, and an actor
  that needs to react to another message failing handles `Fault<T>` like any saga. <!-- Jeremy to review --> For an
  actor that fails over and over, a [failure budget](/guide/durability/actors#parking-a-broken-actor) parks it, as a
  circuit breaker for one actor rather than a supervisor <Badge type="tip" text="7.5" />. Timers that live only in
  memory, next to the durable reminders, are discussed in [#6957](https://github.com/JasperFx/wolverine/issues/6957).

If those are your main use cases, use Orleans or Akka.NET for that part of the system. Wolverine and Marten work well
next to an actor framework for everything around it: the durable workflows, the event store, and the messaging to and
from other services.

## A Note on Orleans "Durable Jobs"

Orleans' new `Orleans.Durable` work (prerelease at the time of writing) includes a feature called "Durable Jobs." Those
are one-time, scheduled callbacks to a grain, which in Wolverine terms is an
[actor reminder](/guide/durability/actors#reminders) or a
[scheduled message](/guide/messaging/message-bus#scheduling-message-delivery-or-execution), not a long-running import or
backfill.
