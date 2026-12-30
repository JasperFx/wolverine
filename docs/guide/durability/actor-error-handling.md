# Actors and an Unreachable Database <Badge type="tip" text="7.5" />

<!-- Jeremy to review -->
Databases restart, fail over, and drop connections. An [actor](/guide/durability/actors) saves its state on every
message, so a message that runs while its database can't be reached fails. What happens to that message next is up to
your application's [error handling](/guide/handlers/error-handling).

::: warning
Wolverine doesn't retry these messages by itself, and there's no default for you to tune. If you want an actor's
messages to outlast a short outage, add one of the rules on this page.
:::

## Without a Rule

<!-- Jeremy to review -->
The message is tried once. The copy of the actor in memory is thrown away, and the message goes to the dead letter
queue. Writing the dead letter needs the database too, but one dropped connection is enough to fail a message, and the
next connection may well work. If the dead letter can't be written either, the message stays in the inbox and is tried
again about thirty seconds later.

That's worse for an actor that drives itself, one whose handler sends the message for its own next step. Once that
message is in the dead letter queue nothing sends it again, so the actor stops where it is until somebody notices.
The only retry Wolverine adds to an actor's messages is the one after a
[version conflict](/guide/durability/actors#how-the-state-is-kept), and an unreachable database isn't one.

<!-- spec: An unreachable database without a rule -->
**Rule: Without a rule, one failed attempt sends an actor's message to the dead letter queue**

*a message is dead lettered after one attempt*

- **Given** `RegisterPallet(PalletId: #thePallet)` has already been received
- **And** the database cannot be reached for the next `1` attempt(s) of `#thePallet`
- **When** `ScanPallet(PalletId: #thePallet, Location: "Austin")` is received
- **Then** `ScanPallet` is attempted `1` times
- **And** `ScanPallet` is dead-lettered for `NpgsqlException`
- **And** the pallet `#thePallet` has stored no scans

**Rule: An actor that drives itself stops when its next step is dead-lettered, and goes on once the step is replayed**

*a dead lettered step stops the route until it is replayed*

- **Given** the database cannot be reached for `1` attempt(s) of `#theRoute`, once it has visited `1` stop(s)
- **When** `StartRoute(RouteId: #theRoute, Stops: 3)` is received
- **Then** `VisitNextStop` is dead-lettered for `NpgsqlException`
- **And** the route `#theRoute` has visited `1` stop(s), and has no message left to go on with
- **When** the dead letters of `VisitNextStop` are replayed
- **Then** the route `#theRoute` goes on to visit `3` stop(s)
- **And** `0` `VisitNextStop` message(s) are in the dead letter queue

**Rule: A rule on one actor type covers that type's messages**

*an actor type with a rule of its own is retried*

- **Given** `RegisterCrate(CrateId: #theCrate)` has already been received
- **And** the database cannot be reached for the next `2` attempt(s) of `#theCrate`
- **When** `ScanCrate(CrateId: #theCrate, Location: "Austin")` is received
- **Then** `ScanCrate` is attempted `3` times
- **And** no `ScanCrate` is dead-lettered
- **And** the crate `#theCrate` goes on to store the scans `Austin`

<sup>Specification: <a href='https://github.com/JasperFx/wolverine/blob/main/src/Testing/ActorTests/Specs/an_unreachable_database.cs' title='Specification source'>an_unreachable_database.cs</a></sup>
<!-- endSpec -->

## Adding a Rule

<!-- Jeremy to review -->
Retry with a cooldown, and make the cooldowns add up to more than the outage you want to get through. This covers every
message in the application, the actors' messages included, for actors kept by Marten:

<!-- snippet: sample_actor_retry_for_every_message -->
<a id='snippet-sample_actor_retry_for_every_message'></a>
```cs
// A dropped, refused or timed out connection to PostgreSQL. The message is tried again after one second, then
// after two, and so on: a little over a minute in all before it goes to the error queue
opts.Policies.OnTransientPostgresFailure()
    .RetryWithCooldown(1.Seconds(), 2.Seconds(), 5.Seconds(), 10.Seconds(), 15.Seconds(), 30.Seconds());
```
<sup><a href='https://github.com/JasperFx/wolverine/blob/main/src/Testing/ActorTests/Specs/OutageActors.cs#L194-L201' title='Snippet source file'>snippet source</a> | <a href='#snippet-sample_actor_retry_for_every_message' title='Start of snippet'>anchor</a></sup>
<!-- endSnippet -->

<!-- Jeremy to review -->
To cover your actors and nothing else, use a handler policy:

<!-- snippet: sample_actor_retry_for_every_actor -->
<a id='snippet-sample_actor_retry_for_every_actor'></a>
```cs
// Every message of every actor in the application, and nothing else
public class RetryActorsOnTransientFailures : IHandlerPolicy
{
    public void Apply(IReadOnlyList<HandlerChain> chains, GenerationRules rules, IServiceContainer container)
    {
        foreach (var chain in chains.OfType<SagaChain>().Where(x => x.IsActor))
        {
            chain.OnTransientPostgresFailure()
                .RetryWithCooldown(1.Seconds(), 2.Seconds(), 5.Seconds(), 10.Seconds(), 15.Seconds(), 30.Seconds());
        }
    }
}
```
<sup><a href='https://github.com/JasperFx/wolverine/blob/main/src/Testing/ActorTests/Specs/OutageActors.cs#L142-L157' title='Snippet source file'>snippet source</a> | <a href='#snippet-sample_actor_retry_for_every_actor' title='Start of snippet'>anchor</a></sup>
<!-- endSnippet -->

<!-- snippet: sample_actor_retry_for_every_actor_registration -->
<a id='snippet-sample_actor_retry_for_every_actor_registration'></a>
```cs
opts.Policies.Add<RetryActorsOnTransientFailures>();
```
<sup><a href='https://github.com/JasperFx/wolverine/blob/main/src/Testing/ActorTests/Specs/OutageActors.cs#L215-L219' title='Snippet source file'>snippet source</a> | <a href='#snippet-sample_actor_retry_for_every_actor_registration' title='Start of snippet'>anchor</a></sup>
<!-- endSnippet -->

<!-- Jeremy to review -->
Or put the rule on one actor type, in its own `Configure` method:

<!-- snippet: sample_actor_retry_for_one_actor_type -->
<a id='snippet-sample_actor_retry_for_one_actor_type'></a>
```cs
[WolverineIgnore]
[Actor("crate")]
public class Crate : Actor
{
    // Called once for each message type this actor handles
    public static void Configure(HandlerChain chain)
    {
        chain.OnTransientPostgresFailure()
            .RetryWithCooldown(1.Seconds(), 2.Seconds(), 5.Seconds(), 10.Seconds(), 15.Seconds(), 30.Seconds());
    }

    public Guid Id { get; set; }
    public List<string> Scans { get; set; } = [];

    public static Crate Start(RegisterCrate command) => new() { Id = command.CrateId };

    public void Handle(ScanCrate scan, Envelope envelope)
    {
        UnreachableDatabase.Reach(Id, envelope);
        Scans.Add(scan.Location);
    }
}
```
<sup><a href='https://github.com/JasperFx/wolverine/blob/main/src/Testing/ActorTests/Specs/OutageActors.cs#L88-L113' title='Snippet source file'>snippet source</a> | <a href='#snippet-sample_actor_retry_for_one_actor_type' title='Start of snippet'>anchor</a></sup>
<!-- endSnippet -->

A rule on the actor type or from a handler policy is asked before the application's own rules.

A few things to know when you pick the cooldowns:

* Attempts are counted across all of a message's rules. A message that already failed once for a version conflict starts
  at the second cooldown here
* Every actor in the application fails at about the same time, so they all retry at the same time too. Add
  [jitter](/guide/handlers/error-handling#jitter), such as `.WithFullJitter()`, to spread them out
* The retry is at-least-once. If the connection broke while the transaction was committing, the first attempt may have
  gone through. See the warning in
  [Transient Database Failures](/guide/handlers/error-handling#transient-database-failures)
* A failed [ask](/guide/durability/actors#asking-an-actor-through-its-mailbox) isn't retried, whatever rule you add. The
  failure is the caller's to handle
* A failed [reminder](/guide/durability/actors#reminders) never goes to the dead letter queue. It's delivered again
  after `ReminderRetryDelay`

### Which Rule for Which Store

<!-- Jeremy to review -->
The same outage reaches your actor's error handling as a different exception from each store, so the rule depends on
where the actor's state is kept:

| Actor state in | What a refused, broken or silent connection looks like | Rule |
|----------------|--------------------------------------------------------|------|
| Marten | `NpgsqlException`, or `MartenCommandException` around it | `OnTransientPostgresFailure()` |
| PostgreSQL saga tables | `NpgsqlException` | `OnException(UnreachablePostgresql.Is)` |
| EF Core on PostgreSQL | `NpgsqlException`, or `InvalidOperationException` around it. With `EnableRetryOnFailure()`, `RetryLimitExceededException` around it | `OnException(UnreachablePostgresql.Is)` |
| SQL Server saga tables | `SqlException` | `OnException(UnreachableSqlServer.Is)` |
| EF Core on SQL Server | `SqlException`, or `DbUpdateException` around it | `OnException(UnreachableSqlServer.Is)` |

`UnreachablePostgresql` and `UnreachableSqlServer` aren't part of Wolverine. They're small classes to copy into your own
application.

#### PostgreSQL without Marten

<!-- Jeremy to review -->
`OnTransientPostgresFailure()` comes with `WolverineFx.Marten`, and it doesn't look inside the exceptions EF Core puts
around an `NpgsqlException`. Without Marten, use this:

<!-- snippet: sample_unreachable_postgresql_through_any_wrapper -->
<a id='snippet-sample_unreachable_postgresql_through_any_wrapper'></a>
```cs
public static class UnreachablePostgresql
{
    // EF Core wraps what Npgsql throws, up to three deep, so look through every inner exception
    public static bool Is(Exception? exception)
    {
        for (var e = exception; e != null; e = e.InnerException)
        {
            if (e is NpgsqlException { IsTransient: true }) return true;

            // What the next command sees when the connection broke in the middle of a transaction
            if (e is ObjectDisposedException { ObjectName: nameof(NpgsqlTransaction) }) return true;
        }

        return false;
    }
}
```
<sup><a href='https://github.com/JasperFx/wolverine/blob/main/src/Testing/ActorTests/failures_of_an_unreachable_database_7092.cs#L199-L218' title='Snippet source file'>snippet source</a> | <a href='#snippet-sample_unreachable_postgresql_through_any_wrapper' title='Start of snippet'>anchor</a></sup>
<!-- endSnippet -->

```csharp
opts.Policies.OnException(UnreachablePostgresql.Is, "Unreachable PostgreSQL")
    .RetryWithCooldown(1.Seconds(), 2.Seconds(), 5.Seconds(), 10.Seconds(), 15.Seconds(), 30.Seconds());
```

#### SQL Server

<!-- Jeremy to review -->
`OnTransientSqlServerFailure()` matches a timeout, but it can miss a connection that was refused or broken: `SqlClient`
may report those with error number 10061 or 0, and doesn't mark them as transient. This matches both:

<!-- snippet: sample_unreachable_sql_server -->
<a id='snippet-sample_unreachable_sql_server'></a>
```cs
public static class UnreachableSqlServer
{
    public static bool Is(Exception? exception)
    {
        // Timeouts, deadlocks, Azure SQL failing over and more, through every inner exception
        if (TransientSqlServerFailure.Is(exception)) return true;

        // A refused or broken connection, whatever error number the platform gives it. SqlClient reports an error that
        // ends the connection, or that kept it from being made, with a class of 20 or more
        for (var e = exception; e != null; e = e.InnerException)
        {
            if (e is SqlException { Class: >= 20 }) return true;
        }

        return false;
    }
}
```
<sup><a href='https://github.com/JasperFx/wolverine/blob/main/src/Testing/ActorTests/failures_of_an_unreachable_database_7092.cs#L220-L240' title='Snippet source file'>snippet source</a> | <a href='#snippet-sample_unreachable_sql_server' title='Start of snippet'>anchor</a></sup>
<!-- endSnippet -->

```csharp
opts.Policies.OnException(UnreachableSqlServer.Is, "Unreachable SQL Server")
    .RetryWithCooldown(1.Seconds(), 2.Seconds(), 5.Seconds(), 10.Seconds(), 15.Seconds(), 30.Seconds());
```

Leave some room in the cooldowns too. After a failed connection, `SqlClient`'s connection pool may refuse new ones for
a while without trying the server: five seconds at first, and up to a minute if the failures go on. A message can use up
short cooldowns while the server is already back.

#### EF Core's Own Retries

<!-- Jeremy to review -->
EF Core's `EnableRetryOnFailure()` only works with `TransactionMiddlewareMode.Lightweight`, and it isn't a replacement
for the rule. Once EF Core has used up its own retries the message fails like any other, so keep the rule as well.

#### Other Databases

<!-- Jeremy to review -->
MySQL, SQLite, Oracle, RavenDB and Cosmos DB each have a rule of their own, listed under
[Transient Database Failures](/guide/handlers/error-handling#transient-database-failures).

## While a Message Waits for Its Retry

<!-- Jeremy to review -->
With `RetryWithCooldown()` the message keeps the actor's turn for the whole wait:

* Later messages for the same actor wait behind it, and run in order once it's done. A [mailbox
  limit](/guide/durability/actors#mailbox-limits) applies to the messages waiting, so a long outage can fill a
  mailbox that has one
* Other actors carry on. The waiting message does keep its place under `MaxConcurrentActorsPerSlot`, and in the node's
  budget of [concurrent actor messages](/guide/durability/actors#concurrency-and-the-connection-pool), so enough waiting
  actors do hold up the rest
* The actor isn't passivated while it waits. Each attempt loads it from the database again
* If the actor's slot moves to another node, this node finishes the message first, retries included. The messages behind
  it go to the slot's next owner. This node waits for `opts.Durability.DrainTimeout` at most, 30 seconds by default.
  After that the next owner starts on the messages behind it while this one is still being retried here
* If the node shuts down, the wait ends right away and the message stays in the inbox for the slot's next owner

`ScheduleRetry()` is different. The message goes back to the inbox until its time comes and the actor's turn is given
away, so the messages behind it run first. Only use it for an actor that doesn't care about the order of its messages.

<!-- spec: An unreachable database with a rule -->
**Rule: With a rule, the message is tried again until the database answers, and is applied once**

*a message outlasts a short outage*

- **Given** `RegisterPallet(PalletId: #thePallet)` has already been received
- **And** the database cannot be reached for the next `2` attempt(s) of `#thePallet`
- **When** `ScanPallet(PalletId: #thePallet, Location: "Austin")` is received
- **Then** `ScanPallet` is attempted `3` times
- **And** no `ScanPallet` is dead-lettered
- **And** the pallet `#thePallet` goes on to store the scans `Austin`

**Rule: An actor that drives itself goes on after a short outage**

*a route outlasts a short outage*

- **Given** the database cannot be reached for `2` attempt(s) of `#theRoute`, once it has visited `1` stop(s)
- **When** `StartRoute(RouteId: #theRoute, Stops: 3)` is received
- **Then** no `VisitNextStop` is dead-lettered
- **And** the route `#theRoute` goes on to visit `3` stop(s)

**Rule: A message waiting for its retry keeps the actor's turn: later messages wait behind it, in order**

*later messages wait behind the retry*

- **Given** `RegisterPallet(PalletId: #thePallet)` has already been received
- **And** the database cannot be reached for the next `2` attempt(s) of `#thePallet`
- **And** `ScanPallet(PalletId: #thePallet, Location: "Austin")` has failed `2` time(s), and is waiting for its retry
- **When** `ScanPallet(PalletId: #thePallet, Location: "Dallas")` is sent, and nobody waits for it to be handled
- **Then** the pallet `#thePallet` goes on to store the scans `Austin, Dallas`
- **And** the attempts of `#thePallet` were numbered `1, 2, 3, 1`

**Rule: Other actors in the slot are handled while one waits for its retry**

*another actor in the slot does not wait*

- **Given** `RegisterPallet(PalletId: #thePallet)` has already been received
- **And** `RegisterPallet(PalletId: #theNeighbour)` has already been received
- **And** the database cannot be reached for the next `3` attempt(s) of `#thePallet`
- **And** `ScanPallet(PalletId: #thePallet, Location: "Austin")` has failed `3` time(s), and is waiting for its retry
- **When** `ScanPallet(PalletId: #theNeighbour, Location: "Dallas")` is sent, and is handled while the pallet `#thePallet` still waits for its retry
- **Then** the pallet `#thePallet` goes on to store the scans `Austin`

**Rule: The mailbox limit applies to the messages that wait behind the retry**

*a message over the mailbox limit is turned away*

- **Given** `RegisterPallet(PalletId: #thePallet)` has already been received
- **And** the database cannot be reached for the next `3` attempt(s) of `#thePallet`
- **And** `ScanPallet(PalletId: #thePallet, Location: "Austin")` has failed `3` time(s), and is waiting for its retry
- **And** `ScanPallet(PalletId: #thePallet, Location: "Dallas")` is waiting in its pallet's mailbox
- **And** `ScanPallet(PalletId: #thePallet, Location: "Tulsa")` is waiting in its pallet's mailbox
- **When** `ScanPallet(PalletId: #thePallet, Location: "Wichita")` is sent, and nobody waits for it to be handled
- **Then** `1` `ScanPallet` message(s) are in the dead letter queue
- **And** the pallet `#thePallet` goes on to store the scans `Austin, Dallas, Tulsa`

**Rule: An actor is not passivated while a message waits for its retry**

*an idle timeout does not drop the retry*

- **Given** `RegisterPallet(PalletId: #thePallet)` has already been received
- **And** the database cannot be reached for the next `2` attempt(s) of `#thePallet`
- **And** `ScanPallet(PalletId: #thePallet, Location: "Austin")` has failed `2` time(s), and is waiting for its retry
- **And** `ScanPallet(PalletId: #thePallet, Location: "Dallas")` is waiting in its pallet's mailbox
- **When** the `Pallet` `#thePallet` sits idle for `5` minutes, and its slot looks for idle actors
- **Then** the pallet `#thePallet` goes on to store the scans `Austin, Dallas`
- **And** the attempts of `#thePallet` were numbered `1, 2, 3, 1`

**Rule: A node that gives the slot up lets the waiting message finish first, and the messages behind it go to the slot's next owner**

*a handover waits for the retry*

- **Given** `RegisterPallet(PalletId: #thePallet)` has already been received
- **And** the database cannot be reached for the next `3` attempt(s) of `#thePallet`
- **And** `ScanPallet(PalletId: #thePallet, Location: "Austin")` has failed `3` time(s), and is waiting for its retry
- **And** `ScanPallet(PalletId: #thePallet, Location: "Dallas")` is waiting in its pallet's mailbox
- **When** this node gives up the slot of the pallet `#thePallet` during the wait
- **Then** the attempts of `#thePallet` were numbered `1, 2, 3, 4`
- **When** the slot of the `Pallet` `#thePallet` gets its next owner
- **Then** the pallet `#thePallet` goes on to store the scans `Austin, Dallas`
- **And** the attempts of `#thePallet` were numbered `1, 2, 3, 4, 1`

<sup>Specification: <a href='https://github.com/JasperFx/wolverine/blob/main/src/Testing/ActorTests/Specs/an_unreachable_database.cs' title='Specification source'>an_unreachable_database.cs</a></sup>
<!-- endSpec -->

::: details The rule on actors only, and a scheduled retry
<!-- spec: An unreachable database with a rule for actors only -->
**Rule: A policy can put the rule on every actor, and on nothing else**

*an actors message is retried*

- **Given** `RegisterPallet(PalletId: #thePallet)` has already been received
- **And** the database cannot be reached for the next `2` attempt(s) of `#thePallet`
- **When** `ScanPallet(PalletId: #thePallet, Location: "Austin")` is received
- **Then** `ScanPallet` is attempted `3` times
- **And** no `ScanPallet` is dead-lettered
- **And** the pallet `#thePallet` goes on to store the scans `Austin`

*a message of another handler is not*

- **Given** the database cannot be reached for the next `1` attempt(s) of `#thePallet`
- **When** `TellCustomer(PalletId: #thePallet)` is received
- **Then** `TellCustomer` is attempted `1` times
- **And** `TellCustomer` is dead-lettered for `NpgsqlException`

<sup>Specification: <a href='https://github.com/JasperFx/wolverine/blob/main/src/Testing/ActorTests/Specs/an_unreachable_database.cs' title='Specification source'>an_unreachable_database.cs</a></sup>
<!-- endSpec -->

<!-- spec: An unreachable database with a scheduled retry -->
**Rule: A scheduled retry gives the actor's turn away, so later messages overtake it**

*later messages overtake a scheduled retry*

- **Given** `RegisterPallet(PalletId: #thePallet)` has already been received
- **And** the database cannot be reached for the next `1` attempt(s) of `#thePallet`
- **And** `ScanPallet(PalletId: #thePallet, Location: "Austin")` has failed `1` time(s), and is waiting for its retry
- **When** `ScanPallet(PalletId: #thePallet, Location: "Dallas")` is sent, and nobody waits for it to be handled
- **Then** the pallet `#thePallet` goes on to store the scans `Dallas, Austin`

<sup>Specification: <a href='https://github.com/JasperFx/wolverine/blob/main/src/Testing/ActorTests/Specs/an_unreachable_database.cs' title='Specification source'>an_unreachable_database.cs</a></sup>
<!-- endSpec -->
:::

## Messages That Haven't Reached the Actor Yet

<!-- Jeremy to review -->
The rules above are for a message that already runs. A message that arrives through its slot's queue is written to the inbox
first, and during a longer outage that write fails too. No rule is needed for that. The slot's listener pauses, the messages
wait in the queue, and the listener starts again by itself once the database answers. See
[When the Inbox Is Unavailable](/guide/messaging/partitioning#when-the-inbox-is-unavailable) for what each transport does with
the messages the listener had already taken.

This is what it looks like for slots on RabbitMQ:

<!-- spec: An actor's slot during a database outage -->
**Rule: While the database is unavailable, the messages of a RabbitMQ slot wait in its queue, and are handled in order after the outage**

*messages wait at the broker and are handled in order after the outage*

- **Given** `RegisterDevice(DeviceId: #theDevice)` has already been received
- **And** the database is unavailable for writes to the inbox
- **When** `8` readings, of `1` upwards, are sent to the device `#theDevice` through its slot's queue
- **Then** the listener of the device `#theDevice`'s slot reports `Paused`
- **And** `8` message(s) wait in the queue of the device `#theDevice`'s slot
- **And** the device `#theDevice` has handled no readings
- **When** the database is available again
- **Then** the device `#theDevice` has stored the readings `1.0, 2.0, 3.0, 4.0, 5.0, 6.0, 7.0, 8.0`
- **And** the listener of the device `#theDevice`'s slot reports `Accepting`
- **And** `0` message(s) wait in the queue of the device `#theDevice`'s slot

<sup>Specification: <a href='https://github.com/JasperFx/wolverine/blob/main/src/Testing/ActorTests/Specs/a_slot_during_a_database_outage.cs' title='Specification source'>a_slot_during_a_database_outage.cs</a></sup>
<!-- endSpec -->

## Messages That Were Already Dead-Lettered

<!-- Jeremy to review -->
A rule only helps from now on. The messages that went to the dead letter queue before you added it are still there, and
can be [replayed](/guide/durability/dead-letter-storage) once the database is back:

<!-- snippet: sample_replay_dead_letters_of_an_actor -->
<a id='snippet-sample_replay_dead_letters_of_an_actor'></a>
```cs
// Every dead letter of this message type. The query can also narrow by exception type, time and more
var store = host.Services.GetRequiredService<IMessageStore>();
await store.DeadLetters.ReplayAsync(
    new DeadLetterEnvelopeQuery { MessageType = messageType.ToMessageTypeName() },
    CancellationToken.None);
```
<sup><a href='https://github.com/JasperFx/wolverine/blob/main/src/Testing/ActorTests/Specs/ActorSpec.Outages.cs#L61-L69' title='Snippet source file'>snippet source</a> | <a href='#snippet-sample_replay_dead_letters_of_an_actor' title='Start of snippet'>anchor</a></sup>
<!-- endSnippet -->

<!-- Jeremy to review -->
`dotnet run -- storage replay` does the same from the command line, and so does CritterWatch. A replayed message goes
back through the actor's mailbox like any other, and an actor that drives itself picks up at the step it stopped on.

It does arrive late, though. The actor has handled everything that came in since, so check that the message still
makes sense before you replay it. The dead letter queue keeps a message for ten days by default.
