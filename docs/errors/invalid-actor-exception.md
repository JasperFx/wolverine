# InvalidActorException <Badge type="tip" text="7.0" />

`Wolverine.Actors.InvalidActorException` in the `WolverineFx` package. The actor runtime that throws most of them is in
the `WolverineFx.Actors` package.

Wolverine can't run an actor type, or a message for an actor, the way it's configured. Almost every one of these is
thrown at startup, while Wolverine checks your actor types and their topology, so the application fails to start
instead of running actors it can't place or protect. The message names the actor type or message type and says what's
wrong. A few are thrown when you send a message to an actor or start one through `IActorRegistry`.

The usual causes, at startup:

- **Actors aren't turned on.** Handler discovery found a type that derives from `Actor` or `EventSourcedActor`, but
  nothing called `opts.UseActors(...)`. Wolverine won't turn actors on for you.
- **The durability mode runs no slot owners.** Actors are placed on global partitioned slots, each owned by one node,
  so `MediatorOnly`, `Serverless` and `ServerlessWithOutbox` can't run them.
- **The topology can't hold actors.** `UseActors()` was given no global partitioned topology, or one that isn't
  durable, has no sharded endpoints, or uses `ProcessInParallelWithNativeAcks()`, which removes the local queues the
  actors' mailboxes run on.
- **The saga storage can't fence a stale copy.** A document actor on Marten, Polecat or Fisher must implement
  `JasperFx.IRevisioned`, an EF Core actor needs a mapped concurrency token, and event-sourced actors can't be kept in
  EF Core at all.
- **A message type is handled by an actor and by something else.** A message for an actor runs only in that actor's
  mailbox, so it can't have a second handler.
- **The actor type itself is invalid**: two actor types share an alias, an alias uses characters other than letters,
  digits, `-` and `.`, Wolverine can't find the actor's identity member, the type declares `IdNotProvided()`, or an
  `[ActorReminder]` names a message the actor doesn't handle, has no interval or cron schedule, or has no public
  parameterless constructor, or a `[Schedules(..., Reminder = "...")]` on a method names more than one message type, or
  one the actor doesn't handle.
- **An `OnActivated` or `OnPassivating` method Wolverine can't use** <Badge type="tip" text="7.5" />: it returns
  something other than `void`, `Task` or `ValueTask`, it takes an `IMessageBus`, an `IMessageContext` or an
  `Envelope` (neither method can send messages), it's static or generic, or the actor type has more than one of them.
  See [`OnActivated` and `OnPassivating`](/guide/durability/actors#onactivated-and-onpassivating).
- **A declared actor's message is invalid.** A message passed to `actors.Declare()` doesn't carry the actor's id, or
  isn't handled by exactly one actor type.

And at run time:

- **A message for an actor was sent with its own `GroupId`.** An actor's slot depends only on its identity, so
  Wolverine sets the group id itself and refuses one that disagrees.
- **The actor's identity is too long**, or a message passed to `IActorRegistry.StartAsync()` doesn't carry the
  actor's id, or is handled by more than one actor type.

## What to do

Read the message: it names the type and the rule it broke. Most fixes are a line of configuration. Turn actors on and
give them a durable global partitioned topology on sharded queues:

```cs
opts.UseActors(actors =>
{
    actors.GlobalPartitioned(t => t.UseShardedPostgresqlQueues("actors", 8));
});
```

Run the host in `Solo` or `Balanced` durability mode. Add `IRevisioned` to a document actor, or map a concurrency token
on an EF Core actor. Give a message that an actor handles no other handler, using a separate message type for any
other work. Don't set a `GroupId` on messages for actors.

## Related

- [Actors](/guide/durability/actors)
- [Turning Actors On](/guide/durability/actors#turning-actors-on)
- [Identity and Placement](/guide/durability/actors#identity-and-placement)
- [Actors in EF Core](/guide/durability/actors#actors-in-ef-core)
- [Global Partitioning](/guide/messaging/partitioning)

<AiSkillCallout covers="Wolverine.Actors.InvalidActorException" />
