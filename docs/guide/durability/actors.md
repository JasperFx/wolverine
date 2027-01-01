# Actors <Badge type="tip" text="7.0" />

An actor is a [saga](/guide/durability/sagas) that Wolverine keeps in memory on exactly one node of your cluster. You
write it exactly like any other saga, with the same `Start`, `Handle`, `NotFound` and `MarkCompleted()` conventions,
but every message for one actor goes to the one node that owns that actor, waits in that actor's own mailbox, and runs
against the copy Wolverine kept in memory from the last message instead of a copy loaded from the database.

That's the "in-memory half" of what actor frameworks like [Microsoft Orleans](https://learn.microsoft.com/en-us/dotnet/orleans/overview)
and [Akka.NET](https://getakka.net/) give you, built on top of pieces Wolverine already had: global partitioning,
agents, the durable inbox and outbox, and saga persistence. If you're coming from one of those frameworks, see
[Wolverine for Orleans and Akka.NET Users](/introduction/from-orleans-and-akka) too.

What you get:

* Exactly one copy of each actor in memory across the whole cluster, never more
* Each actor processes its own messages strictly one at a time, in order
* A slow actor never holds up any other actor
* The actor's state is still saved on every message, so nothing is lost when a node dies
* Durable reminders, including recurring reminders declared on the actor type
* A registry of every actor, with a runtime API to start, find, query, stop and passivate them
* Long-running work like file imports and backfills, with progress reporting and cancellation from outside

[Actors in Wolverine 7](https://jasperfx.net/news/actors-in-wolverine-7) introduces the feature and what it is built on.

Not sure whether you need a saga or an actor? This eight minute video compares them:

@[youtube](pWOnJZJrK-Q)

## Turning Actors On

Actors ship in their own NuGet package, `WolverineFx.Actors`, which brings in the `Actor` and `EventSourcedActor`
base classes, `IActorRegistry` and the `UseActors()` extension method:

```bash
dotnet add package WolverineFx.Actors
```

The `Actor` and `EventSourcedActor` base classes and `UseActors()` are in the `Wolverine` namespace. Everything else,
like `[Actor]`, `[ActorReminder]`, `IActorRegistry`, `ActorQuery` and `ActorStep`, is in `Wolverine.Actors`.

Actors are opt-in. You turn them on with `UseActors()`, which also says where the actors live. Actors are built on
[global partitioning](/guide/messaging/partitioning): you give them a global partitioned topology of their own, and
each of its "slots" is owned by exactly one node of the cluster at a time. The actors' state, the registry and the
reminders live in your database:

<!-- snippet: sample_using_actors -->
<a id='snippet-sample_using_actors'></a>
```cs
using var host = await Host.CreateDefaultBuilder()
    .UseWolverine(opts =>
    {
        // Actor state, the registry and reminders live in the database,
        // and so do the slot queues in this sample
        opts.PersistMessagesWithPostgresql(connectionString, "myapp")
            .EnableMessageTransport(x => x.AutoProvision());

        opts.UseActors(actors =>
        {
            // Actors live on a global partitioned topology of their own.
            // Eight slots, each owned by exactly one node at a time, on
            // PostgreSQL queues here, but any transport's sharded queues work
            actors.GlobalPartitioned(t => t.UseShardedPostgresqlQueues("actors", 8));

            // How many different actors one slot may run at the same time
            actors.MaxConcurrentActorsPerSlot = 50;

            // Drop idle devices from memory after ten minutes
            actors.ForActor<DeviceActor>(x => x.IdleTimeout = 10.Minutes());

            // Heavy imports get slots of their own, one import running in each,
            // and keep their completed runs for a month
            actors.ForActor<ImportActor>(x =>
            {
                x.GlobalPartitioned(t => t.UseShardedPostgresqlQueues("imports", 4));
                x.MaxConcurrentActorsPerSlot = 1;
                x.KeepCompletedFor = 30.Days();
            });
        });
    }).StartAsync();
```
<sup><a href='https://github.com/JasperFx/wolverine/blob/main/src/Samples/DocumentationSamples/ActorSamples.cs#L22-L56' title='Snippet source file'>snippet source</a> | <a href='#snippet-sample_using_actors' title='Start of snippet'>anchor</a></sup>
<!-- endSnippet -->

The actor topology is an ordinary global partitioned topology, so you configure it the same way: PostgreSQL or
SQL Server queues as in the sample above, or Rabbit MQ, Amazon SQS, Azure Service Bus, Kafka and the rest through their
own `UseSharded...()` methods. Wolverine adds every message type your actors handle to it for you. Fisher
applications use SQLite queues, see [Actors on Polecat and Fisher](#actors-on-polecat-and-fisher).

::: warning
If you run more than one node and your broker is Rabbit MQ, Azure Service Bus or Amazon SQS, call
`EnableWolverineControlQueues()` as well. Otherwise the answers to `AskActorAsync()` go through a table in your database.
See [Use Your Broker's Control Queues](#use-your-brokers-control-queues).
:::

Wolverine's own actor tests run on these slot transports <Badge type="tip" text="7.0" />. "Every actor test" is every test
that is not about one database or one transport: slots and mailboxes, the registry, reminders, failover and handover
between nodes, completed actors, long-running work and interrupted steps, pausing, purging a tenant, faults, and reply
tokens. Every transport runs all of them since 7.5 <Badge type="tip" text="7.5" />, except SQLite, which runs the ones that need a single node:

| Slot transport | `UseSharded...()` | Actor tests |
|----------------|-------------------|-------------|
| PostgreSQL queues | `UseShardedPostgresqlQueues()` | every actor test |
| SQL Server queues | `UseShardedSqlServerQueues()` | every actor test |
| MySQL queues <Badge type="tip" text="7.5" /> | `UseShardedMySqlQueues()` | every actor test, and the fence |
| Oracle queues <Badge type="tip" text="7.5" /> | `UseShardedOracleQueues()` | every actor test, the fence, and the startup check of the fence's grant |
| Rabbit MQ queues | `UseShardedRabbitQueues()` | every actor test |
| Kafka topics | `UseShardedKafkaTopics()` | every actor test |
| Amazon SQS queues | `UseShardedAmazonSqsQueues()` | every actor test, against LocalStack |
| NATS subjects | `UseShardedNatsSubjects()` | every actor test |
| Redis streams | `UseShardedRedisStreams()` | every actor test |
| Pulsar topics | `UseShardedPulsarTopics()` | every actor test |
| GCP Pub/Sub topics | `UseShardedPubsubTopics()` | every actor test, against the Pub/Sub emulator |
| Azure Service Bus queues | `UseShardedAzureServiceBusQueues()` | every actor test, against the Azure Service Bus emulator |
| SQLite queues | `UseShardedSqliteQueues()` | every actor test for a single node. A SQLite file is not shared between nodes, so there is no failover, no control of an actor from another node, and no registry page across nodes. |

::: tip
A SQLite file has one writer at a time. An actor kept in Wolverine's own SQLite message store takes the write lock only to
save, after its handler has finished <Badge type="tip" text="7.5" />, so a slow handler, a long-running step or a question
to another actor in the same file doesn't hold up the rest of the application. Its state, its reminders and the messages it
sent are written together in that one short transaction, and nothing is written or sent when the handler fails.

A handler that takes a `SqliteConnection` or `SqliteTransaction` of its own under
[`[SqlTransaction]`](/guide/durability/sqlite#plain-sql-handlers-in-one-transaction) is the exception. It needs the
transaction while it runs, so it holds the write lock from start to finish: keep that one short, and don't ask another
actor in the same file from it. The same goes for an ordinary saga on SQLite, which is read and saved in one transaction.
:::

::: details The specification of a busy actor in a SQLite file
<!-- spec: A busy actor in a SQLite file -->
**Rule: While an actor's handler is running, the rest of the application can write to the same SQLite file**

*another actor is saved while a handler is running*

- **Given** the ledger `travel` is an actor in a SQLite file
- **And** the ledger `office` is an actor in a SQLite file
- **And** the ledger `travel` is adding `flights`, and its handler takes a while
- **When** `paper` is sent to the ledger `office`
- **Then** the ledger `office` in the file has the entries `paper`
- **And** the handler of the ledger `travel` is still running
- **And** the ledger `travel` in the file has the entries `(none)`

*a plain sql write succeeds while a handler is running*

- **Given** the ledger `travel` is an actor in a SQLite file
- **And** the application has a table `receipts` of its own in that file
- **And** the ledger `travel` is adding `flights`, and its handler takes a while
- **When** a row is inserted into `receipts` on a connection of the application's own
- **Then** the table `receipts` has `1` row(s)
- **And** the handler of the ledger `travel` is still running

**Rule: The actor is saved once its handler has finished**

*the busy actor is saved when its handler has finished*

- **Given** the ledger `travel` is an actor in a SQLite file
- **And** the ledger `office` is an actor in a SQLite file
- **And** the ledger `travel` is adding `flights`, and its handler takes a while
- **And** `paper` has been added to the ledger `office` meanwhile
- **When** the handler of the ledger `travel` finishes
- **Then** the ledger `travel` in the file has the entries `flights`
- **And** the ledger `office` in the file has the entries `paper`

<sup>Specification: <a href='https://github.com/JasperFx/wolverine/blob/main/src/Testing/ActorTransportTests/Specs/a_busy_actor_in_a_sqlite_file.cs' title='Specification source'>a_busy_actor_in_a_sqlite_file.cs</a></sup>
<!-- endSpec -->
:::

::: tip
The Azure Service Bus row is from the Azure Service Bus emulator, not a real namespace. The emulator caps a namespace
at 50 queues and topics, and every node adds a reply queue of its own, so size a test namespace with your slots, your
nodes and the rest of your queues in mind.
:::

::: details The specifications that run on each broker
<!-- spec: Actors on MySQL queues -->
**Rule: On every slot transport, an actor handles its own messages one at a time, in order, on the node that owns its slot**

*readings are handled in order on mysql queue slots*

- **Given** `RegisterDevice(DeviceId: #theDevice)` has already been received
- **When** `DeviceReading(DeviceId: #theDevice, Value: 20.5)` is received
- **And** `DeviceReading(DeviceId: #theDevice, Value: 21)` is received
- **And** `DeviceReading(DeviceId: #theDevice, Value: 21.5)` is received
- **Then** the device `#theDevice` has stored the readings `20.5, 21.0, 21.5`
- **And** the `Device` `#theDevice` is held in memory

**Rule: On every slot transport, a reminder fires in the actor's own mailbox on the node that owns the actor**

*a reminder fires on mysql queue slots*

- **Given** the application's clock reads `09:00`
- **And** `RegisterDevice(DeviceId: #theDevice)` has already been received
- **And** `DeviceReading(DeviceId: #theDevice, Value: 20.5)` has already been received
- **When** `15 minutes` passes
- **Then** the device `#theDevice` is marked offline

**Rule: On every slot transport, the call chain an envelope carries reaches the actor's mailbox unchanged**

*the call chain survives mysql queue slots*

- **When** a call to the switchboard `#theSwitchboard` is sent through its slot's own queue, carrying the call chain `actor://order/41 actor://customer/7`
- **Then** the switchboard `#theSwitchboard` saw the call chains `actor://order/41 actor://customer/7 | (none)`

**Rule: With FenceExclusiveDatabaseQueueListeners on, the owner of a MySQL queue slot holds the slot's database lock**

*with the fence on a mysql queue slots owner holds its lock*

- **Then** this node owns `2` slots, and the database fence of each slot's listener is `Held`

<sup>Specification: <a href='https://github.com/JasperFx/wolverine/blob/main/src/Testing/ActorTransportTests/Specs/actors_on_every_slot_transport.cs' title='Specification source'>actors_on_every_slot_transport.cs</a></sup>
<!-- endSpec -->

<!-- spec: Actors on Oracle queues -->
**Rule: On every slot transport, an actor handles its own messages one at a time, in order, on the node that owns its slot**

*readings are handled in order on oracle queue slots*

- **Given** `RegisterDevice(DeviceId: #theDevice)` has already been received
- **When** `DeviceReading(DeviceId: #theDevice, Value: 20.5)` is received
- **And** `DeviceReading(DeviceId: #theDevice, Value: 21)` is received
- **And** `DeviceReading(DeviceId: #theDevice, Value: 21.5)` is received
- **Then** the device `#theDevice` has stored the readings `20.5, 21.0, 21.5`
- **And** the `Device` `#theDevice` is held in memory

**Rule: On every slot transport, a reminder fires in the actor's own mailbox on the node that owns the actor**

*a reminder fires on oracle queue slots*

- **Given** the application's clock reads `09:00`
- **And** `RegisterDevice(DeviceId: #theDevice)` has already been received
- **And** `DeviceReading(DeviceId: #theDevice, Value: 20.5)` has already been received
- **When** `15 minutes` passes
- **Then** the device `#theDevice` is marked offline

**Rule: On every slot transport, the call chain an envelope carries reaches the actor's mailbox unchanged**

*the call chain survives oracle queue slots*

- **When** a call to the switchboard `#theSwitchboard` is sent through its slot's own queue, carrying the call chain `actor://order/41 actor://customer/7`
- **Then** the switchboard `#theSwitchboard` saw the call chains `actor://order/41 actor://customer/7 | (none)`

**Rule: With FenceExclusiveDatabaseQueueListeners on, the owner of an Oracle queue slot holds the slot's database lock**

*with the fence on an oracle queue slots owner holds its lock*

- **Then** this node owns `2` slots, and the database fence of each slot's listener is `Held`

<sup>Specification: <a href='https://github.com/JasperFx/wolverine/blob/main/src/Testing/ActorTransportTests/Specs/actors_on_every_slot_transport.cs' title='Specification source'>actors_on_every_slot_transport.cs</a></sup>
<!-- endSpec -->

<!-- spec: Actors on Kafka topics -->
**Rule: On every slot transport, an actor handles its own messages one at a time, in order, on the node that owns its slot**

*readings are handled in order on kafka slots*

- **Given** `RegisterDevice(DeviceId: #theDevice)` has already been received
- **When** `DeviceReading(DeviceId: #theDevice, Value: 20.5)` is received
- **And** `DeviceReading(DeviceId: #theDevice, Value: 21)` is received
- **And** `DeviceReading(DeviceId: #theDevice, Value: 21.5)` is received
- **Then** the device `#theDevice` has stored the readings `20.5, 21.0, 21.5`
- **And** the `Device` `#theDevice` is held in memory

**Rule: On every slot transport, a reminder fires in the actor's own mailbox on the node that owns the actor**

*a reminder fires on kafka slots*

- **Given** the application's clock reads `09:00`
- **And** `RegisterDevice(DeviceId: #theDevice)` has already been received
- **And** `DeviceReading(DeviceId: #theDevice, Value: 20.5)` has already been received
- **When** `15 minutes` passes
- **Then** the device `#theDevice` is marked offline

**Rule: On every slot transport, the call chain an envelope carries reaches the actor's mailbox unchanged**

*the call chain survives kafka slots*

- **When** a call to the switchboard `#theSwitchboard` is sent through its slot's own queue, carrying the call chain `actor://order/41 actor://customer/7`
- **Then** the switchboard `#theSwitchboard` saw the call chains `actor://order/41 actor://customer/7 | (none)`

<sup>Specification: <a href='https://github.com/JasperFx/wolverine/blob/main/src/Testing/ActorTransportTests/Specs/actors_on_every_slot_transport.cs' title='Specification source'>actors_on_every_slot_transport.cs</a></sup>
<!-- endSpec -->

<!-- spec: Actors on Amazon SQS queues -->
**Rule: On every slot transport, an actor handles its own messages one at a time, in order, on the node that owns its slot**

*readings are handled in order on sqs slots*

- **Given** `RegisterDevice(DeviceId: #theDevice)` has already been received
- **When** `DeviceReading(DeviceId: #theDevice, Value: 20.5)` is received
- **And** `DeviceReading(DeviceId: #theDevice, Value: 21)` is received
- **And** `DeviceReading(DeviceId: #theDevice, Value: 21.5)` is received
- **Then** the device `#theDevice` has stored the readings `20.5, 21.0, 21.5`
- **And** the `Device` `#theDevice` is held in memory

**Rule: On every slot transport, a reminder fires in the actor's own mailbox on the node that owns the actor**

*a reminder fires on sqs slots*

- **Given** the application's clock reads `09:00`
- **And** `RegisterDevice(DeviceId: #theDevice)` has already been received
- **And** `DeviceReading(DeviceId: #theDevice, Value: 20.5)` has already been received
- **When** `15 minutes` passes
- **Then** the device `#theDevice` is marked offline

**Rule: On every slot transport, the call chain an envelope carries reaches the actor's mailbox unchanged**

*the call chain survives sqs slots*

- **When** a call to the switchboard `#theSwitchboard` is sent through its slot's own queue, carrying the call chain `actor://order/41 actor://customer/7`
- **Then** the switchboard `#theSwitchboard` saw the call chains `actor://order/41 actor://customer/7 | (none)`

<sup>Specification: <a href='https://github.com/JasperFx/wolverine/blob/main/src/Testing/ActorTransportTests/Specs/actors_on_every_slot_transport.cs' title='Specification source'>actors_on_every_slot_transport.cs</a></sup>
<!-- endSpec -->

<!-- spec: Actors on NATS subjects -->
**Rule: On every slot transport, an actor handles its own messages one at a time, in order, on the node that owns its slot**

*readings are handled in order on nats slots*

- **Given** `RegisterDevice(DeviceId: #theDevice)` has already been received
- **When** `DeviceReading(DeviceId: #theDevice, Value: 20.5)` is received
- **And** `DeviceReading(DeviceId: #theDevice, Value: 21)` is received
- **And** `DeviceReading(DeviceId: #theDevice, Value: 21.5)` is received
- **Then** the device `#theDevice` has stored the readings `20.5, 21.0, 21.5`
- **And** the `Device` `#theDevice` is held in memory

**Rule: On every slot transport, a reminder fires in the actor's own mailbox on the node that owns the actor**

*a reminder fires on nats slots*

- **Given** the application's clock reads `09:00`
- **And** `RegisterDevice(DeviceId: #theDevice)` has already been received
- **And** `DeviceReading(DeviceId: #theDevice, Value: 20.5)` has already been received
- **When** `15 minutes` passes
- **Then** the device `#theDevice` is marked offline

**Rule: On every slot transport, the call chain an envelope carries reaches the actor's mailbox unchanged**

*the call chain survives nats slots*

- **When** a call to the switchboard `#theSwitchboard` is sent through its slot's own queue, carrying the call chain `actor://order/41 actor://customer/7`
- **Then** the switchboard `#theSwitchboard` saw the call chains `actor://order/41 actor://customer/7 | (none)`

<sup>Specification: <a href='https://github.com/JasperFx/wolverine/blob/main/src/Testing/ActorTransportTests/Specs/actors_on_every_slot_transport.cs' title='Specification source'>actors_on_every_slot_transport.cs</a></sup>
<!-- endSpec -->

<!-- spec: Actors on Redis streams -->
**Rule: On every slot transport, an actor handles its own messages one at a time, in order, on the node that owns its slot**

*readings are handled in order on redis slots*

- **Given** `RegisterDevice(DeviceId: #theDevice)` has already been received
- **When** `DeviceReading(DeviceId: #theDevice, Value: 20.5)` is received
- **And** `DeviceReading(DeviceId: #theDevice, Value: 21)` is received
- **And** `DeviceReading(DeviceId: #theDevice, Value: 21.5)` is received
- **Then** the device `#theDevice` has stored the readings `20.5, 21.0, 21.5`
- **And** the `Device` `#theDevice` is held in memory

**Rule: On every slot transport, a reminder fires in the actor's own mailbox on the node that owns the actor**

*a reminder fires on redis slots*

- **Given** the application's clock reads `09:00`
- **And** `RegisterDevice(DeviceId: #theDevice)` has already been received
- **And** `DeviceReading(DeviceId: #theDevice, Value: 20.5)` has already been received
- **When** `15 minutes` passes
- **Then** the device `#theDevice` is marked offline

**Rule: On every slot transport, the call chain an envelope carries reaches the actor's mailbox unchanged**

*the call chain survives redis slots*

- **When** a call to the switchboard `#theSwitchboard` is sent through its slot's own queue, carrying the call chain `actor://order/41 actor://customer/7`
- **Then** the switchboard `#theSwitchboard` saw the call chains `actor://order/41 actor://customer/7 | (none)`

**Rule: On Redis slots, a node that stops lets go of a slot at once, without waiting for the next scheduled-message poll**

*a slot listener stops at once on redis slots*

- **Given** `RegisterDevice(DeviceId: #theDevice)` has already been received
- **When** the listener of the device `#theDevice`'s slot is stopped, and started again
- **Then** the listener stopped within `2 seconds`
- **When** `DeviceReading(DeviceId: #theDevice, Value: 20.5)` is received
- **Then** the device `#theDevice` has stored the readings `20.5`

**Rule: On Redis slots, an actor type with slots of its own gets them on the one Redis transport, however many times the application calls UseRedisTransport()**

*an actor type with slots of its own on redis slots*

- **Given** `InstallGauge(GaugeId: #theGauge)` has already been received
- **When** `RecordPressure(GaugeId: #theGauge, Value: 1.5)` is received
- **And** `RecordPressure(GaugeId: #theGauge, Value: 2.5)` is received
- **Then** the gauge `#theGauge` has stored the pressures `1.5, 2.5`

<sup>Specification: <a href='https://github.com/JasperFx/wolverine/blob/main/src/Testing/ActorTransportTests/Specs/actors_on_every_slot_transport.cs' title='Specification source'>actors_on_every_slot_transport.cs</a></sup>
<!-- endSpec -->

<!-- spec: Actors on Pulsar topics -->
**Rule: On every slot transport, an actor handles its own messages one at a time, in order, on the node that owns its slot**

*readings are handled in order on pulsar slots*

- **Given** `RegisterDevice(DeviceId: #theDevice)` has already been received
- **When** `DeviceReading(DeviceId: #theDevice, Value: 20.5)` is received
- **And** `DeviceReading(DeviceId: #theDevice, Value: 21)` is received
- **And** `DeviceReading(DeviceId: #theDevice, Value: 21.5)` is received
- **Then** the device `#theDevice` has stored the readings `20.5, 21.0, 21.5`
- **And** the `Device` `#theDevice` is held in memory

**Rule: On every slot transport, a reminder fires in the actor's own mailbox on the node that owns the actor**

*a reminder fires on pulsar slots*

- **Given** the application's clock reads `09:00`
- **And** `RegisterDevice(DeviceId: #theDevice)` has already been received
- **And** `DeviceReading(DeviceId: #theDevice, Value: 20.5)` has already been received
- **When** `15 minutes` passes
- **Then** the device `#theDevice` is marked offline

**Rule: On every slot transport, the call chain an envelope carries reaches the actor's mailbox unchanged**

*the call chain survives pulsar slots*

- **When** a call to the switchboard `#theSwitchboard` is sent through its slot's own queue, carrying the call chain `actor://order/41 actor://customer/7`
- **Then** the switchboard `#theSwitchboard` saw the call chains `actor://order/41 actor://customer/7 | (none)`

<sup>Specification: <a href='https://github.com/JasperFx/wolverine/blob/main/src/Testing/ActorTransportTests/Specs/actors_on_every_slot_transport.cs' title='Specification source'>actors_on_every_slot_transport.cs</a></sup>
<!-- endSpec -->

<!-- spec: Actors on GCP Pub/Sub topics -->
**Rule: On every slot transport, an actor handles its own messages one at a time, in order, on the node that owns its slot**

*readings are handled in order on pubsub slots*

- **Given** `RegisterDevice(DeviceId: #theDevice)` has already been received
- **When** `DeviceReading(DeviceId: #theDevice, Value: 20.5)` is received
- **And** `DeviceReading(DeviceId: #theDevice, Value: 21)` is received
- **And** `DeviceReading(DeviceId: #theDevice, Value: 21.5)` is received
- **Then** the device `#theDevice` has stored the readings `20.5, 21.0, 21.5`
- **And** the `Device` `#theDevice` is held in memory

**Rule: On every slot transport, a reminder fires in the actor's own mailbox on the node that owns the actor**

*a reminder fires on pubsub slots*

- **Given** the application's clock reads `09:00`
- **And** `RegisterDevice(DeviceId: #theDevice)` has already been received
- **And** `DeviceReading(DeviceId: #theDevice, Value: 20.5)` has already been received
- **When** `15 minutes` passes
- **Then** the device `#theDevice` is marked offline

**Rule: On every slot transport, the call chain an envelope carries reaches the actor's mailbox unchanged**

*the call chain survives pubsub slots*

- **When** a call to the switchboard `#theSwitchboard` is sent through its slot's own queue, carrying the call chain `actor://order/41 actor://customer/7`
- **Then** the switchboard `#theSwitchboard` saw the call chains `actor://order/41 actor://customer/7 | (none)`

<sup>Specification: <a href='https://github.com/JasperFx/wolverine/blob/main/src/Testing/ActorTransportTests/Specs/actors_on_every_slot_transport.cs' title='Specification source'>actors_on_every_slot_transport.cs</a></sup>
<!-- endSpec -->

<!-- spec: Actors on Azure Service Bus queues -->
**Rule: On every slot transport, an actor handles its own messages one at a time, in order, on the node that owns its slot**

*readings are handled in order on azure service bus slots*

- **Given** `RegisterDevice(DeviceId: #theDevice)` has already been received
- **When** `DeviceReading(DeviceId: #theDevice, Value: 20.5)` is received
- **And** `DeviceReading(DeviceId: #theDevice, Value: 21)` is received
- **And** `DeviceReading(DeviceId: #theDevice, Value: 21.5)` is received
- **Then** the device `#theDevice` has stored the readings `20.5, 21.0, 21.5`
- **And** the `Device` `#theDevice` is held in memory

**Rule: On every slot transport, a reminder fires in the actor's own mailbox on the node that owns the actor**

*a reminder fires on azure service bus slots*

- **Given** the application's clock reads `09:00`
- **And** `RegisterDevice(DeviceId: #theDevice)` has already been received
- **And** `DeviceReading(DeviceId: #theDevice, Value: 20.5)` has already been received
- **When** `15 minutes` passes
- **Then** the device `#theDevice` is marked offline

**Rule: On every slot transport, the call chain an envelope carries reaches the actor's mailbox unchanged**

*the call chain survives azure service bus slots*

- **When** a call to the switchboard `#theSwitchboard` is sent through its slot's own queue, carrying the call chain `actor://order/41 actor://customer/7`
- **Then** the switchboard `#theSwitchboard` saw the call chains `actor://order/41 actor://customer/7 | (none)`

<sup>Specification: <a href='https://github.com/JasperFx/wolverine/blob/main/src/Testing/ActorTransportTests/Specs/actors_on_azure_service_bus_slots.cs' title='Specification source'>actors_on_azure_service_bus_slots.cs</a></sup>
<!-- endSpec -->
:::

The node that owns a slot keeps the slot's actors in memory and runs each actor's messages one at a time, in order, in
the actor's own mailbox on the slot's local queue. A message for an actor in a slot this node owns, which includes every
message an actor sends itself, like the next step of an import, goes straight to that local queue and never leaves the
node. Only a message for an actor whose slot another node owns travels through the slot's queue on your transport.

::: tip
Queue names on a message broker belong to the broker (and on Rabbit MQ, to the virtual host), not to your database
schema. Two applications sharing one broker need different slot names.
:::

A few things to know:

* Without `UseActors()`, an actor type found by handler discovery fails your application at startup with a message
  telling you to call `UseActors()`. Wolverine won't quietly turn actors on for you
* Actors need nodes to own their slots, so they're refused in the `MediatorOnly`, `Serverless` and
  `ServerlessWithOutbox` durability modes
* The actor topology has to be durable, and can't use `ProcessInParallelWithNativeAcks()`, which takes away the local
  queues the actors' mailboxes run on
* `UseActors()` adds three tables to your main message store, `wolverine_actors`, `wolverine_actor_reminders` and,
  from 7.5, `wolverine_actor_layouts`, on PostgreSQL, SQL Server, MySQL <Badge type="tip" text="7.5" />, SQLite and
  Oracle <Badge type="tip" text="7.5" /> (`WOLVERINE_ACTORS`, `WOLVERINE_ACTOR_REMINDERS` and
  `WOLVERINE_ACTOR_LAYOUTS`). A RavenDB or CosmosDB message store <Badge type="tip" text="7.5" />
  keeps the registry and the reminders as documents instead. Applications that don't use actors get no schema change
  at all
* MySQL and Oracle message stores have sharded queues of their own since 7.5 (`UseShardedMySqlQueues()`,
  `UseShardedOracleQueues()`), or their actors' slots can go on a message broker
  ([#6953](https://github.com/JasperFx/wolverine/issues/6953), [#6954](https://github.com/JasperFx/wolverine/issues/6954)).
  RavenDB and CosmosDB have no queues at all, so their actors' slots go on a message broker, such as Rabbit MQ
* Wolverine checks your actor types and their topology at startup, and refuses anything it can't run as an actor with
  an [InvalidActorException](/errors/invalid-actor-exception) that names the type and the rule it broke

### Actors on Polecat and Fisher <Badge type="tip" text="7.0" />

Polecat and Fisher hold actors just like Marten does. Document actors must implement `JasperFx.IRevisioned`,
event-sourced actors use their stream version, and the registry and reminders live in the store's own message
storage. When an actor's message moves a reminder forward, that change commits in the same Polecat or Fisher
transaction as the actor's state. The one exception is an application with a database per tenant: a session on a
tenant database can't reach the main store's reminder table, so there every reminder change is written right after the
commit instead.

With Polecat, the slots can sit on SQL Server queues in the same database with `t.UseShardedSqlServerQueues(...)`, or
on any broker. With Fisher, `t.UseShardedSqliteQueues(...)` puts the slots in the Fisher file itself. A SQLite file has
only one writer, so a Fisher application runs its actors on a single node in `DurabilityMode.Solo`:

```cs
opts.Services.AddFisher(m => m.Connection("Data Source=app.db"))
    .IntegrateWithWolverine();

opts.Durability.Mode = DurabilityMode.Solo;

opts.UseActors(actors =>
{
    actors.GlobalPartitioned(t => t.UseShardedSqliteQueues("actors", 4));
});
```


### Actors in RavenDB and CosmosDB <Badge type="tip" text="7.5" /> {#actors-in-ravendb-and-cosmosdb}

An actor can be kept as a RavenDB or CosmosDB document, with the registry and its reminders as documents of the same
store. CosmosDB documents are known by strings, so a CosmosDB actor needs a `string` identity.

Neither database has a version on the document itself, so Wolverine keeps the one the database gave the actor's last
save beside the copy its slot holds in memory: RavenDB's change vector, or CosmosDB's ETag. The next save from that
copy is refused if anything else saved the actor since, and Wolverine throws the stale copy away and retries the
message once against a fresh read, as it does on every other store. A copy whose version Wolverine doesn't know is
never used, so that message reads the actor from the database first.

The two differ in how a reminder change is saved:

* In RavenDB, a reminder change commits in the same `SaveChangesAsync()` as the actor's state when both are in the
  message store's database. When the actor's state is kept in another database, the reminder change is written right
  after the state is saved
* In CosmosDB, an actor's reminders are kept in a partition of their own, and a CosmosDB transaction can't span two
  partitions, so a reminder change is always written right after the actor's state is saved

Neither has queues, so the actors' slots go on a message broker:

```cs
builder.UseWolverine(opts =>
{
    opts.UseRavenDbPersistence(); // or opts.UseCosmosDbPersistence("databaseName")

    opts.UseRabbitMq().AutoProvision();
    opts.UseActors(actors =>
    {
        actors.GlobalPartitioned(t => t.UseShardedRabbitQueues("actors", 8));
    });
});
```

Each slot also [reads its reminders again](#reading-a-slots-reminders-again) once a minute. That read only asks
for the reminders due in the next two minutes, but it still costs a little more here than on the other stores:

* In RavenDB, every slot loads the reminders of all slots that run the same actor types that are due that soon, and
  picks out its own
* In CosmosDB, every slot runs a query across all partitions, and each one is charged in request units, even when it
  finds nothing

If that matters to you, set `ReminderReloadTime` to a longer interval, or to `TimeSpan.Zero` to turn it off:

```cs
opts.UseActors(actors =>
{
    actors.GlobalPartitioned(t => t.UseShardedRabbitQueues("actors", 8));

    // The default is one minute
    actors.ReminderReloadTime = TimeSpan.FromMinutes(15);
});
```

A reminder that another node added, moved or deleted is then noticed that much later. The reminders that an actor's own
messages schedule on the slot's node aren't affected.

::: details The specifications for RavenDB
<!-- spec: Actors in a RavenDB message store -->
**Rule: An actor type stored in RavenDB is accepted when the application starts**

*an application with a ravendb actor starts*

- **Given** `InstallThermostat(ThermostatId: #theThermostat)` has already been received
- **When** `RecordTemperature(ThermostatId: #theThermostat, Degrees: 20.5)` is received
- **Then** the thermostat `#theThermostat` has saved the readings `20.5`, in that order
- **And** the thermostat `#theThermostat` is held in memory

**Rule: An actor served from memory saves against the document version it was last saved at, without loading it again**

*the copy in memory saves without being loaded again*

- **Given** `InstallThermostat(ThermostatId: #theThermostat)` has already been received
- **And** `RecordTemperature(ThermostatId: #theThermostat, Degrees: 20.5)` has already been received
- **And** the thermostat `#theThermostat` is held in memory
- **When** `RecordTemperature(ThermostatId: #theThermostat, Degrees: 21)` is received
- **Then** the reading ran against the copy in memory: RavenDB was not asked for the thermostat `#theThermostat`
- **And** the thermostat `#theThermostat` has saved the readings `20.5, 21`, in that order

**Rule: A save from a stale copy of an actor is refused as a concurrency failure**

*two copies of one actor never both save*

- **Given** `InstallThermostat(ThermostatId: #theThermostat)` has already been received
- **And** `RecordTemperature(ThermostatId: #theThermostat, Degrees: 20.5)` has already been received
- **And** two copies of the thermostat `#theThermostat`, each loaded from RavenDB with the change vector it was saved at
- **When** the first copy saves a reading of `21`, and then the second copy saves a reading of `21.5`
- **Then** the second save is refused as a concurrency failure
- **And** the thermostat `#theThermostat` has saved the readings `20.5, 21`, in that order

*a stale copy in memory is thrown away and its message retried*

- **Given** `InstallThermostat(ThermostatId: #theThermostat)` has already been received
- **And** `RecordTemperature(ThermostatId: #theThermostat, Degrees: 20.5)` has already been received
- **And** something outside the thermostat `#theThermostat`'s mailbox saves a reading of `21` to it
- **When** `RecordTemperature(ThermostatId: #theThermostat, Degrees: 21.5)` is received
- **Then** the refused copy was thrown away, and the retry read the thermostat `#theThermostat` from RavenDB once
- **And** the thermostat `#theThermostat` has saved the readings `20.5, 21, 21.5`, in that order
- **And** the thermostat `#theThermostat` is held in memory

**Rule: The registry in a RavenDB message store does everything the registry does elsewhere**

*an actor is registered after its first message and can be found*

- **When** `InstallThermostat(ThermostatId: #theThermostat)` is received
- **Then** the thermostat `#theThermostat` is registered as `Active`
- **And** a query for `Active` thermostats finds the thermostat `#theThermostat`

**Rule: A reminder change commits with the actor's state when both are kept in the same RavenDB database**

*a reminder change and the state commit together in one database*

- **Given** the application's clock reads `09:00`
- **And** `InstallThermostat(ThermostatId: #theThermostat)` has already been received
- **When** `RecordTemperature(ThermostatId: #theThermostat, Degrees: 20.5)` is received
- **Then** the thermostat `#theThermostat` has saved the readings `20.5`, in that order
- **And** the thermostat `#theThermostat` has a `went-quiet` reminder due in `15 minutes`

**Rule: Reminders in a RavenDB message store fire in the actor's own mailbox, on the application's clock**

*a one time reminder fires once and is gone*

- **Given** the application's clock reads `09:00`
- **And** `InstallThermostat(ThermostatId: #theThermostat)` has already been received
- **And** `RecordTemperature(ThermostatId: #theThermostat, Degrees: 20.5)` has already been received
- **When** `15 minutes` passes
- **Then** the thermostat `#theThermostat` has gone quiet
- **And** the thermostat `#theThermostat` has no reminders

**Rule: A reminder that another node has already fired is not handled a second time**

*a reminder that another node fired is not handled again*

- **Given** the application's clock reads `09:00`
- **And** `InstallThermostat(ThermostatId: #theThermostat)` has already been received
- **And** `RecordTemperature(ThermostatId: #theThermostat, Degrees: 20.5)` has already been received
- **And** another node that owns the slot too has fired the `went-quiet` reminder of the thermostat `#theThermostat`
- **When** `15 minutes` passes
- **Then** the thermostat `#theThermostat` is not marked quiet
- **And** the thermostat `#theThermostat` has no reminders

**Rule: The registry in a RavenDB message store does everything the registry does elsewhere**

*a pause is kept in the registry and survives a handover* (planned, not built yet)

- **Given** device A is paused with the reason "INC-4211"
- **When** device A's slot moves to another node
- **Then** the registry still shows device A as Paused, with the reason "INC-4211"
- **And** the new owner holds device A's messages

**Rule: A declared actor is started once, however many nodes start at the same time**

*two nodes racing to register a declared actor start it once* (planned, not built yet)

- **Given** an application that declares a backfill of orders, which has never run
- **When** two nodes start at the same moment
- **Then** the backfill of orders is registered once, and started once

**Rule: A reminder change is written right after the commit when the message store and the actor's state are in different databases**

*a reminder change is written after the commit across two databases* (planned, not built yet)

- **Given** the message store is kept in one RavenDB database and the thermostats in another
- **When** a thermostat handles a reading that schedules a "went quiet" check 15 minutes later
- **Then** the reading is saved first, and the reminder right after

<sup>Specification: <a href='https://github.com/JasperFx/wolverine/blob/main/src/Persistence/RavenDbTests/Actors/actors_in_a_ravendb_message_store.cs' title='Specification source'>actors_in_a_ravendb_message_store.cs</a></sup>
<!-- endSpec -->
:::

::: details The specifications for CosmosDB
<!-- spec: Actors in a CosmosDB message store -->
**Rule: An actor type stored in CosmosDB is accepted when the application starts**

*an application with a cosmosdb actor starts*

- **Given** `InstallThermostat(ThermostatId: #theThermostat)` has already been received
- **When** `RecordTemperature(ThermostatId: #theThermostat, Degrees: 20.5)` is received
- **Then** the thermostat `#theThermostat` has saved the readings `20.5`, in that order
- **And** the thermostat `#theThermostat` is held in memory

**Rule: An actor served from memory saves against the ETag it was last saved at, without reading it again**

*the copy in memory saves without being read again*

- **Given** `InstallThermostat(ThermostatId: #theThermostat)` has already been received
- **And** `RecordTemperature(ThermostatId: #theThermostat, Degrees: 20.5)` has already been received
- **And** the thermostat `#theThermostat` is held in memory
- **When** `RecordTemperature(ThermostatId: #theThermostat, Degrees: 21)` is received
- **Then** the reading ran against the copy in memory: CosmosDB was not asked for the thermostat `#theThermostat`
- **And** the thermostat `#theThermostat` has saved the readings `20.5, 21`, in that order

**Rule: A save from a stale copy of an actor is refused as a concurrency failure**

*two copies of one actor never both save*

- **Given** `InstallThermostat(ThermostatId: #theThermostat)` has already been received
- **And** `RecordTemperature(ThermostatId: #theThermostat, Degrees: 20.5)` has already been received
- **And** two copies of the thermostat `#theThermostat`, each read from CosmosDB with the ETag it was saved at
- **When** the first copy saves a reading of `21`, and then the second copy saves a reading of `21.5`
- **Then** the second save is refused as a concurrency failure
- **And** the thermostat `#theThermostat` has saved the readings `20.5, 21`, in that order

*a stale copy in memory is thrown away and its message retried*

- **Given** `InstallThermostat(ThermostatId: #theThermostat)` has already been received
- **And** `RecordTemperature(ThermostatId: #theThermostat, Degrees: 20.5)` has already been received
- **And** something outside the thermostat `#theThermostat`'s mailbox saves a reading of `21` to it
- **When** `RecordTemperature(ThermostatId: #theThermostat, Degrees: 21.5)` is received
- **Then** the refused copy was thrown away, and the retry read the thermostat `#theThermostat` from CosmosDB once
- **And** the thermostat `#theThermostat` has saved the readings `20.5, 21, 21.5`, in that order
- **And** the thermostat `#theThermostat` is held in memory

**Rule: An actor is created only if it does not exist yet**

*a second create of the same actor is refused*

- **Given** `InstallThermostat(ThermostatId: #theThermostat)` has already been received
- **When** a second thermostat `#theThermostat` is created
- **Then** the second save is refused as a concurrency failure
- **And** the thermostat `#theThermostat` has saved the readings , in that order

**Rule: The registry in a CosmosDB message store does everything the registry does elsewhere**

*an actor is registered after its first message and can be found*

- **When** `InstallThermostat(ThermostatId: #theThermostat)` is received
- **Then** the thermostat `#theThermostat` is registered as `Active`
- **And** a query for `Active` thermostats finds the thermostat `#theThermostat`

**Rule: A reminder change is written right after the actor's state is saved: CosmosDB keeps them in different partitions, which cannot share a transaction**

*a reminder change is written right after the state*

- **Given** the application's clock reads `09:00`
- **And** `InstallThermostat(ThermostatId: #theThermostat)` has already been received
- **When** `RecordTemperature(ThermostatId: #theThermostat, Degrees: 20.5)` is received
- **Then** the thermostat `#theThermostat` has saved the readings `20.5`, in that order
- **And** the thermostat `#theThermostat` has a `went-quiet` reminder due in `15 minutes`

**Rule: Reminders in a CosmosDB message store fire in the actor's own mailbox, on the application's clock**

*a one time reminder fires once and is gone*

- **Given** the application's clock reads `09:00`
- **And** `InstallThermostat(ThermostatId: #theThermostat)` has already been received
- **And** `RecordTemperature(ThermostatId: #theThermostat, Degrees: 20.5)` has already been received
- **When** `15 minutes` passes
- **Then** the thermostat `#theThermostat` has gone quiet
- **And** the thermostat `#theThermostat` has no reminders

**Rule: Reminders in a CosmosDB message store are durable and fire on the node that owns the actor**

*a reminder survives a restart and fires once* (planned, not built yet)

- **Given** device A has a "went quiet" reminder due at 09:15
- **When** the application restarts at 09:05, and the clock reaches 09:15
- **Then** device A handles "went quiet" once

**Rule: The registry in a CosmosDB message store does everything the registry does elsewhere**

*a pause is kept in the registry and survives a handover* (planned, not built yet)

- **Given** device A is paused with the reason "INC-4211"
- **When** device A's slot moves to another node
- **Then** the registry still shows device A as Paused, with the reason "INC-4211"
- **And** the new owner holds device A's messages

**Rule: A declared actor is started once, however many nodes start at the same time**

*two nodes racing to register a declared actor start it once* (planned, not built yet)

- **Given** an application that declares a backfill of orders, which has never run
- **When** two nodes start at the same moment
- **Then** the backfill of orders is registered once, and started once

<sup>Specification: <a href='https://github.com/JasperFx/wolverine/blob/main/src/Persistence/CosmosDbTests/Actors/actors_in_a_cosmosdb_message_store.cs' title='Specification source'>actors_in_a_cosmosdb_message_store.cs</a></sup>
<!-- endSpec -->
:::

::: details The specifications for Oracle
<!-- spec: Actors in an Oracle message store -->
**Rule: An application whose message store is Oracle turns actors on, and records every actor right after its first successful message**

*an actor is registered after its first message and can be found*

- **When** `RegisterTruck(Plate: "TX-100")` is received
- **Then** the truck `TX-100` is registered as `Active`
- **And** a query for the `truck` actors lists `"TX-100"`, in the order of their identities

**Rule: A query of an Oracle registry reads a page at a time**

*a query pages through the actors*

- **Given** `RegisterTruck(Plate: "TX-100")` has already been received
- **And** `RegisterTruck(Plate: "TX-200")` has already been received
- **When** `RegisterTruck(Plate: "TX-300")` is received
- **Then** page `1` of the `truck` actors, `2` to a page, lists `"TX-100", "TX-200"` out of `3` in all
- **And** page `2` of the `truck` actors, `2` to a page, lists `"TX-300"` out of `3` in all

**Rule: A Oracle registry stores and reads back the application's time as the same moment**

*times are stored and read back as the same moment*

- **Given** the application's clock reads `12:00`
- **When** `ShipParcel(ParcelId: #theParcel, Destination: "Austin")` is received
- **Then** the registry shows the last activity of the `Parcel` `#theParcel` at `12:00`

**Rule: A Oracle registry counts actors by type and status**

*the registry counts actors by type and status*

- **Given** `RegisterTruck(Plate: "TX-100")` has already been received
- **And** `RegisterTruck(Plate: "TX-200")` has already been received
- **When** `RetireTruck(Plate: "TX-200")` is received
- **Then** the registry counts `1` `Active` `truck` actor(s)
- **And** the registry counts `1` `Completed` `truck` actor(s)

**Rule: Reminders in an Oracle message store fire in the actor's own mailbox, on the application's clock**

*an interval reminder fires once a minute*

- **Given** the application's clock reads `09:00`
- **And** `RegisterDevice(DeviceId: #theDevice)` has already been received
- **When** `5 minutes` passes
- **Then** the device `#theDevice` has run `5` health check(s)
- **And** the `Device` `#theDevice` has a `health-check` reminder that is next due in `1 minute`

*a one time reminder fires once and is gone*

- **Given** the application's clock reads `09:00`
- **And** `RegisterDevice(DeviceId: #theDevice)` has already been received
- **And** `DeviceReading(DeviceId: #theDevice, Value: 20.5)` has already been received
- **When** `15 minutes` passes
- **Then** the device `#theDevice` is marked offline
- **And** the `Device` `#theDevice` has no `went-quiet` reminder

**Rule: The registry in an Oracle message store does everything the registry does elsewhere**

*registering an actor again updates its row*

- **Given** `RegisterTruck(Plate: "TX-100")` has already been received
- **When** `RetireTruck(Plate: "TX-100")` is received
- **Then** the truck `TX-100` is registered as `Completed`
- **And** the registry has one row for the truck `TX-100`

**Rule: A starting slot loads only its own actors from the registry**

*a slot reads only its own actors*

- **Given** `RegisterTruck(Plate: "TX-100")` has already been received
- **And** `RegisterTruck(Plate: "TX-200")` has already been received
- **And** `RegisterTruck(Plate: "TX-300")` has already been received
- **And** `RegisterTruck(Plate: "TX-400")` has already been received
- **When** each of the two slots loads its trucks from the registry, as a node taking the slot over does
- **Then** each of the trucks `"TX-100", "TX-200", "TX-300", "TX-400"` is loaded by one slot only: the one its placement names

**Rule: Reminders in an Oracle message store are durable and fire on the node that owns the actor**

*a reminder is loaded by the node that takes its slot over*

- **Given** the truck `TX-100` has a `inspection` reminder due at `09:15`
- **When** each of the two slots loads its reminders from the message store, as a node taking the slot over does
- **Then** the slot that owns the truck `TX-100` holds its `inspection` reminder, due at `09:15`, and the other slot does not

**Rule: On Oracle a reminder change commits in the same transaction as the actor's state**

*a reminder change rolls back with its message*

- **When** the truck `TX-100`'s `inspection` reminder, due at `09:15`, is written in a message's transaction, and the transaction rolls back
- **Then** the truck `TX-100` has no reminders

*a reminder change commits with its message*

- **When** the truck `TX-100`'s `inspection` reminder, due at `09:15`, is written in a message's transaction, and the transaction commits
- **Then** the truck `TX-100` has a `inspection` reminder due at `09:15`

<sup>Specification: <a href='https://github.com/JasperFx/wolverine/blob/main/src/Testing/ActorTransportTests/Specs/actors_in_an_oracle_message_store.cs' title='Specification source'>actors_in_an_oracle_message_store.cs</a></sup>
<!-- endSpec -->
:::

## Writing an Actor

Derive from `Actor` and name it with `[Actor]`. That name is part of every actor's identity, so give it a stable alias
rather than relying on the class name, or renaming the class later orphans the actors you've already stored:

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
<sup><a href='https://github.com/JasperFx/wolverine/blob/main/src/Samples/DocumentationSamples/ActorSamples.cs#L286-L332' title='Snippet source file'>snippet source</a> | <a href='#snippet-sample_device_actor' title='Start of snippet'>anchor</a></sup>
<!-- endSnippet -->

Everything else is the [saga](/guide/durability/sagas) you already know: the actor's identity comes from the message
with the same conventions, `NotFound` methods handle messages for an actor that doesn't exist, and `MarkCompleted()`
ends the actor. Sending a message to an actor is just sending a message:

```cs
await bus.SendAsync(new DeviceReading(deviceId, 21.5));
```

Wolverine works out which actor the message is for, stamps the actor's identity on the envelope and sends it to the
slot that owns that actor.

Like any saga, an actor with a `Handle(Fault<T>)` (or a `Compensate(T, ...)`) method asks for the fault of every `T` it
sends, so it's told when that message is dead-lettered even if you never turned on `PublishFaultEvents()`. With fault
events on as well, the fault still reaches the actor only once.

### Activate on First Message

An Orleans grain exists the moment something calls it. The Wolverine equivalent is a `StartOrHandle` method, which the
saga conventions run whether or not the actor exists yet. The first message for an id creates the actor, which is
registered and kept in memory like any other, and every later message for that id reaches the same copy:

<!-- snippet: sample_actor_activated_by_its_first_message -->
<a id='snippet-sample_actor_activated_by_its_first_message'></a>
```cs
[Actor("visitor")]
public class VisitorActor : Actor
{
    public Guid Id { get; set; }
    public int Visits { get; set; }

    // Called whether or not the actor exists yet
    public void StartOrHandle(Visit visit)
    {
        Id = visit.Id;
        Visits++;
    }
}

public record Visit(Guid Id);
```
<sup><a href='https://github.com/JasperFx/wolverine/blob/main/src/Samples/DocumentationSamples/ActorSamples.cs#L242-L260' title='Snippet source file'>snippet source</a> | <a href='#snippet-sample_actor_activated_by_its_first_message' title='Start of snippet'>anchor</a></sup>
<!-- endSnippet -->

Use `Start` instead when an actor should only be created by one particular message, and `StartOrHandle` when any
message of that type may be the first one.

The same rules as specifications:

<!-- spec: Starting an actor -->
**Rule: An actor with a Start method is created by its starting message, registered and kept in memory**

*the starting message creates the actor*

- **When** `ShipParcel(ParcelId: #theParcel, Destination: "Austin")` is received
- **Then** the parcel `#theParcel` is stored, bound for `Austin`
- **And** the `Parcel` `#theParcel` is registered as `Active`
- **And** the `Parcel` `#theParcel` is held in memory

**Rule: An actor with a Start method is only created by its starting message: any other message for an actor that doesn't exist fails**

*another message does not create the actor*

- **When** `DeviceReading(DeviceId: #theDevice, Value: 20.5)` is received
- **Then** refused with `UnknownSagaException`
- **And** there is no `Device` saga `#theDevice`
- **And** the `Device` `#theDevice` is not in the registry

**Rule: A NotFound method handles a message for an actor that doesn't exist, and creates nothing**

*a not found method handles a message for an actor that does not exist*

- **When** `ScanParcel(ParcelId: #theParcel, Location: "Memphis")` is received
- **Then** the act succeeds
- **And** the trail of the parcel `#theParcel` shows a scan of an unknown parcel at `Memphis`
- **And** there is no `Parcel` saga `#theParcel`
- **And** the `Parcel` `#theParcel` is not in the registry

**Rule: With StartOrHandle, the first message for an id creates the actor, which is registered and kept in memory like any other**

*the first message activates the actor*

- **When** `Visit(VisitorId: #theVisitor)` is received
- **Then** the visitor `#theVisitor` has made `1` visit(s)
- **And** the `Visitor` `#theVisitor` is registered as `Active`
- **And** the `Visitor` `#theVisitor` is held in memory

**Rule: With StartOrHandle, every later message for that id reaches the same actor**

*a later message reaches the same actor*

- **Given** `Visit(VisitorId: #theVisitor)` has already been received
- **When** `Visit(VisitorId: #theVisitor)` is received
- **Then** the visitor `#theVisitor` has made `2` visit(s)

**Rule: IActorRegistry.StartAsync() starts an actor through its own slot, and hands its identity back**

*the registry starts an actor and hands back its identity*

- **When** IActorRegistry.StartAsync() is called with a ShipParcel for the parcel `#theParcel`, bound for `Austin`
- **Then** the registry hands back the identity actor://`parcel`/`#theParcel`
- **And** the parcel `#theParcel` is stored, bound for `Austin`
- **And** the `Parcel` `#theParcel` is registered as `Active`

<sup>Specification: <a href='https://github.com/JasperFx/wolverine/blob/main/src/Testing/ActorTests/Specs/starting_an_actor.cs' title='Specification source'>starting_an_actor.cs</a></sup>
<!-- endSpec -->

## Identity and Placement

Every actor has a Uri identity, `actor://{name}/{id}`, or `actor://{name}/{tenant}/{id}` for an actor that belongs to a
tenant. The same id in two different tenants is two different actors.

The actor's slot is a hash of that whole identity, so a tenant's actors spread out over the whole cluster. If you'd
rather keep all of a tenant's actors on the same node (each one still in its own mailbox), opt in with
`[Actor("device", TenantPlacement = true)]`.

### Placing Related Actors Together <Badge type="tip" text="7.5" /> {#placing-related-actors-together}

An actor type can be placed by a key worked out from its id instead of by its whole identity, so related actors share a
slot, and a message from one to another is handled on the same node:

```cs
opts.UseActors(actors =>
{
    actors.GlobalPartitioned(t => t.UseShardedPostgresqlQueues("actors", 16));

    // An order line, "order-123/line-4", lives in the slot of its order, "order-123"
    actors.ForActor<OrderLine>(x => x.PlaceWith<PurchaseOrder>(id => id.Split('/')[0]));

    // Every actor of any type placed by the key "order" with the same key shares a slot
    actors.ForActor<Shipment>(x => x.PlaceBy("order", id => id.Split('/')[0]));
});
```

* `PlaceWith<T>(id => ...)` works out the id of an actor of type `T` and places the actor wherever that one is placed.
  Both types have to be on the same topology, and `T` can't itself be placed with another type. The host refuses to
  start otherwise
* `PlaceBy(name, id => ...)` places the actor by a key under that name. Two actor types placed by the same name and key
  share a slot
* The key is worked out from the id on every node, so a message is still routed without a lookup, and the registry
  finds each actor in its slot as before. Each actor still has a mailbox of its own
* An actor type can't be placed both by its tenant and by a key
* The placement, `with:purchase-order` or `key:order`, is part of [the topology's layout](#nodes-agree-on-a-topologys-layout),
  and is shown in the service capabilities. Changing it needs every node stopped

Preferring the newest nodes during a rolling deploy isn't offered yet.

<!-- spec: Placing actors by a key -->
**Rule: An actor placed with an actor of another type lives in that actor's slot**

*the lines of an order live in the slot of the order*

- **Given** `OpenPurchaseOrder(OrderId: "order-123")` has already been received
- **When** `AddOrderLine(LineId: "order-123/line-4")` is received
- **And** `AddOrderLine(LineId: "order-123/line-7")` is received
- **And** `AddOrderLine(LineId: "order-123/line-9")` is received
- **Then** the `purchase-order order-123, order-line order-123/line-4, order-line order-123/line-7, order-line order-123/line-9` are held in memory in one slot

**Rule: Actors placed by the same key always share a slot**

*shipments placed by the order key share a slot*

- **When** `PlanShipment(ShipmentId: "order-555/ship-1")` is received
- **And** `PlanShipment(ShipmentId: "order-555/ship-2")` is received
- **And** `PlanShipment(ShipmentId: "order-555/ship-3")` is received
- **Then** the `shipment order-555/ship-1, shipment order-555/ship-2, shipment order-555/ship-3` are held in memory in one slot

*actors of different orders are spread over the slots*

- **Given** a shipment is planned for each of the orders order-1 to order-12
- **Then** the shipments of the twelve orders are spread over more than one slot

**Rule: The registry still finds actors that are placed by a key**

*the registry finds each line in the slot of its order*

- **Given** `OpenPurchaseOrder(OrderId: "order-321")` has already been received
- **And** `AddOrderLine(LineId: "order-321/line-1")` has already been received
- **And** `AddOrderLine(LineId: "order-321/line-2")` has already been received
- **Then** the registry names one slot for the `purchase-order order-321, order-line order-321/line-1, order-line order-321/line-2`

**Rule: Every node agrees on how an actor type is placed: its placement is recorded in the topology's layout**

*the placement is described and recorded in the layout*

- **Then** the `OrderLine` actor type is described as placed by `with:purchase-order`
- **And** the `Shipment` actor type is described as placed by `key:order`
- **And** the topology's layout records `order-line=with:purchase-order` and `shipment=key:order`

**Rule: An actor type can only be placed with an actor type on the same topology**

*placing a type with one on another topology is refused at startup*

- **When** a service starts in which order lines have slots of their own, and are placed with their orders
- **Then** the service is refused at startup because the type it is placed with `is on another topology`

**Rule: An actor type can only be placed with an actor type that is not itself placed with another one**

*a shipment placed with an order line that is placed with its order is refused at startup*

- **When** a service starts `with Shipment placed with OrderLine, and OrderLine placed with PurchaseOrder`
- **Then** the service refuses to start: `which is itself placed with another actor type`

*an order line placed with a shipment that is placed with its order is refused at startup*

- **When** a service starts `with OrderLine placed with Shipment, and Shipment placed with PurchaseOrder`
- **Then** the service refuses to start: `which is itself placed with another actor type`

<sup>Specification: <a href='https://github.com/JasperFx/wolverine/blob/main/src/Testing/ActorTests/Specs/placing_actors_by_a_key.cs' title='Specification source'>placing_actors_by_a_key.cs</a></sup>
<!-- endSpec -->

<!-- spec: Several actors on a cluster of two nodes/an order line reaches its order without leaving the node -->
**Rule: A message between actors that share a slot never leaves the node**

*an order line reaches its order without leaving the node*

- **Given** `OpenPurchaseOrder(OrderId: #theOrder)` has been sent from node `one`
- **And** `AddOrderLine(LineId: "#theOrder/line-4")` has been sent from node `one`
- **When** `PackOrderLine(LineId: "#theOrder/line-4")` is sent from node `one`
- **Then** the order `#theOrder` knows that its line `#theOrder/line-4` was packed
- **And** the message was handed to its actor on the same node, without going through the slot's queue

<sup>Specification: <a href='https://github.com/JasperFx/wolverine/blob/main/src/Testing/ActorTests/Specs/TwoNodes/several_actors_on_two_nodes.cs' title='Specification source'>several_actors_on_two_nodes.cs</a></sup>
<!-- endSpec -->

<!-- spec: Several actors on a cluster of two nodes/every sender works out the same slot without a lookup -->
**Rule: The slot of an actor is worked out from its identity alone, on every node**

*every sender works out the same slot without a lookup*

- **Given** `OpenPurchaseOrder(OrderId: #theOrder)` has been sent from node `one`
- **And** `AddOrderLine(LineId: "#theOrder/line-4")` has been sent from node `two`
- **And** `PackOrderLine(LineId: "#theOrder/line-4")` has been sent from node `one`
- **When** `PackOrderLine(LineId: "#theOrder/line-4")` is sent from node `two`
- **Then** the order line `#theOrder/line-4` was packed `2` times
- **And** the `OrderLine` `#theOrder/line-4` is held in memory on node `one`, and on no other

<sup>Specification: <a href='https://github.com/JasperFx/wolverine/blob/main/src/Testing/ActorTests/Specs/TwoNodes/several_actors_on_two_nodes.cs' title='Specification source'>several_actors_on_two_nodes.cs</a></sup>
<!-- endSpec -->

### Changes That Need Every Node Stopped {#changes-that-need-every-node-stopped}

Every node works out an actor's slot by itself, from the actor's identity and the number of slots. That means a few
changes can't be rolled out one node at a time. For as long as
old and new nodes run side by side, they'd send the same actor's messages to different slots, and two nodes could each
load that actor:

* The number of slots in an actor topology
* `TenantPlacement` on an actor type, or its `PlaceBy()` or `PlaceWith<T>()` placement
* Moving an actor type onto slots of its own with `ForActor<T>(x => x.GlobalPartitioned(...))`, or back again
* The alias in `[Actor("...")]`. The alias is part of every actor's identity, so on top of the above, the registry rows
  and reminders already stored under the old alias are left behind

For any of these, let the slot queues empty out, stop every node, deploy, and start again. A message still sitting in
a slot's queue was put there by the old layout. If you do get it wrong, the optimistic concurrency check still keeps
two copies of an actor from overwriting each other's state, but that actor's messages are no longer handled in one
place, in order. Since Wolverine 7.5 a starting node checks itself against the layout the other nodes use, see below.

### Nodes Agree on a Topology's Layout <Badge type="tip" text="7.5" /> {#nodes-agree-on-a-topologys-layout}

Wolverine records the layout of every actor topology in the message store: its slot count, the version of the hashing
that places an identity in a slot, and how each actor type on it is placed (by its whole identity, by its tenant, by a key,
or with another actor type). The first node to start records it. Every node after that checks itself against the record
as it starts, before any of its
slots can start:

* A node that agrees starts as usual. A node that adds an actor type agrees too, since a new type moves no actor, and the
  type is added to the record
* A node that disagrees while another node is alive starts anyway and logs an error that names the topology and what
  differs, such as "12 slots where 8 are recorded". The record isn't changed
* With `actors.RefuseLayoutMismatch = true`, that node doesn't start at all: its startup fails with the same message
* A node that disagrees while no other node is alive is the deliberate change described above. It records its own layout
  and logs a warning. A node in Solo mode is the only node there is, so it always does this

A node counts as alive while its last health check is newer than `Durability.StaleNodeTimeout`, so a node that crashed
within that time still counts. Renaming an actor type's alias isn't caught: the old and the new alias are simply two
different actor types. The check reads and writes a `wolverine_actor_layouts` table on the relational stores, and a
document of its own on RavenDB and CosmosDB. If the record can't be read, the node logs a warning and starts without the
check.

Changing a layout while keeping the messages waiting in the old slots (a "relayout" step) isn't offered yet.

<!-- spec: Nodes agree on an actor topology's layout -->
**Rule: The first node to start with a layout records it**

*the first node records the layout of the topology*

- **When** a node starts with `8` slots on the topology
- **Then** the node has started
- **And** the recorded layout is `8` slots, with the placement `device=identity;sensor=identity`

**Rule: A node that agrees with the recorded layout starts as usual**

*a single node restarting with the same layout is unaffected*

- **Given** a node started with `8` slots on the topology, and has stopped
- **When** a node starts with `8` slots on the topology
- **Then** the node has started
- **And** nothing is logged about the layout
- **And** the recorded layout is `8` slots, with the placement `device=identity;sensor=identity`

*a second node with the same layout joins*

- **Given** a node runs with `8` slots on the topology
- **When** a node starts with `8` slots on the topology
- **Then** the node has started
- **And** nothing is logged about the layout

**Rule: A node that adds an actor type agrees with the recorded layout, and the type is added to it**

*a node that adds an actor type joins*

- **Given** a node runs with `8` slots on the topology, and devices but no sensors
- **When** a node starts with `8` slots on the topology
- **Then** the node has started
- **And** nothing is logged about the layout
- **And** the recorded layout is `8` slots, with the placement `device=identity;sensor=identity`

**Rule: A node that disagrees with the recorded layout while another node is alive starts, and logs an error**

*a node with a different slot count starts and logs an error*

- **Given** a node runs with `8` slots on the topology
- **When** a node starts with `12` slots on the topology
- **Then** the node has started
- **And** an error is logged that names `'layout'` and says `12 slots where 8 are recorded`
- **And** the recorded layout is `8` slots, with the placement `device=identity;sensor=identity`

**Rule: With RefuseLayoutMismatch, a node that disagrees with the recorded layout while another node is alive does not start**

*a node with a different slot count refuses*

- **Given** a node runs with `8` slots on the topology
- **When** a node that refuses a layout it disagrees with starts with `12` slots on the topology
- **Then** the node did not start, and its failure names `'layout'` and says `12 slots where 8 are recorded`
- **And** the recorded layout is `8` slots, with the placement `device=identity;sensor=identity`

*a node that moves a type onto slots of its own refuses*

- **Given** a node runs with `8` slots on the topology
- **When** a node that refuses a layout it disagrees with starts with the sensors on 4 slots of their own
- **Then** the node did not start, and its failure names `'layout'` and says `actor type 'sensor' placed on topology 'sensors'`

*a node that places a type by a key when the others do not refuses*

- **Given** a node runs with `8` slots on the topology
- **When** a node that refuses a layout it disagrees with starts with the sensors placed by the key 'site'
- **Then** the node did not start, and its failure names `'layout'` and says `actor type 'sensor' placed by key:site where placement by identity is recorded`

**Rule: A node that disagrees with the recorded layout while no other node is alive records its own, and logs a warning**

*a node with a new layout records it when every other node is stopped*

- **Given** a node started with `8` slots on the topology, and has stopped
- **When** a node starts with `12` slots on the topology
- **Then** the node has started
- **And** a warning is logged that names `'layout'` and says `12 slots where 8 are recorded`
- **And** the recorded layout is `12` slots, with the placement `device=identity;sensor=identity`

**Rule: LATER (9.4): the layout is changed deliberately, with every other node stopped**

*the change of layout is refused while another node is alive* (planned, not built yet)

- **Given** two running nodes whose actors live on a topology of 8 slots, recorded as 8 slots
- **When** the deliberate change of that topology to 12 slots is asked for
- **Then** the change is refused, because another node is alive
- **And** the recorded layout is still 8 slots

**Rule: LATER (9.4): a deliberate change of layout loses no actor and no reminder**

*every actor and reminder is found by its new slot after the change* (planned, not built yet)

- **Given** every node is stopped
- **And** 100 devices are registered on a topology recorded as 8 slots, each with a reminder due in 15 minutes
- **When** the topology is deliberately changed to 12 slots, a node starts, and 15 minutes pass
- **Then** each device is held in memory in the slot its identity gives among 12
- **And** each device handles its reminder once

**Rule: LATER (9.4): a deliberate change of layout loses no message waiting in the old slots**

*messages waiting in the old slots are not lost* (planned, not built yet)

- **Given** every node is stopped
- **And** 50 numbered readings for devices are still waiting, unhandled, in the slots of a topology recorded as 8 slots
- **When** the topology is deliberately changed to 12 slots, and a node starts
- **Then** every one of the 50 readings is handled exactly once, by the device it was sent to

<sup>Specification: <a href='https://github.com/JasperFx/wolverine/blob/main/src/Testing/ActorTests/Specs/nodes_agree_on_a_topology_layout.cs' title='Specification source'>nodes_agree_on_a_topology_layout.cs</a></sup>
<!-- endSpec -->

### Keeping Slots to Some Nodes <Badge type="tip" text="7.5" /> {#keeping-slots-to-some-nodes}

By default the leader spreads every slot evenly over the live nodes, and doesn't care what a node can do. When some work
needs something only some of your nodes have, such as the memory or the file share an import needs, give those nodes a
label and keep the actor type's own slots to them:

```cs
// On the nodes that can run imports, usually read from deployment configuration
// (Wolverine__Durability__NodeLabels__0=imports)
opts.Durability.NodeLabels.Add("imports");
```

<!-- snippet: sample_actor_slots_only_on_labelled_nodes -->
<a id='snippet-sample_actor_slots_only_on_labelled_nodes'></a>
```cs
actors.ForActor<Importer>(x => x
    .GlobalPartitioned(t => t.UseShardedPostgresqlQueues("imports", ImportSlots))
    .OnlyOnNodesWith("imports"));
```
<sup><a href='https://github.com/JasperFx/wolverine/blob/main/src/Testing/ActorTests/Specs/TwoNodes/slots_kept_to_labelled_nodes.cs#L98-L104' title='Snippet source file'>snippet source</a> | <a href='#snippet-sample_actor_slots_only_on_labelled_nodes' title='Start of snippet'>anchor</a></sup>
<!-- endSnippet -->

`OnlyOnNodesWith()` is on the topology itself too (`t.OnlyOnNodesWith("imports")` inside any `GlobalPartitioned(...)`),
so it works for the default actor topology and for global partitioned topologies that have nothing to do with actors.
A node needs every label you name. Labels are compared trimmed and in lower case.

* The leader spreads the slots evenly over the labelled nodes only, and moves a slot off a node without the labels.
* When no live node carries the labels, the slots stay unassigned, and their actors don't run anywhere else. The leader
  logs a warning, and each slot's agent in the assignment grid says why with `UnplacedReason.NoNodeWithLabels`, which is
  what CritterWatch shows. The slots start on the first labelled node that joins.
* A slot an operator pinned to a node number stays there, labels or not.
* A node of a Wolverine older than 7.5 has no labels, so a leader on 7.5 never gives it these slots. While an older node
  still leads during a rolling upgrade, the slots are spread without looking at labels.

::: tip Why new labels, and not `NodeWorkloads`
`Durability.Workloads` (`NodeWorkloads`) is a fixed set of flags for the work Wolverine itself splits between tiers
(messaging, durability, projections), and an application can't add a word to it. A label is the application's own word.
It travels to the leader the way the workloads do, as a marker in the node's capabilities
(`wolverine://node-label/imports`), so no node table changes on any store. `CapacityAwareAssignment` doesn't help here
either: it places agents by how loaded a node says it is, not by what the node is.
:::

<!-- spec: Slots kept to the nodes with a label -->
**Rule: A topology's slots run only on the nodes that carry its labels**

*the import slots all run on the one node labelled for imports*

- **Given** node `one` has started, labelled `imports`
- **And** node `two` has started, labelled `nothing`
- **When** node `three` starts, labelled `nothing`
- **Then** node `one` owns `4` of the 4 import slots
- **And** node `two` owns `0` of the 4 import slots
- **And** node `three` owns `0` of the 4 import slots

<sup>Specification: <a href='https://github.com/JasperFx/wolverine/blob/main/src/Testing/ActorTests/Specs/TwoNodes/slots_kept_to_labelled_nodes.cs' title='Specification source'>slots_kept_to_labelled_nodes.cs</a></sup>
<!-- endSpec -->

<!-- spec: Slots kept to the nodes with a label, when no such node is alive -->
**Rule: With no live node carrying a topology's labels, its slots stay unassigned, and that is reported**

*with no labelled node alive the slots stay unassigned and that is reported*

- **Given** node `one` has started, labelled `imports`
- **And** node `two` has started, labelled `nothing`
- **And** node `one` owns `4` of the 4 import slots
- **When** node `one` stops
- **Then** the leader reports `4` slots that no live node labelled `imports` can run
- **And** node `two` owns `0` of the 4 import slots

<sup>Specification: <a href='https://github.com/JasperFx/wolverine/blob/main/src/Testing/ActorTests/Specs/TwoNodes/slots_kept_to_labelled_nodes.cs' title='Specification source'>slots_kept_to_labelled_nodes.cs</a></sup>
<!-- endSpec -->

<!-- spec: Slots kept to the nodes with a label, when a labelled node joins -->
**Rule: Slots waiting for a labelled node start on the first node with the labels that joins**

*the slots move to a labelled node when one starts*

- **Given** node `one` has started, labelled `nothing`
- **And** the leader reports `4` slots that no live node labelled `imports` can run
- **When** node `two` starts, labelled `imports`
- **Then** node `two` owns `4` of the 4 import slots
- **And** node `one` owns `0` of the 4 import slots

<sup>Specification: <a href='https://github.com/JasperFx/wolverine/blob/main/src/Testing/ActorTests/Specs/TwoNodes/slots_kept_to_labelled_nodes.cs' title='Specification source'>slots_kept_to_labelled_nodes.cs</a></sup>
<!-- endSpec -->

### Pinning and Pausing a Slot <Badge type="tip" text="7.0" /> {#pinning-and-pausing-a-slot}

You can't pin one actor to one node, and that's on purpose. An actor's slot is a function of its identity (or of its
tenant, with `TenantPlacement`), and every sender works out the slot from the identity without looking anything up, so
there's nowhere to record "this one actor lives over there". If you're coming from Orleans or Akka.NET, "move this actor
to that node" is probably one of the first things you'll ask for, and the answer in Wolverine is one level up: **a slot
can be pinned**.

Each slot is owned by its exclusive listener, which is an [agent](/tutorials/leader-election) like
any other, so you can pin a slot to a node or pause it exactly as you would any agent. The agent Uri of each slot is in
the actor type's `ActorDescriptor.Topology.SlotAgents` (it's `wolverine-listener://{transport}/{slot endpoint name}`):

```cs
var runtime = host.Services.GetRequiredService<IWolverineRuntime>();

var restrictions = new AgentRestrictions();

// Run the first imports slot on node 3, say the one with the big disk
restrictions.PinAgent(new Uri("wolverine-listener://postgresql/imports1"), 3);

// Or hold every actor in a slot still
// restrictions.PauseAgent(new Uri("wolverine-listener://postgresql/imports2"));

await runtime.Agents.ApplyRestrictionsAsync(restrictions, CancellationToken.None);
```

Pinning or pausing a slot does it to **every** actor in that slot, not just the one you were thinking of. If what you
want is "the imports run on that node", give the actor type slots of its own with `ForActor<T>(x => x.GlobalPartitioned(...))`,
as `ImportActor` gets in the configuration at the top of this page, and pin those slots: nothing else lives in them.

To see where an actor is right now, `IActorRegistry.FindAsync()` returns an `ActorSnapshot` whose `OwningNodeNumber` is
the assigned number of the node that owns the actor's slot, read from the agent assignments Wolverine persists with
the nodes. It's null while the slot isn't assigned to any node, and outside of `Balanced` mode.
For a whole page of actors at once, see [`QuerySnapshotsAsync()`](#listing-finding-and-counting-actors) <Badge type="tip" text="7.0" />.

::: warning
An actor's slot has to depend only on its identity, or two nodes could load the same actor. Wolverine sets the
`GroupId` of every message to an actor itself, and refuses a message to an actor that was sent with a different
`GroupId` of its own.
:::

#### A Pin That Survives a Restart <Badge type="tip" text="7.5" /> {#a-pin-that-survives-a-restart}

A pin to a node number doesn't survive that node restarting. A restarted node usually comes back under a new number, and
the leader drops a pin whose node number is gone. Pin the slot to a [node label](#keeping-slots-to-some-nodes) instead:

```cs
// Node "big-disk" carries opts.Durability.NodeLabels.Add("big-disk")
restrictions.PinAgentToNodeLabel(new Uri("wolverine-listener://postgresql/imports1"), "big-disk");
await runtime.Agents.ApplyRestrictionsAsync(restrictions, CancellationToken.None);
```

The slot goes to a live node with the label, staying where it is if its node already has it. While no live node carries
the label, the pin waits: the slot runs nowhere else, and the leader reports it with `UnplacedReason.NoNodeWithLabels`.
When the node comes back, whatever its number, the slot goes back to it. `PinAgent()` and `PinAgentToNodeLabel()` replace
each other on the same slot, and `RemovePin()` removes either.

::: tip Why a pin names a label, and not a pin that waits for its node number
A node number belongs to one run of a process. A label is part of the node's configuration, so it's the same after a
restart, and on a replacement machine as well. A pin to a label is stored as an ordinary restriction row (its type is
`PinnedToLabel`, and the row's URI carries both the slot and the label), so no store's table changes. A node of a
Wolverine older than 7.5 can't read the row on any store: the relational stores fail on a restriction type they don't
know, and RavenDB and CosmosDB keep the type as a typed value an older node may fail to read. So pin to a label only once
every node runs 7.5.
:::

<!-- spec: A slot pinned to a node label -->
**Rule: A slot pinned to a node label is owned by a node with that label, even after it restarts under a new number**

*a pin survives its node restarting*

- **Given** node `one` has started, labelled `imports`
- **And** node `two` has started, labelled `big-disk`
- **And** an operator has pinned beacon slot `1` to the nodes labelled `big-disk`
- **And** node `two` owns beacon slot `1`
- **And** node `two` has stopped
- **And** the leader reports `1` slots that no live node labelled `big-disk` can run
- **When** node `two` starts, labelled `big-disk`
- **Then** node `two` owns beacon slot `1`
- **And** beacon slot `1` is still pinned to the nodes labelled `big-disk`

<sup>Specification: <a href='https://github.com/JasperFx/wolverine/blob/main/src/Testing/ActorTests/Specs/TwoNodes/slots_kept_to_labelled_nodes.cs' title='Specification source'>slots_kept_to_labelled_nodes.cs</a></sup>
<!-- endSpec -->

## How the State Is Kept

The first message for an actor loads it from storage like any saga. After that, the node that owns the actor keeps it
in memory, and the next message runs against that copy. The state is still saved on every message, so the database
always has the latest state.

The saga storage's optimistic concurrency check is what keeps two copies of one actor from ever overwriting each
other. That's why Wolverine refuses an actor type at startup if its storage doesn't have one:

* The lightweight saga tables for PostgreSQL, SQL Server and MySQL always check the saga's version
* A Marten, Polecat or Fisher document actor must implement `JasperFx.IRevisioned`
* An [actor stored through EF Core](#actors-in-ef-core) must have a concurrency token mapped on its entity type, such as
  `Version` with `.IsConcurrencyToken()` <Badge type="tip" text="7.0" />
* An [event-sourced actor](#event-sourced-actors) always checks its stream version
* The lightweight saga tables for Oracle <Badge type="tip" text="7.5" /> check the saga's version just the same
* A RavenDB actor <Badge type="tip" text="7.5" /> saves against the change vector of the document it was last read or
  saved at, and a CosmosDB actor <Badge type="tip" text="7.5" /> against its ETag. Neither needs anything on the actor
  type. See [Actors in RavenDB and CosmosDB](#actors-in-ravendb-and-cosmosdb)

An event-sourced actor needs an event store, Marten, Polecat or Fisher, so one in an application without one is refused
at startup too, whether or not it's also mapped in a `DbContext`: EF Core can't hold an event-sourced actor.

<!-- spec: Actor types refused at startup -->
**Rule: An actor type is refused at startup when its storage has no optimistic concurrency check: a Marten document actor must implement IRevisioned**

*a marten document actor without a revision is refused*

- **When** a service starts `with Ledger, an actor kept as a Marten document that does not implement IRevisioned`
- **Then** the service refuses to start: `Add IRevisioned to the actor type so a stale copy of it cannot overwrite a newer one`

**Rule: Actors are opt-in: an application with an actor type that never calls UseActors() is refused at startup**

*an actor type without use actors is refused*

- **When** a service starts `with Turnstile, an actor type, and no call to UseActors()`
- **Then** the service refuses to start: `actors are not turned on. Call opts.UseActors(...)`

**Rule: Actors are placed on slots that one node owns at a time, so a durability mode that runs no slot owners is refused at startup**

*a durability mode that cannot own slots is refused*

- **When** a service starts `in MediatorOnly mode with Turnstile, an actor type, and UseActors()`
- **Then** the service refuses to start: `Durability.Mode MediatorOnly runs none. Run this host in Solo or Balanced mode`

**Rule: An event-sourced actor needs an event store, so one with none, mapped in a DbContext or not, is refused at startup**

*an event sourced actor through ef core is refused*

- **When** a service starts `with Tally, an event-sourced actor mapped in a DbContext, and no event store`
- **Then** the service refuses to start: `it is event sourced, and its storage`

**Rule: An actor type that cannot be paused cannot have a failure budget, which parks an actor by pausing it**

*a failure budget on a type that cannot be paused is refused*

- **When** a service starts `with Ledger, an actor type declared with Pausable = false, given a failure budget`
- **Then** the service refuses to start: `is declared with [Actor(Pausable = false)], so it cannot be parked`

<sup>Specification: <a href='https://github.com/JasperFx/wolverine/blob/main/src/Testing/ActorTests/Specs/actor_types_refused_at_startup.cs' title='Specification source'>actor_types_refused_at_startup.cs</a></sup>
<!-- endSpec -->

If a message for an actor fails for any reason, Wolverine throws away the copy in memory, and the retry (or the next
message) loads the actor from the database again. If something outside the actor's mailbox changed the actor, the
version check fails, the stale copy is thrown away, and Wolverine retries the message once against a fresh load. Other
failures aren't retried by default, except when the message failed while its node
[didn't know whether it still owned the actor](#a-node-that-was-out-of-touch) <Badge type="tip" text="7.5" />. It then
runs once more.

Completing an actor makes the same check <Badge type="tip" text="7.5" />. A message that calls `MarkCompleted()` on a
stale copy is retried once against a fresh load, so nothing another node saved to the actor in the meantime is lost, and
it isn't completed twice. If another node has completed the actor already, the message goes to your `NotFound` method,
or fails with an `UnknownSagaException` if you don't have one, and the actor doesn't come back. Before 7.5, actors in the
lightweight saga tables, in Marten, Polecat and Fisher documents and in CosmosDB could lose a change, be completed twice
or come back that way. A saga that isn't an actor works as it always has: it's loaded by the message that completes it.

<!-- spec: Completing an actor two nodes own -->
**Rule: An actor is completed only by a copy of it that is up to date**

*completing an actor does not lose what the other node saved*

- **Given** `OpenAuction(AuctionId: #theAuction, ClosesInSeconds: 3600)` has already been received
- **And** `PlaceBid(AuctionId: #theAuction, Amount: 100)` has already been received
- **And** the other node has taken a bid of `250` for the auction `#theAuction`, which this node does not know
- **When** `WithdrawAuction(AuctionId: #theAuction)` is received
- **Then** the highest bidder of the withdrawn auction `#theAuction` was the one who bid `250`
- **And** the auction `#theAuction` is not stored any more

**Rule: An actor that is completed stays completed**

*an actor the other node completed does not come back*

- **Given** `OpenAuction(AuctionId: #theAuction, ClosesInSeconds: 3600)` has already been received
- **And** `PlaceBid(AuctionId: #theAuction, Amount: 100)` has already been received
- **And** the other node has closed the auction `#theAuction`, which this node does not know
- **When** `PlaceBid(AuctionId: #theAuction, Amount: 300)` is received
- **Then** the bid of `300` for the auction `#theAuction` was refused, because there is no such auction
- **And** the auction `#theAuction` is not stored any more

<sup>Specification: <a href='https://github.com/JasperFx/wolverine/blob/main/src/Testing/ActorTests/Specs/completing_an_actor_two_nodes_own.cs' title='Specification source'>completing_an_actor_two_nodes_own.cs</a></sup>
<!-- endSpec -->

That one retry, on the first attempt, is the only error handling Wolverine adds to an actor's messages, apart from an
[ask](#asking-an-actor-through-its-mailbox), whose failure goes back to the caller. After it, your
own error handling for a `ConcurrencyException` decides, as it does for any other message. Without a rule of your own,
a message that loses its version check a second time is dead-lettered. Attempts are counted across all rules, so a
message that already failed once for another reason does not get the actor's own retry. Before 7.5, the actor's retry
hid your own rules for a `ConcurrencyException`, and a second conflict was always dead-lettered.

<!-- Jeremy to review -->
That goes for an unreachable database too. Wolverine doesn't retry an actor's message because a connection dropped, so
without a rule of your own a short outage sends it to the dead letter queue after one attempt, and an actor that drives
itself stops there. See [Actors and an Unreachable Database](/guide/durability/actor-error-handling) for the rule to
add. <Badge type="tip" text="7.5" />

<!-- spec: An actor's version conflicts -->
**Rule: After an actor's own retry for a version conflict, the application's own error handling decides**

*a message that loses once is handled on its second attempt*

- **Given** `InstallTurnstile(TurnstileId: #theTurnstile)` has already been received
- **And** another writer saves the turnstile `#theTurnstile` first, `1` time(s) in a row
- **When** `PassTurnstile(TurnstileId: #theTurnstile)` is received
- **Then** `PassTurnstile` is attempted `2` times
- **And** the turnstile `#theTurnstile` has counted `1` passage(s)

*a message that loses twice is retried by the application rule*

- **Given** `InstallTurnstile(TurnstileId: #theTurnstile)` has already been received
- **And** another writer saves the turnstile `#theTurnstile` first, `2` time(s) in a row
- **When** `PassTurnstile(TurnstileId: #theTurnstile)` is received
- **Then** `PassTurnstile` is attempted `3` times
- **And** no `PassTurnstile` is dead-lettered
- **And** the turnstile `#theTurnstile` has counted `1` passage(s)

*a message that outlasts the application rule is dead lettered*

- **Given** `InstallTurnstile(TurnstileId: #theTurnstile)` has already been received
- **And** another writer saves the turnstile `#theTurnstile` first, `10` time(s) in a row
- **When** `PassTurnstile(TurnstileId: #theTurnstile)` is received
- **Then** `PassTurnstile` is attempted `6` times
- **And** `PassTurnstile` is dead-lettered for `ConcurrencyException`
- **And** the turnstile `#theTurnstile` has counted `0` passage(s)

**Rule: Without a rule of the application's own, a message that loses its version check a second time is dead-lettered**

*a message that loses twice without an application rule is dead lettered*

- **Given** `InstallTurnstile(TurnstileId: #theTurnstile)` has already been received
- **And** another writer saves the turnstile `#theTurnstile` first, `2` time(s) in a row
- **When** `PassTurnstile(TurnstileId: #theTurnstile)` is received
- **Then** `PassTurnstile` is attempted `2` times
- **And** `PassTurnstile` is dead-lettered for `ConcurrencyException`
- **And** the turnstile `#theTurnstile` has counted `0` passage(s)

*a message that loses once without an application rule is still handled*

- **Given** `InstallTurnstile(TurnstileId: #theTurnstile)` has already been received
- **And** another writer saves the turnstile `#theTurnstile` first, `1` time(s) in a row
- **When** `PassTurnstile(TurnstileId: #theTurnstile)` is received
- **Then** `PassTurnstile` is attempted `2` times
- **And** no `PassTurnstile` is dead-lettered
- **And** the turnstile `#theTurnstile` has counted `1` passage(s)

<sup>Specification: <a href='https://github.com/JasperFx/wolverine/blob/main/src/Testing/ActorTests/Specs/an_actors_version_conflicts.cs' title='Specification source'>an_actors_version_conflicts.cs</a></sup>
<!-- endSpec -->

The same rules as specifications, where `Device` is an actor that keeps every reading it is sent:

<!-- spec: An actor keeps its state -->
**Rule: An actor handles its own messages one at a time, in the order they were sent**

*readings are handled in the order they were sent*

- **Given** `RegisterDevice(DeviceId: #theDevice)` has already been received
- **When** the readings 20.5, 21 and 21.5 are sent to the device, one after another
- **Then** the device `#theDevice` has handled the readings `20.5, 21, 21.5`, in that order

**Rule: An actor's state is saved on every message, and the actor stays in memory between messages**

*the state is saved and the actor stays in memory*

- **Given** `RegisterDevice(DeviceId: #theDevice)` has already been received
- **When** `DeviceReading(DeviceId: #theDevice, Value: 20.5)` is received
- **Then** the device `#theDevice` has handled the readings `20.5`, in that order
- **And** the `Device` `#theDevice` is held in memory
- **And** the `Device` `#theDevice` is registered as `Active`

**Rule: An actor dropped from memory is loaded again by its next message**

*an actor dropped from memory is loaded by its next message*

- **Given** `RegisterDevice(DeviceId: #theDevice)` has already been received
- **And** `DeviceReading(DeviceId: #theDevice, Value: 20.5)` has already been received
- **When** an operator drops the `Device` `#theDevice` from memory
- **Then** the `Device` `#theDevice` is not held in memory
- **And** the `Device` `#theDevice` is registered as `Passivated`
- **When** `DeviceReading(DeviceId: #theDevice, Value: 21)` is received
- **Then** the device `#theDevice` has handled the readings `20.5, 21`, in that order
- **And** the `Device` `#theDevice` is held in memory

<sup>Specification: <a href='https://github.com/JasperFx/wolverine/blob/main/src/Testing/ActorTests/Specs/an_actor_keeps_its_state.cs' title='Specification source'>an_actor_keeps_its_state.cs</a></sup>
<!-- endSpec -->

<!-- Jeremy to review -->
::: warning
The copy in memory is thrown away after any failed message, when the actor is passivated, and when its slot moves to
another node. Anything you keep on an actor that isn't saved with its state -- a field your serializer skips, a cached
lookup -- is gone at that point, without any error. A plain saga shows you that mistake on the very next message,
because it's loaded from storage every time. An actor can run for days before it does. Keep everything the actor
needs in the state that gets saved, or rebuild it in [`OnActivated`](#onactivated-and-onpassivating) each time the
actor comes into memory.
:::

<!-- spec: Members that are not saved with an actor's state -->
**Rule: A member that is not saved keeps its value for as long as the actor stays in memory**

*an unsaved member is kept while the actor stays in memory*

- **Given** `InstallGauge(GaugeId: #theGauge)` has already been received
- **And** `RecordPressure(GaugeId: #theGauge, Value: 20.5)` has already been received
- **When** `NoteLastSeen(GaugeId: #theGauge)` is received
- **Then** the gauge `#theGauge` wrote down `20.5` as the pressure it last saw

**Rule: A member that is not saved is lost when a failed message throws the copy in memory away**

*an unsaved member is lost after a failed message*

- **Given** `InstallGauge(GaugeId: #theGauge)` has already been received
- **And** `RecordPressure(GaugeId: #theGauge, Value: 20.5)` has already been received
- **When** `JamGauge(GaugeId: #theGauge)` is received
- **Then** the act is retried and succeeds
- **And** the gauge `#theGauge` wrote down `nothing` as the pressure it last saw

**Rule: A member that is not saved is lost when the actor is dropped from memory**

*an unsaved member is lost on passivation*

- **Given** `InstallGauge(GaugeId: #theGauge)` has already been received
- **And** `RecordPressure(GaugeId: #theGauge, Value: 20.5)` has already been received
- **And** an operator has dropped the `Gauge` `#theGauge` from memory
- **When** `NoteLastSeen(GaugeId: #theGauge)` is received
- **Then** the gauge `#theGauge` wrote down `nothing` as the pressure it last saw

**Rule: A member that is not saved is lost when the actor's slot changes owner**

*an unsaved member is lost when the slot changes owner*

- **Given** `InstallGauge(GaugeId: #theGauge)` has already been received
- **And** `RecordPressure(GaugeId: #theGauge, Value: 20.5)` has already been received
- **And** this node has given up the slot of the `Gauge` `#theGauge`
- **And** the slot of the `Gauge` `#theGauge` has its next owner
- **When** `NoteLastSeen(GaugeId: #theGauge)` is received
- **Then** the gauge `#theGauge` wrote down `nothing` as the pressure it last saw

<sup>Specification: <a href='https://github.com/JasperFx/wolverine/blob/main/src/Testing/ActorTests/Specs/members_that_are_not_saved.cs' title='Specification source'>members_that_are_not_saved.cs</a></sup>
<!-- endSpec -->

### `OnActivated` and `OnPassivating` <Badge type="tip" text="7.5" /> {#onactivated-and-onpassivating}

Sometimes an actor needs something in memory that isn't its state: a price list it looks things up in, a parsed model,
a connection to a device. You don't want to save any of that with the actor, and you don't want to build it again for
every message either. For that, give the actor an `OnActivated` method. Wolverine finds it by name, the way it finds
`Start` and `Handle`, and calls it each time a copy of the actor comes into memory, before the next message that copy
handles. `OnPassivating` is its counterpart for when the actor leaves memory:

<!-- snippet: sample_actor_on_activated -->
<a id='snippet-sample_actor_on_activated'></a>
```cs
[Actor("kiosk")]
public class KioskActor : Actor
{
    public Guid Id { get; set; }
    public decimal Takings { get; set; }

    // Not part of the kiosk's state. A private field is never saved, whatever the storage
    private IReadOnlyDictionary<string, decimal>? _prices;

    public static KioskActor Start(OpenKiosk command) => new() { Id = command.KioskId };

    // Runs each time a copy of this kiosk comes into memory, before the next message that copy handles.
    // Its parameters are services, as a handler's are
    public async Task OnActivatedAsync(IKioskPriceList prices, CancellationToken cancellation)
    {
        _prices = await prices.ReadAsync(cancellation);
    }

    public void Handle(SellItem command)
    {
        // OnActivated has run on this copy by now, so the prices are there
        Takings += _prices![command.Item];
    }

    // Runs when the kiosk leaves memory in an orderly way. It's best effort: it never runs after a crash
    // or a failed message, so nothing here may be needed for the kiosk to be right
    public void OnPassivating()
    {
        _prices = null;
    }
}

public record OpenKiosk(Guid KioskId);

public record SellItem(Guid KioskId, string Item);
```
<sup><a href='https://github.com/JasperFx/wolverine/blob/main/src/Samples/DocumentationSamples/ActorSamples.cs#L430-L468' title='Snippet source file'>snippet source</a> | <a href='#snippet-sample_actor_on_activated' title='Start of snippet'>anchor</a></sup>
<!-- endSnippet -->

The two methods follow the conventions you know from handlers:

* They're public instance methods named `OnActivated` or `OnActivatedAsync`, and `OnPassivating` or
  `OnPassivatingAsync`. An actor type has at most one of each
* They return `void`, `Task` or `ValueTask`
* Their parameters are services from your application's container, plus a `CancellationToken` if you want one. An
  `ILogger` is the actor type's own logger. Wolverine generates the code that calls them, as it does for a handler,
  and `codegen preview` shows it beside your handlers
* Neither one gets the message. `OnActivated` doesn't know which message brought the actor into memory, and it would
  be a mistake to care

#### When `OnActivated` Runs

It runs once for every copy of the actor that comes into memory, in the actor's own turn, right before the first
message that copy handles. So it never runs beside one of the actor's messages, and a copy that stays in memory is
never activated a second time. An actor's copy comes into memory, and is activated before its next message, when:

* A message loads the actor from storage, because it was passivated or was never in memory on this node
* Its slot starts on a node and loads its registered actors. The load itself doesn't call `OnActivated`. The first
  message for each actor does, so a slot with ten thousand actors doesn't read ten thousand price lists as it starts
* A message failed. The copy in memory was thrown away, and the retry, or the next message, loads the actor again
* The actor's slot moved to another node
* A message is [invoked inline](#what-actors-don-t-do-yet) with `InvokeAsync()`, which runs against a copy of its
  own from storage

`Start` is the one exception. `Start` creates the actor, so it runs without `OnActivated`, and so does a
`StartOrHandle` method on the message that creates the actor. `OnActivated` runs before the new actor's next message.
If `Start` needs what `OnActivated` builds, build it there too.

With [`ReloadOnEveryMessage`](#testing-actors) on, no copy is kept, so `OnActivated` runs before every message. That
makes it a good way to find a member that `OnActivated` forgot to rebuild.

#### What `OnActivated` Can't Do

`OnActivated` prepares things in memory, and that's all. A load has no side effects, and it's repeated after every
eviction and every handover, so:

* **It can't send messages.** An `OnActivated` (or `OnPassivating`) method that returns something to cascade, or
  takes an `IMessageBus`, an `IMessageContext` or an `Envelope`, is refused at startup with an
  [InvalidActorException](/errors/invalid-actor-exception). Send messages from a handler
* **It shouldn't change the actor's saved state.** `OnActivated` saves nothing. But the message that follows saves
  the whole actor, so a change `OnActivated` made rides along with it if that message succeeds, and is gone if it
  fails. Leave saved state to the handlers
* **It doesn't share the message's transaction.** `OnActivated` gets a service scope of its own, so a `DbContext` or
  a Marten session it takes is not the one the handler gets. Use it to read

If `OnActivated` throws, that's the failure of the message that was about to be handled. The handler isn't called
against a half-prepared actor, the copy isn't kept in memory, and the message goes through its own
[error handling](/guide/handlers/error-handling) like any other failure. A retry loads the actor and runs
`OnActivated` again.

#### When `OnPassivating` Runs, and When It Doesn't

`OnPassivating` runs when the actor leaves memory in an orderly way:

* It sat idle past its type's `IdleTimeout`
* Its slot went over its [limit on loaded actors](#a-limit-on-the-actors-a-slot-keeps-in-memory)
* An operator dropped it from memory with `IActorRegistry.PassivateAsync()`
* The node gives its slot up, or the application stops. That's after the slot's mailboxes have drained and before the
  slot can start anywhere else

A passivation is the actor's own turn too. A message that arrives while `OnPassivating` runs waits for it, and then
loads the actor again.

::: warning
`OnPassivating` is best effort. Don't put anything in it that the actor needs to be right. It does **not** run when:

* The process crashes or is killed
* A failed message throws the copy in memory away, a failed version check included
* The node hangs and its slot [loses its fence](#a-node-that-hangs)
* The actor completes. Completing isn't passivation, so clean up in the handler that calls `MarkCompleted()`
* The copy was never activated: one its slot loaded that never got a message, or a new actor before its second message
* The node gives the slot up and `DurabilitySettings.DrainTimeout` runs out before every actor in the slot had its turn
:::

`OnPassivating` gets `OnPassivatingTimeout`, 5 seconds unless you change it. After that its `CancellationToken` is
cancelled and Wolverine stops waiting. A timeout or an exception is logged as a warning, and the actor leaves memory
all the same:

```cs
opts.UseActors(actors =>
{
    actors.GlobalPartitioned(t => t.UseShardedPostgresqlQueues("actors", 4));
    actors.OnPassivatingTimeout = 2.Seconds();
});
```

So anything `OnActivated` holds has to be safe to simply drop. `OnPassivating` is for being polite about it, like
closing a connection now rather than whenever the garbage collector gets to it.

#### Members That Aren't Saved

What keeps a member out of the actor's saved state depends on where the actor is stored:

| Storage | What isn't saved |
|---------|------------------|
| The lightweight saga tables | The actor is saved with System.Text.Json: a field, a property that isn't public, and a property with `[JsonIgnore]` |
| A Marten document, and the snapshot of an [event-sourced actor](#event-sourced-actors) | Whatever Marten's serializer leaves out. That's System.Text.Json unless you changed it, so the same three |
| A Polecat or Fisher document, and the snapshot of an event-sourced actor in either one | The same three as Marten. Both use System.Text.Json |
| RavenDB | A field that isn't public, and a property or field with Newtonsoft.Json's `[JsonIgnore]`. See the warning below |
| CosmosDB, with the client's own serializer | A field or property that isn't public, and one with Newtonsoft.Json's `[JsonIgnore]`. See the warning below |
| [EF Core](#actors-in-ef-core) | Whatever isn't mapped: a field, a property with `[NotMapped]`, or one you `Ignore()` in the model |

::: warning
The RavenDB and CosmosDB clients serialize with Newtonsoft.Json, not System.Text.Json. On an actor stored there,
`[System.Text.Json.Serialization.JsonIgnore]` does nothing and the property is saved. Use
`[Newtonsoft.Json.JsonIgnore]`. A public field is saved too, which System.Text.Json wouldn't do, and RavenDB saves even a
private property.
:::

A private field is the simplest choice. It needs no attribute, and none of these storages saves it. That's how the
kiosk above keeps its prices.

An event-sourced actor has one more thing going for it: only its events are its state, so a member that no `Apply`
method sets is never rebuilt from the stream. `OnActivated` is where it gets its value.

::: tip
[`CheckActorRoundTripAsync()`](#testing-actors) compares the public members of the copy in memory with what's in
storage, so a public `[JsonIgnore]` property that `OnActivated` fills shows up as a difference. Name it in `ignoring`.
A private field isn't compared. And in a unit test that calls a handler method on an actor you built yourself, nothing
calls `OnActivated` for you: call it first.
:::

<!-- spec: An actor's OnActivated method -->
**Rule: OnActivated runs each time a copy of the actor comes into memory, before the next message that copy handles**

*on activated runs before the message that loads the actor*

- **Given** the kiosk `#theKiosk` is open
- **And** the kiosk `#theKiosk` has sold a `coffee`
- **And** an operator has dropped the `Kiosk` `#theKiosk` from memory
- **When** `SellItem(KioskId: #theKiosk, Item: "tea")` is received
- **Then** the kiosk `#theKiosk`'s lifecycle methods and handlers ran in this order: `"OnActivated", "sold coffee", "OnPassivating", "OnActivated", "sold tea"`
- **And** the kiosk `#theKiosk` has stored the sales `coffee, tea`, and takings of `6.25`

*on activated runs for an actor its slot loaded when the slot started*

- **Given** the kiosk `#theKiosk` is open
- **And** the kiosk `#theKiosk` has sold a `coffee`
- **And** this node has given up the slot of the `Kiosk` `#theKiosk`
- **And** the slot of the `Kiosk` `#theKiosk` has its next owner
- **Then** the `Kiosk` `#theKiosk` is held in memory
- **When** `SellItem(KioskId: #theKiosk, Item: "tea")` is received
- **Then** the kiosk `#theKiosk`'s lifecycle methods and handlers ran in this order: `"OnActivated", "sold coffee", "OnPassivating", "OnActivated", "sold tea"`
- **And** the kiosk `#theKiosk` has stored the sales `coffee, tea`, and takings of `6.25`

*on activated runs again after a failed message threw the copy away*

- **Given** the kiosk `#theKiosk` is open
- **And** the kiosk `#theKiosk` has sold a `coffee`
- **When** `SellItem(KioskId: #theKiosk, Item: "anchovy")` is received
- **Then** `SellItem` is dead-lettered
- **When** `SellItem(KioskId: #theKiosk, Item: "tea")` is received
- **Then** the kiosk `#theKiosk`'s lifecycle methods and handlers ran in this order: `"OnActivated", "sold coffee", "OnActivated", "sold tea"`
- **And** the kiosk `#theKiosk` has stored the sales `coffee, tea`, and takings of `6.25`

*on activated runs on the copy an invoked message loads for itself*

- **Given** the kiosk `#theKiosk` is open
- **And** the kiosk `#theKiosk` has sold a `coffee`
- **When** `SellItem(KioskId: #theKiosk, Item: "tea")` is invoked
- **Then** the invoke succeeds
- **And** the kiosk `#theKiosk`'s lifecycle methods and handlers ran in this order: `"OnActivated", "sold coffee", "OnActivated", "sold tea"`
- **And** the kiosk `#theKiosk` has stored the sales `coffee, tea`, and takings of `6.25`

**Rule: OnActivated runs once for a copy: an actor that stays in memory is not activated again**

*on activated does not run again while the actor stays in memory*

- **Given** the kiosk `#theKiosk` is open
- **And** the kiosk `#theKiosk` has sold a `coffee`
- **When** `SellItem(KioskId: #theKiosk, Item: "tea")` is received
- **Then** the kiosk `#theKiosk`'s lifecycle methods and handlers ran in this order: `"OnActivated", "sold coffee", "sold tea"`

**Rule: Start creates an actor and runs without OnActivated, which runs before the new actor's next message**

*a new actor is activated before the first message after the one that created it*

- **When** `OpenKiosk(KioskId: #theKiosk)` is received
- **Then** nothing has run on the kiosk `#theKiosk` since it was opened: Start created it, and OnActivated waits for its next message
- **When** `SellItem(KioskId: #theKiosk, Item: "coffee")` is received
- **Then** the kiosk `#theKiosk`'s lifecycle methods and handlers ran in this order: `"OnActivated", "sold coffee"`

**Rule: OnActivated runs in the actor's own turn, so it never runs beside one of the actor's messages**

*no message is handled while on activated is running*

- **Given** the kiosk `#theKiosk` is open
- **And** the kiosk `#theKiosk`'s OnActivated takes `300` ms to read the price list
- **When** `SellItem(KioskId: #theKiosk, Item: "coffee")` and `SellItem(KioskId: #theKiosk, Item: "tea")` are sent to the kiosk, one after the other
- **Then** the kiosk `#theKiosk`'s lifecycle methods and handlers ran in this order: `"OnActivated", "sold coffee", "sold tea"`

**Rule: A failure in OnActivated is the failure of the message that follows: its handler is not called, and the copy is not kept**

*a message whose actor cannot be activated is not handled*

- **Given** the kiosk `#theKiosk` is open
- **And** the kiosk `#theKiosk` has sold a `coffee`
- **And** an operator has dropped the `Kiosk` `#theKiosk` from memory
- **And** the price list cannot be read the next `2` time(s) the kiosk `#theKiosk` is activated
- **When** `SellItem(KioskId: #theKiosk, Item: "tea")` is received
- **Then** `SellItem` is dead-lettered
- **And** the kiosk `#theKiosk`'s lifecycle methods and handlers ran in this order: `"OnActivated", "sold coffee", "OnPassivating", "OnActivated failed", "OnActivated failed"`
- **And** the kiosk `#theKiosk` has stored the sales `coffee`, and takings of `3.50`
- **And** the `Kiosk` `#theKiosk` is not held in memory

**Rule: A failure in OnActivated follows the message's own error handling: a retry loads the actor and runs OnActivated again**

*a retry after a failed on activated activates the actor again*

- **Given** the kiosk `#theKiosk` is open
- **And** the kiosk `#theKiosk` has sold a `coffee`
- **And** an operator has dropped the `Kiosk` `#theKiosk` from memory
- **And** the price list cannot be read the next `1` time(s) the kiosk `#theKiosk` is activated
- **When** `SellItem(KioskId: #theKiosk, Item: "tea")` is received
- **Then** the act is retried and succeeds
- **And** the kiosk `#theKiosk`'s lifecycle methods and handlers ran in this order: `"OnActivated", "sold coffee", "OnPassivating", "OnActivated failed", "OnActivated", "sold tea"`
- **And** the kiosk `#theKiosk` has stored the sales `coffee, tea`, and takings of `6.25`

**Rule: OnActivated saves nothing: a change it makes to the actor's saved state is gone when the message that follows fails**

*a state change made in on activated is not stored by the activation*

- **Given** the kiosk `#theKiosk` is open
- **And** the kiosk `#theKiosk` has sold a `coffee`
- **And** an operator has dropped the `Kiosk` `#theKiosk` from memory
- **And** the kiosk `#theKiosk`'s OnActivated also counts a restock, in a member that is saved
- **When** `SellItem(KioskId: #theKiosk, Item: "anchovy")` is received
- **Then** `SellItem` is dead-lettered
- **And** the kiosk `#theKiosk` has stored `0` restock(s)

**Rule: A change OnActivated makes to the actor's saved state is saved with the actor when the message that follows succeeds, so OnActivated should leave saved state alone**

*a state change made in on activated is stored by the message that follows*

- **Given** the kiosk `#theKiosk` is open
- **And** the kiosk `#theKiosk` has sold a `coffee`
- **And** an operator has dropped the `Kiosk` `#theKiosk` from memory
- **And** the kiosk `#theKiosk`'s OnActivated also counts a restock, in a member that is saved
- **When** `SellItem(KioskId: #theKiosk, Item: "tea")` is received
- **Then** the kiosk `#theKiosk` has stored `1` restock(s)

<sup>Specification: <a href='https://github.com/JasperFx/wolverine/blob/main/src/Testing/ActorTests/Specs/an_actors_on_activated_method.cs' title='Specification source'>an_actors_on_activated_method.cs</a></sup>
<!-- endSpec -->

<!-- spec: An actor's OnPassivating method -->
**Rule: OnPassivating runs when the actor leaves memory in an orderly way: idle passivation, an operator's passivation, the limit on loaded actors, and a graceful handover**

*on passivating runs on idle passivation*

- **Given** the kiosk `#theKiosk` is open
- **And** the kiosk `#theKiosk` has sold a `coffee`
- **When** the `Kiosk` `#theKiosk` sits idle for `10` minutes, and its slot looks for idle actors
- **Then** the kiosk `#theKiosk`'s lifecycle methods and handlers ran in this order: `"OnActivated", "sold coffee", "OnPassivating"`
- **And** the `Kiosk` `#theKiosk` is not held in memory
- **And** the `Kiosk` `#theKiosk` is registered as `Passivated`

*on passivating runs when an operator drops the actor from memory*

- **Given** the kiosk `#theKiosk` is open
- **And** the kiosk `#theKiosk` has sold a `coffee`
- **When** an operator drops the `Kiosk` `#theKiosk` from memory
- **Then** the kiosk `#theKiosk`'s lifecycle methods and handlers ran in this order: `"OnActivated", "sold coffee", "OnPassivating"`
- **And** the `Kiosk` `#theKiosk` is registered as `Passivated`

*on passivating runs on a graceful handover before the slot is let go*

- **Given** the kiosk `#theKiosk` is open
- **And** the kiosk `#theKiosk` has sold a `coffee`
- **When** this node gives up the slot of the `Kiosk` `#theKiosk`
- **Then** the kiosk `#theKiosk`'s lifecycle methods and handlers have already run in this order: `"OnActivated", "sold coffee", "OnPassivating"`
- **And** the `Kiosk` `#theKiosk` is not held in memory

**Rule: OnPassivating is best effort: it does not run when a failed message throws the actor's copy away, nor when the actor's slot loses its fence**

*on passivating does not run when a failed message throws the copy away*

- **Given** the kiosk `#theKiosk` is open
- **And** the kiosk `#theKiosk` has sold a `coffee`
- **When** `SellItem(KioskId: #theKiosk, Item: "anchovy")` is received
- **Then** `SellItem` is dead-lettered
- **And** the `Kiosk` `#theKiosk` is not held in memory
- **And** the kiosk `#theKiosk`'s lifecycle methods and handlers ran in this order: `"OnActivated", "sold coffee"`

*on passivating does not run when the slot loses its fence*

- **Given** the kiosk `#theKiosk` is open
- **And** the kiosk `#theKiosk` has sold a `coffee`
- **When** the kiosk `#theKiosk`'s slot loses the database lock that fences its owner
- **Then** the `Kiosk` `#theKiosk` is not held in memory
- **And** the kiosk `#theKiosk`'s lifecycle methods and handlers ran in this order: `"OnActivated", "sold coffee"`

**Rule: Completing an actor is not passivation: OnPassivating does not run for it**

*on passivating does not run when the actor completes*

- **Given** the kiosk `#theKiosk` is open
- **And** the kiosk `#theKiosk` has sold a `coffee`
- **When** `CloseKiosk(KioskId: #theKiosk)` is received
- **Then** the `Kiosk` `#theKiosk` is not held in memory
- **And** the kiosk `#theKiosk`'s lifecycle methods and handlers ran in this order: `"OnActivated", "sold coffee"`

**Rule: OnPassivating runs only for a copy that OnActivated ran for**

*on passivating does not run for a copy that never handled a message*

- **Given** the kiosk `#theKiosk` is open
- **And** the kiosk `#theKiosk` has sold a `coffee`
- **And** this node has given up the slot of the `Kiosk` `#theKiosk`
- **And** the slot of the `Kiosk` `#theKiosk` has its next owner
- **Then** the `Kiosk` `#theKiosk` is held in memory
- **When** an operator drops the `Kiosk` `#theKiosk` from memory
- **Then** the kiosk `#theKiosk`'s lifecycle methods and handlers ran in this order: `"OnActivated", "sold coffee", "OnPassivating"`

**Rule: OnPassivating is the actor's own turn: a message that arrives while it runs waits, and then loads the actor again**

*a message that arrives during on passivating waits and loads the actor again*

- **Given** the kiosk `#theKiosk` is open
- **And** the kiosk `#theKiosk` has sold a `coffee`
- **And** the kiosk `#theKiosk` has sat idle for `10` minutes, and its slot's look for idle actors is in the middle of the kiosk's OnPassivating
- **And** `SellItem(KioskId: #theKiosk, Item: "tea")` has arrived meanwhile, and waits in its kiosk's mailbox
- **When** the kiosk `#theKiosk`'s OnPassivating is over
- **Then** the kiosk `#theKiosk`'s lifecycle methods and handlers ran in this order: `"OnActivated", "sold coffee", "OnPassivating", "OnActivated", "sold tea"`
- **And** the kiosk `#theKiosk` has stored the sales `coffee, tea`, and takings of `6.25`
- **And** the `Kiosk` `#theKiosk` is held in memory
- **And** the `Kiosk` `#theKiosk` is registered as `Active`

**Rule: An OnPassivating that fails, or does not finish in time, does not keep the actor in memory**

*an actor whose on passivating throws still leaves memory*

- **Given** the kiosk `#theKiosk` is open
- **And** the kiosk `#theKiosk` has sold a `coffee`
- **And** the kiosk `#theKiosk`'s OnPassivating throws
- **When** an operator drops the `Kiosk` `#theKiosk` from memory
- **Then** the kiosk `#theKiosk`'s lifecycle methods and handlers ran in this order: `"OnActivated", "sold coffee", "OnPassivating failed"`
- **And** the `Kiosk` `#theKiosk` is not held in memory
- **And** the `Kiosk` `#theKiosk` is registered as `Passivated`

<sup>Specification: <a href='https://github.com/JasperFx/wolverine/blob/main/src/Testing/ActorTests/Specs/an_actors_on_passivating_method.cs' title='Specification source'>an_actors_on_passivating_method.cs</a></sup>
<!-- endSpec -->

<!-- spec: An actor's OnPassivating method, at the limit on loaded actors and past its timeout -->
**Rule: OnPassivating runs when the actor leaves memory in an orderly way: idle passivation, an operator's passivation, the limit on loaded actors, and a graceful handover**

*on passivating runs for an actor dropped at the limit on loaded actors*

- **Given** the kiosks `#kioskA, #kioskB` have each sold a coffee, a minute apart
- **When** `OpenKiosk(KioskId: #kioskC)` is received
- **Then** the `Kiosk` `#kioskA` is no longer held in memory
- **And** the kiosk `#kioskA`'s lifecycle methods and handlers ran in this order: `"OnActivated", "sold coffee", "OnPassivating"`
- **And** the kiosk `#kioskB`'s lifecycle methods and handlers ran in this order: `"OnActivated", "sold coffee"`
- **And** the `Kiosk` `#kioskA` is registered as `Passivated`

**Rule: An OnPassivating that fails, or does not finish in time, does not keep the actor in memory**

*an actor whose on passivating does not finish in time still leaves memory*

- **Given** the kiosk `#kioskA` is open
- **And** the kiosk `#kioskA` has sold a `coffee`
- **And** the kiosk `#kioskA`'s OnPassivating never returns
- **When** an operator drops the `Kiosk` `#kioskA` from memory
- **Then** the `Kiosk` `#kioskA` is not held in memory
- **And** the `Kiosk` `#kioskA` is registered as `Passivated`
- **And** the kiosk `#kioskA`'s lifecycle methods and handlers ran in this order: `"OnActivated", "sold coffee"`

<sup>Specification: <a href='https://github.com/JasperFx/wolverine/blob/main/src/Testing/ActorTests/Specs/an_actors_on_passivating_method.cs' title='Specification source'>an_actors_on_passivating_method.cs</a></sup>
<!-- endSpec -->

<!-- spec: An actor's OnPassivating method and the drain timeout of a handover -->
**Rule: On a handover, OnPassivating is called until DrainTimeout runs out for the slot, and the actors whose turn had not come leave memory without it**

*no more on passivating calls start once the drain timeout has run out*

- **Given** the kiosks `#kioskA, #kioskB, #kioskC` have each sold a coffee, a minute apart
- **And** the kiosk `#kioskA`'s OnPassivating never returns
- **And** the kiosk `#kioskB`'s OnPassivating never returns
- **And** the kiosk `#kioskC`'s OnPassivating never returns
- **When** this node gives up the slot of the `Kiosk` `#kioskA`
- **Then** OnPassivating was called for `1` of the kiosks `#kioskA, #kioskB, #kioskC`, and for none of the others
- **And** the `Kiosk` `#kioskA` is not held in memory
- **And** the `Kiosk` `#kioskB` is not held in memory
- **And** the `Kiosk` `#kioskC` is not held in memory
- **And** a warning says the slot was given up before OnPassivating had run for all `3` actors, because the drain timeout ran out

*the slots next owner carries on with an actor that never had its on passivating*

- **Given** the kiosks `#kioskA, #kioskB` have each sold a coffee, a minute apart
- **And** the kiosk `#kioskA`'s OnPassivating never returns
- **And** the kiosk `#kioskB`'s OnPassivating never returns
- **And** this node has given up the slot of the `Kiosk` `#kioskA`
- **And** the slot of the `Kiosk` `#kioskA` has its next owner
- **When** `SellItem(KioskId: #kioskA, Item: "tea")` is received
- **And** `SellItem(KioskId: #kioskB, Item: "tea")` is received
- **Then** the kiosk `#kioskA`'s lifecycle methods and handlers ran in this order: `"OnActivated", "sold coffee", "OnActivated", "sold tea"`
- **And** the kiosk `#kioskB`'s lifecycle methods and handlers ran in this order: `"OnActivated", "sold coffee", "OnActivated", "sold tea"`
- **And** the kiosk `#kioskA` has stored the sales `coffee, tea`, and takings of `6.25`
- **And** the kiosk `#kioskB` has stored the sales `coffee, tea`, and takings of `6.25`

<sup>Specification: <a href='https://github.com/JasperFx/wolverine/blob/main/src/Testing/ActorTests/Specs/on_passivating_and_the_drain_timeout.cs' title='Specification source'>on_passivating_and_the_drain_timeout.cs</a></sup>
<!-- endSpec -->

<!-- spec: Lifecycle methods refused at startup -->
**Rule: OnActivated and OnPassivating cannot send messages: one that returns something, or takes something to send with, is refused at startup**

*an on activated that returns a message is refused*

- **When** a service starts `with AnnouncingBooth, an actor whose OnActivated returns a BoothCameUp message`
- **Then** the service refuses to start: `OnActivated cannot send or cascade messages`

*an on activated that takes the message bus is refused*

- **When** a service starts `with PublishingBooth, an actor whose OnActivatedAsync takes an IMessageBus`
- **Then** the service refuses to start: `OnActivated cannot send messages`

*an on passivating that takes the message context is refused*

- **When** a service starts `with FarewellBooth, an actor whose OnPassivatingAsync takes an IMessageContext`
- **Then** the service refuses to start: `OnPassivating cannot send messages`

**Rule: An actor type has one OnActivated method and one OnPassivating method**

*two on activated methods are refused*

- **When** a service starts `with TwiceActivatedBooth, an actor with an OnActivated and an OnActivatedAsync method`
- **Then** the service refuses to start: `An actor type has one: OnActivated() or OnActivatedAsync()`

<sup>Specification: <a href='https://github.com/JasperFx/wolverine/blob/main/src/Testing/ActorTests/Specs/lifecycle_methods_refused_at_startup.cs' title='Specification source'>lifecycle_methods_refused_at_startup.cs</a></sup>
<!-- endSpec -->

### Testing Actors <Badge type="tip" text="7.5" /> {#testing-actors}

`WolverineFx.Actors` has three things to help catch that mistake in a test, and to unit test a handler.

**Reload for every message.** Turn on `ReloadOnEveryMessage` in a test host, and no actor is kept in memory between
messages: every message runs against the actor freshly loaded from storage, or rebuilt from its stream for an
event-sourced actor. A member that isn't saved is then lost by the very next message, as it would be with a plain
saga. An event-sourced actor is rebuilt from its events alone, never read from the inline snapshot, so a member a
handler set directly, instead of in the `Apply` method of an event, is lost too. Every message pays for a load, so
it's meant for tests, and Wolverine logs a warning at startup when it's on outside the `Development` environment:

```cs
opts.UseActors(actors =>
{
    actors.GlobalPartitioned(t => t.UseShardedPostgresqlQueues("actors", 4));
    actors.ReloadOnEveryMessage = true;
});
```

<!-- spec: Reloading an actor for every message -->
**Rule: With the reload switch on, every message runs against the actor freshly loaded from storage**

*no copy is kept in memory between messages*

- **Given** `InstallGauge(GaugeId: #theGauge)` has already been received
- **And** `RecordPressure(GaugeId: #theGauge, Value: 20.5)` has already been received
- **When** `RecordPressure(GaugeId: #theGauge, Value: 21)` is received
- **Then** the gauge `#theGauge` has stored the pressures `20.5, 21.0`
- **And** the `Gauge` `#theGauge` is not held in memory

*a member that is not saved is lost by the very next message*

- **Given** `InstallGauge(GaugeId: #theGauge)` has already been received
- **And** `RecordPressure(GaugeId: #theGauge, Value: 20.5)` has already been received
- **When** `NoteLastSeen(GaugeId: #theGauge)` is received
- **Then** the gauge `#theGauge` wrote down `nothing` as the pressure it last saw

<sup>Specification: <a href='https://github.com/JasperFx/wolverine/blob/main/src/Testing/ActorTests/Specs/testing_actors.cs' title='Specification source'>testing_actors.cs</a></sup>
<!-- endSpec -->

<!-- spec: Reloading an event-sourced actor for every message -->
**Rule: With the reload switch on, an event-sourced actor is rebuilt from its stream for every message**

*each message rebuilds the flight from its stream*

- **Given** `ScheduleFlight(FlightId: #theFlight, Destination: "Oslo")` has already been received
- **And** `BoardPassenger(FlightId: #theFlight, Name: "Ann")` has already been received
- **When** `BoardPassenger(FlightId: #theFlight, Name: "Cy")` is received
- **Then** `PassengerBoarded(Number: 2, Name: "Cy")` are emitted
- **And** the flight `#theFlight` is bound for `Oslo` with `Ann, Cy` on board
- **And** the `Flight` `#theFlight` is not held in memory

*a member changed without an event is lost by the very next message*

- **Given** `ScheduleFlight(FlightId: #theFlight, Destination: "Oslo")` has already been received
- **And** `AnnounceGate(FlightId: #theFlight, Gate: "B12")` has already been received
- **When** `PrintBoardingPass(FlightId: #theFlight, Name: "Ann")` is received
- **Then** `BoardingPassPrinted(Name: "Ann", Gate: "no gate")` are emitted

<sup>Specification: <a href='https://github.com/JasperFx/wolverine/blob/main/src/Testing/ActorTests/Specs/testing_actors.cs' title='Specification source'>testing_actors.cs</a></sup>
<!-- endSpec -->

<!-- spec: Reloading an actor for every message outside Development -->
**Rule: The reload switch is meant for tests: outside the Development environment it logs a warning at startup**

*the switch in production logs a warning*

- **When** a host with the reload switch on starts in the `Production` environment
- **Then** a warning naming `ReloadOnEveryMessage` and `Production` is logged

*the switch in development logs nothing*

- **When** a host with the reload switch on starts in the `Development` environment
- **Then** no warning naming `ReloadOnEveryMessage` is logged

<sup>Specification: <a href='https://github.com/JasperFx/wolverine/blob/main/src/Testing/ActorTests/Specs/testing_actors.cs' title='Specification source'>testing_actors.cs</a></sup>
<!-- endSpec -->

**Check that an actor survives a reload.** `CheckActorRoundTripAsync<T>(id)` compares the copy of a document actor in
memory on this node with the same actor freshly loaded from storage, member by member, and names every member that
differs. It compares the public properties and fields the actor type declares, and leaves out the bookkeeping members
of Wolverine's own base classes. Pass `ignoring` to leave out a member the actor rebuilds on its own. The actor has to be
held in memory on this node:

```cs
var roundTrip = await host.CheckActorRoundTripAsync<Gauge>(gaugeId);

// Throws, naming each member that differs, e.g.
// "LastSeen is 20.5 in memory and null after the reload"
roundTrip.AssertPassed();
```

**An event-sourced actor is rebuilt from its stream** <Badge type="tip" text="7.5" />. For an `EventSourcedActor`, the
same `CheckActorRoundTripAsync<T>(id)` compares the copy in memory with the actor rebuilt from its stream's events
alone, up to the stream version the copy in memory reflects. It never reads the inline snapshot: that snapshot is
written from the very copy in memory, so a member a handler set directly, instead of in the `Apply` method of an event,
is in the snapshot too, and only a rebuild from the events shows it's lost:

```cs
var roundTrip = await host.CheckActorRoundTripAsync<Flight>(flightId);

// Throws, naming each member that differs, e.g.
// "Gate is "B12" in memory and null after the rebuild from its stream"
roundTrip.AssertPassed();
```

`roundTrip.RebuiltFromStream` tells you which kind of check ran. It works with Marten, Polecat and Fisher, through
`IEventSourcingFrameProvider.AggregateStreamAsync()`, and another event store integration can implement that method to
get the same check.

<!-- spec: Checking that an event-sourced actor survives a rebuild from its stream -->
**Rule: The round-trip check rebuilds an event-sourced actor from its stream and compares it with the copy in memory**

*an actor whose whole state comes from its events passes the check*

- **Given** `ScheduleFlight(FlightId: #theFlight, Destination: "Oslo")` has already been received
- **And** `BoardPassenger(FlightId: #theFlight, Name: "Ann")` has already been received
- **And** `BoardPassenger(FlightId: #theFlight, Name: "Cy")` has already been received
- **When** the test checks that the flight `#theFlight` survives a rebuild from its stream
- **Then** the check passes

*a member no event records fails the check with a readable difference*

- **Given** `ScheduleFlight(FlightId: #theFlight, Destination: "Oslo")` has already been received
- **And** `BoardPassenger(FlightId: #theFlight, Name: "Ann")` has already been received
- **And** `AnnounceGate(FlightId: #theFlight, Gate: "B12")` has already been received
- **When** the test checks that the flight `#theFlight` survives a rebuild from its stream
- **Then** the check fails on `Gate`, which is `B12` in memory and `null` after the rebuild

<sup>Specification: <a href='https://github.com/JasperFx/wolverine/blob/main/src/Testing/ActorTests/Specs/testing_actors.cs' title='Specification source'>testing_actors.cs</a></sup>
<!-- endSpec -->

**Read the reminders a handler asked for.** In a unit test that calls an actor's handler directly, with no host
running, `RequestedReminders()` lists the reminders the handler scheduled or cancelled, with their due time, interval
or cron, message and [policy](#reminder-policies):

```cs
var sensor = new Sensor { Id = sensorId };
sensor.Handle(new WarnOwnerAt(sensorId, warnAt));

var reminder = sensor.RequestedReminders().Single();
reminder.Name.ShouldBe("warn");
reminder.DueAt.ShouldBe(warnAt);
reminder.IsCancelled.ShouldBeFalse();
```

<!-- spec: Checking that an actor survives a reload -->
**Rule: Without the reload switch, a member that is not saved goes unnoticed while the actor stays in memory**

*without the switch the same mistake goes unnoticed*

- **Given** `InstallGauge(GaugeId: #theGauge)` has already been received
- **And** `RecordPressure(GaugeId: #theGauge, Value: 20.5)` has already been received
- **When** `NoteLastSeen(GaugeId: #theGauge)` is received
- **Then** the gauge `#theGauge` wrote down `20.5` as the pressure it last saw

**Rule: The round-trip check passes only when a saved and reloaded actor equals the one in memory**

*an actor whose whole state is saved passes the check*

- **Given** `RegisterDevice(DeviceId: #theDevice)` has already been received
- **And** `DeviceReading(DeviceId: #theDevice, Value: 20.5)` has already been received
- **And** `DeviceReading(DeviceId: #theDevice, Value: 21)` has already been received
- **When** the test checks that the device `#theDevice` survives a reload
- **Then** the check passes

*a lost member fails the check with a readable difference*

- **Given** `InstallGauge(GaugeId: #theGauge)` has already been received
- **And** `RecordPressure(GaugeId: #theGauge, Value: 20.5)` has already been received
- **When** the test checks that the gauge `#theGauge` survives a reload
- **Then** the check fails on `LastSeen`, which is `20.5` in memory and `null` after the reload

*a member the check is told to ignore is not compared*

- **Given** `InstallGauge(GaugeId: #theGauge)` has already been received
- **And** `RecordPressure(GaugeId: #theGauge, Value: 20.5)` has already been received
- **When** the test checks that the gauge `#theGauge` survives a reload, ignoring its `LastSeen`
- **Then** the check passes

**Rule: A unit test of a handler can read the reminders the handler scheduled and cancelled**

*a unit test reads the reminder a handler scheduled*

- **Given** a sensor, with no host running
- **When** the test calls the sensor's handler that warns its owner at `12:15`
- **Then** the sensor asked for a `warn` reminder, due at `12:15`

*a unit test reads the reminder a handler cancelled*

- **Given** a subscription, with no host running
- **When** the test calls the subscription's handler that stops billing
- **Then** the subscription cancelled its `billing` reminder, and scheduled none

<sup>Specification: <a href='https://github.com/JasperFx/wolverine/blob/main/src/Testing/ActorTests/Specs/testing_actors.cs' title='Specification source'>testing_actors.cs</a></sup>
<!-- endSpec -->

::: tip
`InvokeAsync()` on a message for an actor still works, but it runs right there and then, on whichever node you called
it from, outside the actor's mailbox. It loads a copy of the actor of its own from storage and saves that, which
leaves the copy in the owning node's memory one version behind, so the actor's next message from its mailbox fails
the version check and gets its one retry against a fresh load. Two calls for the same actor at the same time run
side by side, and the one that loses the version check runs its handler a second time against a fresh load. It never
waits on a mailbox, so it can't hang, but it isn't a way to talk to an actor either. Send messages to actors
instead, [ask one through its mailbox](#asking-an-actor-through-its-mailbox) <Badge type="tip" text="7.5" />, or use
[request, then continue](#request-then-continue) between actors. The specifications under
[What Actors Don't Do (Yet)](#what-actors-don-t-do-yet) spell all of this out.
:::

::: warning A generated gRPC service invokes
A [Wolverine gRPC service](/guide/grpc/handlers) forwards each call with `InvokeAsync<T>()`, so a gRPC contract whose
request type is an actor's own message bypasses the mailbox in the same way. One call at a time looks fine, but
overlapping calls to one actor run side by side, fail the version check and come back to the callers as `Aborted`.
Write the gRPC service by hand instead, send the actor's message from it, and return a reply that says the message was
accepted. See [gRPC and actors](/guide/grpc/handlers#grpc-and-actors). Since 7.5 a hand-written service can also
[ask the actor through its mailbox](#asking-an-actor-through-its-mailbox) and return its answer, and a generated
code-first service does the same for a contract method marked `[AskActor]`.
:::

When a slot moves to another node, the old owner stops taking messages, waits for the running messages to finish (up
to `DurabilitySettings.DrainTimeout`), forgets every actor in that slot, and only then lets the slot go.

If a handler is still running when the drain gives up, the new owner may already be running the same actor. The old
handler's save then fails the version check, its copy is thrown away, and its message is retried once against the
state the new owner saved. Nothing is ever applied to the actor's state twice. If that retry loses its version check
too, your own error handling for a `ConcurrencyException` decides what happens next, and without a rule of your own
the message is dead-lettered. See [How the State Is Kept](#how-the-state-is-kept).

A handler isn't cancelled just because its slot is moving. The `CancellationToken` an actor's handler gets is
cancelled when the application is shutting down, or when the handler runs past its execution timeout
(`opts.DefaultExecutionTimeout`, 60 seconds unless you change it, or `[MessageTimeout]` on the handler). A
[long-running step](#long-running-work) is the exception: its `ActorStep.Cancellation` is cancelled when the node
gives the slot up.

### How Long a Slot Goes Without an Owner {#how-long-a-slot-goes-without-an-owner}

Nothing is lost when a node goes away, but the actors in its slots do wait for a new owner, and how long depends on
how the node went:

* A node that **shuts down cleanly** drains its slots and removes itself from the cluster on its way out. The
  other nodes see that at their next health check, within about ten seconds with the default
  `opts.Durability.HealthCheckPollingTime`, and the slots start somewhere else
* A node that **crashes** or is killed can't say goodbye. The other nodes give up on it when its last health check is
  older than `opts.Durability.StaleNodeTimeout`, so with the defaults its slots start somewhere else a little over a
  minute later. See [Node Health Checks and Hosts That Pause](/guide/durability/leadership-and-troubleshooting#node-health-checks-and-hosts-that-pause)
* <Badge type="tip" text="7.5" /> When **the database goes away** and comes back, the slots stay where they are. See
  [When the database goes away](/guide/durability/leadership-and-troubleshooting#when-the-database-goes-away)
* A **new cluster** has no owner for any slot until the first node is elected leader and assigns them, several seconds
  after it starts. <Badge type="tip" text="7.5" /> To keep a readiness probe from letting traffic in before then, add
  the opt-in [global partition health check](/guide/health-checks#global-partition-slots),
  `AddWolverineGlobalPartitions()`. Wolverine's other health checks only see listeners that exist, so they say
  `Healthy` while a slot has no owner anywhere

### A Node That Hangs <Badge type="tip" text="7.5" /> {#a-node-that-hangs}

A node that's hung or cut off from the leader, but not dead -- a long garbage collection, a paused VM, a network
split -- is the harder case, because nobody gets to tell it to stop. A node that wakes up after the leader gave its
slots away would go on reading those queues next to the new owner until it hears about it. The version check keeps
the two copies of an actor from overwriting each other, so the actor's state stays right, but for that window both
nodes run handlers for the same actor, anything a handler does outside its own transaction can happen twice, and
the two nodes' saves conflict. The actor's reminders come due on both nodes too, see
[Reminders While Two Nodes Own a Slot](#reminders-while-two-nodes-own-a-slot).

On database queues the **database queue fence** closes that window. With the fence on, a slot's listener only reads
its queue while it holds a lock the database itself enforces, so the new owner waits until the old one is really
gone. It costs one more database connection for every slot a node owns. See
[Fencing Exclusive Database Queues](/guide/messaging/exclusive-node-processing#fencing-exclusive-database-queues).

A broker has no such lock. For slots on RabbitMQ, Azure Service Bus and most other brokers, a node that wakes up
[holds its actors by itself](#a-node-that-was-out-of-touch) until it knows it still owns them.

Since 7.5, the fence is **on by default** for actor slots on database queues in `Balanced` mode: PostgreSQL, SQL
Server, MySQL and Oracle. You don't need to do anything to get it. That's a change for an existing `Balanced` application with actor
slots on those queues: each node now holds one more connection per slot it owns. Nothing else changes, and nothing
outside the actor slots is fenced unless you ask for it. Before 7.5 the fence was off unless you turned it on.

To turn it off, say so:

```cs
opts.Durability.FenceExclusiveDatabaseQueueListeners = false;
```

::: tip The setting reads `false` when you haven't set it
`FenceExclusiveDatabaseQueueListeners` is about *every* exclusive listener on a database queue, and for those the default
is still off. So if you print your settings without having set it, you'll see `false`, even though your actor slots
are fenced. Setting it to `false` yourself is what turns the fence off for the actor slots too, and setting it to
`true` also fences your other exclusive database queue listeners. To see what a running slot really does, look at
[who holds the lock](#who-holds-the-lock).
:::

If you do, give your actors a rule for the conflicts a hung node causes. After an actor's one retry for a version
conflict, your own error handling for a `ConcurrencyException` decides, and without a rule a message that loses its
version check a second time goes to the dead letter queue. The durability chaos rig measured it: a three-node
cluster without the fence, with nodes frozen past the stale node timeout, dead-lettered 49 of 22,530 actor messages
in two minutes, and none with the fence on. A rule of your own keeps them:

```cs
opts.Policies.OnException<ConcurrencyException>().RetryTimes(3);
```

A `Balanced` node whose actor slots are on database queues with the fence turned off logs a warning at startup that
says so. A `Solo` node shares its slots with no one, isn't fenced by default, and isn't warned about.

On Oracle, the fence holds a `DBMS_LOCK` lock, which needs a grant of its own for the application's database user:

```sql
GRANT EXECUTE ON SYS.DBMS_LOCK TO your_application_user;
```

Without it a fenced listener could never take its lock, so it would never read its queue. Rather than start a node
whose slots would stand still, Wolverine checks the grant when the Oracle transport connects, and a node with any
fenced Oracle queue listener and no grant **fails at startup** with an error that names the user, the grant, and the
way to turn the fence off. That covers the actor slots of `UseShardedOracleQueues()` and an exclusive Oracle queue
listener with the fence turned on. <Badge type="tip" text="7.5" />

<!-- spec: The database queue fence of a Balanced actor cluster on Oracle queues -->
**Rule: In Balanced mode the owner of an actor slot on an Oracle queue holds the slot's DBMS_LOCK lock, unless the application turns the fence off**

*a balanced node fences its oracle queue slots by default*

- **When** a Balanced node starts with actor slots on Oracle queues, and the fence `left unset`
- **Then** this node owns both slots, and the database fence of each slot's listener is `Held`

**Rule: A Balanced node whose Oracle user may not execute DBMS_LOCK is refused at startup while its actor slots are fenced**

*a balanced node without the grant is refused at startup*

- **When** a Balanced node whose database user lacks EXECUTE on SYS.DBMS_LOCK starts with actor slots on Oracle queues, and the fence `left unset`
- **Then** the node was refused at startup, with a message naming `GRANT EXECUTE ON SYS.DBMS_LOCK TO WOLV_ACTORS_NO_DBMS_LOCK`, `FenceExclusiveDatabaseQueueListeners = false` and the slot queue `FENCEORA1`

*a balanced node without the grant starts with the fence turned off*

- **When** a Balanced node whose database user lacks EXECUTE on SYS.DBMS_LOCK starts with actor slots on Oracle queues, and the fence `turned off`
- **Then** the node started
- **And** this node owns both slots, and the database fence of each slot's listener is `NotFenced`

<sup>Specification: <a href='https://github.com/JasperFx/wolverine/blob/main/src/Testing/ActorTransportTests/Specs/the_fence_of_a_balanced_cluster_on_oracle_queues.cs' title='Specification source'>the_fence_of_a_balanced_cluster_on_oracle_queues.cs</a></sup>
<!-- endSpec -->

A process that's frozen outright (a `SIGSTOP`, a VM suspended with its connections still open) keeps its database
session, so it keeps the lock: its slots are never read twice, but they stand still until the process either wakes up or
dies and the database drops its session. There's no lease that expires underneath a frozen owner. That's a deliberate
trade: safe but stalled, and visible, since the waiting node's health for the slot is degraded.

<!-- spec: The database queue fence of a Balanced actor cluster -->
**Rule: In Balanced mode the owner of an actor slot on a database queue holds the slot's database lock, unless the application turns the fence off**

*a balanced node fences its slots by default*

- **When** a `Balanced` node starts with actor slots on PostgreSQL queues, and the fence `left unset`
- **Then** this node owns both slots, and the database fence of each slot's listener is `Held`
- **And** no warning naming `FenceExclusiveDatabaseQueueListeners` is logged

*a balanced node fences its slots when the fence is turned on*

- **When** a `Balanced` node starts with actor slots on PostgreSQL queues, and the fence `turned on`
- **Then** this node owns both slots, and the database fence of each slot's listener is `Held`
- **And** no warning naming `FenceExclusiveDatabaseQueueListeners` is logged

**Rule: A Balanced cluster whose fence is turned off holds no database lock for its slots, and logs a warning at startup**

*a balanced node with the fence turned off is warned about*

- **When** a `Balanced` node starts with actor slots on PostgreSQL queues, and the fence `turned off`
- **Then** this node owns both slots, and the database fence of each slot's listener is `NotFenced`
- **And** a warning naming `'fence-default'`, `FenceExclusiveDatabaseQueueListeners` and `ConcurrencyException` is logged

**Rule: A single node shares its slots with no one, so by default it holds no lock and is not warned**

*a solo node holds no lock and logs nothing*

- **When** a `Solo` node starts with actor slots on PostgreSQL queues, and the fence `left unset`
- **Then** this node owns both slots, and the database fence of each slot's listener is `NotFenced`
- **And** no warning naming `FenceExclusiveDatabaseQueueListeners` is logged

<sup>Specification: <a href='https://github.com/JasperFx/wolverine/blob/main/src/Testing/ActorTests/Specs/the_fence_of_a_balanced_cluster.cs' title='Specification source'>the_fence_of_a_balanced_cluster.cs</a></sup>
<!-- endSpec -->

With the fence on, a slot also stops on its own the moment its listener loses that lock -- when the connection
holding it fails, say -- without waiting for the leader to tell it anything. Until it has the lock back the slot
hands nothing more from its actors' mailboxes to a handler, and keeps none of its actors in memory. A message that was
already running finishes, but its copy of the actor isn't kept. The messages waiting in the mailboxes are held where
they are: when the slot gets its lock back they carry on, in order, loading their actors from storage, and if the slot
moves to another node instead, they go back to the inbox for the new owner, just as a paused actor's do. A slot whose
listener hasn't taken its lock yet, right after it starts on a node, waits the same way before it loads its actors.

The fence only exists for database queues. On a message broker, what keeps a second node off a slot is whatever the
broker itself does with a second reader, and on most of them that's nothing but the leader's assignment. Since 7.5,
Wolverine declares RabbitMQ actor slot queues with a single active consumer, so the broker keeps a node that wakes up
off a slot; see [below](#a-single-active-consumer-on-rabbitmq). See
[what each transport does](#what-keeps-a-second-node-off-a-slot) for the rest.

<!-- spec: The hung-owner fence of a database queue slot -->
**Rule: A Solo node shares its slots with no one, and holds no database lock for them unless the fence is turned on**

*a solo slots owner holds no database lock*

- **Then** this node owns `2` slots, and the database fence of each slot's listener is `NotFenced`

**Rule: With FenceExclusiveDatabaseQueueListeners on, the owner of a slot holds the slot's database lock**

*with the fence on a slots owner holds its database lock*

- **Then** this node owns `2` slots, and the database fence of each slot's listener is `Held`

**Rule: An actor handles its messages with the fence on**

*actors handle their messages with the fence on*

- **Given** `RegisterDevice(DeviceId: #theDevice)` has already been received
- **When** `DeviceReading(DeviceId: #theDevice, Value: 20.5)` is received
- **Then** the device `#theDevice` has stored the readings `20.5`
- **And** this node owns `2` slots, and the database fence of each slot's listener is `Held`

**Rule: A slot that loses its database lock stops at once, without waiting to be told**

*a slot whose lock is lost holds its mailboxes and forgets its actors*

- **Given** `InstallGauge(GaugeId: #theGauge)` has already been received
- **And** `InstallGauge(GaugeId: #theOtherGauge)` has already been received
- **And** `RecordPressure(GaugeId: #theOtherGauge, Value: 5)` has already been received
- **And** the gauges `#theGauge` and `#theOtherGauge` live in the same slot
- **And** the gauge `#theGauge` is in the middle of a RecordPressureSlowly of `7` from its mailbox
- **And** `RecordPressure(GaugeId: #theGauge, Value: 8)` is waiting in its gauge's mailbox
- **When** the connection that holds the database lock of the gauge `#theGauge`'s slot fails, and another session takes the lock
- **Then** the database fence of the gauge `#theGauge`'s slot is `Lost`
- **And** the gauge `#theOtherGauge` is soon not held in memory
- **When** the gauge `#theGauge`'s RecordPressureSlowly is let through, and `2 seconds` passes
- **Then** the gauge `#theGauge` has stored the pressures `7.0`
- **And** the `Gauge` `#theGauge` is not held in memory
- **When** the other session lets the lock go
- **Then** the database fence of the gauge `#theGauge`'s slot is `Held`
- **And** the gauge `#theGauge` goes on to store the pressures `7.0, 8.0`

**Rule: A slot that loses its database lock while it takes waiting messages from its inbox hands them back, and does not run them**

*a message claimed as the lock was lost goes back for the new owner*

- **Given** `InstallGauge(GaugeId: #theGauge)` has already been received
- **And** the database is slow to let a node claim a waiting message
- **And** `RecordPressure(GaugeId: #theGauge, Value: 9)` is waiting in the inbox of its slot, for any node to take
- **And** the slot has read the message and is claiming it
- **When** the connection that holds the database lock of the gauge `#theGauge`'s slot fails, and another session takes the lock
- **And** the claim goes through after all
- **Then** the message is in the slot's inbox, for any node to take
- **And** the gauge `#theGauge` has stored no pressures
- **When** the other session lets the lock go
- **Then** the gauge `#theGauge` stores the pressures `9.0` once the slot has its lock back and has read its inbox

**Rule: A slot that comes back to a node loads no actor before its listener holds the database lock**

*a slot that comes back loads no actor before it holds its lock*

- **Given** `InstallGauge(GaugeId: #theGauge)` has already been received
- **And** this node gave up the slot of the gauge `#theGauge`
- **When** the slot of the gauge `#theGauge` is given back to this node, and its listener is not built yet
- **Then** the slot of the gauge `#theGauge` has loaded nothing, and holds no actor in memory
- **When** the listener of the gauge `#theGauge`'s slot is built
- **Then** the database fence of the gauge `#theGauge`'s slot is `Held`
- **And** the gauge `#theGauge` is soon held in memory

<sup>Specification: <a href='https://github.com/JasperFx/wolverine/blob/main/src/Testing/ActorTests/Specs/the_hung_owner_fence.cs' title='Specification source'>the_hung_owner_fence.cs</a></sup>
<!-- endSpec -->

#### Who Holds the Lock <Badge type="tip" text="7.5" /> {#who-holds-the-lock}

On PostgreSQL, a node that's waiting for a slot's lock tells you who has it. The session holding a slot's lock calls
itself `wolverine node {node number} {service name}` in `pg_stat_activity.application_name`, and the waiting node's
degraded health for that slot names it, along with the session's process id and client address, for example
`held by 'wolverine node 3 Orders', pid 4321 from 10.0.0.7/32`. The same text is the `holder` entry in the health
check's data, and `IFencedListener.FenceHolder` in code. That's how you find a frozen owner: its node number, and the
process id to hand to `pg_terminate_backend()` if the process won't die on its own.

SQL Server, MySQL and Oracle report the holder as unknown. Each of them can name the holder of a lock, but only to a
database user with permissions an application user rarely has (`VIEW SERVER STATE` on SQL Server, `performance_schema`
on MySQL, `v$lock` on Oracle), so Wolverine doesn't ask.

These are the same stories on a real cluster of two nodes, where node `one` is the leader and node `two` is the one
that hangs:

<!-- spec: A hung owner of an actor slot -->
**Rule: With the fence on, an actor is never in memory on two nodes, even when the old owner never hears its slot moved**

*the new owner waits while the old owner still holds the slot*

- **Given** node `one` is the leader
- **And** node `two` owns the slot of the beacon `#theBeacon`
- **And** `LightBeacon(BeaconId: #theBeacon)` has been sent from node `two`
- **And** the beacon `#theBeacon` is held in memory on node `two`
- **And** from now on, a watch notes any moment the beacon `#theBeacon` is held in memory on both nodes
- **And** node `two` stops hearing from the cluster, and is never told that its slot moved
- **And** the leader gives the slot of the beacon `#theBeacon` to node `one`
- **When** `Signal(BeaconId: #theBeacon)` is sent from node `one`
- **Then** node `one` is waiting for the slot of the beacon `#theBeacon`, and reads nothing from it
- **And** the beacon `#theBeacon` is not held in memory on node `one`
- **And** the messages of the beacon `#theBeacon` were handled on nodes `two, two`, in that order
- **And** at no moment was the beacon `#theBeacon` held in memory on both nodes

*the new owner takes over when the old owners session ends*

- **Given** node `one` is the leader
- **And** node `two` owns the slot of the beacon `#theBeacon`
- **And** `LightBeacon(BeaconId: #theBeacon)` has been sent from node `two`
- **And** from now on, a watch notes any moment the beacon `#theBeacon` is held in memory on both nodes
- **And** node `two` stops hearing from the cluster, and is never told that its slot moved
- **And** the leader gives the slot of the beacon `#theBeacon` to node `one`
- **And** node `one` is waiting for the slot of the beacon `#theBeacon`
- **When** node `two` shuts down, which ends its session with the database
- **Then** node `one` starts reading the slot of the beacon `#theBeacon`
- **When** `Signal(BeaconId: #theBeacon)` is sent from node `one`
- **Then** the messages of the beacon `#theBeacon` were handled on nodes `two, one`, in that order
- **And** at no moment was the beacon `#theBeacon` held in memory on both nodes

**Rule: With the fence off, the version check still keeps an actor's state right, but both nodes' handlers run**

*two owners without the fence keep the state right at the cost of running twice*

- **Given** node `one` is the leader
- **And** node `two` owns the slot of the beacon `#theBeacon`
- **And** `LightBeacon(BeaconId: #theBeacon)` has been sent from node `two`
- **And** node `two` stops hearing from the cluster, and is never told that its slot moved
- **And** the leader gives the slot of the beacon `#theBeacon` to node `one`
- **And** node `one` has caught up on the slot of the beacon `#theBeacon`
- **When** a Signal for the beacon `#theBeacon` is sent from each node at the same moment
- **Then** the beacon `#theBeacon` first handled its light on node `two`, then one Signal on each node

**Rule: A frozen owner keeps its lock, so its slot stands still but is never read twice**

*the new owner waits for a frozen owner and says who holds the lock*

- **Given** node `one` is the leader
- **And** node `two` owns the slot of the beacon `#theBeacon`
- **And** `LightBeacon(BeaconId: #theBeacon)` has been sent from node `two`
- **And** node `two` freezes while it owns the slot of the beacon `#theBeacon`, and keeps its database session
- **And** the leader gives the slot of the beacon `#theBeacon` to node `one`
- **When** `Signal(BeaconId: #theBeacon)` is sent from node `one`, and nothing waits for it to be handled
- **Then** node `one` is waiting for the slot of the beacon `#theBeacon`, and reads nothing from it
- **And** after `2 seconds`, the messages of the beacon `#theBeacon` are still only the ones handled on nodes `two`
- **And** the health of node `one`'s listener for the beacon `#theBeacon`'s slot is `Degraded`, and names node `two` as holding its lock

*the new owner takes the slot when the frozen owner dies*

- **Given** node `one` is the leader
- **And** node `two` owns the slot of the beacon `#theBeacon`
- **And** `LightBeacon(BeaconId: #theBeacon)` has been sent from node `two`
- **And** node `two` freezes while it owns the slot of the beacon `#theBeacon`, and keeps its database session
- **And** the leader gives the slot of the beacon `#theBeacon` to node `one`
- **And** node `one` is waiting for the slot of the beacon `#theBeacon`
- **When** `Signal(BeaconId: #theBeacon)` is sent from node `one`, and nothing waits for it to be handled
- **And** node `two`'s process is killed while it holds the lock of the beacon `#theBeacon`'s slot
- **Then** node `one` starts reading the slot of the beacon `#theBeacon`
- **And** the messages of the beacon `#theBeacon` were handled on nodes `two, one`, in that order

<sup>Specification: <a href='https://github.com/JasperFx/wolverine/blob/main/src/Testing/ActorTests/Specs/TwoNodes/a_hung_owner_on_two_nodes.cs' title='Specification source'>a_hung_owner_on_two_nodes.cs</a></sup>
<!-- endSpec -->

<!-- spec: A RabbitMQ slot read by two nodes -->
**Rule: With WithoutSingleActiveConsumer(), only the leader's assignment keeps a second node off a RabbitMQ slot: the broker lets both read it**

*two nodes listening to one rabbitmq slot both receive its messages*

- **Given** two nodes, each listening to every slot queue of one actor topology on RabbitMQ queues declared without a single active consumer
- **When** `100` devices are registered through the first slot's queue
- **Then** both nodes handled some of the `100` registrations, `100` in all

<sup>Specification: <a href='https://github.com/JasperFx/wolverine/blob/main/src/Testing/ActorTests/Specs/a_rabbitmq_slot_read_by_two_nodes.cs' title='Specification source'>a_rabbitmq_slot_read_by_two_nodes.cs</a></sup>
<!-- endSpec -->

### A Single Active Consumer on RabbitMQ <Badge type="tip" text="7.5" /> {#a-single-active-consumer-on-rabbitmq}

Since 7.5, Wolverine declares the slot queues of an actor topology on RabbitMQ with a
[single active consumer](https://www.rabbitmq.com/docs/consumers#single-active-consumer). You don't need to do anything
to get it. The broker hands a slot queue's messages to one consumer at a time, so a node that hangs and wakes up after
its slot moved waits as a standby instead of reading the slot next to its new owner, and takes over only when the
active consumer goes away. That covers what is still in the queue. What a node had already read when it hung is covered by
[the node itself](#a-node-that-was-out-of-touch). Only actor slot queues get this default; every other Wolverine queue, the slot queues of a
global partitioned topology without actors included, is declared as before.

The durability chaos rig is why. Over two-minute runs, three nodes on four RabbitMQ actor slots, with nodes killed,
stopped, frozen past the stale node timeout and cut off from the database and the broker for 3 to 11 seconds at a time,
dead-lettered 4 and 3 actor messages (two seeds) for a `ConcurrencyException` without a single active
consumer, with 24 and 12 handler runs of one actor
overlapping on two nodes. With it, both runs were clean, with 2 and 0 overlapping runs. The price is a slower typical
handover: the new owner only gets messages once the old consumer is gone (the median handover took 4 to 10 seconds
instead of 2 to 3), while the slowest were about the same.

To opt out, and have the broker hand a slot's messages to every node that listens to it, say so:

```cs
opts.UseActors(actors =>
{
    actors.GlobalPartitioned(t => t.UseShardedRabbitQueues("actors", 8, queues => queues.WithoutSingleActiveConsumer()));
});
```

Then give your actors a rule for the conflicts a second reader causes, such as
`opts.Policies.OnException<ConcurrencyException>().RetryTimes(3)`.

::: warning Upgrading an application whose slot queues already exist
RabbitMQ only takes `x-single-active-consumer` when a queue is first declared, and refuses to declare an existing queue
again with different arguments. So an actor slot queue that an earlier version of Wolverine declared keeps working as
it is, without a single active consumer, and each node logs a warning at startup that names the queue. To get the
single active consumer for those queues:

1. Stop every node that uses the actor topology, including nodes that only send to it
2. Let the slot queues drain
3. Delete the slot queues (`rabbitmqctl delete_queue actors1`, and so on, or the management UI)
4. Start the nodes on 7.5, which declare the queues again with the argument

To keep the existing queues as they are, and stop the warning, use `WithoutSingleActiveConsumer()`. Turning the
single active consumer off again later needs the same four steps. `SingleActiveConsumer()` asks for it
explicitly; a queue that asks for it explicitly and already exists without it fails at startup with these steps.
:::

<!-- spec: A RabbitMQ slot with a single active consumer -->
**Rule: By default an actor slot queue on RabbitMQ has a single active consumer, so the broker hands a slot's messages to only one of the nodes listening to it**

*only one node reads a rabbitmq slot*

- **Given** two nodes, each listening to every slot queue of one actor topology on RabbitMQ queues left at the default
- **When** `100` devices are registered through the first slot's queue
- **Then** one node handled all `100` registrations, and the other none

**Rule: A slot queue that already exists without a single active consumer is used as it is, with a warning that says how to migrate**

*an existing slot queue is used as it is and the node warns*

- **Given** the slot queues already existed on the broker without a single active consumer when the node started
- **When** `RegisterDevice(DeviceId: #theDevice)` is received
- **Then** the `Device` `#theDevice` is registered as `Active`
- **And** a warning naming `x-single-active-consumer` and `WithoutSingleActiveConsumer` was logged

<sup>Specification: <a href='https://github.com/JasperFx/wolverine/blob/main/src/Testing/ActorTests/Specs/a_rabbitmq_slot_read_by_two_nodes.cs' title='Specification source'>a_rabbitmq_slot_read_by_two_nodes.cs</a></sup>
<!-- endSpec -->

### What Keeps a Second Node off a Slot {#what-keeps-a-second-node-off-a-slot}

When a node hangs and wakes up after its slots were given away, the leader's assignment can't stop it from reading a
slot until it hears of the move. Two things can: the transport underneath, and the node itself, which since 7.5
[holds its actors](#a-node-that-was-out-of-touch) until it knows its slots are still its own. The transport decides who
reads a slot's messages. It does nothing about messages a node had already read, so that part is up to the node.
Written from reading each transport's code, with the ones a specification checks marked:

| Slots on | Kept to one reader by the transport? | Does the node hold its actors? | Notes |
|----------|--------------------------------------|--------------------------------|-------|
| PostgreSQL, SQL Server, MySQL queues | **Yes, with the fence on** | Yes, by the same fence | On by default in `Balanced` mode since 7.5; `opts.Durability.FenceExclusiveDatabaseQueueListeners = false` turns it off, with a startup warning, and then neither protects the slot. Checked by a specification |
| Oracle queues | **Yes, with the fence on** | Yes, by the same fence | On by default in `Balanced` mode since 7.5, like the other database queues. It needs `EXECUTE` on `SYS.DBMS_LOCK`, and a node without that grant fails at startup, naming it and `FenceExclusiveDatabaseQueueListeners = false`, the way out. Checked by a specification |
| SQLite queues | Not needed | Not needed | A single node only |
| RabbitMQ queues | **Yes, with a single active consumer** | **Yes** | On by default for actor slot queues since 7.5 (a queue that already existed without it is used as it is, with a warning); `WithoutSingleActiveConsumer()` opts out, and then both nodes get some of the slot's messages. All of it is checked by specifications |
| Kafka topics | **Yes, through the consumer group**, for a slot topic with one partition | **Yes** <Badge type="tip" text="7.5" /> | Every node joins the same consumer group (the service name by default), and Kafka gives a partition to one member of the group at a time. A slot topic with more than one partition is split between the nodes. The group can't stop a node that froze from running messages it had already read, so the node holds them like any other broker's. Both are checked by specifications |
| Pulsar topics | **Yes, by default** | **Yes** <Badge type="tip" text="7.5" /> | Wolverine subscribes `Exclusive` unless told otherwise, so the broker refuses a second consumer. `Failover` also keeps to one reader; `Shared` and `KeyShared` don't. The subscription can't stop a node that froze from running messages it had already read, so the node holds them. While it holds the subscription, the new owner can't start the slot's listener, so a node that wakes up usually finds the slot nobody's, takes it back and runs what it held. Checked by specifications |
| Azure Service Bus queues | No | **Yes** | Competing consumers. Sessions would hold a lock per session, but slot queues don't use them |
| Amazon SQS queues | No | **Yes** | Competing consumers |
| Google Cloud Pub/Sub topics | No | **Yes** | Subscribers of one subscription share its messages |
| NATS subjects | No | **Yes** | A slot subject is a JetStream work-queue stream, and the nodes listening to it pull from the same consumer and share its messages |
| Redis streams | No | **Yes** | A consumer group shares a stream's entries between its consumers |

#### A Node That Was out of Touch <Badge type="tip" text="7.5" /> {#a-node-that-was-out-of-touch}

The other nodes give a node's slots away when it has written no health check for `opts.Durability.StaleNodeTimeout`, one
minute by default. That node may still be alive: a paused virtual machine, a laptop that slept, or a very long garbage
collection. When it wakes up it has actors, messages and reminders in memory, and doesn't know that another node has
taken them over.

So a node watches the age of its own last health check. Once that is one health check period short of the timeout (50
seconds by default), it holds the actors of its slots: it starts no actor message, fires no reminder, takes no messages for
the slot back from the inbox, and drops the actors it had in memory. Then it

1. writes a health check, and tries again every second as long as that fails,
2. waits one `HealthCheckPollingTime`, because the leader may have given a slot away just before, and the new owner is
   only recorded once it has started. With a control queue in the message store, it waits up to another five seconds,
3. reads from the message store who owns each slot.

If the slot is still its own, it reads the slot's paused actors and reminders again and goes on, in the order the messages
arrived. If another node owns it, it stops its copy of the slot, and the messages it held go back to the inbox for the new
owner.

An outage of the message store looks the same from the inside: no node can write a health check. If it lasts that long,
every node holds its actors, no slot moves, and each node goes on by itself about ten seconds after the store is back
(fifteen with a control queue in the message store). A shorter outage holds nothing. An application on a single node
doesn't wait at all. Neither does one in `Solo` mode, which has no other node to lose a slot to.

The hold is on by default for the transports marked in the table. `HoldSlotsWhenOutOfTouch = false` in `UseActors()` turns
it off, and then a node that wakes up runs what it holds, next to the new owner.

What is still possible:

- **A message that was already running** when the node froze can't be stopped. It finishes, and its save is refused by the
  version check if the new owner has saved the actor meanwhile. If it fails while the node doesn't know whether it still
  owns the slot, for that or any other reason, it goes back in front of the actor's other messages, and runs again on
  whichever node turns out to own the actor.
- **Effects outside the database can happen twice.** A message that runs again repeats what its handler did before it
  failed, and so does one that the new owner was handling too: an HTTP call is made again, an e-mail is sent again. Only
  what is saved with the actor counts once. Make such calls idempotent, or send a message for them instead, which goes
  out with the actor's save.
- **A new owner that takes longer to start** than the node waits in step 2 isn't seen in step 3. For a moment both nodes
  run the slot, until the old one finds out from its next health checks.
- **A clock that doesn't jump** when the machine wakes up hides the freeze. The node goes by the system's time, like the
  health checks themselves, so a virtual machine has to have its clock synchronized when it's resumed.

::: warning
Apart from the single retry after a lost version check, Wolverine doesn't retry a failed actor message by default. A message
that failed while its node was out of touch is the one exception, whether you have an error handling policy or not. It
happens at most once each time the node was out of touch, and that attempt isn't counted. If the message fails again after
that, your error handling policies decide as usual, and without one it's dead-lettered.
:::

For those moments, where a node can still finish a message it was already running, the version check
keeps each actor's saved state right, but both nodes may run handlers for the same actor. After the actor's one retry for a
conflict, your own rule for a `ConcurrencyException` decides, and without one the message is dead-lettered, so a rule such
as `opts.Policies.OnException<ConcurrencyException>().RetryTimes(3)` is still a good idea.

<!-- spec: An owner that was out of touch -->
**Rule: A node that wakes up after its slots were given away runs nothing for their actors, and what it holds goes to the new owner**

*messages a woken node still holds are handled by the new owner in order*

- **Given** node `one` is the leader
- **And** node `two` owns the slot of the beacon `#theBeacon`
- **And** `LightBeacon(BeaconId: #theBeacon)` has been sent from node `two`
- **And** the beacon `#theBeacon` is held in memory on node `two`
- **And** node `two` is frozen, and its health checks stop
- **And** the leader gives the slot of the beacon `#theBeacon` to node `one`
- **And** the slot of the beacon `#theBeacon` is to stay on node `one`
- **When** node `two` wakes up, and goes on with `Flash(BeaconId: #theBeacon, Number: 1)` and `Flash(BeaconId: #theBeacon, Number: 2)` before anything else
- **Then** after `2 seconds`, the beacon `#theBeacon` has not flashed on node `two`
- **And** the beacon `#theBeacon` is not held in memory on node `two`
- **When** node `two` writes a health check again
- **Then** the beacon `#theBeacon` flashed `1 on one, 2 on one`
- **And** node `two` no longer owns the slot of the beacon `#theBeacon`
- **And** no message was dead-lettered

*a reminder that comes due on a woken node fires on the new owner*

- **Given** node `one` is the leader
- **And** node `two` owns the slot of the beacon `#theBeacon`
- **And** `LightBeacon(BeaconId: #theBeacon)` has been sent from node `two`
- **And** `DimLater(BeaconId: #theBeacon)` has been sent from node `two`
- **And** node `two` is frozen, and its health checks stop
- **And** the leader gives the slot of the beacon `#theBeacon` to node `one`
- **And** the slot of the beacon `#theBeacon` is to stay on node `one`
- **When** `15 minutes` later, node `two` wakes up and looks for due reminders before anything else
- **Then** the beacon `#theBeacon` was not dimmed
- **When** node `two` writes a health check again
- **And** the slots of node `one` look for due reminders
- **Then** the beacon `#theBeacon` was dimmed on node `one`
- **And** node `two` no longer owns the slot of the beacon `#theBeacon`

**Rule: A pause of the slot's listener changes nothing: when it ends the node still holds the slot, and it never brings back a slot that was given up**

*a listener that starts again on a woken node does not end the hold*

- **Given** node `one` is the leader
- **And** node `two` owns the slot of the beacon `#theBeacon`
- **And** `LightBeacon(BeaconId: #theBeacon)` has been sent from node `two`
- **And** node `two` is frozen, and its health checks stop
- **And** node `two` pauses its listener for the slot of the beacon `#theBeacon` for `8 seconds`
- **And** the leader gives the slot of the beacon `#theBeacon` to node `one`
- **And** the slot of the beacon `#theBeacon` is to stay on node `one`
- **When** the pause of node `two`'s listener for the slot of the beacon `#theBeacon` is over, and it listens again
- **And** node `two` wakes up, and goes on with `Flash(BeaconId: #theBeacon, Number: 1)` and `Flash(BeaconId: #theBeacon, Number: 2)` before anything else
- **Then** after `2 seconds`, the beacon `#theBeacon` has not flashed on node `two`
- **When** node `two` writes a health check again
- **Then** the beacon `#theBeacon` flashed `1 on one, 2 on one`
- **And** node `two` no longer owns the slot of the beacon `#theBeacon`
- **And** no message was dead-lettered

*the end of a pause does not bring back a slot the node gave up*

- **Given** node `one` is the leader
- **And** node `two` owns the slot of the beacon `#theBeacon`
- **And** `LightBeacon(BeaconId: #theBeacon)` has been sent from node `two`
- **And** node `two` is frozen, and its health checks stop
- **And** the leader gives the slot of the beacon `#theBeacon` to node `one`
- **And** the slot of the beacon `#theBeacon` is to stay on node `one`
- **When** node `two` wakes up, and goes on with `Flash(BeaconId: #theBeacon, Number: 1)` and `Flash(BeaconId: #theBeacon, Number: 2)` before anything else
- **Given** node `two` pauses its listener for the slot of the beacon `#theBeacon` for `15 seconds`
- **When** node `two` writes a health check again
- **Then** the beacon `#theBeacon` flashed `1 on one, 2 on one`
- **And** node `two` no longer owns the slot of the beacon `#theBeacon`
- **And** after `17 seconds`, node `two` still does not listen to the slot of the beacon `#theBeacon`
- **And** no message was dead-lettered

**Rule: After an outage of the message store every node finds its slots still its own, and goes on by itself**

*no slot moves and what was held is handled where it was*

- **Given** node `one` is the leader
- **And** node `two` owns the slot of the beacon `#theBeacon`
- **And** `LightBeacon(BeaconId: #theBeacon)` has been sent from node `two`
- **And** the message store is away, and neither node can write a health check
- **When** `Flash(BeaconId: #theBeacon, Number: 1)` is sent from node `two`, and nothing waits for it to be handled
- **And** `Flash(BeaconId: #theBeacon, Number: 2)` is sent from node `two`, and nothing waits for it to be handled
- **Then** after `1 second`, the flashes of the beacon `#theBeacon` are still `(none)`
- **When** the message store is back
- **Then** the beacon `#theBeacon` flashed `1 on two, 2 on two`
- **And** node `two` still owns the slot of the beacon `#theBeacon`
- **And** no message was dead-lettered

**Rule: A node that does not know whether it still owns a slot takes none of the slot's messages back from the inbox**

*a node out of touch takes no messages back from the inbox*

- **Given** node `one` is the leader
- **And** node `two` owns the slot of the beacon `#theBeacon`
- **And** `LightBeacon(BeaconId: #theBeacon)` has been sent from node `two`
- **And** the message store is away, and neither node can write a health check
- **When** `Flash(BeaconId: #theBeacon, Number: 1)` is sent from node `two`, and nothing waits for it to be handled
- **And** `Flash(BeaconId: #theBeacon, Number: 2)` is sent from node `two`, and nothing waits for it to be handled
- **And** the inbox messages of node `two` are handed back, as its peers do for a node they take for gone
- **Then** after `3 seconds`, no node has taken the `2` messages for itself
- **When** the message store is back
- **Then** the beacon `#theBeacon` flashed `1 on two, 2 on two`
- **And** no message was dead-lettered

**Rule: A message that was already running when the node lost touch may finish, and its save counts only if no other node saved the actor meanwhile**

*a running message finishes and the next one waits*

- **Given** node `one` is the leader
- **And** node `two` owns the slot of the beacon `#theBeacon`
- **And** `LightBeacon(BeaconId: #theBeacon)` has been sent from node `two`
- **And** `SlowFlash(BeaconId: #theBeacon, Number: 1)` is being handled on node `two`
- **And** the message store is away, and neither node can write a health check
- **When** `Flash(BeaconId: #theBeacon, Number: 2)` is sent from node `two`, and nothing waits for it to be handled
- **And** the handler of the beacon `#theBeacon` that was running on node `two` finishes
- **Then** the beacon `#theBeacon` flashed `1 on two`
- **And** after `1 second`, the flashes of the beacon `#theBeacon` are still `1 on two`
- **When** the message store is back
- **Then** the beacon `#theBeacon` flashed `1 on two, 2 on two`
- **And** node `two` still owns the slot of the beacon `#theBeacon`

*a running message whose slot moved counts once on the new owner*

- **Given** node `one` is the leader
- **And** node `two` owns the slot of the beacon `#theBeacon`
- **And** `LightBeacon(BeaconId: #theBeacon)` has been sent from node `two`
- **And** `SlowFlash(BeaconId: #theBeacon, Number: 1)` is being handled on node `two`
- **And** node `two` is frozen, and its health checks stop
- **And** the leader gives the slot of the beacon `#theBeacon` to node `one`
- **And** the slot of the beacon `#theBeacon` is to stay on node `one`
- **And** `Signal(BeaconId: #theBeacon)` has been sent from node `one`
- **When** the handler of the beacon `#theBeacon` that was running on node `two` finishes
- **And** node `two` writes a health check again
- **Then** the beacon `#theBeacon` flashed `1 on one`
- **And** the messages of the beacon `#theBeacon` were handled on nodes `two, one`, in that order
- **And** node `two` no longer owns the slot of the beacon `#theBeacon`
- **And** no message was dead-lettered

**Rule: A message that fails while the node does not know whether it still owns the slot waits with the others, and is not dead-lettered**

*a version conflict out of touch does not dead letter the message*

- **Given** node `one` is the leader
- **And** node `two` owns the slot of the beacon `#theBeacon`
- **And** `LightBeacon(BeaconId: #theBeacon)` has been sent from node `two`
- **And** `SlowFlash(BeaconId: #theBeacon, Number: 1)` is being handled on node `two`
- **And** the message store is away, and neither node can write a health check
- **When** `Flash(BeaconId: #theBeacon, Number: 2)` is sent from node `two`, and nothing waits for it to be handled
- **And** the handler of the beacon `#theBeacon` that was running on node `two` fails with a version conflict, every time it runs
- **Then** no message was dead-lettered
- **When** nothing else saves the beacon `#theBeacon` on node `two` any more
- **And** the message store is back
- **Then** the beacon `#theBeacon` flashed `1 on two, 2 on two`
- **And** no message was dead-lettered

**Rule: A message goes back at most once each time its node was out of touch. A second failure follows the usual error rules**

*a message that fails again once the node is back in touch is dead lettered*

- **Given** node `one` is the leader
- **And** node `two` owns the slot of the beacon `#theBeacon`
- **And** `LightBeacon(BeaconId: #theBeacon)` has been sent from node `two`
- **And** `SlowFlash(BeaconId: #theBeacon, Number: 1)` is being handled on node `two`
- **And** the message store is away, and neither node can write a health check
- **When** `Flash(BeaconId: #theBeacon, Number: 2)` is sent from node `two`, and nothing waits for it to be handled
- **And** the handler of the beacon `#theBeacon` that was running on node `two` fails with `The lamp is broken`, every time it runs
- **Then** the slow flash of the beacon `#theBeacon` has run `1` times on node `two`
- **And** no message was dead-lettered
- **When** the message store is back
- **Then** only `SlowFlash` was dead-lettered, with `The lamp is broken`
- **And** the beacon `#theBeacon` flashed `2 on two`
- **And** the slow flash of the beacon `#theBeacon` has run `2` times on node `two`

**Rule: With HoldSlotsWhenOutOfTouch turned off, a node that wakes up runs what it holds, next to the new owner**

*a woken node handles what it holds when the hold is turned off*

- **Given** node `one` is the leader
- **And** node `two` owns the slot of the beacon `#theBeacon`
- **And** `LightBeacon(BeaconId: #theBeacon)` has been sent from node `two`
- **And** node `two` is frozen, and its health checks stop
- **And** the leader gives the slot of the beacon `#theBeacon` to node `one`
- **And** the slot of the beacon `#theBeacon` is to stay on node `one`
- **When** node `two` wakes up, and goes on with `Flash(BeaconId: #theBeacon, Number: 1)` and `Flash(BeaconId: #theBeacon, Number: 2)` before anything else
- **Then** the beacon `#theBeacon` flashed `1 on two, 2 on two`

<sup>Specification: <a href='https://github.com/JasperFx/wolverine/blob/main/src/Testing/ActorTests/Specs/TwoNodes/an_owner_that_was_out_of_touch.cs' title='Specification source'>an_owner_that_was_out_of_touch.cs</a></sup>
<!-- endSpec -->

On Kafka and Pulsar <Badge type="tip" text="7.5" />:

<!-- spec: An owner that was out of touch, on Kafka and Pulsar -->
**Rule: A node that wakes up after its Kafka slots were given away runs nothing it had already read, and the new owner does**

*messages a woken node had read from kafka are handled by the new owner*

- **Given** node `one` is the leader
- **And** node `two` owns the slot of the beacon `#theBeacon`
- **And** `LightBeacon(BeaconId: #theBeacon)` has been sent from node `two`
- **And** the beacon `#theBeacon` is held in memory on node `two`
- **And** node `two` is frozen, and its health checks stop
- **And** the leader gives the slot of the beacon `#theBeacon` to node `one`
- **And** the slot of the beacon `#theBeacon` is to stay on node `one`
- **When** node `two` wakes up, and goes on with `Flash(BeaconId: #theBeacon, Number: 1)` and `Flash(BeaconId: #theBeacon, Number: 2)` before anything else
- **Then** after `2 seconds`, the beacon `#theBeacon` has not flashed on node `two`
- **And** the beacon `#theBeacon` is not held in memory on node `two`
- **When** node `two` writes a health check again
- **Then** the beacon `#theBeacon` flashed `1 on one, 2 on one`
- **And** node `two` no longer owns the slot of the beacon `#theBeacon`
- **And** no message was dead-lettered

**Rule: After an outage of the message store a node finds its Kafka or Pulsar slots still its own, and goes on by itself**

*a kafka slot does not move and what was held is handled where it was*

- **Given** node `one` is the leader
- **And** node `two` owns the slot of the beacon `#theBeacon`
- **And** `LightBeacon(BeaconId: #theBeacon)` has been sent from node `two`
- **And** the message store is away, and neither node can write a health check
- **When** `Flash(BeaconId: #theBeacon, Number: 1)` is sent from node `two`, and nothing waits for it to be handled
- **And** `Flash(BeaconId: #theBeacon, Number: 2)` is sent from node `two`, and nothing waits for it to be handled
- **Then** after `1 second`, the flashes of the beacon `#theBeacon` are still `(none)`
- **When** the message store is back
- **Then** the beacon `#theBeacon` flashed `1 on two, 2 on two`
- **And** node `two` still owns the slot of the beacon `#theBeacon`
- **And** no message was dead-lettered

**Rule: On Pulsar a woken node runs nothing it had already read until the message store says whose slot it is**

*messages a woken node had read from pulsar wait until it knows whose slot it is*

- **Given** node `one` is the leader
- **And** node `two` owns the slot of the beacon `#theBeacon`
- **And** `LightBeacon(BeaconId: #theBeacon)` has been sent from node `two`
- **And** the beacon `#theBeacon` is held in memory on node `two`
- **And** node `two` is frozen, and its health checks stop
- **And** the leader gives the slot of the beacon `#theBeacon` to node `one`
- **When** node `two` wakes up, and goes on with `Flash(BeaconId: #theBeacon, Number: 1)` and `Flash(BeaconId: #theBeacon, Number: 2)` before anything else
- **Then** after `2 seconds`, the beacon `#theBeacon` has not flashed on node `two`
- **And** the beacon `#theBeacon` is not held in memory on node `two`
- **When** node `two` writes a health check again
- **Then** the beacon `#theBeacon` flashed `1 on two, 2 on two`
- **And** no message was dead-lettered

**Rule: After an outage of the message store a node finds its Kafka or Pulsar slots still its own, and goes on by itself**

*a pulsar slot does not move and what was held is handled where it was*

- **Given** node `one` is the leader
- **And** node `two` owns the slot of the beacon `#theBeacon`
- **And** `LightBeacon(BeaconId: #theBeacon)` has been sent from node `two`
- **And** the message store is away, and neither node can write a health check
- **When** `Flash(BeaconId: #theBeacon, Number: 1)` is sent from node `two`, and nothing waits for it to be handled
- **And** `Flash(BeaconId: #theBeacon, Number: 2)` is sent from node `two`, and nothing waits for it to be handled
- **Then** after `1 second`, the flashes of the beacon `#theBeacon` are still `(none)`
- **When** the message store is back
- **Then** the beacon `#theBeacon` flashed `1 on two, 2 on two`
- **And** node `two` still owns the slot of the beacon `#theBeacon`
- **And** no message was dead-lettered

<sup>Specification: <a href='https://github.com/JasperFx/wolverine/blob/main/src/Testing/ActorTransportTests/Specs/an_owner_that_was_out_of_touch_on_kafka_and_pulsar.cs' title='Specification source'>an_owner_that_was_out_of_touch_on_kafka_and_pulsar.cs</a></sup>
<!-- endSpec -->

<!-- spec: A Kafka slot read by two nodes -->
**Rule: On Kafka the consumer group keeps a second node off a slot topic with one partition**

*only one node in the group reads a kafka slot*

- **Given** two nodes in one consumer group, each listening to every slot topic of one actor topology on Kafka
- **When** `100` devices are registered through the first slot's topic
- **Then** one node handled all `100` registrations, and the other none

<sup>Specification: <a href='https://github.com/JasperFx/wolverine/blob/main/src/Testing/ActorTransportTests/Specs/a_kafka_slot_read_by_two_nodes.cs' title='Specification source'>a_kafka_slot_read_by_two_nodes.cs</a></sup>
<!-- endSpec -->

A SQLite file isn't shared between machines, so actors on SQLite slots run on a single node, and there's no second
reader to keep off a slot. The fence doesn't cover SQLite queues, and a node on them isn't warned about it.

<!-- spec: Actors on SQLite slots need no fence -->
**Rule: A single node on SQLite slots needs no fence**

*actors on sqlite slots run without a fence*

- **When** a single node starts with actor slots on SQLite queues
- **Then** this node owns both slots, and the database fence of each slot's listener is `NotFenced`
- **And** no warning naming `FenceExclusiveDatabaseQueueListeners` is logged

**Rule: On SQLite slots, the first message to a new actor is handled at once**

*the first message to a new actor on sqlite slots is handled at once*

- **When** a single node starts with actor slots on SQLite queues
- **Then** this node owns both slots, and the database fence of each slot's listener is `NotFenced`
- **When** a message registers a new device
- **Then** the message was handled within `5` seconds
- **And** the actor registry has the device
- **And** no warning naming `database is locked` is logged

<sup>Specification: <a href='https://github.com/JasperFx/wolverine/blob/main/src/Testing/ActorTests/Specs/actors_on_sqlite_slots_need_no_fence.cs' title='Specification source'>actors_on_sqlite_slots_need_no_fence.cs</a></sup>
<!-- endSpec -->

## The Registry

Wolverine records every actor in the `wolverine_actors` table right after its first successful message. When a slot
starts on a node, that node loads the slot's registered actors into memory in the background, and an actor that
hasn't been loaded yet is loaded by its next message.

::: tip
That load takes in every active actor registered in the slot (an event-sourced actor is loaded by its first message
instead), and without an idle timeout or a `MaxLoadedActorsPerSlot` they all stay in memory.
That's what you want for hundreds or thousands of actors. If you expect a great many more than that, give the actor
type an `IdleTimeout` with `ForActor<T>(x => x.IdleTimeout = ...)`, so the actors nobody is talking to are dropped
from memory. A passivated actor isn't loaded again when a slot starts, only by its next message or reminder.
:::

`IActorRegistry` is the runtime API for actors:

<!-- snippet: sample_actor_registry_usage -->
<a id='snippet-sample_actor_registry_usage'></a>
```cs
var registry = host.Services.GetRequiredService<IActorRegistry>();

// Start an actor through its own slot, and get its identity back
var device = await registry.StartAsync(new RegisterDevice(deviceId));

// Look one up, or page through them
var snapshot = await registry.FindAsync(device);
var page = await registry.QueryAsync(new ActorQuery { Alias = "device", Status = ActorStatus.Active });

// Stop it after the messages already in its mailbox, or just drop it from memory
var stopped = await registry.StopAsync(device);
var passivated = await registry.PassivateAsync(device);
```
<sup><a href='https://github.com/JasperFx/wolverine/blob/main/src/Samples/DocumentationSamples/ActorSamples.cs#L87-L102' title='Snippet source file'>snippet source</a> | <a href='#snippet-sample_actor_registry_usage' title='Start of snippet'>anchor</a></sup>
<!-- endSnippet -->

The controls answer with an `ActorControlResult` that says what actually happened: `Accepted`, `NotFound`,
`AlreadyCompleted`, `UnknownActorType` or `Refused`. `StopAsync()` puts a stop message in the actor's own mailbox, so
the actor never stops halfway through its own work.

`StopAsync()` works for an actor that belongs to a tenant too <Badge type="tip" text="7.0" />. The actor's state is
completed where that tenant's sagas are kept: through a session for the tenant on Marten, Polecat and Fisher (conjoined
or database per tenant), through the tenant's `DbContext` under Wolverine-managed EF Core multi-tenancy, and in the
tenant's own database for the lightweight saga tables under database-per-tenant storage. It answers `Refused` only for a
saga storage that says it can't complete a tenant's saga. The same tenant-aware calls are on
`IWolverineRuntime.SagaStorage` for any saga, actor or not: `CompleteSagaAsync(sagaTypeName, id, reason, tenantId, token)`,
`ReadSagaAsync(sagaTypeName, id, tenantId, token)` and `SupportsSagaCompletion(sagaTypeName, tenantId)`. See
[Completing a Saga from Outside its Handlers](/guide/durability/sagas#completing-a-saga-from-outside-its-handlers).

### Listing, Finding and Counting Actors <Badge type="tip" text="7.0" />

`ActorQuery` filters by `Alias`, `TenantId` and `Status`, and it also takes:

* `IdPrefix`, which keeps only the actors whose id starts with that text. The match is literal, so `%` and `_` aren't
  wildcards, but whether it's case sensitive is up to your database's collation
* `OrderBy`, which is `ActorQueryOrder.Uri` (by identity, the default), `LastActivityAscending` (longest since the
  actor was registered or last changed status first) or `LastActivityDescending` (most recently registered, loaded again,
  paused, resumed or passivated first). The registry's last activity isn't moved by every message an actor handles.
  Actors with the same last activity are ordered by identity, so paging is stable
* `PageNumber` (from 1, the default) and `PageSize` (100 by default). Each page comes back with the `TotalCount` of
  every actor that matches

`QueryAsync()` returns bare `ActorRecord`s. When you want to show where each actor is, `QuerySnapshotsAsync()` returns the
same page as `ActorSnapshot`s, each with its `Slot` and `OwningNodeNumber`. It reads the node assignments once for the
whole page rather than once per actor. `LoadedOnThisNode` still only tells you what the node you asked has in memory:

<!-- snippet: sample_actor_registry_paging -->
<a id='snippet-sample_actor_registry_paging'></a>
```cs
// The 50 actors that were registered or last changed status the longest ago, and which node owns each one
var stale = await registry.QuerySnapshotsAsync(new ActorQuery
{
    Alias = "import",
    Status = ActorStatus.Active,
    OrderBy = ActorQueryOrder.LastActivityAscending,
    PageSize = 50
});

foreach (var snapshot in stale.Actors)
{
    Console.WriteLine($"{snapshot.Actor} is in slot {snapshot.Slot}, owned by node {snapshot.OwningNodeNumber}");
}

// Find one actor without knowing its whole id
var found = await registry.QueryAsync(new ActorQuery { Alias = "device", IdPrefix = "sensor-42" });
```
<sup><a href='https://github.com/JasperFx/wolverine/blob/main/src/Samples/DocumentationSamples/ActorSamples.cs#L109-L128' title='Snippet source file'>snippet source</a> | <a href='#snippet-sample_actor_registry_paging' title='Start of snippet'>anchor</a></sup>
<!-- endSnippet -->

To count actors without paging through them, there are three grouped queries over the registry. Each one counts for one
tenant or, by default, for every tenant added up:

<!-- snippet: sample_actor_registry_counts -->
<a id='snippet-sample_actor_registry_counts'></a>
```cs
// How many of each actor type have each status, Paused and Completed included
IReadOnlyList<ActorCount> byType = await registry.CountAsync();

// How many of each actor type and status are in each slot, with the slot's topology and owning node
IReadOnlyList<ActorSlotCount> bySlot = await registry.CountBySlotAsync();

// The same, added up by owning node: which node is carrying the most actors
IReadOnlyList<ActorNodeCount> byNode = await registry.CountByNodeAsync(tenantId: "tenant1");
```
<sup><a href='https://github.com/JasperFx/wolverine/blob/main/src/Samples/DocumentationSamples/ActorSamples.cs#L130-L141' title='Snippet source file'>snippet source</a> | <a href='#snippet-sample_actor_registry_counts' title='Start of snippet'>anchor</a></sup>
<!-- endSnippet -->

A combination with no actors isn't listed. As with a snapshot's `OwningNodeNumber`, the owning node is null for a slot
that isn't assigned to any node right now, and for every slot outside of `Balanced` mode. The slot counts only cover
the actor types your application has today, so registry rows left behind by an actor type you've since removed show up
in `CountAsync()` but not in the counts by slot.

### Reading an Actor's State <Badge type="tip" text="7.5" />

`StateAsync<TActor>(id)` reads an actor's last saved state from its storage, on any node, without going through the
actor's mailbox. It doesn't wait for the messages queued for the actor, or for a long-running step, so a dashboard or a
query endpoint can read an actor that's busy:

```cs
var registry = host.Services.GetRequiredService<IActorRegistry>();

// null when no state is stored for the device
var device = await registry.StateAsync<Device>(deviceId);

// An actor that belongs to a tenant is read from that tenant's storage
var other = await registry.StateAsync<Device>(deviceId, tenantId: "red");
```

* The answer is a copy of its own. It's never the actor its slot holds in memory, and changing it changes nothing
* Reading an actor doesn't load it into memory or register it, so a passivated actor stays passivated
* The answer is behind the actor by at most the message it's handling right now, which hasn't been saved yet
* An event-sourced actor's state is its event stream, so `StateAsync()` refuses it with an
  [InvalidActorException](/errors/invalid-actor-exception). Read its stream from the event store instead
* `StateAsync()` has a default implementation on the interface, so an `IActorRegistry` you write yourself, a test fake
  for instance, still compiles without it. Calling it on such a registry throws `NotSupportedException`

#### Over HTTP <Badge type="tip" text="7.5" />

In a [Wolverine.Http](/guide/http/) endpoint, put `[ActorState]` on a parameter of the actor's type, and Wolverine
loads it through `StateAsync()` before the endpoint runs. The endpoint itself stays synchronous:

<!-- snippet: sample_reading_an_actors_state_over_http -->
<a id='snippet-sample_reading_an_actors_state_over_http'></a>
```cs
// [ActorState] loads the actor's last saved state through IActorRegistry.StateAsync(): a copy of its own, read from
// storage on whichever node takes the request, without going through the actor's mailbox. No thermometer, no 404
[WolverineIgnore]
public static class ThermometerEndpoints
{
    [WolverineGet("/thermometers/{id}")]
    public static Thermometer Get([ActorState] Thermometer thermometer) => thermometer;

    // The identity under a name of its own
    [WolverineGet("/sites/{site}/thermometers/{thermometerId}/latest")]
    public static double Latest(string site, [ActorState("thermometerId")] Thermometer thermometer) =>
        thermometer.Temperatures.LastOrDefault();
}
```
<sup><a href='https://github.com/JasperFx/wolverine/blob/main/src/Http/Wolverine.Http.Tests/Actors/reading_an_actors_state_over_http_6941.cs#L38-L54' title='Snippet source file'>snippet source</a> | <a href='#snippet-sample_reading_an_actors_state_over_http' title='Start of snippet'>anchor</a></sup>
<!-- endSnippet -->

`[ActorState]` works like [`[Entity]`](/guide/handlers/persistence#automatically-loading-entities-to-method-parameters), and takes the same settings:

* The identity comes from the argument name you give it, then `{ActorType}Id`, then `Id`, found in a route value, the
  query string or the request body
* When there's no such actor, a parameter that isn't nullable answers `404`, and a nullable one gets `null`.
  `Required`, `OnMissing` and `MissingMessage` change that just as they do for `[Entity]`, and the OpenAPI
  description lists the `404` with the actor type as the `200`
* An actor that belongs to a tenant is read from the storage of the request's tenant
* Everything above about `StateAsync()` holds: the endpoint gets a copy of its own, from any node, without waiting
  behind the actor's mailbox, and the read doesn't load the actor into memory or register it
* An event-sourced actor, or a type that isn't an actor, is refused when Wolverine generates the endpoint's code

`[ActorState]` comes from `WolverineFx.Actors`, and also works on the parameter of a message handler that isn't the
actor's own.

::: details The specifications
<!-- spec: Reading an actor's state -->
**Rule: Over HTTP, a GET with an [ActorState] parameter answers with the actor's saved state, or 404**

*an http get reads an actors saved state*

- **Given** `RegisterDevice(DeviceId: #theDevice)` has already been received
- **And** `DeviceReading(DeviceId: #theDevice, Value: 20.5)` has already been received
- **And** `DeviceReading(DeviceId: #theDevice, Value: 21)` has already been received
- **When** GET /devices/`#theDevice` is called
- **Then** the response status is `200`
- **And** the response body is the device, with the readings `20.5, 21`

*an http get for an actor that does not exist answers 404*

- **When** GET /devices/`#theDevice` is called
- **Then** the response status is `404`
- **And** the `Device` `#theDevice` is not in the registry

**Rule: An actor's last saved state can be read without going through its mailbox**

*the saved state is read on the node that owns the actor*

- **Given** `RegisterDevice(DeviceId: #theDevice)` has already been received
- **And** `DeviceReading(DeviceId: #theDevice, Value: 20.5)` has already been received
- **And** `DeviceReading(DeviceId: #theDevice, Value: 21)` has already been received
- **When** the device `#theDevice`'s state is read
- **Then** the answer has the readings `20.5, 21`

*reading an actor that does not exist answers with nothing*

- **When** the device `#theDevice`'s state is read
- **Then** the answer is that there is no such device
- **And** the `Device` `#theDevice` is not in the registry
- **And** the `Device` `#theDevice` is not held in memory

**Rule: A read hands back a copy of its own that is never the actor in the slot**

*changing what a read returned does not change the actor*

- **Given** `RegisterDevice(DeviceId: #theDevice)` has already been received
- **And** `DeviceReading(DeviceId: #theDevice, Value: 20.5)` has already been received
- **And** the device `#theDevice`'s state was read, and the caller added the reading `99` to what it was given
- **When** `DeviceReading(DeviceId: #theDevice, Value: 21)` is received
- **Then** the device `#theDevice` has handled the readings `20.5, 21`, in that order

*reading a passivated actor does not bring it into memory*

- **Given** `RegisterDevice(DeviceId: #theDevice)` has already been received
- **And** `DeviceReading(DeviceId: #theDevice, Value: 20.5)` has already been received
- **And** an operator has dropped the `Device` `#theDevice` from memory
- **When** the device `#theDevice`'s state is read
- **Then** the answer has the readings `20.5`
- **And** the `Device` `#theDevice` is not held in memory
- **And** the `Device` `#theDevice` is registered as `Passivated`

**Rule: A read of the saved state never waits behind the actor's mailbox**

*a read is answered while a long step runs*

- **Given** `StartReindex(ReindexId: #theReindex)` has already been received
- **And** the reindex `#theReindex` is running a step over `5` pages, and has reported page `2`
- **When** the reindex `#theReindex`'s state is read
- **Then** the step of the `Reindex` `#theReindex` is still running
- **And** the answer says the reindex is `not finished`

**Rule: A read of the saved state is behind by at most the message that is running right now**

*a read sees a message once it has finished*

- **Given** `StartReindex(ReindexId: #theReindex)` has already been received
- **And** the reindex `#theReindex` is running a step over `5` pages, and has reported page `2`
- **And** the reindex `#theReindex`'s state was read
- **Then** the answer says the reindex is `not finished`
- **When** the step of the reindex `#theReindex` runs to its end, and its state is read again
- **Then** the answer says the reindex is `finished`

**Rule: A registry written by the application that does not read state says so when asked to**

*a hand written registry refuses to read state as not supported*

- **Given** a registry written by the application, which implements only the members it must
- **When** the device `#theDevice`'s state is read through that registry
- **Then** the read is refused with a NotSupportedException

<sup>Specification: <a href='https://github.com/JasperFx/wolverine/blob/main/src/Testing/ActorTests/Specs/reading_an_actors_state_over_http.cs' title='Specification source'>reading_an_actors_state_over_http.cs</a>, <a href='https://github.com/JasperFx/wolverine/blob/main/src/Testing/ActorTests/Specs/reading_an_actors_state.cs' title='Specification source'>reading_an_actors_state.cs</a></sup>
<!-- endSpec -->

<!-- spec: Actors of a tenant/the same id in two tenants reads two different actors -->
**Rule: The registry reads a tenant's actor from where that tenant's state is kept**

*the same id in two tenants reads two different actors*

- **Given** `InstallMeter(MeterId: #theMeter)` has already been received for tenant `acme`
- **And** `InstallMeter(MeterId: #theMeter)` has already been received for tenant `globex`
- **And** `RecordUsage(MeterId: #theMeter, Kwh: 5)` has already been received for tenant `acme`
- **And** `RecordUsage(MeterId: #theMeter, Kwh: 7)` has already been received for tenant `globex`
- **When** the state of the meter `#theMeter` of tenant `globex` is read through the registry
- **Then** the answer is a meter that has recorded `7` kWh

<sup>Specification: <a href='https://github.com/JasperFx/wolverine/blob/main/src/Testing/ActorTests/Specs/actors_of_a_tenant.cs' title='Specification source'>actors_of_a_tenant.cs</a></sup>
<!-- endSpec -->

<!-- spec: Several actors on a cluster of two nodes/the saved state is read on a node that does not own the actor -->
**Rule: An actor's last saved state can be read on a node that does not own the actor**

*the saved state is read on a node that does not own the actor*

- **Given** `LightBeacon(BeaconId: #theBeacon)` has been sent from node `two`
- **And** `Signal(BeaconId: #theBeacon)` has been sent from node `two`
- **When** the state of the beacon `#theBeacon` is read on node `one`
- **Then** the answer is a beacon whose messages were handled on nodes `two, two`
- **And** the beacon `#theBeacon` is not held in memory on node `one`

<sup>Specification: <a href='https://github.com/JasperFx/wolverine/blob/main/src/Testing/ActorTests/Specs/TwoNodes/several_actors_on_two_nodes.cs' title='Specification source'>several_actors_on_two_nodes.cs</a></sup>
<!-- endSpec -->
:::

### Pausing and Resuming an Actor <Badge type="tip" text="7.0" />

Sometimes you need one actor to hold still and carry on later: an import hammering a downstream system that's having
an incident, an actor failing every message for a reason that needs a fix, or a tenant who asked for their jobs to be
suspended. Stopping it throws its work away, and leaving it running fills your dead letter queue:

<!-- snippet: sample_pausing_and_resuming_an_actor -->
<a id='snippet-sample_pausing_and_resuming_an_actor'></a>
```cs
await registry.PauseAsync(import, "The billing API is down, INC-4211");

// ...later
await registry.ResumeAsync(import);
```
<sup><a href='https://github.com/JasperFx/wolverine/blob/main/src/Samples/DocumentationSamples/ActorSamples.cs#L148-L155' title='Snippet source file'>snippet source</a> | <a href='#snippet-sample_pausing_and_resuming_an_actor' title='Start of snippet'>anchor</a></sup>
<!-- endSnippet -->

While an actor is paused:

* Its mailbox isn't dispatched. Messages for it keep arriving and wait in its mailbox in the order they came, and it
  handles them in that order once it's resumed
* A message or [long-running step](#long-running-work) that was already running isn't interrupted. Use
  `CancelStepAsync()` to stop a step; the pause then holds whatever comes next, including the step's message when it
  runs again
* Reminders that come due wait, and each one fires once when the actor is resumed, not once for every occurrence it
  missed
* It isn't passivated, however long it sits idle
* Its registry row has the `Paused` status and the reason you gave, so `QueryAsync()` can find paused actors and
  `FindAsync()` says why

`PauseAsync()` and `ResumeAsync()` take effect on the node that owns the actor's slot before they answer, whichever node
you call them on, so a message sent after `PauseAsync()` returns is held. When you call them on a node that doesn't own
the slot, it asks the other nodes and waits for the owner to confirm.

If a node doesn't answer within ten seconds, `PauseAsync()` and `ResumeAsync()` still answer `Accepted`, because the
pause is already on the registry row, and, unless the node that owns the slot did answer, the result's `Message` names
the nodes that couldn't be reached. If one of them owns the actor's slot, it applies the pause (or the resume) when the
slot next starts. `ResumeAsync()` answers
`Refused` for an actor that isn't paused, and both answer `Refused` in an application with no message store, because
the pause lives in the registry.

The pause is recorded on the actor's registry row, not just in memory, so it survives a slot handover or a restart. When
the slot moves, the messages the paused actor was holding go back to the inbox unacknowledged, and the slot's next owner
reads the pause from the registry before it dispatches anything, so it holds the actor too.

If the message store can't be reached when the slot starts <Badge type="tip" text="7.5" />, the slot dispatches nothing
until it has read which of its actors are paused or parked. It tries again as it does for
[its reminders](#when-a-slot-cant-read-its-reminders): half a second after the first failure, twice as long after each
one that follows, and never more than 30 seconds apart. The messages wait in the mailboxes, in order, and go back to the
inbox if the slot stops before then. Before 7.5 the slot went on without them, and a paused actor handled its messages
until the slot started again.

<!-- spec: A slot that cannot read its paused actors -->
**Rule: A slot that cannot read its paused actors when it starts runs nothing until it can, or until it stops**

*a paused actor stays paused once the message store is back*

- **Given** `OpenAuction(AuctionId: #theAuction, ClosesInSeconds: 3600)` has already been received
- **And** an operator has paused the `Auction` `#theAuction` because `under review`
- **And** the slot of the auction `#theAuction` has started again, and could not read which of its actors are paused
- **When** `PlaceBid(AuctionId: #theAuction, Amount: 100)` is sent, and nobody waits for it to be handled
- **Then** after `2 seconds`, the highest bid for the auction `#theAuction` is still `0`
- **When** the message store answers the slot of the auction `#theAuction` again
- **Then** after `1 second`, the highest bid for the auction `#theAuction` is still `0`
- **When** an operator resumes the `Auction` `#theAuction`
- **Then** the highest bid for the auction `#theAuction` is `100`

*the slot stops although it has not read them*

- **Given** `OpenAuction(AuctionId: #theAuction, ClosesInSeconds: 3600)` has already been received
- **And** an operator has paused the `Auction` `#theAuction` because `under review`
- **And** the slot of the auction `#theAuction` has started again, and could not read which of its actors are paused
- **When** `PlaceBid(AuctionId: #theAuction, Amount: 100)` is sent, and nobody waits for it to be handled
- **And** the slot of the auction `#theAuction` stops, within `10 seconds`
- **Then** after `1 second`, the highest bid for the auction `#theAuction` is still `0`

<sup>Specification: <a href='https://github.com/JasperFx/wolverine/blob/main/src/Testing/ActorTests/Specs/a_slot_that_cannot_read_its_paused_actors.cs' title='Specification source'>a_slot_that_cannot_read_its_paused_actors.cs</a></sup>
<!-- endSpec -->

A few choices worth knowing about:

* A paused actor's messages count toward its slot's buffering limits like any other messages, so a flood of messages to
  a paused actor eventually applies back pressure to its whole slot. Pause for an incident, not as a place to park
  traffic for days. The same goes for any actor that gets messages faster than it handles them: unless you give its
  actor type a [mailbox limit](#mailbox-limits) <Badge type="tip" text="7.5" />, a mailbox has no limit of its own,
  only its slot does. The limit is checked on a timer, so a slot can take
  in more than its maximum before it stops, and while it's stopped a message for an idle actor in the same slot waits
  too. The specification below shows it
* Controls that go through the actor's mailbox, like `StopAsync()`, `PassivateAsync()` and the reminder controls, wait
  behind the pause like everything else. Resume an actor before you stop it, or turn on the
  [control lane](#the-control-lane) <Badge type="tip" text="7.5" />, which lets a stop or a reminder control through to a
  paused actor
* An actor type can opt out with `[Actor("payments", Pausable = false)]` where holding its messages isn't safe, and
  `PauseAsync()` answers `Refused` for its actors. `ActorDescriptor.Pausable` says which types can be paused
* `UseActors()` adds a nullable `paused_reason` column to the `wolverine_actors` table

The same rules as specifications:

<!-- spec: Pausing and resuming an actor -->
**Rule: A paused actor's registry row has the Paused status and the reason it was paused for**

*a paused actor is registered as paused with the reason*

- **Given** `RegisterDevice(DeviceId: #theDevice)` has already been received
- **When** an operator pauses the `Device` `#theDevice` because `The billing API is down, INC-4211`
- **Then** the `Device` `#theDevice` is registered as Paused because `The billing API is down, INC-4211`

**Rule: While an actor is paused, messages for it keep arriving and wait in its mailbox**

*a paused actor holds its messages*

- **Given** `RegisterDevice(DeviceId: #theDevice)` has already been received
- **And** an operator has paused the `Device` `#theDevice` because `The billing API is down, INC-4211`
- **When** the readings `20.5, 21, 21.5` are sent to the device `#theDevice` one after another
- **Then** the `Device` `#theDevice` is holding `3` message(s) in its mailbox
- **And** the device `#theDevice` has handled no readings
- **And** for `1 second`: no `DeviceReading` is published

**Rule: A resumed actor handles the messages it held, in the order they came**

*a resumed actor handles what it held in order*

- **Given** `RegisterDevice(DeviceId: #theDevice)` has already been received
- **And** an operator has paused the `Device` `#theDevice` because `The billing API is down, INC-4211`
- **And** the readings `20.5, 21, 21.5` have been sent to the device `#theDevice` one after another, and wait in its mailbox
- **When** an operator resumes the `Device` `#theDevice`
- **Then** the device `#theDevice` has handled the readings `20.5, 21, 21.5`, in that order
- **And** the `Device` `#theDevice` is holding `0` message(s) in its mailbox
- **And** the `Device` `#theDevice` is registered as `Active`

**Rule: While an actor is paused, reminders that come due wait**

*a paused actors reminders wait*

- **Given** the application's clock reads `09:00`
- **And** `RegisterDevice(DeviceId: #theDevice)` has already been received
- **And** an operator has paused the `Device` `#theDevice` because `The billing API is down, INC-4211`
- **When** `5 minutes` passes
- **Then** the device `#theDevice` has run `0` health check(s)

**Rule: A reminder that came due while its actor was paused fires once when the actor is resumed, not once for every occurrence it missed**

*a reminder that came due while paused fires once on resume*

- **Given** the application's clock reads `09:00`
- **And** `RegisterDevice(DeviceId: #theDevice)` has already been received
- **And** an operator has paused the `Device` `#theDevice` because `The billing API is down, INC-4211`
- **And** `5 minutes` has passed
- **When** an operator resumes the `Device` `#theDevice`
- **And** the slots next look for due reminders
- **Then** the device `#theDevice` has run `1` health check(s)
- **And** the `Device` `#theDevice` has a `health-check` reminder that is next due in `1 minute`

**Rule: ResumeAsync() answers Refused for an actor that isn't paused**

*resuming an actor that is not paused is refused*

- **Given** `RegisterDevice(DeviceId: #theDevice)` has already been received
- **When** an operator asks to resume the `Device` `#theDevice`
- **Then** the registry answers `Refused`

**Rule: An actor type can opt out with Pausable = false, and PauseAsync() answers Refused for its actors**

*an actor whose type opts out cannot be paused*

- **Given** `OpenLedger(LedgerId: #theLedger)` has already been received
- **When** an operator asks to pause the `Ledger` `#theLedger` because `The billing API is down, INC-4211`
- **Then** the registry answers `Refused`
- **And** the `Ledger` `#theLedger` is registered as `Active`

**Rule: PauseAsync() answers NotFound for an actor that isn't registered**

*pausing an actor that is not there answers not found*

- **When** an operator asks to pause the `Device` `#aDeviceNobodyRegistered` because `The billing API is down, INC-4211`
- **Then** the registry answers `NotFound`

**Rule: The pause is recorded on the actor's registry row, so the slot's next owner holds the actor too**

*the pause is held when the slot stops and starts again*

- **Given** `RegisterDevice(DeviceId: #theDevice)` has already been received
- **And** an operator has paused the `Device` `#theDevice` because `The billing API is down, INC-4211`
- **And** the slot of the `Device` `#theDevice` has stopped on this node
- **And** the slot of the `Device` `#theDevice` has started again
- **When** the readings `20.5` are sent to the device `#theDevice` one after another
- **Then** the `Device` `#theDevice` is holding `1` message(s) in its mailbox
- **And** the device `#theDevice` has handled no readings
- **And** the `Device` `#theDevice` is registered as Paused because `The billing API is down, INC-4211`

**Rule: When the slot moves, the messages a paused actor was holding go back to the inbox, and the actor handles them once it's resumed**

*a message held when the slot stopped is handled after the resume*

- **Given** `RegisterDevice(DeviceId: #theDevice)` has already been received
- **And** an operator has paused the `Device` `#theDevice` because `The billing API is down, INC-4211`
- **And** the readings `20.5` have been sent to the device `#theDevice` one after another, and wait in its mailbox
- **And** the slot of the `Device` `#theDevice` has stopped on this node
- **And** the slot of the `Device` `#theDevice` has started again
- **When** an operator resumes the `Device` `#theDevice`
- **Then** the device `#theDevice` has handled the readings `20.5`, in that order

<sup>Specification: <a href='https://github.com/JasperFx/wolverine/blob/main/src/Testing/ActorTests/Specs/pausing_an_actor.cs' title='Specification source'>pausing_an_actor.cs</a></sup>
<!-- endSpec -->

<!-- spec: One hot actor and its slot -->
**Rule: An actor that receives faster than it handles fills its slot's buffers, and back pressure then holds up the whole slot**

*one hot actor applies back pressure to its slot*

- **Given** `InstallGauge(GaugeId: #theGauge)` has already been received
- **And** `InstallGauge(GaugeId: #theIdleGauge)` has already been received
- **And** the gauges `#theGauge` and `#theIdleGauge` live in the same slot
- **And** the gauge `#theGauge` is in the middle of a RecordPressureSlowly of `1` from its mailbox
- **When** `12` RecordPressure messages, of `2` upwards, are sent to the gauge `#theGauge`, and nobody waits for them
- **Then** the listener of the gauge `#theGauge`'s slot reports `TooBusy`
- **When** `RecordPressure(GaugeId: #theIdleGauge, Value: 50)` is sent, nobody waits for it, and `2 seconds` passes
- **Then** the gauge `#theIdleGauge` has stored no pressures
- **When** the gauge `#theGauge`'s RecordPressureSlowly is let through
- **Then** the listener of the gauge `#theGauge`'s slot reports `Accepting`
- **And** the gauge `#theIdleGauge` goes on to store the pressures `50.0`
- **And** the gauge `#theGauge` goes on to store the pressures `1.0, 2.0, 3.0, 4.0, 5.0, 6.0, 7.0, 8.0, 9.0, 10.0, 11.0, 12.0, 13.0`

<sup>Specification: <a href='https://github.com/JasperFx/wolverine/blob/main/src/Testing/ActorTests/Specs/one_hot_actor_and_its_slot.cs' title='Specification source'>one_hot_actor_and_its_slot.cs</a></sup>
<!-- endSpec -->

By default every registered actor stays in memory. An idle timeout (`ForActor<T>(x => x.IdleTimeout = ...)`, above)
passivates actors of that type after they've sat idle that long. A passivated actor stays registered, its reminders keep
firing, and its next message loads it again.

### Parking a Broken Actor <Badge type="tip" text="7.5" /> {#parking-a-broken-actor}

Wolverine's error handling deals with a bad message. A failure budget deals with a bad actor: one whose state can't be
loaded, or whose handlers fail for every message it gets. Give its actor type a budget, and once it has used it up, the
actor is parked:

```cs
opts.UseActors(actors =>
{
    actors.GlobalPartitioned(t => t.UseShardedPostgresqlQueues("actors", 8));

    // Park a pump once 5 of its messages have failed for good within a minute
    actors.ForActor<Pump>(x => x.ParkAfter(failures: 5, within: 1.Minutes()));
});
```

* Parking is a pause that Wolverine makes. A parked actor holds its messages in order, its reminders wait, and its
  registry row is `Paused`, with the budget and the last failure as the `PausedReason`, and its `IsParked` flag set
  (`ActorRecord.IsParked`, `ActorSnapshot.IsParked`). The park survives a slot handover or a restart, like any pause
* Only final failures count: a message that ended in the dead letter queue or was discarded by an error policy, and a
  reminder's message that failed. A failed load counts through the message whose load failed. An attempt that will be
  retried doesn't count, nor does the actor's one retry after a stale copy, nor a failed
  [ask](#asking-an-actor-through-its-mailbox), whose caller hears about it
* The message that used up the budget has already gone where its error handling sent it. Parking holds what comes after
* A parked actor only resumes through `IActorRegistry.ResumeAsync()`, from your code, CritterWatch or the MCP tools,
  which also clears its parked flag. There's no automatic resume yet
* An actor is normally registered by its first successful message. One that is parked before that, because its first
  messages all failed, is registered when it is parked, so it can be resumed like any other. If the parking can't be
  written to the registry right away, Wolverine keeps trying, and a resume waits for it, whichever node you call
  `ResumeAsync()` on: before it answers that the actor isn't paused, it asks the other nodes to finish writing a parking
  first. During a rolling upgrade, a node on an older Wolverine can't answer that question, so such a resume may wait up
  to ten seconds for it before it's refused
* An ask to a parked actor is refused at once with `ActorAskRefusal.Parked`, and isn't kept
* A parked actor still counts its held messages toward its slot's buffering limits, so give the actor type a
  [mailbox limit](#mailbox-limits) too. Off by default. An actor type declared with `[Actor(Pausable = false)]` can't
  have a failure budget, and is refused at startup if it does
* `UseActors()` adds a nullable `is_parked` column to the `wolverine_actors` table, and RavenDB and CosmosDB keep an
  `IsParked` member on the actor's document
* `wolverine.actors.parked` counts parked actors by `wolverine.actor.alias` and `wolverine.actor.park.reason`
  (`failures`, or `mailbox` for a full mailbox under the `Park` policy), and a warning is logged with the last failure

::: details The specifications
<!-- spec: A failure budget that parks a broken actor -->
**Rule: An actor that uses up its failure budget is parked**

*five failures within a minute park the pump*

- **Given** the application's clock reads `09:00`
- **And** the pump `#thePump` is installed
- **And** `4` readings of the pump `#thePump` have failed for good
- **When** another reading of the pump `#thePump` fails for good
- **Then** the pump `#thePump` is parked, because `Parked after 5 failure(s) within 00:01:00; the last failure: InvalidOperationException`

*four failures do not park the pump*

- **Given** the application's clock reads `09:00`
- **And** the pump `#thePump` is installed
- **And** `3` readings of the pump `#thePump` have failed for good
- **When** another reading of the pump `#thePump` fails for good
- **And** `PumpReading(PumpId: #thePump, Value: 20.5)` is received
- **Then** the pump `#thePump` is not parked
- **And** the pump `#thePump` has the saved readings `20.5`

*five failures spread over more than a minute do not park the pump*

- **Given** the application's clock reads `09:00`
- **And** the pump `#thePump` is installed
- **And** `4` readings of the pump `#thePump` have failed for good, `30 seconds` apart
- **And** `30 seconds` has passed
- **When** another reading of the pump `#thePump` fails for good
- **Then** the pump `#thePump` is not parked

**Rule: A parked actor holds its messages in order, and handles them once it is resumed**

*a parked pump holds its readings until it is resumed*

- **Given** the application's clock reads `09:00`
- **And** the pump `#thePump` is installed
- **And** `5` readings of the pump `#thePump` have failed for good
- **Then** the pump `#thePump` is parked, because `Parked after 5 failure(s)`
- **Given** the readings `20.5, 21, 21.5` are waiting in the pump `#thePump`'s mailbox
- **When** an operator resumes the `Pump` `#thePump`
- **Then** the pump `#thePump` has the saved readings `20.5, 21, 21.5`
- **And** the pump `#thePump` is not parked

*a pump parked before it was installed can be resumed*

- **Given** the application's clock reads `09:00`
- **And** `5` readings of the pump `#thePump` have failed for good
- **Then** the pump `#thePump` is parked, because `Parked after 5 failure(s)`
- **Given** `InstallPump(PumpId: #thePump)` was sent, and nobody waited for it to be handled
- **Then** the `Pump` `#thePump` is holding `1` message(s) in its mailbox
- **When** an operator resumes the `Pump` `#thePump`
- **Then** the pump `#thePump` is not parked
- **When** `PumpReading(PumpId: #thePump, Value: 20.5)` is received
- **Then** the pump `#thePump` has the saved readings `20.5`

*another pump in the same slot carries on*

- **Given** the application's clock reads `09:00`
- **And** the pump `#thePump` is installed
- **And** the pump `#otherPump` is installed
- **And** `5` readings of the pump `#thePump` have failed for good
- **When** `PumpReading(PumpId: #otherPump, Value: 20.5)` is received
- **Then** the pump `#otherPump` has the saved readings `20.5`

**Rule: The park is recorded on the actor's registry row, so the slot's next owner keeps the actor parked**

*the park survives the slot stopping and starting again*

- **Given** the application's clock reads `09:00`
- **And** the pump `#thePump` is installed
- **And** `5` readings of the pump `#thePump` have failed for good
- **Then** the pump `#thePump` is parked, because `Parked after 5 failure(s)`
- **Given** the slot of the `Pump` `#thePump` has stopped on this node
- **And** the slot of the `Pump` `#thePump` has started again
- **When** `PumpReading(PumpId: #thePump, Value: 20.5)` is sent, and nobody waits for it to be handled
- **Then** the `Pump` `#thePump` is holding `1` message(s) in its mailbox
- **And** the pump `#thePump` is parked, because `Parked after 5 failure(s)`

**Rule: A message that is dead-lettered and a failed reminder each count as a failure**

*a failing reminder parks the pump and stops being delivered*

- **Given** the application's clock reads `09:00`
- **And** the pump `#thePump` is installed
- **And** `BreakPumpSelfTest(PumpId: #thePump)` has already been received
- **When** `10 minutes` passes
- **Then** the pump `#thePump` is parked, because `the last failure: InvalidOperationException: The pump failed its self test`
- **And** the pump `#thePump` has run `0` self test(s)

**Rule: A failed ask does not count as a failure, because its caller hears about it**

*a failed ask does not count*

- **Given** the application's clock reads `09:00`
- **And** the pump `#thePump` is installed
- **And** `4` readings of the pump `#thePump` have failed for good
- **When** a caller asks the pump `#thePump` to take the reading `-1`
- **Then** the caller is told the ask failed, with the handler's failure `A pump cannot read -1`
- **And** the pump `#thePump` is not parked

**Rule: An ask to a parked actor is refused at once, with the reason it was parked**

*an ask to a parked pump is refused*

- **Given** the application's clock reads `09:00`
- **And** the pump `#thePump` is installed
- **And** `5` readings of the pump `#thePump` have failed for good
- **Then** the pump `#thePump` is parked, because `Parked after 5 failure(s)`
- **When** a caller asks the pump `#thePump` to take the reading `20.5`
- **Then** the caller is told the ask was refused because the actor is `Parked`
- **And** the caller was told within `4 seconds`

**Rule: The retry after a stale copy does not count as a failure**

*a reading that succeeds on its retry after a stale copy does not count*

- **Given** the application's clock reads `09:00`
- **And** the pump `#thePump` is installed
- **And** `4` readings of the pump `#thePump` have failed for good
- **And** `PumpReading(PumpId: #thePump, Value: 20)` has already been received
- **And** something outside the pump `#thePump`'s mailbox, an InvokeAsync(), has saved the reading `20.5`
- **When** `PumpReading(PumpId: #thePump, Value: 21)` is received
- **Then** the act is retried and succeeds
- **And** the pump `#thePump` has the saved readings `20, 20.5, 21`
- **And** the pump `#thePump` is not parked

<sup>Specification: <a href='https://github.com/JasperFx/wolverine/blob/main/src/Testing/ActorTests/Specs/a_failure_budget.cs' title='Specification source'>a_failure_budget.cs</a></sup>
<!-- endSpec -->

<!-- spec: A failure budget is only for actor types that have one -->
**Rule: No actor is parked unless its type has a failure budget**

*a pump with no budget is never parked*

- **Given** the pump `#thePump` is installed
- **And** `8` readings of the pump `#thePump` have failed for good
- **When** `PumpReading(PumpId: #thePump, Value: 20.5)` is received
- **Then** the pump `#thePump` is not parked
- **And** the pump `#thePump` has the saved readings `20.5`

<sup>Specification: <a href='https://github.com/JasperFx/wolverine/blob/main/src/Testing/ActorTests/Specs/a_failure_budget.cs' title='Specification source'>a_failure_budget.cs</a></sup>
<!-- endSpec -->
:::

### Mailbox Limits <Badge type="tip" text="7.5" /> {#mailbox-limits}

A slow actor doesn't hold up the other actors in its slot, but a flooded one still can: its messages count toward the
slot's buffering limits, and once those are reached, back pressure stops the slot's listener for every actor in it. A
mailbox limit bounds one actor's mailbox instead, and says what to do with a message that arrives when it's full:

```cs
opts.UseActors(actors =>
{
    actors.GlobalPartitioned(t => t.UseShardedPostgresqlQueues("actors", 8));

    // A device's mailbox holds at most 500 waiting messages. Anything beyond that is dead-lettered
    actors.ForActor<Device>(x => x.MailboxLimit(500, ActorMailboxOverflow.DeadLetter));

    // Losing a gauge reading does no harm: the next one is on its way
    actors.ForActor<Gauge>(x => x.MailboxLimit(50, ActorMailboxOverflow.Discard));

    // A full mailbox means something is wrong with the pump: park it
    actors.ForActor<Pump>(x => x.MailboxLimit(1_000, ActorMailboxOverflow.Park));
});
```

| Policy | What happens to a message that arrives at a full mailbox |
|--------|-------------------------------------------------------------|
| `DeadLetter` | It goes to the dead letter queue with an `ActorMailboxFullException` |
| `Discard` | It's dropped, logged and counted. The older messages in the mailbox stay |
| `Park` | It's kept, and the actor is [parked](#parking-a-broken-actor): the limit is a trip wire |

* A mailbox has no limit unless you set one. Most applications don't need one, see
  [When to Set a Limit](#when-to-set-a-limit)
* The messages that were accepted keep their order, whatever the policy
* Under `DeadLetter` and `Discard`, a message over the limit is settled at once and never counts toward the slot's
  buffering limit, so the slot's other actors keep going. Under `Park` it is kept, and counts like any other held message
* Wolverine's own controls, `StopAsync()`, `PassivateAsync()` and the reminder controls, are never turned away
* `wolverine.actors.mailbox.overflows` counts what a full mailbox turned away, by `wolverine.actor.alias` and
  `wolverine.actor.mailbox.overflow`

#### How Deep Is a Mailbox

* `ActorSnapshot.MailboxDepth`, on a snapshot from `FindAsync()`, says how many messages wait in an actor's mailbox, when
  the node you ask holds the actor
* `IActorRegistry.DeepestMailboxesAsync(count)` answers with the deepest mailboxes across the cluster, deepest first,
  asking every live node as the other cross-node controls do
* `wolverine.actors.mailbox.depth_at_enqueue` is a histogram of the depth each message found when it arrived, tagged by
  `wolverine.actor.alias` only. The actor's id is never a metric tag
* Set `ActorOptions.DeepMailboxWarning` to log a warning, and count it in `wolverine.actors.mailbox.deep`, when an
  actor's mailbox reaches that many waiting messages
* When a slot reaches its listener's buffering limit, and back pressure pauses the listener, a warning names the actors
  holding the most messages, with their counts

#### The Control Lane

Turn on `ActorOptions.ControlLane` to give every actor a second, small queue for Wolverine's own controls:

```cs
opts.UseActors(actors =>
{
    actors.GlobalPartitioned(t => t.UseShardedPostgresqlQueues("actors", 8));
    actors.ControlLane = true;
});
```

* A control waits for the message that is running, not for the messages waiting behind it
* A stop or a reminder control is handled even while the actor is paused. Passivating a paused actor still waits for the
  resume, because the pause lives on the actor in memory
* A long-running step still holds a control up until it ends; `CancelStepAsync()` doesn't wait for anything
* Only Wolverine's own controls use the lane. Asks wait their turn in the mailbox
* It's off by default, so a control stays ordered with the actor's own messages, as it always has

::: details The specifications
<!-- spec: Mailbox limits -->
**Rule: A mailbox has no limit unless one is set**

*a mailbox with no limit takes every message*

- **Given** the pump `#thePump` is installed
- **And** the pump `#thePump` is in the middle of a slow reading of `1`
- **And** the readings `2, 3, 4, 5, 6, 7, 8, 9, 10, 11` are waiting in the pump `#thePump`'s mailbox
- **Then** `10` message(s) wait in the pump `#thePump`'s mailbox
- **And** nothing is in the dead letter queue for the pump's readings

**Rule: The depth of one actor's mailbox can be seen**

*the registry says how many messages wait in an actors mailbox*

- **Given** the pump `#thePump` is installed
- **And** the pump `#thePump` is in the middle of a slow reading of `1`
- **And** the readings `2, 3, 4, 5, 6, 7, 8` are waiting in the pump `#thePump`'s mailbox
- **When** the pump `#thePump`'s depth is looked up in the registry
- **Then** the registry says `7` message(s) wait in the pump's mailbox

*the deepest mailboxes are reported deepest first*

- **Given** the pump `#pumpA` is installed
- **And** the pump `#pumpB` is installed
- **And** the pump `#pumpA` is in the middle of a slow reading of `1`
- **And** the pump `#pumpB` is in the middle of a slow reading of `1`
- **And** the readings `2, 3` are waiting in the pump `#pumpB`'s mailbox
- **And** the readings `2, 3, 4, 5, 6` are waiting in the pump `#pumpA`'s mailbox
- **When** the `2` deepest mailboxes are asked for
- **Then** the deepest mailboxes are `pump A with 5, pump B with 2`

<sup>Specification: <a href='https://github.com/JasperFx/wolverine/blob/main/src/Testing/ActorTests/Specs/mailbox_limits_and_the_control_lane.cs' title='Specification source'>mailbox_limits_and_the_control_lane.cs</a></sup>
<!-- endSpec -->

<!-- spec: Several actors on a cluster of two nodes/the deepest mailboxes across two nodes -->
**Rule: The deepest mailboxes are those of the whole cluster, whichever node is asked**

*the deepest mailboxes across two nodes*

- **Given** the pump `#pumpA`, on node `one`, is in the middle of a slow reading with `5` more waiting
- **And** the pump `#pumpB`, on node `two`, is in the middle of a slow reading with `2` more waiting
- **When** the `2` deepest mailboxes are asked for on node `one`
- **Then** the deepest mailboxes are `(pumpA, 5), (pumpB, 2)`

<sup>Specification: <a href='https://github.com/JasperFx/wolverine/blob/main/src/Testing/ActorTests/Specs/TwoNodes/several_actors_on_two_nodes.cs' title='Specification source'>several_actors_on_two_nodes.cs</a></sup>
<!-- endSpec -->

<!-- spec: Mailbox limits: dead-letter what does not fit -->
**Rule: A message that arrives at a full mailbox is dead-lettered with the reason, when that is the policy**

*a reading that does not fit is dead lettered*

- **Given** the pump `#thePump` is installed
- **And** the pump `#thePump` is in the middle of a slow reading of `20`
- **And** the readings `20.5, 21, 21.5` are waiting in the pump `#thePump`'s mailbox
- **When** the reading `22` arrives for the pump `#thePump`
- **And** the pump `#thePump` is let through
- **Then** the reading `22` is in the dead letter queue because the pump's mailbox was full
- **And** the pump `#thePump` has the saved readings `20, 20.5, 21, 21.5`

<sup>Specification: <a href='https://github.com/JasperFx/wolverine/blob/main/src/Testing/ActorTests/Specs/mailbox_limits_and_the_control_lane.cs' title='Specification source'>mailbox_limits_and_the_control_lane.cs</a></sup>
<!-- endSpec -->

<!-- spec: Mailbox limits: discard what does not fit -->
**Rule: A message that arrives at a full mailbox is dropped, logged and counted, when that is the policy**

*a reading that does not fit is discarded*

- **Given** the pump `#thePump` is installed
- **And** the pump `#thePump` is in the middle of a slow reading of `20`
- **And** the readings `20.5, 21, 21.5` are waiting in the pump `#thePump`'s mailbox
- **When** the reading `22` arrives for the pump `#thePump`
- **And** the pump `#thePump` is let through
- **Then** the pump `#thePump` has the saved readings `20, 20.5, 21, 21.5`
- **And** nothing is in the dead letter queue for the pump's readings

<sup>Specification: <a href='https://github.com/JasperFx/wolverine/blob/main/src/Testing/ActorTests/Specs/mailbox_limits_and_the_control_lane.cs' title='Specification source'>mailbox_limits_and_the_control_lane.cs</a></sup>
<!-- endSpec -->

<!-- spec: Mailbox limits: park the actor when its mailbox is full -->
**Rule: A full mailbox parks its actor, when that is the policy**

*a reading that does not fit parks the pump and is held*

- **Given** the pump `#thePump` is installed
- **And** the pump `#thePump` is in the middle of a slow reading of `20`
- **And** the readings `20.5, 21, 21.5` are waiting in the pump `#thePump`'s mailbox
- **When** the reading `22` arrives for the pump `#thePump`
- **And** the pump `#thePump` is let through
- **Then** the pump `#thePump` is parked, because `its mailbox was full`
- **And** `4` message(s) wait in the pump `#thePump`'s mailbox
- **And** the pump `#thePump` has the saved readings `20`

*a parked pump handles what it held in order once resumed*

- **Given** the pump `#thePump` is installed
- **And** the pump `#thePump` is in the middle of a slow reading of `20`
- **And** the readings `20.5, 21, 21.5` are waiting in the pump `#thePump`'s mailbox
- **When** the reading `22` arrives for the pump `#thePump`
- **And** the pump `#thePump` is let through
- **And** an operator resumes the `Pump` `#thePump`
- **Then** the pump `#thePump` has the saved readings `20, 20.5, 21, 21.5, 22`
- **And** the `Pump` `#thePump` is registered as `Active`

<sup>Specification: <a href='https://github.com/JasperFx/wolverine/blob/main/src/Testing/ActorTests/Specs/mailbox_limits_and_the_control_lane.cs' title='Specification source'>mailbox_limits_and_the_control_lane.cs</a></sup>
<!-- endSpec -->

<!-- spec: Mailbox limits: a flooded actor and its slot -->
**Rule: A flooded actor with a mailbox limit does not stop the other actors in its slot**

*a flooded actor with a limit does not pause its slots listener*

- **Given** the pump `#pumpA` is installed
- **And** the pump `#pumpB` is installed
- **And** the pump `#pumpA` is in the middle of a slow reading of `1`
- **And** `300` readings have been sent to the pump `#pumpA`, `50` at a time
- **When** `PumpReading(PumpId: #pumpB, Value: 20.5)` is received
- **Then** the pump `#pumpB` has the saved readings `20.5`
- **And** `10` message(s) wait in the pump `#pumpA`'s mailbox
- **And** the listener of the pump `#pumpA`'s slot was accepting messages all along

<sup>Specification: <a href='https://github.com/JasperFx/wolverine/blob/main/src/Testing/ActorTests/Specs/mailbox_limits_and_the_control_lane.cs' title='Specification source'>mailbox_limits_and_the_control_lane.cs</a></sup>
<!-- endSpec -->

<!-- spec: Mailbox limits: Wolverine's own controls -->
**Rule: Wolverine's own controls always get past a full mailbox, with the control lane on or off: they are never turned away, and they take no room from the actor's messages**

*a stop is taken in at a full mailbox and handled in its turn*

- **Given** the pump `#thePump` is installed
- **And** the pump `#thePump` is in the middle of a slow reading of `20`
- **And** the readings `20.5, 21, 21.5` are waiting in the pump `#thePump`'s mailbox
- **When** an operator stops the pump `#thePump`
- **Then** `4` message(s) wait in the pump `#thePump`'s mailbox
- **And** none of Wolverine's own controls is in the dead letter queue
- **When** the pump `#thePump` is let through
- **Then** the pump `#thePump` has completed
- **And** nothing is in the dead letter queue for the pump's readings

*a passivation is taken in at a full mailbox and handled in its turn*

- **Given** the pump `#thePump` is installed
- **And** the pump `#thePump` is in the middle of a slow reading of `20`
- **And** the readings `20.5, 21, 21.5` are waiting in the pump `#thePump`'s mailbox
- **When** an operator asks for the pump `#thePump` to be dropped from memory
- **Then** `4` message(s) wait in the pump `#thePump`'s mailbox
- **And** none of Wolverine's own controls is in the dead letter queue
- **When** the pump `#thePump` is let through
- **Then** the pump `#thePump` has the saved readings `20, 20.5, 21, 21.5`
- **And** the `Pump` `#thePump` is no longer held in memory
- **And** the `Pump` `#thePump` is registered as `Passivated`

*a reminder control is taken in at a full mailbox and handled in its turn*

- **Given** the pump `#thePump` is installed
- **And** the pump `#thePump` is in the middle of a slow reading of `20`
- **And** the readings `20.5, 21, 21.5` are waiting in the pump `#thePump`'s mailbox
- **When** an operator cancels the `self-test` reminder of the pump `#thePump`
- **Then** `4` message(s) wait in the pump `#thePump`'s mailbox
- **And** none of Wolverine's own controls is in the dead letter queue
- **When** the pump `#thePump` is let through
- **Then** the pump `#thePump` has the saved readings `20, 20.5, 21, 21.5`
- **And** the pump `#thePump` no longer has a `self-test` reminder

*a control that waits in the mailbox takes no room from the messages*

- **Given** the pump `#thePump` is installed
- **And** the pump `#thePump` is in the middle of a slow reading of `20`
- **And** the readings `20.5, 21` are waiting in the pump `#thePump`'s mailbox
- **And** an operator has asked for the pump `#thePump` to be dropped from memory
- **When** the reading `21.5` arrives for the pump `#thePump`
- **Then** `4` message(s) wait in the pump `#thePump`'s mailbox
- **And** nothing is in the dead letter queue for the pump's readings
- **When** the pump `#thePump` is let through
- **Then** the pump `#thePump` has the saved readings `20, 20.5, 21, 21.5`

*a message that arrives behind the control is still turned away*

- **Given** the pump `#thePump` is installed
- **And** the pump `#thePump` is in the middle of a slow reading of `20`
- **And** the readings `20.5, 21, 21.5` are waiting in the pump `#thePump`'s mailbox
- **And** an operator has asked for the pump `#thePump` to be dropped from memory
- **When** the reading `22` arrives for the pump `#thePump`
- **And** the pump `#thePump` is let through
- **Then** the reading `22` is in the dead letter queue because the pump's mailbox was full
- **And** the pump `#thePump` has the saved readings `20, 20.5, 21, 21.5`

<sup>Specification: <a href='https://github.com/JasperFx/wolverine/blob/main/src/Testing/ActorTests/Specs/mailbox_limits_and_the_control_lane.cs' title='Specification source'>mailbox_limits_and_the_control_lane.cs</a></sup>
<!-- endSpec -->

<!-- spec: The control lane -->
**Rule: With the control lane, a paused actor can be stopped, and its reminders changed, without resuming it**

*a paused pump can be stopped*

- **Given** the pump `#thePump` is installed
- **And** an operator has paused the `Pump` `#thePump` because `The pump is being serviced`
- **And** the readings `20.5, 21` are waiting in the pump `#thePump`'s mailbox
- **When** an operator stops the pump `#thePump`, and it is not resumed
- **Then** the pump `#thePump` has completed

*a paused pumps reminder can be cancelled*

- **Given** the pump `#thePump` is installed
- **And** an operator has paused the `Pump` `#thePump` because `The pump is being serviced`
- **And** the readings `20.5` are waiting in the pump `#thePump`'s mailbox
- **When** an operator cancels the pump `#thePump`'s `self-test` reminder, and it is not resumed
- **Then** the `Pump` `#thePump` is holding `1` message(s) in its mailbox

**Rule: Passivating a paused actor still waits for it to be resumed**

*passivating a paused pump waits for the resume*

- **Given** the pump `#thePump` is installed
- **And** an operator has paused the `Pump` `#thePump` because `The pump is being serviced`
- **When** an operator asks for the pump `#thePump` to be dropped from memory
- **Then** the `Pump` `#thePump` is held in memory

**Rule: A control message waits for the message that is running, not for the backlog**

*a stop is handled ahead of a hundred waiting messages*

- **Given** the pump `#thePump` is installed
- **And** the pump `#thePump` is in the middle of a slow reading of `20`
- **And** `100` more readings are waiting in the pump `#thePump`'s mailbox
- **And** an operator has stopped the pump `#thePump`
- **When** the pump `#thePump` is let through, and nobody waits for its backlog
- **Then** the pump `#thePump` has completed
- **And** the pump `#thePump` took `1` reading(s) before it stopped

<sup>Specification: <a href='https://github.com/JasperFx/wolverine/blob/main/src/Testing/ActorTests/Specs/mailbox_limits_and_the_control_lane.cs' title='Specification source'>mailbox_limits_and_the_control_lane.cs</a></sup>
<!-- endSpec -->
:::

### A Limit on the Actors a Slot Keeps in Memory <Badge type="tip" text="7.5" />

`MaxLoadedActorsPerSlot` caps how many actors one slot keeps in memory. It's off by default, and most applications
can leave it off, see [When to Set a Limit](#when-to-set-a-limit):

```cs
opts.UseActors(actors =>
{
    actors.GlobalPartitioned(t => t.UseShardedPostgresqlQueues("actors", 8));
    actors.MaxLoadedActorsPerSlot = 20_000;

    // An actor type with slots of its own can have a limit of its own
    actors.ForActor<FileImport>(x =>
    {
        x.GlobalPartitioned(t => t.UseShardedPostgresqlQueues("imports", 4));
        x.MaxLoadedActorsPerSlot = 100;
    });
});
```

* When an actor coming into memory puts a slot over its limit, the slot passivates the actors that have gone longest
  without a message until it's back at the limit. They're passivated just like idle actors: they stay registered as
  `Passivated`, their reminders keep firing, and their next message or reminder loads them again
* An actor that's running a message, has messages waiting or is paused is never dropped. A slot whose actors are all busy
  stays over its limit until some of them are idle
* A starting slot loads no more actors than its limit, the most recently active first. On a relational message store it
  reads only that many registry rows
* A passivation caused by the limit is counted under the reason `limit` on `wolverine.actors.passivations`, apart from
  `idle` and `requested`

`EagerLoad = false` turns off loading a slot's registered actors as the slot starts. Each actor is then loaded by its
first message instead, which spreads the reads out over time.

::: details The specifications
<!-- spec: A limit on the actors a slot keeps in memory -->
**Rule: A slot at its limit drops the actor that has been idle the longest**

*the least recently active actor is dropped at the limit*

- **Given** the devices `#deviceA, #deviceB, #deviceC` each handled the reading 20.5, one minute apart, in that order
- **When** `RegisterDevice(DeviceId: #deviceD)` is received
- **Then** the device `#deviceA` is no longer held in memory
- **And** the `Device` `#deviceB` is held in memory
- **And** the `Device` `#deviceC` is held in memory
- **And** the `Device` `#deviceD` is held in memory
- **And** the `Device` `#deviceA` is registered as `Passivated`

*a slot of 12 actors with a limit of 3 keeps the 3 most recently active*

- **When** the devices `#devices` each handle the reading 20.5, one minute apart, in that order
- **Then** the devices held in memory are `devices[^3..]`, and no others

*an actor dropped by the limit is loaded again by its next message*

- **Given** the devices `#deviceA, #deviceB, #deviceC, #deviceD` each handled the reading 20.5, one minute apart, in that order
- **And** the device `#deviceA` was dropped from memory by the limit
- **When** `DeviceReading(DeviceId: #deviceA, Value: 21)` is received
- **Then** the device `#deviceA` has handled the readings `20.5, 21`, in that order
- **And** the `Device` `#deviceA` is held in memory

**Rule: An actor that is running, has messages waiting or is paused is never dropped by the limit**

*an actor with a message running is not dropped*

- **Given** `StartReindex(ReindexId: #theReindex)` has already been received
- **And** the reindex `#theReindex` is running a step over `5` pages, and has reported page `2`
- **And** the devices `#deviceB, #deviceC, #deviceD` each handled the reading 20.5, one minute apart, in that order
- **When** `RegisterDevice(DeviceId: #deviceE)` is received
- **Then** the device `#deviceB` is no longer held in memory
- **And** the step of the `Reindex` `#theReindex` is still running
- **And** the `Device` `#deviceE` is held in memory

*a paused actor is not dropped*

- **Given** the devices `#deviceA, #deviceB, #deviceC` each handled the reading 20.5, one minute apart, in that order
- **And** an operator has paused the `Device` `#deviceA` because `INC-4211`
- **When** `RegisterDevice(DeviceId: #deviceD)` is received
- **Then** the device `#deviceB` is no longer held in memory
- **And** the `Device` `#deviceA` is held in memory
- **And** the `Device` `#deviceA` is registered as `Paused`

**Rule: A starting slot loads no more actors than its limit, the most recently active first**

*a slot with 8 registered actors and a limit of 3 loads the 3 most recent*

- **Given** the devices `#devices` each handled the reading 20.5, one minute apart, in that order
- **And** the devices `devices[5], devices[1], devices[7], devices[0], devices[3], devices[6], devices[2], devices[4]` are registered as active, last active in that order
- **When** the listener of the device `#deviceA`'s slot is stopped, and started again
- **Then** the devices held in memory are `devices[6], devices[2], devices[4]`, and no others

*an actor the slot did not load is loaded by its next message*

- **Given** the devices `#deviceA, #deviceB, #deviceC, #deviceD` each handled the reading 20.5, one minute apart, in that order
- **And** the devices `#deviceA, #deviceB, #deviceC, #deviceD` are registered as active, last active in that order
- **And** the listener of the device `#deviceA`'s slot was stopped, and started again
- **Then** the `Device` `#deviceA` is not held in memory
- **When** `DeviceReading(DeviceId: #deviceA, Value: 21)` is received
- **Then** the device `#deviceA` has handled the readings `20.5, 21`, in that order
- **And** the `Device` `#deviceA` is held in memory

**Rule: An actor dropped by the limit keeps its reminders**

*a dropped actors reminder still fires and loads it again*

- **Given** the application's clock reads `09:00`
- **And** the devices `#deviceA, #deviceB, #deviceC, #deviceD` each handled the reading 20.5, one minute apart, in that order
- **And** the device `#deviceA` was dropped from memory by the limit
- **When** `15 minutes` passes
- **Then** the device `#deviceA` is marked offline
- **And** the `Device` `#deviceA` is held in memory

**Rule: A passivation caused by the limit is counted apart from an idle one and a requested one**

*the limit shows as its own reason on the passivation count*

- **Given** the devices `#deviceA, #deviceB, #deviceC` each handled the reading 20.5, one minute apart, in that order
- **When** `RegisterDevice(DeviceId: #deviceD)` is received
- **Then** the passivation is counted with the reason `limit`

**Rule: With the eager load turned off, a starting slot loads none of its actors, and each one is loaded by its first message**

*a slot without the eager load loads each actor with its first message*

- **Given** the devices `#deviceA, #deviceB` each handled the reading 20.5, one minute apart, in that order
- **And** the application's actors are not loaded as their slot starts (EagerLoad = false)
- **And** the listener of the device `#deviceA`'s slot was stopped, and started again
- **When** `DeviceReading(DeviceId: #deviceA, Value: 21)` is received
- **Then** the `Device` `#deviceA` is held in memory
- **And** the `Device` `#deviceB` is not held in memory
- **And** the device `#deviceA` has handled the readings `20.5, 21`, in that order

<sup>Specification: <a href='https://github.com/JasperFx/wolverine/blob/main/src/Testing/ActorTests/Specs/a_limit_on_loaded_actors.cs' title='Specification source'>a_limit_on_loaded_actors.cs</a></sup>
<!-- endSpec -->

<!-- spec: A limit on the actors a slot keeps in memory, and an actor with messages waiting -->
**Rule: An actor that has messages waiting is never dropped by the limit, however long it has been idle**

*an actor with messages waiting is not dropped*

- **Given** the devices `#theWaitingDevice, #theIdleDevice` each handled the reading 20.5, one minute apart, in that order
- **And** the pump `#theBusyPump` is installed
- **And** the pump `#theBusyPump` is in the middle of a slow reading of `1`
- **And** the reading `21` is waiting in the device `#theWaitingDevice`'s mailbox
- **When** the slot may keep `1` actors in memory from now on, and looks at its limit
- **Then** the device `#theIdleDevice` is no longer held in memory
- **And** the `Device` `#theWaitingDevice` is held in memory

<sup>Specification: <a href='https://github.com/JasperFx/wolverine/blob/main/src/Testing/ActorTests/Specs/a_limit_on_loaded_actors.cs' title='Specification source'>a_limit_on_loaded_actors.cs</a></sup>
<!-- endSpec -->

<!-- spec: A limit on the event-sourced actors a slot keeps in memory -->
**Rule: Event-sourced actors count toward the limit, and the one that has been idle the longest is dropped**

*event sourced actors count toward the limit*

- **Given** the flights `#flightA, #flightB, #flightC`, all in one slot, each boarded a passenger, one minute apart, in that order
- **Then** the `Flight` `#flightA` is held in memory
- **Given** `ScheduleFlight(FlightId: #flightD, Destination: "Oslo")` has already been received
- **When** `BoardPassenger(FlightId: #flightD, Name: "Bo")` is received
- **Then** the flight `#flightA` is no longer held in memory
- **And** the `Flight` `#flightB` is held in memory
- **And** the `Flight` `#flightC` is held in memory
- **And** the `Flight` `#flightD` is held in memory

<sup>Specification: <a href='https://github.com/JasperFx/wolverine/blob/main/src/Testing/ActorTests/Specs/event_sourced_actors.cs' title='Specification source'>event_sourced_actors.cs</a></sup>
<!-- endSpec -->
:::

### When to Set a Limit <Badge type="tip" text="7.5" /> {#when-to-set-a-limit}

<!-- Jeremy to review -->
Four settings bound how much actor work a node takes on, and their names are easy to mix up:

| Setting | What it bounds | Default |
|---------|----------------|---------|
| `MaxConcurrentActorsPerSlot` | Actors *running* at the same moment in one slot | 50 |
| `MaxConcurrentActorMessagesPerNode` | Actor messages *running* at the same moment on one node, over all its slots | sized from the [connection pool](#concurrency-and-the-connection-pool) |
| `MaxLoadedActorsPerSlot` | Actors *in memory* in one slot, busy or not | off |
| `MailboxLimit()` | Messages *waiting* for one actor | off |

The first two protect your database, and you can leave them alone. The last two are off because most applications don't
need them, and because the right number depends on your actors:

* **Actors in memory are cheap.** On our own rig, 100,000 small actors took about 1.3 KB of memory each, and a new node
  had them all loaded in 5.2 seconds. That's roughly 130 MB. A limit that's too low costs you a lot more than that,
  because every actor it drops has to be read from the database again for its next message
* **Waiting messages are already bounded.** A slot's listener stops reading its queue when more than 1,000 messages are
  waiting in the slot, and starts again at 500. The rest stay safely in the queue. A mailbox limit doesn't
  wait like that. It turns messages away

#### How Many Actors in Memory

Start with `IdleTimeout`. If nobody talks to an actor for ten minutes, let it go, and you may never need a hard limit.

Set `MaxLoadedActorsPerSlot` when you have more registered actors than fit in memory, and `IdleTimeout` on its own isn't
enough: too many of them are active within the timeout, or a burst of traffic wakes up all of them at once. To
find the number:

1. **Measure how big one of your actors is.** Load a known number of them on a test node, 10,000 say, and
   compare the size of the managed heap before and after (`dotnet-counters` shows it). Our 1.3 KB is for an actor with almost no state. One
   that holds a list of 500 readings is a different story, so measure your own
2. **Decide how much memory a node may spend on actors.** Leave room for everything else the node does
3. **Divide by the most slots one node may have to own**, and count that for the day a node is missing. With 8 slots on
   3 nodes, a node owns 3 of them at the most, but 4 when one of the nodes is gone

With 2 GB for actors, 20 KB for each of them, and 4 slots on a node, that's 2 GB / 20 KB / 4 = 25,000 actors per slot.

Then watch it. `wolverine.actors.loaded` counts the actors in memory, and the limit counts the actors it drops
under the reason `limit` on `wolverine.actors.passivations`. A few of those are the limit doing its job. If they keep
coming, and `wolverine.actors.activations` goes up along with them, the same actors are being dropped and
loaded over and over. The limit is then lower than the number of actors that are really in use, so raise it, or add nodes.

Don't set it when most of your actors are busy most of the time. An actor that's running, has messages waiting or is
paused is never dropped, so the limit can't help you there. More nodes can.

#### How Many Messages in a Mailbox

Set a `MailboxLimit()` when one actor can get so many messages that it holds up the other actors in its slot: a device
that goes haywire and reports a thousand times a second, for example. To find the number:

1. **Set `DeepMailboxWarning` first**, and no limit. It turns nothing away. It logs a warning with the actor's identity, and counts it in
   `wolverine.actors.mailbox.deep`, each time a mailbox reaches that many messages. 100 is a fair place to start:

   ```cs
   opts.UseActors(actors =>
   {
       actors.GlobalPartitioned(t => t.UseShardedPostgresqlQueues("actors", 8));
       actors.DeepMailboxWarning = 100;
   });
   ```

2. **Look at what's normal.** `wolverine.actors.mailbox.depth_at_enqueue` shows, for each actor type, how many messages were already
   waiting when the next one arrived. Look at the highest values over a few busy days, not at the average
3. **Pick a number well above your worst normal burst, and well below 1,000**, where the listener stops for the
   whole slot. If a busy actor sometimes has 60 messages waiting, 300 is fine

Don't use it to slow a sender down. With the default, `DeadLetter`, everything over the limit goes to the dead letter
queue, and those are often perfectly good messages that only came too fast. Use `Discard` only if you can lose a message
without any harm, because it's gone for good. And note *which* message it drops: the one that just arrived, not the oldest
one in the mailbox. If the actor is simply too slow for its normal traffic, a limit won't fix that either. Split it into
several actors, or make its handler faster.

### Purging Tenants and Declaring Well-Known Actors <Badge type="tip" text="7.0" />

`PurgeTenantAsync(tenantId)` forgets every actor of one tenant <Badge type="tip" text="7.0" />: their registry rows and
reminders are deleted, and every node in the cluster drops its own in-memory copies of them, along with the reminders
its slots were holding in memory, so a purged actor's reminder never comes due again. It returns once every live node
has done that, with the number of registry rows it deleted. A node that doesn't answer within
ten seconds is logged as a warning, and it may hold the tenant's actors and their reminders in memory until its slots
next start. A message that was already running for one of the tenant's actors still finishes, but it doesn't keep the
actor in memory or register it again, and the reminders it scheduled or moved on are dropped with the rest. The actors' state is left alone in
the tenant's own storage. Purging isn't a tombstone: a message that reaches a purged actor later loads it from that
storage like any other message would, and registers it again.

You can also declare well-known actors by the message that starts them. Each one is started once, however many nodes
start at the same time, and once it completes it never runs again:

```cs
actors.Declare(new StartBackfill("orders"));
```

## Reminders

A reminder wakes an actor up later by putting a message in its own mailbox. Reminders are durable, they always fire on
the node that owns the actor, and moving a reminder forward is written in the same transaction as the actor's state, so
a reminder can't fire without its effect being saved. A handler that fails is tried again later, so what it does
outside its own transaction can happen more than once.

The `DeviceActor` above shows both kinds. `[ActorReminder]` declares a recurring reminder on the actor type, and every
actor of that type gets it when it's created. Inside a handler, `ScheduleReminder()` schedules a one-time reminder, a
reminder that repeats at an interval, or one on a cron schedule, and `CancelReminder()` cancels one by name. Scheduling
a reminder under a name that's already used replaces it, which is exactly what "push this device's 'went quiet' check
back another 15 minutes" needs. `IActorRegistry.RemindersAsync(actor)` lists an actor's reminders.

`dotnet run -- saga-flow DeviceActor` <Badge type="tip" text="7.0" /> draws the reminders declared with `[ActorReminder]`
as scheduled messages, with how often each one repeats. A reminder a handler schedules with `ScheduleReminder()` is
set in the method body, so `Handle(DeviceReading)` declares it with
`[Schedules(typeof(DeviceWentQuiet), Reminder = "went-quiet")]`. The declaration is purely diagnostic and doesn't
change how the reminder runs. It lets `saga-flow`, `describe-event-model` and CritterWatch show the reminder, and the
host refuses to start when a declared reminder's message isn't one the actor handles. A reminder scheduled without a
declaration isn't drawn, and the legend says so. See [Actors and their reminders](/guide/durability/sagas#actors-and-their-reminders).

An operator, or any code that isn't the actor, can change one of an actor's reminders through `IActorRegistry`
<Badge type="tip" text="7.0" />, without stopping the actor or touching its other reminders:

<!-- snippet: sample_controlling_an_actors_reminders -->
<a id='snippet-sample_controlling_an_actors_reminders'></a>
```cs
// Turn off the nightly sync of this one device, which is hitting a system that's down for the week
await registry.CancelReminderAsync(device, "nightly-sync");

// Move a one-time reminder that was scheduled for the wrong time
await registry.RescheduleReminderAsync(device, "went-quiet", DateTimeOffset.UtcNow.AddHours(1));

// Fire it now, to test a fix or catch up after an incident
await registry.FireReminderNowAsync(device, "health-check");
```
<sup><a href='https://github.com/JasperFx/wolverine/blob/main/src/Samples/DocumentationSamples/ActorSamples.cs#L162-L173' title='Snippet source file'>snippet source</a> | <a href='#snippet-sample_controlling_an_actors_reminders' title='Start of snippet'>anchor</a></sup>
<!-- endSnippet -->

Each one answers with an `ActorControlResult`, `NotFound` for an actor or a reminder that isn't there, and goes
through the actor's own mailbox, just like `StopAsync()`. That keeps the reminder table and the slot's reminders in
memory in step, and orders the change with the actor's own `ScheduleReminder()` and `CancelReminder()` calls, so an
operator's cancel can't race a handler that's rescheduling the same reminder. Firing a recurring reminder now, or
rescheduling it, keeps its interval or cron schedule, and the schedule carries on from that occurrence.

A control message reaches a passivated actor's mailbox like any other message, but it only changes the reminder: the
actor's own state isn't loaded until a message for the actor itself arrives. Controls work for a tenant's actor too,
since nothing about a reminder change completes the actor's state. Cancelling a reminder declared with
`[ActorReminder]` turns it off for that one actor for good, because declared reminders are only written when an actor is
created.

If your whole cluster was down when a reminder came due, it fires once when its actor's slot starts again, not once for
every occurrence it missed, unless [its policy](#reminder-policies) says to skip them. A reminder whose message fails is tried again after `ReminderRetryDelay`, and completing an
actor deletes its reminders. Plain scheduled messages and saga `TimeoutMessage`s work for actors exactly as they do for
any saga.

### Reminders While Two Nodes Own a Slot <Badge type="tip" text="7.5" /> {#reminders-while-two-nodes-own-a-slot}

A slot reads its actors' reminders from the message store when it starts on a node, and delivers them from memory after
that. When a [node that hung](#a-node-that-hangs) wakes up while another node has its slot, both of them hold the
same reminders for as long as that lasts, and both deliver the ones that come due.

Since 7.5, each occurrence of a reminder is still only handled once. The transaction that saves what the reminder's
message did also moves the reminder on, and it only commits if the stored reminder is still at the occurrence that was
delivered. The node that's second drops its delivery: nothing it did is saved, no message it published is sent, it isn't
retried or dead-lettered, and it doesn't count against the actor's failure budget. The log says so with "Dropped a
delivery of reminder". An actor that completes on a reminder is completed only once for the same reason. Before 7.5 the
second node retried its delivery against the state the first one had saved, and handled the same occurrence again.

After a version conflict, and after a reminder that didn't move on, the slot reads that actor's reminders again. And
about once a minute it [reads all of its reminders again](#reading-a-slots-reminders-again). That's how it finds out
about a reminder the other node scheduled, moved or cancelled.

What's left to know about:

* The handler of the second delivery does run before it's dropped, so what it does outside its own transaction, such as
  calling another system, can happen twice
* Where the actor's own transaction can't reach the reminder table, the reminder is moved on right after the commit
  instead, and that's too late to drop the second delivery. That's the case for an actor in a tenant's own database, and
  for a CosmosDB message store. The stored reminder still isn't set back by the second node
* Until the slot has read its reminders again, about a minute at most by default, a reminder the other node scheduled
  isn't known here, so one that's due sooner than that fires late

<!-- spec: Reminders of an actor two nodes own -->
**Rule: One occurrence of a reminder is handled once, by the node that is first to commit**

*an occurrence the other node handled is not handled again*

- **Given** the application's clock reads `09:00`
- **And** `OpenAuction(AuctionId: #theAuction, ClosesInSeconds: 3600)` has already been received
- **And** the other node has handled the next check of the auction `#theAuction`, which this node does not know
- **When** `1 minute` passes
- **Then** the auction `#theAuction` has been checked `1` time(s)
- **And** the `Auction` `#theAuction` has a `check` reminder that is next due in `1 minute`

*the next occurrence is handled as usual*

- **Given** the application's clock reads `09:00`
- **And** `OpenAuction(AuctionId: #theAuction, ClosesInSeconds: 3600)` has already been received
- **And** the other node has handled the next check of the auction `#theAuction`, which this node does not know
- **When** `5 minutes` passes
- **Then** the auction `#theAuction` has been checked `5` time(s)
- **And** the `Auction` `#theAuction` has a `check` reminder that is next due in `1 minute`

**Rule: Only one of the two nodes can complete an actor on a reminder**

*an actor the other node completed is not completed again*

- **Given** the application's clock reads `09:00`
- **And** `OpenAuction(AuctionId: #theAuction, ClosesInSeconds: 30)` has already been received
- **And** the other node has closed the auction `#theAuction`, which this node does not know
- **When** `30 seconds` passes
- **Then** this node has announced the close of the auction `#theAuction` `0` time(s)

*the reminders of an actor the other node completed stop*

- **Given** the application's clock reads `09:00`
- **And** `OpenAuction(AuctionId: #theAuction, ClosesInSeconds: 3600)` has already been received
- **And** the other node has closed the auction `#theAuction`, which this node does not know
- **When** `1 minute` passes
- **Then** this node knows no reminders of the auction `#theAuction` any more
- **And** the `Auction` `#theAuction` has no `check` reminder

**Rule: A version conflict makes the slot read the actor's reminders again, so one the other node scheduled fires**

*a reminder the other node scheduled fires here*

- **Given** the application's clock reads `09:00`
- **And** `OpenAuction(AuctionId: #theAuction, ClosesInSeconds: 3600)` has already been received
- **And** the other node has scheduled a last call of the auction `#theAuction` in `10 minutes`, which this node does not know
- **And** `PlaceBid(AuctionId: #theAuction, Amount: 100)` has already been received
- **And** this node knows `3` reminders of the auction `#theAuction`
- **When** `10 minutes` passes
- **Then** the auction `#theAuction` has made `1` last call(s)
- **And** the `Auction` `#theAuction` has no `last-call` reminder

<sup>Specification: <a href='https://github.com/JasperFx/wolverine/blob/main/src/Testing/ActorTests/Specs/reminders_of_an_actor_two_nodes_own.cs' title='Specification source'>reminders_of_an_actor_two_nodes_own.cs</a></sup>
<!-- endSpec -->

### Reading a Slot's Reminders Again <Badge type="tip" text="7.5" /> {#reading-a-slots-reminders-again}

The node that owns a slot reads the slot's reminders from the message store again about once a minute. It takes over
what someone else added, moved or deleted there since:

* another node that [owned the slot at the same time](#reminders-while-two-nodes-own-a-slot)
* an actor message run with `InvokeAsync()` on a node that doesn't own the actor. The message runs on that node, and the
  reminder it scheduled fires on the node that does own the actor

A change one of the actor's own messages made wins over what was read, a delivery that's on its way isn't disturbed, and
a failed reminder keeps waiting for its `ReminderRetryDelay`. A reminder that this node changed in the 30 seconds before
a read is left for the next one, because the message store may not have that change yet. If the message store can't be
reached, the slot goes on with the reminders it has and logs one warning.

A slot reads **all** of its reminders only once, when it starts, which is also what the node that takes a slot over
from another node does. After that, each read only asks for the reminders that come due
within two intervals, two minutes by default, overdue ones included. A slot with 100,000 reminders spread over the next
month reads a handful of them every minute instead of all 100,000. The reminders the slot holds that are due later stay
in memory as they are, and a later read takes over whatever another writer did to them before they come due:

* a reminder another writer scheduled for next week is read once it's due within two intervals, so it still fires on
  time
* a reminder that was due soon, and that another writer deleted or moved to next week, drops out of memory at the next
  read, and the moved one comes back once it's due soon again
* a reminder due next week that another writer deleted stays in memory until it would be due soon, and is dropped then,
  long before it would have fired

The second interval is a margin. It means a reminder due just after the next read is already in memory even if that
read starts a poll late, takes a while, or fails outright. The window is measured on the slot's node's own clock, the
same clock its reminders fire by, never on the database's, and an overdue reminder written by a node whose clock is
behind is always read.

::: info
If you've written your own `IActorStore`, it keeps working: `LoadRemindersDueByAsync()` falls back to reading all of the
slot's reminders unless you implement it.
:::

`ReminderReloadTime` changes the interval, and `TimeSpan.Zero` turns it off:

```cs
opts.UseActors(actors =>
{
    // The default is one minute
    actors.ReminderReloadTime = TimeSpan.FromMinutes(5);
});
```

Before 7.5 a slot read its reminders only when it started, so a reminder like that didn't fire until the slot started
again.

<!-- spec: A slot reads its reminders again -->
**Rule: The node that owns a slot reads the slot's reminders again every ReminderReloadTime, 1 minute by default**

*a reminder another writer scheduled fires*

- **Given** the application's clock reads `09:00`
- **And** `OpenAuction(AuctionId: #theAuction, ClosesInSeconds: 3600)` has already been received
- **And** another writer has scheduled a last call of the auction `#theAuction` in `10 minutes`
- **And** `1 minute` has passed, and the slot of the auction `#theAuction` has read its reminders again
- **When** `9 minutes` passes
- **Then** the auction `#theAuction` has made `1` last call(s)

*a reminder another writer cancelled is forgotten*

- **Given** the application's clock reads `09:00`
- **And** `OpenAuction(AuctionId: #theAuction, ClosesInSeconds: 3600)` has already been received
- **And** another writer has cancelled the `check` reminder of the auction `#theAuction`
- **When** `1 minute` passes, and the slot of the auction `#theAuction` reads its reminders again
- **Then** the slot only knows these reminders of the auction `#theAuction`: `close`

**Rule: Read again, a slot reads only the reminders due within two ReminderReloadTimes, and keeps the later ones it holds**

*a reminder another writer moved to tomorrow leaves memory*

- **Given** the application's clock reads `09:00`
- **And** `OpenAuction(AuctionId: #theAuction, ClosesInSeconds: 3600)` has already been received
- **And** another writer has moved the `close` reminder of the auction `#theAuction` to `1 day` from now
- **When** `1 minute` passes, and the slot of the auction `#theAuction` reads its reminders again
- **Then** the slot only knows these reminders of the auction `#theAuction`: `check`

*a reminder another writer scheduled for tomorrow is not read yet*

- **Given** the application's clock reads `09:00`
- **And** `OpenAuction(AuctionId: #theAuction, ClosesInSeconds: 3600)` has already been received
- **And** another writer has scheduled a last call of the auction `#theAuction` in `1 day`
- **When** `1 minute` passes, and the slot of the auction `#theAuction` reads its reminders again
- **Then** the slot only knows these reminders of the auction `#theAuction`: `check, close`

*a reminder another writer scheduled for tomorrow fires on time*

- **Given** the application's clock reads `09:00`
- **And** `OpenAuction(AuctionId: #theAuction, ClosesInSeconds: 259200)` has already been received
- **And** another writer has scheduled a last call of the auction `#theAuction` in `1 day`
- **And** `23 hours` has passed, and the slot of the auction `#theAuction` has read its reminders again
- **When** `1 hour` passes
- **Then** the auction `#theAuction` has made `1` last call(s)

<sup>Specification: <a href='https://github.com/JasperFx/wolverine/blob/main/src/Testing/ActorTests/Specs/a_slot_reads_its_reminders_again.cs' title='Specification source'>a_slot_reads_its_reminders_again.cs</a></sup>
<!-- endSpec -->

<!-- spec: A reminder scheduled with InvokeAsync() on another node -->
**Rule: A reminder scheduled by an actor message that was run with InvokeAsync() on a node that does not own the actor fires on the node that does**

*the owner finds it within a minute*

- **Given** node `one` owns the slot of the beacon `#theBeacon`
- **And** `LightBeacon(BeaconId: #theBeacon)` has been sent from node `one`
- **And** `DimLater(BeaconId: #theBeacon)` has been invoked on node `two`
- **And** node `two` has stopped, and node `one` has started its slot
- **And** `1 minute` has passed, and node `one` has read the reminders of its slots again
- **When** `15 minutes` later, the slots of node `one` look for due reminders
- **Then** the beacon `#theBeacon` was dimmed on node `one`

<sup>Specification: <a href='https://github.com/JasperFx/wolverine/blob/main/src/Testing/ActorTests/Specs/TwoNodes/a_reminder_scheduled_on_another_node.cs' title='Specification source'>a_reminder_scheduled_on_another_node.cs</a></sup>
<!-- endSpec -->

### When a Slot Can't Read Its Reminders <Badge type="tip" text="7.5" /> {#when-a-slot-cant-read-its-reminders}

If the message store can't be reached when a slot starts, the slot goes to work without its reminders and keeps trying
to read them until it can: half a second after the first failure, twice as long after each one that follows, and never
more than 30 seconds apart. Whatever is overdue by then fires. A reminder that an actor schedules, moves or cancels in
the meantime isn't undone by what the slot reads afterwards.

The first failure is logged as an error, the ones after it only at the debug level, and an information message says when
the reminders are loaded. Before 7.5 the slot tried only once, and its reminders didn't fire until the slot moved to
another node or its node was restarted.

<!-- spec: A slot that cannot read its reminders -->
**Rule: A slot that cannot read its reminders when it starts tries again until it can**

*a reminder fires once the message store is back*

- **Given** the application's clock reads `09:00`
- **And** `OpenAuction(AuctionId: #theAuction, ClosesInSeconds: 3600)` has already been received
- **And** the slot of the auction `#theAuction` has started again, and could not read its reminders
- **And** the message store has answered the slot of the auction `#theAuction` since
- **When** `1 minute` passes
- **Then** the auction `#theAuction` has been checked `1` time(s)

*its actors go on handling messages meanwhile*

- **Given** the application's clock reads `09:00`
- **And** `OpenAuction(AuctionId: #theAuction, ClosesInSeconds: 3600)` has already been received
- **And** the slot of the auction `#theAuction` has started again, and could not read its reminders
- **When** `PlaceBid(AuctionId: #theAuction, Amount: 100)` is received
- **Then** the highest bid for the auction `#theAuction` is `100`

<sup>Specification: <a href='https://github.com/JasperFx/wolverine/blob/main/src/Testing/ActorTests/Specs/a_slot_that_cannot_read_its_reminders.cs' title='Specification source'>a_slot_that_cannot_read_its_reminders.cs</a></sup>
<!-- endSpec -->

### Reminders follow the application's clock <Badge type="tip" text="7.0" />

Reminders run on the same clock as scheduled messages: the `TimeProvider` registered in the container, or the system
clock when there isn't one. A declared reminder's first occurrence, the next occurrence of a recurring reminder, an
interval or cron reminder from `ScheduleReminder()`, the retry after `ReminderRetryDelay`, and "now" for
`FireReminderNowAsync()` are all timed from that clock, and a slot decides from it whether a reminder has come due. When
a handler computes a one-time reminder's due time itself, take it from the injected `TimeProvider` too, so both sides
agree. A handler can take a `TimeProvider` as an argument without the application registering one: Wolverine registers
`TimeProvider.System` with `TryAddSingleton`, so a `TimeProvider` the application registers itself, like a
`FakeTimeProvider` in a test, still wins:

<!-- snippet: sample_actor_reminder_on_the_application_clock -->
<a id='snippet-sample_actor_reminder_on_the_application_clock'></a>
```cs
[Actor("watched-device")]
public class WatchedDeviceActor : Actor
{
    public Guid Id { get; set; }

    public static WatchedDeviceActor Start(StartWatchingDevice command) => new() { Id = command.DeviceId };

    // TimeProvider is injected from the container: TimeProvider.System unless the application registers its own,
    // like a FakeTimeProvider in a test
    public void Handle(WatchDevice command, TimeProvider time)
    {
        ScheduleReminder("went-quiet", new WatchedDeviceWentQuiet(), time.GetUtcNow().AddMinutes(15));
    }

    public void Handle(WatchedDeviceWentQuiet quiet)
    {
        // The device has been quiet for 15 minutes by the application's clock
    }
}
```
<sup><a href='https://github.com/JasperFx/wolverine/blob/main/src/Samples/DocumentationSamples/ActorSamples.cs#L211-L233' title='Snippet source file'>snippet source</a> | <a href='#snippet-sample_actor_reminder_on_the_application_clock' title='Start of snippet'>anchor</a></sup>
<!-- endSnippet -->

A slot still looks for due reminders every `ReminderPollingTime` of real time, so when a test moves a `FakeTimeProvider`
forward, a reminder that has come due fires at the slot's next poll. A tracked session can also walk an actor through
its reminders with `PlayScheduledMessagesAsync(advanceBy:)`, see
[letting time pass](/guide/testing#letting-time-pass).

Actor housekeeping follows the application's clock too <Badge type="tip" text="7.3" />: idle passivation, purging
completed actors, and the registry's own timestamps. Only the polls themselves (`PassivationPollingTime` and
`ReminderPollingTime`) tick on real time. Before Wolverine 7.3 the housekeeping read the real clock.

A node reads its slots' actors and reminders into memory as it starts. When a test clears the storage after that
with `IHost.ResetResourceState()`, Wolverine also drops what the node holds in memory, so an actor or a reminder
left behind by an earlier test run can't show up in this one. Before Wolverine 7.4 the copies in memory survived
the reset. The messages a paused or parked actor was holding go too <Badge type="tip" text="7.5" />, because their
inbox rows were cleared with the rest. Before 7.5 the host still counted them, and its shutdown waited the whole
`DrainTimeout` for them.

The rules for reminders as specifications:

<!-- spec: Actor reminders -->
**Rule: A reminder declared with [ActorReminder] is given to every actor of that type when it's created**

*a new actor gets the reminders its type declares*

- **Given** the application's clock reads `09:00`
- **When** `RegisterDevice(DeviceId: #theDevice)` is received
- **Then** the `Device` `#theDevice` has a `health-check` reminder that is next due in `1 minute`

**Rule: A declared reminder recurs: each time it fires, its next occurrence is one interval later**

*a declared reminder fires at every interval*

- **Given** the application's clock reads `09:00`
- **And** `RegisterDevice(DeviceId: #theDevice)` has already been received
- **When** `5 minutes` passes
- **Then** the device `#theDevice` has run `5` health check(s)
- **And** the `Device` `#theDevice` has a `health-check` reminder that is next due in `1 minute`

**Rule: A slot decides from the application's clock whether a reminder has come due**

*a reminder does not fire before it is due on the applications clock*

- **Given** the application's clock reads `09:00`
- **And** `RegisterDevice(DeviceId: #theDevice)` has already been received
- **When** `59 seconds` passes
- **Then** the device `#theDevice` has run `0` health check(s)

**Rule: A one-time reminder wakes its actor up once, with a message in its own mailbox, and is gone**

*a one time reminder fires once and is gone*

- **Given** the application's clock reads `09:00`
- **And** `RegisterDevice(DeviceId: #theDevice)` has already been received
- **And** `DeviceReading(DeviceId: #theDevice, Value: 20.5)` has already been received
- **When** `15 minutes` passes
- **Then** the device `#theDevice` is marked offline
- **And** the `Device` `#theDevice` has no `went-quiet` reminder

**Rule: Scheduling a reminder under a name that's already used replaces it**

*scheduling under a name already used replaces the reminder*

- **Given** the application's clock reads `09:00`
- **And** `RegisterDevice(DeviceId: #theDevice)` has already been received
- **And** `DeviceReading(DeviceId: #theDevice, Value: 20.5)` has already been received
- **And** `10 minutes` has passed
- **When** `DeviceReading(DeviceId: #theDevice, Value: 21)` is received
- **Then** the `Device` `#theDevice` has a `went-quiet` reminder that is next due in `15 minutes`

*a replaced reminder does not fire at its earlier time*

- **Given** the application's clock reads `09:00`
- **And** `RegisterDevice(DeviceId: #theDevice)` has already been received
- **And** `DeviceReading(DeviceId: #theDevice, Value: 20.5)` has already been received
- **And** `10 minutes` has passed
- **And** `DeviceReading(DeviceId: #theDevice, Value: 21)` has already been received
- **When** `10 minutes` passes
- **Then** the device `#theDevice` is not marked offline
- **And** the `Device` `#theDevice` has a `went-quiet` reminder that is next due in `5 minutes`

**Rule: ScheduleReminder() schedules a one-time reminder at the time the handler gives it**

*a handler schedules a one time reminder*

- **Given** the application's clock reads `09:00`
- **And** `StartSubscription(SubscriptionId: #theSubscription)` has already been received
- **And** `StartTrial(SubscriptionId: #theSubscription, Minutes: 45)` has already been received
- **When** `45 minutes` passes
- **Then** the subscription `#theSubscription` is on trial: `false`
- **And** the `Subscription` `#theSubscription` has no `trial-ends` reminder

**Rule: ScheduleReminder() schedules a reminder that repeats at an interval, first due one interval from now**

*a handler schedules a reminder that repeats at an interval*

- **Given** the application's clock reads `09:00`
- **And** `StartSubscription(SubscriptionId: #theSubscription)` has already been received
- **And** `BillEvery(SubscriptionId: #theSubscription, Minutes: 30)` has already been received
- **When** `90 minutes` passes
- **Then** the subscription `#theSubscription` has been billed `3` time(s)
- **And** the `Subscription` `#theSubscription` has a `billing` reminder that is next due in `30 minutes`

**Rule: ScheduleReminder() schedules a reminder on a cron schedule, first due at the schedule's next occurrence**

*a cron reminder is first due at the next occurrence of its schedule*

- **Given** the application's clock reads `09:20`
- **And** `StartSubscription(SubscriptionId: #theSubscription)` has already been received
- **When** `SendStatementsOn(SubscriptionId: #theSubscription, Cron: "0 * * * *")` is received
- **Then** the `Subscription` `#theSubscription` has a `statement` reminder that is next due in `40 minutes`

**Rule: A cron reminder fires at every occurrence of its schedule**

*a cron reminder fires at every occurrence of its schedule*

- **Given** the application's clock reads `09:20`
- **And** `StartSubscription(SubscriptionId: #theSubscription)` has already been received
- **And** `SendStatementsOn(SubscriptionId: #theSubscription, Cron: "0 * * * *")` has already been received
- **When** `2 hours` passes
- **Then** the subscription `#theSubscription` has been sent `2` statement(s)
- **And** the `Subscription` `#theSubscription` has a `statement` reminder that is next due in `40 minutes`

**Rule: CancelReminder() cancels a reminder by name, and it never fires again**

*a reminder its actor cancels never fires again*

- **Given** the application's clock reads `09:00`
- **And** `StartSubscription(SubscriptionId: #theSubscription)` has already been received
- **And** `BillEvery(SubscriptionId: #theSubscription, Minutes: 30)` has already been received
- **And** `30 minutes` has passed
- **And** `StopBilling(SubscriptionId: #theSubscription)` has already been received
- **When** `2 hours` passes
- **Then** the subscription `#theSubscription` has been billed `1` time(s)
- **And** the `Subscription` `#theSubscription` has no `billing` reminder

**Rule: Completing an actor deletes its reminders**

*completing an actor deletes its reminders*

- **Given** the application's clock reads `09:00`
- **And** `RegisterDevice(DeviceId: #theDevice)` has already been received
- **And** `DeviceReading(DeviceId: #theDevice, Value: 20.5)` has already been received
- **When** `DecommissionDevice(DeviceId: #theDevice)` is received
- **Then** the `Device` `#theDevice` has no reminders

**Rule: A passivated actor's reminders keep firing**

*a reminder fires for an actor that was dropped from memory*

- **Given** the application's clock reads `09:00`
- **And** `RegisterDevice(DeviceId: #theDevice)` has already been received
- **When** an operator drops the `Device` `#theDevice` from memory
- **And** `1 minute` passes
- **Then** the device `#theDevice` has run `1` health check(s)

**Rule: A reminder that came due while nothing was running fires once when its actor's slot starts again, not once for every occurrence it missed**

*occurrences missed while the slot was down fire once*

- **Given** the application's clock reads `09:00`
- **And** `RegisterDevice(DeviceId: #theDevice)` has already been received
- **And** the slot of the `Device` `#theDevice` has stopped on this node
- **And** the application's clock reads `09:10`
- **And** the slot of the `Device` `#theDevice` has started again
- **When** the slots next look for due reminders
- **Then** the device `#theDevice` has run `1` health check(s)
- **And** the `Device` `#theDevice` has a `health-check` reminder that is next due in `1 minute`

**Rule: A reminder whose message fails is tried again after ReminderRetryDelay, 30 seconds by default**

*a failed reminder is not tried again before the retry delay*

- **Given** the application's clock reads `09:00`
- **And** `StartSubscription(SubscriptionId: #theSubscription)` has already been received
- **And** `BillEvery(SubscriptionId: #theSubscription, Minutes: 30)` has already been received
- **And** `CardDeclined(SubscriptionId: #theSubscription)` has already been received
- **And** `30 minutes` has passed
- **And** `CardReplaced(SubscriptionId: #theSubscription)` has already been received
- **When** `29 seconds` passes
- **Then** the subscription `#theSubscription` has been billed `0` time(s)

*a failed reminder is tried again after the retry delay*

- **Given** the application's clock reads `09:00`
- **And** `StartSubscription(SubscriptionId: #theSubscription)` has already been received
- **And** `BillEvery(SubscriptionId: #theSubscription, Minutes: 30)` has already been received
- **And** `CardDeclined(SubscriptionId: #theSubscription)` has already been received
- **And** `30 minutes` has passed
- **And** `CardReplaced(SubscriptionId: #theSubscription)` has already been received
- **When** `30 seconds` passes
- **Then** the subscription `#theSubscription` has been billed `1` time(s)

<sup>Specification: <a href='https://github.com/JasperFx/wolverine/blob/main/src/Testing/ActorTests/Specs/actor_reminders.cs' title='Specification source'>actor_reminders.cs</a></sup>
<!-- endSpec -->

<!-- spec: Operator controls over an actor's reminders -->
**Rule: CancelReminderAsync() cancels one of an actor's reminders without touching its other reminders**

*an operator cancels one reminder and the others stay*

- **Given** the application's clock reads `09:00`
- **And** `RegisterDevice(DeviceId: #theDevice)` has already been received
- **And** `DeviceReading(DeviceId: #theDevice, Value: 20.5)` has already been received
- **When** an operator cancels the `went-quiet` reminder of the `Device` `#theDevice`
- **Then** the registry answers `Accepted`
- **And** the `Device` `#theDevice` has no `went-quiet` reminder
- **And** the `Device` `#theDevice` has a `health-check` reminder that is next due in `1 minute`

**Rule: Cancelling a reminder declared with [ActorReminder] turns it off for that one actor**

*cancelling a declared reminder turns it off for that one actor*

- **Given** the application's clock reads `09:00`
- **And** `RegisterDevice(DeviceId: #theDevice)` has already been received
- **And** `RegisterDevice(DeviceId: #theOtherDevice)` has already been received
- **And** an operator has cancelled the `health-check` reminder of the `Device` `#theDevice`
- **When** `5 minutes` passes
- **Then** the device `#theDevice` has run `0` health check(s)
- **And** the device `#theOtherDevice` has run `5` health check(s)

**Rule: RescheduleReminderAsync() moves a reminder so it is next due at the time given**

*an operator moves a reminder to another time*

- **Given** the application's clock reads `09:00`
- **And** `RegisterDevice(DeviceId: #theDevice)` has already been received
- **And** `DeviceReading(DeviceId: #theDevice, Value: 20.5)` has already been received
- **When** an operator moves the `went-quiet` reminder of the `Device` `#theDevice` to `1 hour` from now
- **Then** the registry answers `Accepted`
- **And** the `Device` `#theDevice` has a `went-quiet` reminder that is next due in `1 hour`

**Rule: A rescheduled recurring reminder keeps its interval, and the schedule carries on from that occurrence**

*a rescheduled recurring reminder keeps its interval*

- **Given** the application's clock reads `09:00`
- **And** `RegisterDevice(DeviceId: #theDevice)` has already been received
- **And** an operator has moved the `health-check` reminder of the `Device` `#theDevice` to `10 minutes` from now
- **When** `12 minutes` passes
- **Then** the device `#theDevice` has run `3` health check(s)
- **And** the `Device` `#theDevice` has a `health-check` reminder that is next due in `1 minute`

**Rule: FireReminderNowAsync() makes a reminder due now, so it fires the next time its slot looks for due reminders**

*a reminder fired now does not wait for its time*

- **Given** the application's clock reads `09:00`
- **And** `RegisterDevice(DeviceId: #theDevice)` has already been received
- **And** `DeviceReading(DeviceId: #theDevice, Value: 20.5)` has already been received
- **And** an operator has asked for the `went-quiet` reminder of the `Device` `#theDevice` to fire now
- **When** the slots next look for due reminders
- **Then** the device `#theDevice` is marked offline
- **And** the `Device` `#theDevice` has no `went-quiet` reminder

**Rule: Firing a recurring reminder now keeps its interval, and the schedule carries on from that occurrence**

*a recurring reminder fired now keeps its schedule*

- **Given** the application's clock reads `09:00`
- **And** `RegisterDevice(DeviceId: #theDevice)` has already been received
- **And** `20 seconds` has passed
- **And** an operator has asked for the `health-check` reminder of the `Device` `#theDevice` to fire now
- **When** the slots next look for due reminders
- **Then** the device `#theDevice` has run `1` health check(s)
- **And** the `Device` `#theDevice` has a `health-check` reminder that is next due in `1 minute`

**Rule: A reminder control answers NotFound for an actor that isn't there**

*a reminder control answers not found for a missing actor*

- **When** an operator cancels the `health-check` reminder of the `Device` `#aDeviceNobodyRegistered`
- **Then** the registry answers `NotFound`

**Rule: A reminder control answers NotFound for a reminder that isn't there**

*a reminder control answers not found for a missing reminder*

- **Given** `RegisterDevice(DeviceId: #theDevice)` has already been received
- **When** an operator asks for the `nightly-sync` reminder of the `Device` `#theDevice` to fire now
- **Then** the registry answers `NotFound`

*a cancelled reminder is no longer there to move*

- **Given** the application's clock reads `09:00`
- **And** `RegisterDevice(DeviceId: #theDevice)` has already been received
- **And** an operator has cancelled the `health-check` reminder of the `Device` `#theDevice`
- **When** an operator moves the `health-check` reminder of the `Device` `#theDevice` to `10 minutes` from now
- **Then** the registry answers `NotFound`

<sup>Specification: <a href='https://github.com/JasperFx/wolverine/blob/main/src/Testing/ActorTests/Specs/reminder_controls.cs' title='Specification source'>reminder_controls.cs</a></sup>
<!-- endSpec -->

### Reminders in a Native AOT application <Badge type="tip" text="7.5" />

A reminder's message is kept as JSON. Where reflection-based JSON is off, as it is in a Native AOT publish, Wolverine
writes and reads that JSON with the source-generated context you gave `UseSystemTextJsonForSerialization()`, so the
context has to list the messages of your reminders. See
[JSON in a Native AOT application](/guide/aot#json-in-a-native-aot-application). Before 7.5, scheduling a reminder failed there.

The stored JSON is the same either way. A reminder that one node stored can be delivered by any other, during a rolling
upgrade too.

<!-- spec: Actor reminders without reflection-based JSON -->
**Rule: Where reflection-based JSON is off, a reminder's message is written and read with the application's source-generated context**

*a reminder a handler schedules is delivered*

- **Given** the application's clock reads `09:00`
- **And** `RegisterDevice(DeviceId: #theDevice)` has already been received
- **And** `DeviceReading(DeviceId: #theDevice, Value: 20.5)` has already been received
- **When** `15 minutes` passes
- **Then** the device `#theDevice` is marked offline
- **And** the `Device` `#theDevice` has no `went-quiet` reminder

*a reminder the actor type declares is delivered*

- **Given** the application's clock reads `09:00`
- **And** `RegisterDevice(DeviceId: #theDevice)` has already been received
- **When** `5 minutes` passes
- **Then** the device `#theDevice` has run `5` health check(s)

**Rule: An operator's controls need no JSON metadata from the application: Wolverine.Actors brings its own**

*an operator cancels a reminder*

- **Given** the application's clock reads `09:00`
- **And** `RegisterDevice(DeviceId: #theDevice)` has already been received
- **When** an operator cancels the `health-check` reminder of the `Device` `#theDevice`
- **Then** the registry answers `Accepted`
- **And** the `Device` `#theDevice` has no `health-check` reminder

<sup>Specification: <a href='https://github.com/JasperFx/wolverine/blob/main/src/Testing/ActorTests/Specs/reminders_without_reflection_based_json.cs' title='Specification source'>reminders_without_reflection_based_json.cs</a></sup>
<!-- endSpec -->

### Reminder Policies <Badge type="tip" text="7.5" />

A reminder can carry an `ActorReminderPolicy` that says what to do about the occurrences it missed, when it ends, how
far its occurrences are spread out, and how late one may still be delivered. A reminder without one behaves exactly as
reminders always have, and so does every reminder stored before Wolverine 7.5:

```cs
public void Handle(StartPolling command)
{
    ScheduleReminder("poll", new PollSensor(), TimeSpan.FromMinutes(5), null, new ActorReminderPolicy
    {
        // Nothing for the occurrences missed while the slot had no owner or the actor was paused
        Missed = MissedReminders.Skip,

        // Delete the reminder after its 100th firing, or once this time has passed, whichever comes first
        Times = 100,
        Until = command.ContractEnds,

        // Spread out many sensors polling on the same schedule
        Jitter = TimeSpan.FromSeconds(30),

        // An occurrence found more than 15 minutes late is skipped
        DeliverWithin = TimeSpan.FromMinutes(15)
    });
}
```

Every `ScheduleReminder()` overload, on `Actor` and on `EventSourcedActor`, takes a policy, and `[ActorReminder]` takes
the same settings as `SkipMissed`, `Times`, `JitterSeconds` and `DeliverWithinSeconds`:

```cs
[ActorReminder("ping", typeof(PingBeacon), IntervalSeconds = 300, SkipMissed = true)]
public class Beacon : Actor
```

* `Missed = MissedReminders.FireOnce`, the default, fires once for all the occurrences a reminder missed and carries on
  from now. `MissedReminders.Skip` fires nothing for them and carries on from the first occurrence of the reminder's own
  schedule after now. An occurrence counts as missed once the occurrence after it has come due too, so a reminder that's
  only a poll or two late still fires
* `Until` deletes the reminder once that time has passed, whether it fires its last time before then or is found after
  it, and `Times` deletes it after it has fired that many times. A reminder counts its firings, and the count is saved
  with it, so a slot moving to another node doesn't reset it. A skipped occurrence isn't counted
* `Jitter` moves each occurrence later by a random amount up to the bound. The amount is worked out from the reminder
  and the occurrence, so one occurrence of one reminder always comes due at the same moment, even after a restart. The
  reminder's `NextDue` stays on its schedule, and `ActorReminder.DueAt` is the moment the slot delivers it
* `DeliverWithin` skips an occurrence found later than that. A one-time reminder skipped this way is deleted without
  firing; a recurring one carries on from its next occurrence. A one-time reminder without it fires however late it's
  found
* `IActorRegistry.RemindersAsync()` returns each reminder with its `Policy` and its `Fired` count, and `saga-flow` adds
  a declared reminder's policy to its description, such as "reminder ping, every 5 minutes, skips missed occurrences"

The policy and the count are kept in one new nullable `policy` column of the reminder table (JSON), and in a `policy`
field of the RavenDB and CosmosDB reminder documents. The column is added by the usual schema migration.

`ActorOptions.MaxRemindersPerPoll` caps how many due reminders one slot delivers at each poll, the earliest first. A slot
that starts with a large backlog of overdue reminders, after an outage, then spreads them over several polls instead of
handling them all at once. It's off by default.

Catching up on every missed occurrence and a time zone for cron reminders aren't offered: a handler that needs to know
how many occurrences it missed can work that out from its own state and the clock.

<!-- spec: Reminder policies -->
**Rule: A reminder with no policy fires once for all the occurrences it missed**

*a reminder with no policy fires once after its slot was without an owner*

- **Given** the application's clock reads `12:00`
- **And** `InstallSensor(SensorId: #theSensor)` has already been received
- **And** `PollSensorEvery` has already been received

  | message | values |
  | --- | --- |
  | PollSensorEvery | SensorId: #theSensor,<br>Minutes: 5,<br>SkipMissed: false,<br>Times: 0,<br>JitterSeconds: 0,<br>DeliverWithinMinutes: 0,<br>Until: null |

- **When** the slot of the sensor `#theSensor` has no owner from `12:01` to `12:23`, then starts again and looks for due reminders
- **Then** the sensor `#theSensor` has been polled `1` time(s)
- **And** the sensor `#theSensor`'s poll reminder is next due at `12:28`

*a reminder with no policy fires once when its paused actor is resumed*

- **Given** the application's clock reads `12:00`
- **And** `InstallSensor(SensorId: #theSensor)` has already been received
- **And** `PollSensorEvery` has already been received

  | message | values |
  | --- | --- |
  | PollSensorEvery | SensorId: #theSensor,<br>Minutes: 5,<br>SkipMissed: false,<br>Times: 0,<br>JitterSeconds: 0,<br>DeliverWithinMinutes: 0,<br>Until: null |

- **And** the sensor `#theSensor` is paused from `12:01` to `12:23`
- **When** the sensor `#theSensor` is resumed, and the slots look for due reminders
- **Then** the sensor `#theSensor` has been polled `1` time(s)

**Rule: A reminder that skips missed occurrences fires nothing for them, and carries on from the first occurrence of its schedule after now**

*a skipping reminder fires nothing for the occurrences missed while its slot had no owner*

- **Given** the application's clock reads `12:00`
- **And** `InstallSensor(SensorId: #theSensor)` has already been received
- **And** `PollSensorEvery` has already been received

  | message | values |
  | --- | --- |
  | PollSensorEvery | SensorId: #theSensor,<br>Minutes: 5,<br>SkipMissed: true,<br>Times: 0,<br>JitterSeconds: 0,<br>DeliverWithinMinutes: 0,<br>Until: null |

- **When** the slot of the sensor `#theSensor` has no owner from `12:01` to `12:23`, then starts again and looks for due reminders
- **Then** the sensor `#theSensor` has been polled `0` time(s)
- **And** the sensor `#theSensor`'s poll reminder is next due at `12:25`

*a skipping reminder fires nothing for the occurrences missed while its actor was paused*

- **Given** the application's clock reads `12:00`
- **And** `InstallSensor(SensorId: #theSensor)` has already been received
- **And** `PollSensorEvery` has already been received

  | message | values |
  | --- | --- |
  | PollSensorEvery | SensorId: #theSensor,<br>Minutes: 5,<br>SkipMissed: true,<br>Times: 0,<br>JitterSeconds: 0,<br>DeliverWithinMinutes: 0,<br>Until: null |

- **And** the sensor `#theSensor` is paused from `12:01` to `12:23`
- **When** the sensor `#theSensor` is resumed, and the slots look for due reminders
- **Then** the sensor `#theSensor` has been polled `0` time(s)
- **And** the sensor `#theSensor`'s poll reminder is next due at `12:25`

*a skipping reminder still fires every occurrence it does not miss*

- **Given** the application's clock reads `12:00`
- **And** `InstallSensor(SensorId: #theSensor)` has already been received
- **And** `PollSensorEvery` has already been received

  | message | values |
  | --- | --- |
  | PollSensorEvery | SensorId: #theSensor,<br>Minutes: 5,<br>SkipMissed: true,<br>Times: 0,<br>JitterSeconds: 0,<br>DeliverWithinMinutes: 0,<br>Until: null |

- **When** `20 minutes` passes
- **Then** the sensor `#theSensor` has been polled `4` time(s)

**Rule: A reminder with an end time deletes itself once that time has passed**

*a reminder stops and is deleted after its end time*

- **Given** the application's clock reads `12:00`
- **And** `InstallSensor(SensorId: #theSensor)` has already been received
- **And** `PollSensorEvery` has already been received

  | message | values |
  | --- | --- |
  | PollSensorEvery | SensorId: #theSensor,<br>Minutes: 5,<br>SkipMissed: false,<br>Times: 0,<br>JitterSeconds: 0,<br>DeliverWithinMinutes: 0,<br>Until: DateTimeOffset(Year: 2027, Month: 3, Day: 1, Hour: time.Hour, Minute: time.Minute, Second: 0, Offset: 0 seconds) |

- **When** `1 hour` passes
- **Then** the sensor `#theSensor` has been polled `6` time(s)
- **And** the sensor `#theSensor` has no poll reminder

*a reminder whose end time passed while its slot had no owner is deleted*

- **Given** the application's clock reads `11:50`
- **And** `InstallSensor(SensorId: #theSensor)` has already been received
- **And** `PollSensorEvery` has already been received

  | message | values |
  | --- | --- |
  | PollSensorEvery | SensorId: #theSensor,<br>Minutes: 5,<br>SkipMissed: false,<br>Times: 0,<br>JitterSeconds: 0,<br>DeliverWithinMinutes: 0,<br>Until: DateTimeOffset(Year: 2027, Month: 3, Day: 1, Hour: time.Hour, Minute: time.Minute, Second: 0, Offset: 0 seconds) |

- **When** the slot of the sensor `#theSensor` has no owner from `11:58` to `12:30`, then starts again and looks for due reminders
- **Then** the sensor `#theSensor` has been polled `0` time(s)
- **And** the sensor `#theSensor` has no poll reminder

**Rule: A reminder with a limit on how many times it fires deletes itself after that many firings**

*a reminder is deleted after its last allowed firing*

- **Given** the application's clock reads `12:00`
- **And** `InstallSensor(SensorId: #theSensor)` has already been received
- **And** `PollSensorEvery` has already been received

  | message | values |
  | --- | --- |
  | PollSensorEvery | SensorId: #theSensor,<br>Minutes: 5,<br>SkipMissed: false,<br>Times: 3,<br>JitterSeconds: 0,<br>DeliverWithinMinutes: 0,<br>Until: null |

- **When** `30 minutes` passes
- **Then** the sensor `#theSensor` has been polled `3` time(s)
- **And** the sensor `#theSensor` has no poll reminder

**Rule: A skipped occurrence of one reminder does not hold up the reminders that come due after it**

*a skipped occurrence does not hold up a later reminder*

- **Given** the application's clock reads `11:00`
- **And** `InstallSensor(SensorId: #theOtherSensor)` has already been received
- **And** `PollSensorEvery` has already been received

  | message | values |
  | --- | --- |
  | PollSensorEvery | SensorId: #theOtherSensor,<br>Minutes: 5,<br>SkipMissed: true,<br>Times: 0,<br>JitterSeconds: 0,<br>DeliverWithinMinutes: 0,<br>Until: null |

- **And** the application's clock reads `12:00`
- **And** `InstallSensor(SensorId: #theSensor)` has already been received
- **And** `PollSensorEvery` has already been received

  | message | values |
  | --- | --- |
  | PollSensorEvery | SensorId: #theSensor,<br>Minutes: 5,<br>SkipMissed: false,<br>Times: 3,<br>JitterSeconds: 0,<br>DeliverWithinMinutes: 0,<br>Until: null |

- **When** `30 minutes` passes
- **Then** the sensor `#theSensor` has been polled `3` time(s)

**Rule: A reminder with jitter moves each occurrence later by a random amount, never more than its bound**

*each occurrence is moved by no more than the jitter*

- **Given** the application's clock reads `12:00`
- **And** `20` sensors are installed, each polled every `5` minutes with a jitter of `30` seconds
- **When** the next occurrence of each sensor's poll reminder is worked out
- **Then** every sensor's poll comes due between `12:05` and `30` seconds later, and not all at the same moment

**Rule: The jitter of one occurrence of one reminder is always the same, so a restart does not reshuffle it**

*the jitter of an occurrence is the same after the slot restarts*

- **Given** the application's clock reads `12:00`
- **And** `InstallSensor(SensorId: #theSensor)` has already been received
- **And** `PollSensorEvery` has already been received

  | message | values |
  | --- | --- |
  | PollSensorEvery | SensorId: #theSensor,<br>Minutes: 5,<br>SkipMissed: false,<br>Times: 0,<br>JitterSeconds: 30,<br>DeliverWithinMinutes: 0,<br>Until: null |

- **And** the next occurrence of the sensor `#theSensor`'s poll reminder was worked out
- **When** the slot of the sensor `#theSensor` has no owner from `12:01` to `12:02`, then starts again and looks for due reminders
- **Then** the next occurrence of the sensor `#theSensor`'s poll reminder is still the same

**Rule: A one-time reminder found later than its delivery window is dropped, not fired**

*a one time reminder that is too late is not fired*

- **Given** the application's clock reads `11:40`
- **And** `InstallSensor(SensorId: #theSensor)` has already been received
- **And** `WarnOwnerAt` has already been received

  | message | values |
  | --- | --- |
  | WarnOwnerAt | SensorId: #theSensor,<br>At: DateTimeOffset(Year: 2027, Month: 3, Day: 1, Hour: time.Hour, Minute: time.Minute, Second: 0, Offset: 0 seconds),<br>DeliverWithinMinutes: 15 |

- **When** the slot of the sensor `#theSensor` has no owner from `11:50` to `13:00`, then starts again and looks for due reminders
- **Then** the owner of the sensor `#theSensor` has been warned `0` time(s)
- **And** the `Sensor` `#theSensor` has no reminders

*a one time reminder found inside its delivery window still fires*

- **Given** the application's clock reads `11:40`
- **And** `InstallSensor(SensorId: #theSensor)` has already been received
- **And** `WarnOwnerAt` has already been received

  | message | values |
  | --- | --- |
  | WarnOwnerAt | SensorId: #theSensor,<br>At: DateTimeOffset(Year: 2027, Month: 3, Day: 1, Hour: time.Hour, Minute: time.Minute, Second: 0, Offset: 0 seconds),<br>DeliverWithinMinutes: 15 |

- **When** the slot of the sensor `#theSensor` has no owner from `11:50` to `12:10`, then starts again and looks for due reminders
- **Then** the owner of the sensor `#theSensor` has been warned `1` time(s)

**Rule: A one-time reminder with no delivery window fires however late it is found**

*a late one time reminder with no delivery window still fires*

- **Given** the application's clock reads `11:40`
- **And** `InstallSensor(SensorId: #theSensor)` has already been received
- **And** `WarnOwnerAt` has already been received

  | message | values |
  | --- | --- |
  | WarnOwnerAt | SensorId: #theSensor,<br>At: DateTimeOffset(Year: 2027, Month: 3, Day: 1, Hour: time.Hour, Minute: time.Minute, Second: 0, Offset: 0 seconds),<br>DeliverWithinMinutes: 0 |

- **When** the slot of the sensor `#theSensor` has no owner from `11:50` to `23:50`, then starts again and looks for due reminders
- **Then** the owner of the sensor `#theSensor` has been warned `1` time(s)

**Rule: An occurrence of a recurring reminder found later than its delivery window is skipped, and the reminder carries on**

*a late occurrence of a recurring reminder is skipped*

- **Given** the application's clock reads `11:00`
- **And** `InstallSensor(SensorId: #theSensor)` has already been received
- **And** `PollSensorEvery` has already been received

  | message | values |
  | --- | --- |
  | PollSensorEvery | SensorId: #theSensor,<br>Minutes: 60,<br>SkipMissed: false,<br>Times: 0,<br>JitterSeconds: 0,<br>DeliverWithinMinutes: 15,<br>Until: null |

- **When** the slot of the sensor `#theSensor` has no owner from `11:50` to `12:40`, then starts again and looks for due reminders
- **Then** the sensor `#theSensor` has been polled `0` time(s)
- **And** the sensor `#theSensor`'s poll reminder is next due at `13:00`

**Rule: A slot delivers no more due reminders per poll than its limit, the earliest first**

*a backlog of overdue reminders is spread over several polls*

- **Given** the application's clock reads `12:00`
- **And** no other actor's reminder is waiting in the slots
- **And** `5` sensors are installed, each with a warning to its owner due at `12:05`
- **And** the slots deliver at most `2` due reminders per poll
- **And** the application's clock reads `12:30`
- **When** the slots look for due reminders three times
- **Then** no slot delivered more than `2` reminders at one poll, and the `5` reminders were delivered over more than one poll
- **And** the owner of every sensor has been warned once

*a slot with no limit delivers every due reminder at its first poll*

- **Given** the application's clock reads `12:00`
- **And** no other actor's reminder is waiting in the slots
- **And** `5` sensors are installed, each with a warning to its owner due at `12:05`
- **And** the application's clock reads `12:30`
- **When** the slots look for due reminders three times
- **Then** the first poll delivered all `5` reminders

**Rule: A reminder declared on the actor type takes the same policies as one a handler schedules**

*a declared reminder carries its policies to every actor of the type*

- **When** `InstallBeacon(BeaconId: #theBeacon)` is received
- **Then** the beacon `#theBeacon`'s ping reminder is listed as: `skips missed occurrences`

**Rule: An actor's reminders are listed with their policies**

*the registry lists a reminders policies*

- **Given** the application's clock reads `12:00`
- **And** `InstallSensor(SensorId: #theSensor)` has already been received
- **When** `PollSensorEvery` is received

  | message | values |
  | --- | --- |
  | PollSensorEvery | SensorId: #theSensor,<br>Minutes: 5,<br>SkipMissed: true,<br>Times: 100,<br>JitterSeconds: 30,<br>DeliverWithinMinutes: 0,<br>Until: Elapsed.At("12:00").AddDays(30) |

- **Then** the sensor `#theSensor`'s poll reminder is listed as: `skips missed occurrences, until 2027-03-31 12:00:00Z, at most 100 times, jitter of 00:00:30`

*the description of an actor type shows the policies of its declared reminders*

- **When** the description of the Beacon actor type is read
- **Then** the beacon's reminder is described as: `skips missed occurrences`

**Rule: A reminder stored before policies existed behaves as it always did**

*a reminder stored before the upgrade keeps firing once for missed occurrences*

- **Given** the application's clock reads `12:00`
- **And** `InstallSensor(SensorId: #theSensor)` has already been received
- **And** a poll reminder of the sensor `#theSensor`, due at `12:05` and every `5` minutes, stored by a version without reminder policies
- **When** the slot of the sensor `#theSensor` has no owner from `12:01` to `12:23`, then starts again and looks for due reminders
- **Then** the sensor `#theSensor` has been polled `1` time(s)
- **And** the sensor `#theSensor`'s poll reminder is listed as: `no policy`

<sup>Specification: <a href='https://github.com/JasperFx/wolverine/blob/main/src/Testing/ActorTests/Specs/reminder_policies.cs' title='Specification source'>reminder_policies.cs</a></sup>
<!-- endSpec -->

## Event-Sourced Actors

Derive from `EventSourcedActor` instead to keep the actor's state as its own event stream in Marten, Polecat or Fisher.
It's an [event-sourced saga](/guide/durability/event-sourced-sagas) with all the same conventions, plus everything an
actor gets: its own mailbox on its own node, the registry and reminders. The stream version is the fence.

An event-sourced actor stays in memory between messages too. Wolverine plugs the actor's slot into the event store's
own write cache for `FetchForWriting`, the one Marten, Polecat and Fisher share. When a message for the actor runs,
the store is handed the copy the slot keeps in memory, so it reads only the stream's version and not the snapshot.
After a successful commit the store hands the copy back, brought forward past the events the message appended.

The first message after the actor's slot starts on a node loads it from the store, and so does the next message after
any failure, because a copy is only handed back after a commit. The version check on every append is still there,
so an event appended to the actor's stream from outside the actor is never missed: the next message sees it.

<!-- Jeremy to review -->
The message right after the one that created the actor loads it from the store as well. A `Start` or `StartOrHandle`
method that creates an actor runs before there's any state, and what it returns is only applied by the event store as
it saves. There's no copy with those events in it to keep yet, so the actor comes into memory with its second message:

<!-- spec: The event that creates an event-sourced actor -->
**Rule: An event-sourced actor's state counts every event of its stream, the one that created it included**

*the second message sees the event that created the actor*

- **Given** `SignPetition(PetitionId: #thePetition, Name: "Ann")` has already been received
- **When** `SignPetition(PetitionId: #thePetition, Name: "Cy")` is received
- **Then** `PetitionSigned(Number: 2, Name: "Cy")` are emitted
- **And** the stored petition `#thePetition` is `untitled`, signed by `Ann, Cy`

*every later message still sees it*

- **Given** `SignPetition(PetitionId: #thePetition, Name: "Ann")` has already been received
- **And** `SignPetition(PetitionId: #thePetition, Name: "Bob")` has already been received
- **When** `SignPetition(PetitionId: #thePetition, Name: "Cy")` is received
- **Then** `PetitionSigned(Number: 3, Name: "Cy")` are emitted
- **And** the stored petition `#thePetition` is `untitled`, signed by `Ann, Bob, Cy`
- **And** the `Petition` `#thePetition` is held in memory

*what a starting message recorded is kept too*

- **Given** `OpenPetition(PetitionId: #thePetition, Title: "Longer lunch breaks")` has already been received
- **When** `SignPetition(PetitionId: #thePetition, Name: "Ann")` is received
- **Then** `PetitionSigned(Number: 1, Name: "Ann")` are emitted
- **And** the stored petition `#thePetition` is `Longer lunch breaks`, signed by `Ann`

<sup>Specification: <a href='https://github.com/JasperFx/wolverine/blob/main/src/Testing/ActorTests/Specs/the_event_that_creates_an_actor.cs' title='Specification source'>the_event_that_creates_an_actor.cs</a></sup>
<!-- endSpec -->

The same rules as specifications:

<!-- spec: Event-sourced actors -->
**Rule: An event-sourced actor's state is its own event stream: the message that starts it starts the stream**

*the message that starts the actor starts its stream*

- **When** `ScheduleFlight(FlightId: #theFlight, Destination: "Oslo")` is received
- **Then** `FlightScheduled(FlightId: #theFlight, Destination: "Oslo")` are emitted
- **And** the `Flight` `#theFlight` has the identity actor://`flight`/`#theFlight`
- **And** the `Flight` `#theFlight` is registered as `Active`

**Rule: Each message for an event-sourced actor appends the events its handler returns, and the state is built from them**

*a message appends the events its handler returns*

- **Given** `ScheduleFlight(FlightId: #theFlight, Destination: "Oslo")` has already been received
- **And** `BoardPassenger(FlightId: #theFlight, Name: "Ann")` has already been received
- **When** `BoardPassenger(FlightId: #theFlight, Name: "Cy")` is received
- **Then** `PassengerBoarded(Number: 2, Name: "Cy")` are emitted
- **And** the flight `#theFlight` is bound for `Oslo` with `Ann, Cy` on board

**Rule: An event-sourced actor's own Validate method checks a message against the actor's state before its handler runs**

*validate on the actor stops a message before its handler runs*

- **Given** `ScheduleFlight(FlightId: #theFlight, Destination: "Oslo")` has already been received
- **And** `BoardPassenger(FlightId: #theFlight, Name: "Ann")` has already been received
- **And** `CloseBoarding(FlightId: #theFlight)` has already been received
- **When** `BoardPassenger(FlightId: #theFlight, Name: "Cy")` is received
- **Then** no events are emitted
- **And** the flight `#theFlight` is bound for `Oslo` with `Ann` on board

*validate on the actor lets a message through to its handler*

- **Given** `ScheduleFlight(FlightId: #theFlight, Destination: "Oslo")` has already been received
- **When** `BoardPassenger(FlightId: #theFlight, Name: "Ann")` is received
- **Then** `PassengerBoarded(Number: 1, Name: "Ann")` are emitted
- **And** the flight `#theFlight` is bound for `Oslo` with `Ann` on board

**Rule: An event-sourced actor's own Validate method is not called for the message that starts the actor: there is no state to check yet**

*validate on the actor is not called for the message that starts it*

- **When** `ScheduleFlight(FlightId: #theFlight, Destination: "Oslo")` is received
- **Then** `FlightScheduled(FlightId: #theFlight, Destination: "Oslo")` are emitted
- **And** the `Flight` `#theFlight` is registered as `Active`

**Rule: An event-sourced actor stays in memory between messages**

*the actor stays in memory between messages*

- **Given** `ScheduleFlight(FlightId: #theFlight, Destination: "Oslo")` has already been received
- **When** `BoardPassenger(FlightId: #theFlight, Name: "Ann")` is received
- **Then** the `Flight` `#theFlight` is held in memory
- **And** `PassengerBoarded(Number: 1, Name: "Ann")` are emitted

*the actor stays in memory after an event it has no apply method for*

- **Given** `ScheduleFlight(FlightId: #theFlight, Destination: "Oslo")` has already been received
- **When** `DelayFlight(FlightId: #theFlight, Minutes: 30)` is received
- **Then** `FlightDelayed(Minutes: 30)` are emitted
- **And** the `Flight` `#theFlight` is held in memory

*the next message after an event with no apply method sees the right state*

- **Given** `ScheduleFlight(FlightId: #theFlight, Destination: "Oslo")` has already been received
- **And** `BoardPassenger(FlightId: #theFlight, Name: "Ann")` has already been received
- **And** `DelayFlight(FlightId: #theFlight, Minutes: 30)` has already been received
- **When** `BoardPassenger(FlightId: #theFlight, Name: "Cy")` is received
- **Then** `PassengerBoarded(Number: 2, Name: "Cy")` are emitted
- **And** the flight `#theFlight` is bound for `Oslo` with `Ann, Cy` on board
- **And** the `Flight` `#theFlight` is held in memory

**Rule: An event-sourced actor that is not in memory is loaded from its event stream by its next message**

*an actor that is not in memory is loaded from its stream*

- **Given** `Flight` `#theFlight` has already recorded `FlightScheduled(FlightId: #theFlight, Destination: "Oslo"), PassengerBoarded(Number: 1, Name: "Ann")`
- **When** `BoardPassenger(FlightId: #theFlight, Name: "Cy")` is received
- **Then** `PassengerBoarded(Number: 2, Name: "Cy")` are emitted
- **And** the flight `#theFlight` is bound for `Oslo` with `Ann, Cy` on board
- **And** the `Flight` `#theFlight` is held in memory
- **And** the `Flight` `#theFlight` is registered as `Active`

**Rule: An event appended to the actor's stream from outside the actor is never missed: the next message sees it**

*an event appended from outside is seen by the next message*

- **Given** `ScheduleFlight(FlightId: #theFlight, Destination: "Oslo")` has already been received
- **And** `BoardPassenger(FlightId: #theFlight, Name: "Ann")` has already been received
- **And** `PassengerBoarded(Number: 2, Name: "Bob")` was appended to the stream of flight `#theFlight` from outside the actor
- **When** `BoardPassenger(FlightId: #theFlight, Name: "Cy")` is received
- **Then** `PassengerBoarded(Number: 3, Name: "Cy")` are emitted
- **And** the flight `#theFlight` is bound for `Oslo` with `Ann, Bob, Cy` on board

**Rule: An event-sourced actor gets the reminders its type declares, like any other actor**

*a declared reminder is set when the actor starts*

- **Given** the application's clock reads `09:00`
- **When** `ScheduleFlight(FlightId: #theFlight, Destination: "Oslo")` is received
- **Then** the `Flight` `#theFlight` has a `status-check` reminder due in `1 day`

**Rule: A reminder is delivered to an event-sourced actor's own mailbox, and its handler appends events like any other**

*a reminder that comes due appends its events*

- **Given** the application's clock reads `09:00`
- **When** `ScheduleFlight(FlightId: #theFlight, Destination: "Oslo")` is received
- **And** `25.Hours()` passes
- **Then** `CheckFlightStatus` is handled
- **And** the flight `#theFlight` has had its status checked `1` time(s)
- **And** the `Flight` `#theFlight` has a `status-check` reminder due in `23 hours`

**Rule: An event-sourced actor that completes leaves the registry, and its reminders go with it**

*a completed actor leaves the registry*

- **Given** `ScheduleFlight(FlightId: #theFlight, Destination: "Oslo")` has already been received
- **When** `LandFlight(FlightId: #theFlight)` is received
- **Then** `FlightLanded, SagaCompleted` are emitted
- **And** the `Flight` `#theFlight` is not in the registry
- **And** the `Flight` `#theFlight` has no reminders

**Rule: An event-sourced actor's state is its event stream, so a read of an actor's saved state refuses it**

*reading an event sourced actors saved state is refused*

- **Given** `ScheduleFlight(FlightId: #theFlight, Destination: "Oslo")` has already been received
- **When** the flight `#theFlight`'s saved state is read
- **Then** the read is refused, and the refusal says to read the flight's stream from the event store

<sup>Specification: <a href='https://github.com/JasperFx/wolverine/blob/main/src/Testing/ActorTests/Specs/event_sourced_actors.cs' title='Specification source'>event_sourced_actors.cs</a></sup>
<!-- endSpec -->

An event-sourced actor can't answer with a stream. <Badge type="tip" text="7.5" /> Whatever its handler returns is
appended to its event stream, and its messages are handled one at a time in its mailbox, which a stream a caller kept
open would run beside. A handler of an event-sourced actor that returns `IAsyncEnumerable<T>` (other than
`IAsyncEnumerable<object>`, which appends events as they're produced) is refused with an `InvalidHandlerException` that
names the handler, when the handler is first compiled. Have the actor publish what a caller needs to see instead.

<!-- spec: An event-sourced actor and a stream -->
**Rule: An event-sourced actor's handler can't answer with a stream: what it returns is appended to its event stream, so a handler that returns IAsyncEnumerable&lt;T&gt; is refused, naming the handler**

*a handler that returns a stream is refused naming the handler*

- **When** a caller asks for a stream of numbers with `CountAlong(NumberLineId: #theNumberLine, Start: 1)`
- **Then** the call is refused as an invalid handler, and the refusal names `NumberLine.Handle()` and says an event-sourced actor can't return a stream

<sup>Specification: <a href='https://github.com/JasperFx/wolverine/blob/main/src/Testing/ActorTests/Specs/an_event_sourced_actor_and_a_stream.cs' title='Specification source'>an_event_sourced_actor_and_a_stream.cs</a></sup>
<!-- endSpec -->

## Long-Running Work

Actors are how you host work that's too long for one message, like a big file import or a projection backfill. There
are two ways to do that.

**Stepped work.** The actor handles one chunk per message and sends itself the next step. The cursor is saved in the
same transaction as that chunk's work, and because pause, resume and status messages wait in the same mailbox, the
actor stays responsive between steps:

<!-- snippet: sample_stepped_import_actor -->
<a id='snippet-sample_stepped_import_actor'></a>
```cs
[Actor("import")]
public class ImportActor : Actor
{
    public Guid Id { get; set; }
    public int Cursor { get; set; }
    public int Total { get; set; }
    public bool Paused { get; set; }
    public bool HasParkedStep { get; set; }

    // One chunk per message: the cursor is saved in the same transaction as the chunk's work,
    // and the next step is a message the actor sends itself through the outbox
    public static (ImportActor, ImportChunk) Start(StartImport command) =>
        (new ImportActor { Id = command.Id, Total = command.Chunks }, new ImportChunk(command.Id));

    // Pause and resume wait in the same mailbox, between two steps
    public void Handle(PauseImport command) => Paused = true;

    public ImportChunk? Handle(ResumeImport command)
    {
        Paused = false;
        if (!HasParkedStep) return null;

        HasParkedStep = false;
        return new ImportChunk(Id);
    }

    public ImportChunk? Handle(ImportChunk chunk)
    {
        if (Paused)
        {
            HasParkedStep = true;
            return null;
        }

        // Import one chunk of the file here...
        Cursor++;

        if (Cursor < Total) return new ImportChunk(Id);

        MarkCompleted();
        return null;
    }
}

public record StartImport(Guid Id, int Chunks);

public record ImportChunk(Guid Id);

public record PauseImport(Guid Id);

public record ResumeImport(Guid Id);
```
<sup><a href='https://github.com/JasperFx/wolverine/blob/main/src/Samples/DocumentationSamples/ActorSamples.cs#L335-L389' title='Snippet source file'>snippet source</a> | <a href='#snippet-sample_stepped_import_actor' title='Start of snippet'>anchor</a></sup>
<!-- endSnippet -->

**A long-running step.** Sometimes one handler call has to run for a long time with checkpoints of its own, like the
event store's stored-event rewrite or a projection backfill, which run to completion. Take an `ActorStep` as a
parameter to report progress while it runs and to be cancelled from outside the mailbox:

<!-- snippet: sample_long_running_step -->
<a id='snippet-sample_long_running_step'></a>
```cs
[Actor("backfill")]
public class BackfillActor : Actor
{
    public string Id { get; set; } = null!;

    public static BackfillActor Start(StartBackfill command) => new() { Id = command.Id };

    // A long-running step: one handler call with checkpoints of its own. IActorRegistry.CancelStepAsync()
    // cancels step.Cancellation from outside the mailbox, and step.Report() publishes progress while it runs
    public async Task Handle(RunBackfill command, ActorStep step)
    {
        for (var page = 0; page < command.Pages; page++)
        {
            if (step.IsCancellationRequested) return;

            // Do one page of the work, passing step.Cancellation along, then say how far along it is
            await Task.Delay(50, step.Cancellation);
            step.Report(page + 1, command.Pages, $"page {page}");
        }

        MarkCompleted();
    }
}

public record StartBackfill(string Id);

public record RunBackfill(string Id, int Pages);
```
<sup><a href='https://github.com/JasperFx/wolverine/blob/main/src/Samples/DocumentationSamples/ActorSamples.cs#L392-L422' title='Snippet source file'>snippet source</a> | <a href='#snippet-sample_long_running_step' title='Start of snippet'>anchor</a></sup>
<!-- endSnippet -->

`IActorRegistry.CancelStepAsync(actor)` cancels the running step right away, because a "please stop" message would just
wait in the mailbox behind the step it's trying to stop. Called on a node that isn't running the step, it asks the other
nodes and answers once the node running it has cancelled it, or `Refused` when no node is running a step for that actor. `IActorRegistry.ProgressOf(actor)` gives you the latest
`ActorProgress` when this node owns the actor's slot, and `ProgressAsync(actor)` <Badge type="tip" text="7.0" /> answers from
any node by asking the node that owns the slot. Any `IActorProgressObserver` you register in the container is told when a step starts, makes
progress, completes, fails or is cancelled.

Besides `Report()`, a step can count what it skipped with `step.Skip()`, what failed without failing the whole step with
`step.Fail()`, and anything else under a name of your own with `step.Count("rows", 500)`. `ActorProgress` carries those
as `Skipped`, `Failed` and `Counters`, along with where the step is (`Step` and `Message`), `StartedAt`,
`LastProgressAt`, the `NodeNumber` running it, the message's `Attempt` (so a late report from an earlier attempt can be
dropped), the exception of a step that failed, and its `Transition`: `Started`, `Progressed`, `Completed`, `Failed`,
`Cancelled` or `Interrupted`.

A step that ends because its token was cancelled by the application stopping, or by the node giving the actor's slot up
when the drain timed out, is reported as `Interrupted` <Badge type="tip" text="7.0" />, not `Cancelled`. (A step
cancelled by an explicit `[MessageTimeout]` ends as `Failed`, see [What bounds a step](#what-bounds-a-step).)
The difference matters to whoever is watching: a cancelled step is over, but
an interrupted step's message runs again on the slot's next owner, and the step picks up from its own checkpoints. That
holds however the handler ended, so returning quietly on `step.IsCancellationRequested`, as the sample above does, is
right for both <Badge type="tip" text="7.1" />. See [Interrupted steps resume on the next owner](#interrupted-steps-resume-on-the-next-owner).

Observers get at most one progress report every 500 milliseconds. A report that arrives inside that window is held
back, and the latest one held back is published once the window closes, so an observer is never left showing an old
number while a step works through one slow item. The start and the end of a step are always published right away.

<!-- Jeremy to review -->
**The order of the reports.** <Badge type="tip" text="7.5" /> An observer hears the reports of one step in the order the
step made them. Wolverine keeps a small queue for each running step and calls the observer again only once its last call
has finished, so an observer that forwards progress to a browser never sends page 7 ahead of page 6. The queue exists
only when an observer is registered, and it's gone once the step has ended and its reports are delivered.

* The step doesn't wait for its observers. `step.Report()` returns right away, and the step's message completes without
  waiting for the reports still on their way. Observers are called on a background thread, not on the step's own
* With several observers, each one hears every step in order, and a slow one doesn't hold up the others
* An observer that falls behind skips to the latest progress. At most three reports of a step wait for it: the start, the
  latest progress and the end. A newer progress report replaces the one still waiting, and nothing is lost by that,
  because the counts are running totals
* An observer that throws is logged, and still hears the reports that follow
* An observer gets up to a minute after a step has ended to finish hearing about it. Past that, Wolverine drops what's
  left and logs a warning. When the application stops, it waits up to 5 seconds, or `opts.Durability.DrainTimeout` if
  that's shorter, for the steps that have ended. Giving up a slot doesn't wait for observers at all

The order holds within one run of one step. Nothing orders the reports of different steps, and a step that runs again,
as a retry or on [the slot's next owner](#interrupted-steps-resume-on-the-next-owner), counts as a different step. Its
`Started` can reach an observer before the end of the run it replaces does. Compare `Attempt`, `NodeNumber` and
`StartedAt` to tell the runs apart. An interrupted step runs again under the same `Attempt`. `IActorRegistry.ProgressOf()`
and `ProgressAsync()` don't go through the queue, so they can be ahead of what an observer has heard.

Before 7.5 the reports weren't kept in order, and an observer had to sort them out for itself
([#7094](https://github.com/JasperFx/wolverine/issues/7094)).

The same rules as specifications:

<!-- spec: Long-running work: what a progress observer is told -->
**Rule: A progress observer is told what one step reported in the order the step made the reports, however long it takes over each**

*the end of a step does not overtake its earlier reports*

- **Given** `StartReindex(ReindexId: #theReindex)` has already been received
- **And** a slow progress observer is held up in the middle of the first report about the step of the `Reindex` `#theReindex`
- **And** the reindex `#theReindex` is running a step over `2` pages, and has reported page `2`
- **And** the application's other progress observer has been told of `page 2` of the `Reindex` `#theReindex`
- **And** the step of the `Reindex` `#theReindex` has run to its end
- **When** the slow progress observer of the `Reindex` `#theReindex` carries on
- **Then** the slow progress observer was told of the step of the `Reindex` `#theReindex`, in this order: `Started, page 2, Completed`

**Rule: An observer that falls behind is told the latest progress in place of the progress it missed, and always how the step started and ended**

*an observer that falls behind is told the latest progress*

- **Given** `StartReindex(ReindexId: #theReindex)` has already been received
- **And** a slow progress observer is held up in the middle of the first report about the step of the `Reindex` `#theReindex`
- **And** the reindex `#theReindex` is running a step over `2` pages, and has reported page `1`
- **And** the application's other progress observer has been told of `page 1` of the `Reindex` `#theReindex`
- **And** the step of the reindex `#theReindex` has gone on to page `2`
- **And** the application's other progress observer has been told of `page 2` of the `Reindex` `#theReindex`
- **And** the step of the `Reindex` `#theReindex` has run to its end
- **When** the slow progress observer of the `Reindex` `#theReindex` carries on
- **Then** the slow progress observer was told of the step of the `Reindex` `#theReindex`, in this order: `Started, page 2, Completed`

**Rule: Neither the step nor another observer waits for a slow progress observer**

*a step completes while a progress observer is held up*

- **Given** `StartReindex(ReindexId: #theReindex)` has already been received
- **And** a slow progress observer is held up in the middle of the first report about the step of the `Reindex` `#theReindex`
- **And** the reindex `#theReindex` is running a step over `2` pages, and has reported page `2`
- **When** the step of the reindex `#theReindex` is let run to its end
- **Then** the stored state of the reindex `#theReindex` has `2` pages indexed, finished: `true`
- **And** the application's progress observer is told the step of the `Reindex` `#theReindex` ended as `Completed`
- **And** the slow progress observer of the `Reindex` `#theReindex` is still held up in the middle of its first report

<sup>Specification: <a href='https://github.com/JasperFx/wolverine/blob/main/src/Testing/ActorTests/Specs/what_a_progress_observer_is_told.cs' title='Specification source'>what_a_progress_observer_is_told.cs</a></sup>
<!-- endSpec -->

A step can also say how long it may go without reporting before someone watching should suspect it's stuck:

<!-- snippet: sample_actor_step_expects_progress -->
<a id='snippet-sample_actor_step_expects_progress'></a>
```cs
[Actor("watched-backfill")]
public class WatchedBackfillActor : Actor
{
    public string Id { get; set; } = null!;

    public static WatchedBackfillActor Start(StartWatchedBackfill command) => new() { Id = command.Id };

    public async Task Handle(RunWatchedBackfill command, ActorStep step)
    {
        // A page should never take longer than this
        step.ExpectProgressWithin(2.Minutes());

        for (var page = 0; page < command.Pages; page++)
        {
            if (step.IsCancellationRequested) return;

            await Task.Delay(50, step.Cancellation);
            step.Report(page + 1, command.Pages);
        }

        MarkCompleted();
    }
}
```
<sup><a href='https://github.com/JasperFx/wolverine/blob/main/src/Samples/DocumentationSamples/ActorSamples.cs#L178-L204' title='Snippet source file'>snippet source</a> | <a href='#snippet-sample_actor_step_expects_progress' title='Start of snippet'>anchor</a></sup>
<!-- endSnippet -->

That's carried on every `ActorProgress` as `ExpectedProgressWithin`, which is null when nothing was declared. You can
give every step of an actor type a default with `ForActor<T>(x => x.ExpectProgressWithin = ...)`, or every actor type
with `actors.ExpectProgressWithin`, and the actor type's default is in its `ActorDescriptor`. Wolverine states the
expectation, and tools like CritterWatch decide what to do when a step misses it.

Make each run of a job its own actor (say, `actor://import/{runId}`), so a dry run and the real run never collide. For
heavy work, give the actor type slots of its own with only one actor running in each, as `ImportActor` gets in the
configuration at the top of this page. Pinning one actor to one node isn't supported, so an import should read its
file from shared storage, not from one node's local disk, or you can [pin the import type's own slots](#pinning-and-pausing-a-slot)
to the node that has the disk.

### Polling a step over HTTP <Badge type="tip" text="7.1" />

An HTTP endpoint that starts an actor can return `AcceptedOperation<TActor>`. It answers `202 Accepted` with a
`Location` at a status endpoint that Wolverine generates. By default, that endpoint reports the actor's latest
`ActorProgress`:

* `Running` until the step completes;
* `Completed` once it has;
* `Failed` if the step fails or is cancelled.

An actor that implements `IOperationStatus<TResult>` reports its own status instead. See
[Long-Running Operations and Status Endpoints](/guide/http/operation-status#actors).

<!-- Jeremy to review -->
To push the progress to the client that started the work instead of having it poll, see
[The Progress of a Long-Running Step](/guide/durability/actor-recipes#the-progress-of-a-long-running-step) in the actor
recipes <Badge type="tip" text="7.5" />.

<!-- snippet: sample_actor_operation_status_endpoint -->
<a id='snippet-sample_actor_operation_status_endpoint'></a>
```cs
public static class ActorOperationEndpoints
{
    // The cascaded starting message starts the actor in its own slot
    [WolverinePost("/imports")]
    public static (AcceptedOperation<ImportJobActor>, StartImportJob) StartImport(StartImportJob command) =>
        (new AcceptedOperation<ImportJobActor>(command.Id), command);

    [WolverinePost("/shipments")]
    public static (AcceptedOperation<ShipmentActor>, StartShipment) StartShipment(StartShipment command) =>
        (new AcceptedOperation<ShipmentActor>(command.Id), command);
}
```
<sup><a href='https://github.com/JasperFx/wolverine/blob/main/src/Testing/ActorTests/Marten/actor_operation_status_6284.cs#L179-L192' title='Snippet source file'>snippet source</a> | <a href='#snippet-sample_actor_operation_status_endpoint' title='Start of snippet'>anchor</a></sup>
<!-- endSnippet -->

### What bounds a step <Badge type="tip" text="7.0.1" /> {#what-bounds-a-step}

A long-running step isn't bound by the message execution timeout. `DefaultExecutionTimeout` (60 seconds by default)
doesn't apply to a handler that takes an `ActorStep`, so a step runs for as long as its work takes. These are the only
things that stop it early, through `step.Cancellation`:

| What | How the step ends | What happens to its message <Badge type="tip" text="7.1" /> |
|------|-------------------|-----------------------------|
| `IActorRegistry.CancelStepAsync(actor)` | `Cancelled` | Completes normally if the handler returns quietly. The step is over |
| The application stopping | `Interrupted` | Nothing commits. It runs again on the slot's next owner, without counting an attempt |
| This node giving the actor's slot up, with the step still running once the drain (`opts.Durability.DrainTimeout`) gave up waiting for it | `Interrupted` | Nothing commits. It runs again on the slot's next owner, without counting an attempt |
| An explicit `[MessageTimeout]` on the step's handler (or `ExecutionTimeoutInSeconds` on its chain) | `Failed`, with a `TimeoutException` | Nothing commits. It fails with a `TimeoutException` and goes through its error handling, which counts the attempt |

The last column holds however the handler ended, whether it returned quietly on `step.IsCancellationRequested` or let
the cancellation throw.

`StopAsync()` and `PassivateAsync()` don't stop a running step. They're messages in the actor's mailbox, so they wait
until the step is over.

To put a limit on a step, put `[MessageTimeout]` on its handler. Nothing takes a timed-out step over, so it's reported
as `Failed`, and the message goes through its error handling like any other failure. Since 7.1 that's true even when the
handler returns quietly once the timeout cancels it: Wolverine fails the message with a `TimeoutException` just before
the actor's transaction would commit, so nothing the timed-out run did is saved
([#6470](https://github.com/JasperFx/wolverine/issues/6470)):

```cs
// This step gets 30 minutes, whatever DefaultExecutionTimeout says
[MessageTimeout(30 * 60)]
public async Task Handle(RunBackfill command, ActorStep step)
{
    // ...
}
```

`ExpectProgressWithin()`, above, doesn't stop a step either. It tells whoever is watching when a quiet step looks
stuck. Before 7.0.1 the execution timeout applied to steps too, so a step that ran past it was cancelled and reported
as `Interrupted` ([#6452](https://github.com/JasperFx/wolverine/issues/6452)).

### Interrupted steps resume on the next owner <Badge type="tip" text="7.1" /> {#interrupted-steps-resume-on-the-next-owner}

Wolverine never completes the message of an interrupted step, however its handler ended. That's a step stopped by the
application shutting down, or by this node giving the actor's slot up once the drain gave up on it. The handler can
return quietly on `step.IsCancellationRequested`, as the sample above does, or let the cancellation throw. Either way
the step's message gets the same treatment:

- Nothing the message did is committed. The actor's state, its reminder changes, its events and the messages waiting
  in its outbox are dropped, just as they would be if the node crashed in the middle of the step.
- The message stays in the inbox, and the slot's next owner runs it again. That's another node after a handover, or the
  next node to start after a shutdown.
- The run doesn't count as an attempt, and the message doesn't go through its error handling.
- The step starts again from its own checkpoints, so keep them somewhere the next owner can read them: a table, a
  cursor, a file on shared storage. The actor's own state doesn't count, because it rolls back with the message.

Everything else ends a step as it did before:

| What | The step's message |
|------|--------------------|
| `IActorRegistry.CancelStepAsync(actor)`, with the handler returning quietly | Completes normally. The step is over |
| Running past an explicit `[MessageTimeout]`, however the handler ended | Nothing commits. It fails with a `TimeoutException` and goes through the error handling, which counts the attempt |
| Any other exception | Goes through the error handling, which counts the attempt |

Before 7.1 a handler that returned quietly on an interruption completed its message, so the step never ran again
([#6454](https://github.com/JasperFx/wolverine/issues/6454)). A handler that threw on the interruption went through the
error handling like any other failure instead, which counted an attempt and could dead-letter the message.

The same rules as specifications:

<!-- spec: Long-running work: interrupted steps resume on the next owner -->
**Rule: A step still running when its node gives the actor's slot up is reported as Interrupted, and nothing its message did is committed**

*a step cut short by its slot being given up is interrupted and commits nothing*

- **Given** `StartReindex(ReindexId: #theReindex)` has already been received
- **And** the reindex `#theReindex` is running a step over `5` pages, and has reported page `2`
- **When** this node gives up the slot of the `Reindex` `#theReindex`
- **Then** the application's progress observer is told the step of the `Reindex` `#theReindex` ended as `Interrupted`
- **And** the stored state of the reindex `#theReindex` has `0` pages indexed, finished: `false`

**Rule: The slot's next owner runs an interrupted step again from the step's own checkpoints, and the interrupted run doesn't count as an attempt**

*an interrupted step runs again on the slots next owner*

- **Given** `StartReindex(ReindexId: #theReindex)` has already been received
- **And** the reindex `#theReindex` is running a step over `5` pages, and has reported page `2`
- **And** this node has given up the slot of the `Reindex` `#theReindex`
- **When** the slot of the `Reindex` `#theReindex` gets its next owner
- **Then** the step of the reindex `#theReindex` has run `2` times, the last time from its own checkpoint at page `2`
- **And** every run of the step of the reindex `#theReindex` was attempt `1` of its message
- **And** the application's progress observer is told the step of the `Reindex` `#theReindex` ended as `Completed`
- **And** the stored state of the reindex `#theReindex` has `5` pages indexed, finished: `true`
- **And** the stored state of the reindex `#theReindex` was saved by `1` of the runs of its step

<sup>Specification: <a href='https://github.com/JasperFx/wolverine/blob/main/src/Testing/ActorTests/Specs/interrupted_steps.cs' title='Specification source'>interrupted_steps.cs</a></sup>
<!-- endSpec -->

## Actors in EF Core <Badge type="tip" text="7.0" />

An actor can be an entity in one of your own `DbContext` types, just like an EF Core saga. Its state is then saved in
the `DbContext`'s own transaction, together with everything else the handler changed through that `DbContext`, the
messages it sent through the EF Core outbox, and its reminder changes. That's the shape stepped work wants: a chunk's
rows, the actor's cursor and the message for the next step all commit together, or none of them do. A crash anywhere
in a step leaves the actor where the last step left it, and the retry runs the same chunk again from scratch, so
there's no second checkpoint of your own to keep.

Register the `DbContext` with Wolverine and turn on the EF Core transactional middleware as usual:

<!-- snippet: sample_efcore_actor_storage -->
<a id='snippet-sample_efcore_actor_storage'></a>
```cs
// The actors are mapped in this DbContext, and saved in its transaction together with whatever else
// the handler changed through it, the messages it sends and its reminders
opts.Services.AddDbContextWithWolverineIntegration<ActorWorkDbContext>(x => Backend.UseDatabase(x), Schema);

opts.UseEntityFrameworkCoreTransactions();
```
<sup><a href='https://github.com/JasperFx/wolverine/blob/main/src/Testing/ActorTests/EfCore/efcore_actors_6355.cs#L49-L57' title='Snippet source file'>snippet source</a> | <a href='#snippet-sample_efcore_actor_storage' title='Start of snippet'>anchor</a></sup>
<!-- endSnippet -->

The actor's entity type has to map a concurrency token, because that's what keeps a stale copy of the actor from ever
overwriting a newer one. The simplest is the `Version` property every actor inherits from `Saga`, which Wolverine
increments whenever the actor changes. A rowversion property mapped with `.IsRowVersion()` works too. Wolverine refuses
an actor type without one at startup, and the message says how to map it:

<!-- snippet: sample_efcore_actor_dbcontext -->
<a id='snippet-sample_efcore_actor_dbcontext'></a>
```cs
public class ActorWorkDbContext : DbContext
{
    public ActorWorkDbContext(DbContextOptions<ActorWorkDbContext> options) : base(options)
    {
    }

    public DbSet<EfImportActor> Imports => Set<EfImportActor>();
    public DbSet<ImportedRow> ImportedRows => Set<ImportedRow>();
    public DbSet<EfTallyActor> Tallies => Set<EfTallyActor>();
    public DbSet<EfBeaconActor> Beacons => Set<EfBeaconActor>();

    protected override void OnModelCreating(ModelBuilder modelBuilder)
    {
        modelBuilder.HasDefaultSchema("efcore_actors");

        modelBuilder.Entity<EfImportActor>(map =>
        {
            map.ToTable("imports");
            map.HasKey(x => x.Id);

            // Required for an actor: EF Core checks the version this copy was read at on every update, so a stale copy
            // of the actor can never overwrite a newer one. Wolverine increments Version whenever the actor changes
            map.Property(x => x.Version).IsConcurrencyToken();
        });

        modelBuilder.Entity<ImportedRow>(map =>
        {
            map.ToTable("imported_rows");
            map.HasKey(x => new { x.ImportId, x.Chunk, x.Line });
        });

        modelBuilder.Entity<EfTallyActor>(map =>
        {
            map.ToTable("tallies");
            map.HasKey(x => x.Id);
            map.Property(x => x.Version).IsConcurrencyToken();
        });

        modelBuilder.Entity<EfBeaconActor>(map =>
        {
            map.ToTable("beacons");
            map.HasKey(x => x.Id);
            map.Property(x => x.Version).IsConcurrencyToken();
        });
    }
}
```
<sup><a href='https://github.com/JasperFx/wolverine/blob/main/src/Testing/ActorTests/EfCore/efcore_actors_6355.cs#L220-L269' title='Snippet source file'>snippet source</a> | <a href='#snippet-sample_efcore_actor_dbcontext' title='Start of snippet'>anchor</a></sup>
<!-- endSnippet -->

The token has to be a property of the actor class itself. A shadow property, such as the `xmin` column that Npgsql's
`UseXminAsConcurrencyToken()` maps, only lives in the change tracker, and the copy the actor's slot keeps in memory
between messages can't carry it from one message's `DbContext` to the next.

Here's the stepped import from above, with every chunk's rows written through the `DbContext`:

<!-- snippet: sample_efcore_stepped_import_actor -->
<a id='snippet-sample_efcore_stepped_import_actor'></a>
```cs
// Ignored by conventional discovery so the other hosts in this assembly, which do not use actors, start
[WolverineIgnore]
[Actor("ef-import")]
public partial class EfImportActor : Actor
{
    public Guid Id { get; set; }
    public int Chunks { get; set; }
    public int RowsPerChunk { get; set; }

    // The next chunk to import, saved in the same transaction as the rows of the chunk before it
    public int Cursor { get; set; }
    public bool Done { get; set; }

    public static (EfImportActor, ImportEfChunk) Start(StartEfImport command) =>
        (new EfImportActor { Id = command.Id, Chunks = command.Chunks, RowsPerChunk = command.RowsPerChunk },
            new ImportEfChunk(command.Id));

    // One chunk per message. The chunk's rows, the cursor, and the next step all commit in the DbContext's transaction,
    // or none of them does: a crash anywhere in a step leaves the import where the last step left it, and the retry
    // imports the same chunk again from scratch
    public ImportEfChunk? Handle(ImportEfChunk step, ActorWorkDbContext db)
    {
        for (var line = 0; line < RowsPerChunk; line++)
        {
            db.ImportedRows.Add(new ImportedRow { ImportId = Id, Chunk = Cursor, Line = line });
        }

        Cursor++;
        if (Cursor < Chunks) return new ImportEfChunk(Id);

        Done = true;
        return null;
    }
}
```
<sup><a href='https://github.com/JasperFx/wolverine/blob/main/src/Testing/ActorTests/EfCore/efcore_actors_6355.cs#L271-L308' title='Snippet source file'>snippet source</a> | <a href='#snippet-sample_efcore_stepped_import_actor' title='Start of snippet'>anchor</a></sup>
<!-- endSnippet -->

How it works:

* The copy of the actor kept in memory is attached to each message's `DbContext`, so EF Core's update checks the version
  that copy was read at. If something outside the actor's mailbox changed the actor in the meantime, the update fails,
  the stale copy is thrown away, and the message is retried once against a fresh load, as for any other actor storage
* When a slot starts, its registered actors are loaded with a `DbContext` of their own, the tenant's own one for a
  `DbContext` Wolverine builds per tenant
* Reminder changes are written on the `DbContext`'s connection and transaction when the `DbContext` is in the main message
  store's database, which is where the reminder table is. For a tenant's database, or a `DbContext` enrolled in an
  ancillary store, they are written right after the commit instead. That's also what happens with
  `TransactionMiddlewareMode.Lightweight`, which has no transaction of its own to write them into
* An event-sourced actor can't be stored through EF Core, because EF Core has no event store. An application with an
  event-sourced actor and no event store is refused at startup, mapped in a `DbContext` or not

## Keeping Completed Actors

A completed actor's registry row is deleted, except for a declared actor, which keeps a `Completed` row so it never runs
again. `KeepCompletedFor` keeps the rows of completed actors of a type for a while, say as a history of runs, and each
slot purges its own expired rows. An actor type that keeps its completed saga state with `[RetainWhenCompleted]` or
`opts.Policies.RetainCompletedSagas()` (see [Keeping Completed Sagas](/guide/durability/sagas#keeping-completed-sagas))
keeps its registry rows for as long, unless `KeepCompletedFor` says otherwise. A declared actor's `Completed` row is never
purged, whatever `KeepCompletedFor` says.

The same rules as specifications:

<!-- spec: Keeping completed actors -->
**Rule: A completed actor's registry row is deleted**

*a completed actor leaves the registry*

- **Given** `ShipParcel(ParcelId: #theParcel, Destination: "Austin")` has already been received
- **When** `DeliverParcel(ParcelId: #theParcel)` is received
- **Then** the `Parcel` `#theParcel` is not in the registry

**Rule: KeepCompletedFor keeps the registry rows of completed actors of a type, as Completed, while their state is deleted**

*a completed actor of a kept type stays in the registry as completed*

- **Given** `RegisterTruck(Plate: "KEPT-100")` has already been received
- **When** `RetireTruck(Plate: "KEPT-100")` is received
- **Then** the truck `KEPT-100` is registered as `Completed`
- **And** no state is stored for the truck `KEPT-100`

**Rule: A completed actor's row is kept for as long as KeepCompletedFor says**

*a completed row is kept until its time is up*

- **Given** `RegisterTruck(Plate: "KEPT-200")` has already been received
- **And** `RetireTruck(Plate: "KEPT-200")` has already been received
- **When** `29` days pass, and each slot purges its expired rows
- **Then** the truck `KEPT-200` is registered as `Completed`

**Rule: Each slot purges its own expired rows of completed actors**

*a completed row is purged when its time is up*

- **Given** `RegisterTruck(Plate: "KEPT-300")` has already been received
- **And** `RetireTruck(Plate: "KEPT-300")` has already been received
- **When** `31` days pass, and each slot purges its expired rows
- **Then** the truck `KEPT-300` is not in the registry

**Rule: A control answers AlreadyCompleted for an actor that has already completed**

*stopping a completed actor answers already completed*

- **Given** `RegisterTruck(Plate: "KEPT-400")` has already been received
- **And** `RetireTruck(Plate: "KEPT-400")` has already been received
- **When** an operator stops the truck `KEPT-400`
- **Then** the registry answers `AlreadyCompleted`

<sup>Specification: <a href='https://github.com/JasperFx/wolverine/blob/main/src/Testing/ActorTests/Specs/keeping_completed_actors.cs' title='Specification source'>keeping_completed_actors.cs</a></sup>
<!-- endSpec -->

## Actor Settings <Badge type="tip" text="7.0" />

Everything else on `UseActors()` has a default you rarely need to change:

| Setting                      | Default    | What it does                                                                                     |
|------------------------------|------------|--------------------------------------------------------------------------------------------------|
| `MaxConcurrentActorsPerSlot` | 50         | How many different actors one slot runs at the same time. `ForActor<T>()` can override it for an actor type with slots of its own |
| `MaxConcurrentActorMessagesPerNode` <Badge type="tip" text="7.5" /> | sized from the connection pool | How many actor messages one node runs at the same time across all its slots. See [concurrency and the connection pool](#concurrency-and-the-connection-pool) |
| `PassivationPollingTime`     | 30 seconds | How often a slot looks for actors that have sat idle longer than their type's `IdleTimeout`      |
| `OnPassivatingTimeout` <Badge type="tip" text="7.5" /> | 5 seconds | How long an actor's `OnPassivating` method gets before Wolverine stops waiting for it. See [`OnActivated` and `OnPassivating`](#onactivated-and-onpassivating) |
| `LoadBatchSize`              | 100        | How many registered actors a slot loads into memory at a time when it starts                    |
| `MaxLoadedActorsPerSlot` <Badge type="tip" text="7.5" /> | none | How many actors one slot keeps in memory. See [the limit](#a-limit-on-the-actors-a-slot-keeps-in-memory) and [when to set it](#when-to-set-a-limit) |
| `EagerLoad` <Badge type="tip" text="7.5" /> | `true` | Whether a slot loads its registered actors into memory as it starts |
| `RefuseLayoutMismatch` <Badge type="tip" text="7.5" /> | `false` | Whether a node that disagrees with the recorded topology layout, while another node is alive, refuses to start. See [the layout check](#nodes-agree-on-a-topologys-layout) |
| `ReloadOnEveryMessage` <Badge type="tip" text="7.5" /> | `false` | A testing switch: keep no actor in memory between messages, so every message loads its actor from storage. Logs a warning outside `Development`. See [testing actors](#testing-actors) |
| `ReminderPollingTime`        | 1 second   | How often a slot looks for reminders that have come due, which is also a reminder's resolution  |
| `ReminderReloadTime` <Badge type="tip" text="7.5" /> | 1 minute | How often the node that owns a slot reads the slot's reminders from the message store again, to find the ones another writer changed. Each read asks only for the reminders due within two of these intervals. `TimeSpan.Zero` turns it off. See [reading a slot's reminders again](#reading-a-slots-reminders-again) |
| `ReminderRetryDelay`         | 30 seconds | How long after a failed reminder message the reminder is delivered again                         |
| `MaxRemindersPerPoll` <Badge type="tip" text="7.5" /> | none | How many due reminders one slot delivers at each poll, the earliest first. See [reminder policies](#reminder-policies) |
| `ExpectProgressWithin`       | none       | The default for how long a [long-running step](#long-running-work) may go without reporting progress |
| `DefaultAskTimeout` <Badge type="tip" text="7.5" /> | 5 seconds | How long `AskActorAsync()` waits for an answer when the caller names no timeout. 10 seconds more for an actor on another node over the database control queue |
| `MaxAskChainLength` <Badge type="tip" text="7.5" /> | 8 | The most actors one chain of asks may span, the actor asked included |
| `DeepMailboxWarning` <Badge type="tip" text="7.5" /> | none | Log a warning, and count it, when an actor's mailbox reaches this many waiting messages. See [when to set a limit](#when-to-set-a-limit) |
| `ControlLane` <Badge type="tip" text="7.5" /> | `false` | Whether Wolverine's own controls wait only for the message that is running |

And per actor type, through `ForActor<T>(x => ...)`: `IdleTimeout`, `KeepCompletedFor`, `ExpectProgressWithin`,
`MaxConcurrentActorsPerSlot`, `MaxLoadedActorsPerSlot` <Badge type="tip" text="7.5" />, `GlobalPartitioned(...)` for
slots of its own, [`OnlyOnNodesWith()`](#keeping-slots-to-some-nodes) <Badge type="tip" text="7.5" />,
[`PlaceBy()` / `PlaceWith<T>()`](#placing-related-actors-together) <Badge type="tip" text="7.5" />,
[`MailboxLimit()`](#mailbox-limits) <Badge type="tip" text="7.5" /> and [`ParkAfter()`](#parking-a-broken-actor) <Badge type="tip" text="7.5" />.

### How Often a Slot Reads Its Database Queue <Badge type="tip" text="7.5" /> {#how-often-a-slot-reads-its-database-queue}

<!-- Jeremy to review -->
A message to an actor on the node that sent it skips the queue, and takes about half a millisecond. A message to an actor
on *another* node goes through the slot's queue, and a database queue is polled: the message sits in the table until the
slot's owner reads it again.

Since 7.5, the queue of an actor slot is read **every 250 milliseconds** by default on PostgreSQL, SQL Server, MySQL and
Oracle, so a message from another node waits an eighth of a second on average and a quarter at worst. Before 7.5 a slot
was read every 5 seconds, like any other database queue. In Wolverine's performance rig, at 250 messages a second between
two nodes, that came to this on PostgreSQL:

| Slots | Median | Slowest 1% |
|---|---|---|
| PostgreSQL queues, read every 5 seconds | 2,510 ms | 4,953 ms |
| PostgreSQL queues with `EnableQueueNotifications()` | 2.4 ms | 4.9 ms |

Only the queues of actor slots changed. Your other database queues still wait for
`opts.Durability.ScheduledJobPollingTime`, and so do three things about the slots themselves: the look for scheduled
messages, the next try for a slot whose lock another node holds, and SQLite queues, whose actors run on a single node
anyway.

**What it costs.** An idle slot asks its queue for messages about four times a second. A database per tenant multiplies that, since each slot has a queue in every tenant's database.

**To change it**, set the interval on the slots' queues. Yours wins, wherever you set it. It's then also used for the
slot's scheduled messages, unless you give those their own with `ScheduledMessagePollingInterval()`, and for the next try
for a lock that another node holds.

```cs
opts.UseActors(actors =>
{
    actors.GlobalPartitioned(t => t.UseShardedPostgresqlQueues("actors", 8, slots =>
        slots.ConfigureListening(x => x.PollingInterval(2.Seconds()))));
});
```

A longer interval makes sense when your nodes rarely send messages to each other's actors, or when you have a lot of
slots or tenant databases and the reads show up in your database's load.

::: warning
Raising `opts.Durability.ScheduledJobPollingTime` does **not** slow the actor slots down. If you raised it to spare your
database, the slots are now read every 250 milliseconds anyway, and you have to set the interval on their queues as
shown above. A `ScheduledJobPollingTime` *under* 250 milliseconds does count: the slots are then read that often.
:::

**To make it faster on PostgreSQL**, turn on
[queue notifications](/guide/durability/postgresql#queue-notifications-with-listen-notify) rather than polling even more
often. A message then wakes the slot's owner as it's written, so the queue is only read every
`ScheduledJobPollingTime` in between, 5 seconds by default, in case a notification gets lost. An interval you set on the
slots' queues still wins. If a node loses the connection it listens on, it reads its slots every 250 milliseconds until
that connection is back.

Turn notifications on for every node, because it's the *sender* that notifies. A message from a node without them, or
through a connection pooler that doesn't deliver notifications, can wait for up to 5 seconds. Notifications also cost one
more open connection for each database on each node, so read about the
[downsides](/guide/durability/postgresql#the-downsides) first. On the other databases, a message broker for the slots
does the same job.

<!-- spec: Actors on a cluster of two nodes/messages from another node arrive within moments -->
**Rule: The owner of a slot on a database queue reads the queue every 250 milliseconds, so a message from another node does not wait long**

*messages from another node arrive within moments*

- **Given** node `one` owns the slot of the beacon `#theBeacon`
- **And** `LightBeacon(BeaconId: #theBeacon)` has been sent from node `one`
- **When** node `two` sends the beacon `#theBeacon` `4` signals, each one once the one before it has been handled
- **Then** all of the signals were handled within `5 seconds`
- **And** the messages of the beacon `#theBeacon` were handled on nodes `one, one, one, one, one`, in that order

<sup>Specification: <a href='https://github.com/JasperFx/wolverine/blob/main/src/Testing/ActorTests/Specs/TwoNodes/actors_on_two_nodes.cs' title='Specification source'>actors_on_two_nodes.cs</a></sup>
<!-- endSpec -->

<!-- spec: Actors on a cluster of two nodes with queue notifications/a message from another node wakes the slots owner -->
**Rule: With PostgreSQL's queue notifications on, a message wakes the slot's owner, and the queue is only read every 5 seconds in between**

*a message from another node wakes the slots owner*

- **Given** node `one` owns the slot of the beacon `#theBeacon`
- **And** `LightBeacon(BeaconId: #theBeacon)` has been sent from node `one`
- **Then** node `one` reads the queue of the beacon `#theBeacon` every `5 seconds`
- **When** node `two` sends the beacon `#theBeacon` `4` signals, each one once the one before it has been handled
- **Then** all of the signals were handled within `5 seconds`
- **And** the messages of the beacon `#theBeacon` were handled on nodes `one, one, one, one, one`, in that order

<sup>Specification: <a href='https://github.com/JasperFx/wolverine/blob/main/src/Testing/ActorTests/Specs/TwoNodes/queue_notifications_on_two_nodes.cs' title='Specification source'>queue_notifications_on_two_nodes.cs</a></sup>
<!-- endSpec -->

### Concurrency and the Connection Pool <Badge type="tip" text="7.5" /> {#concurrency-and-the-connection-pool}

Every actor message a slot runs holds a database connection for its transaction, and a slot runs up to
`MaxConcurrentActorsPerSlot` of them at once. A node that owns every slot of a topology can therefore ask the message
store for `slots x MaxConcurrentActorsPerSlot` connections at the same moment, and Wolverine's own durability work
takes connections from the same pool. When that's more than the pool holds, handlers wait for a connection, and the
ones that wait past the pool's timeout fail with the driver's own exception, which no actor rule handles, so after
their retries they're dead-lettered. A burst of brand new actors is the worst case, since every message is an insert;
a slot's backlog after a failover looks the same. Wolverine's performance rig lost 1,431 of 10,000 new actors that way,
with 4 slots and the default of 50 against Npgsql's default pool of 100.

So since 7.5 a node keeps a **budget of actor messages running at once**, across every slot of every actor topology
it owns, `MaxConcurrentActorMessagesPerNode`. A mailbox takes a place in it before it runs a message or a reminder and
gives it back when the message is done. A message over the budget waits in its actor's mailbox for a place; it's never
refused or dead-lettered for it. A handler waiting on an [ask](#asking-an-actor-through-its-mailbox) gives its place
back for the wait, as it does its slot's, so an actor it asks on the same node can run.

Left unset, the budget is sized from the main message store's connection pool: the connection string's `Max Pool Size`
(`Maximum Pool Size` on MySQL), or 100 where it doesn't set one, which is the default of Npgsql, SqlClient,
MySqlConnector and ODP.NET alike, less a fifth of it, and at least four connections, for Wolverine's own work: its
listeners, the inbox and outbox, the durability agent. A pool of 100 gives a budget of 80, and a pool of 10 a budget of
6. Where the pool can't be read, there's no budget. You can set it yourself, or turn it off with 0:

```cs
opts.UseActors(actors =>
{
    // Your own number
    actors.MaxConcurrentActorMessagesPerNode = 40;

    // Or no budget at all, as before 7.5
    actors.MaxConcurrentActorMessagesPerNode = 0;
});
```

A node whose actors can still run more messages at once than its pool holds, because the budget is turned off or set
past the pool, logs a warning at startup that names every topology's slots and limit, the budget, and the pool. The
ways out are to leave the budget unset, raise the pool, or run fewer actors at once per slot:

```cs
// Raise the pool, with room to spare for Wolverine itself
opts.PersistMessagesWithPostgresql("Host=...;Database=...;Max Pool Size=250");

// Or run fewer actors at once per slot. On one node the rig saw no more throughput past 10
opts.UseActors(actors => actors.MaxConcurrentActorsPerSlot = 10);
```

The budget is per node, so a cluster of five nodes can still ask the database for five budgets' worth of connections;
see [connection budgets](/guide/durability/connection-budgets#actors-and-the-connection-pool) for the server's side of
that ([#7061](https://github.com/JasperFx/wolverine/issues/7061)).

<!-- spec: A connection pool smaller than the actors' concurrency -->
**Rule: A node runs no more actor messages at once than its connection pool can serve, so a burst of new actors waits for a place instead of failing**

*a burst of new actors larger than the pool is started in full*

- **When** a node starts with `2` actor slots on PostgreSQL queues, MaxConcurrentActorsPerSlot `50`, a connection pool of `10`, and MaxConcurrentActorMessagesPerNode `left unset`
- **And** `200` gauges are installed at the same moment
- **Then** all `200` gauges started, and none of their starts was dead-lettered

*the budget is sized from the pool and nothing is warned about*

- **When** a node starts with `2` actor slots on PostgreSQL queues, MaxConcurrentActorsPerSlot `50`, a connection pool of `10`, and MaxConcurrentActorMessagesPerNode `left unset`
- **Then** the node's budget of actor messages at once is `6`
- **And** no warning naming `MaxConcurrentActorsPerSlot` is logged

**Rule: A connection string without Max Pool Size has the driver's default pool of 100**

*the default pool of 100 gives a budget of 80*

- **When** a node starts with `4` actor slots on PostgreSQL queues, MaxConcurrentActorsPerSlot `50`, and no Max Pool Size in its connection string
- **Then** the node's budget of actor messages at once is `80`
- **And** no warning naming `MaxConcurrentActorsPerSlot` is logged

**Rule: MaxConcurrentActorMessagesPerNode sets the budget, and 0 turns it off**

*an explicit budget is used as it is*

- **When** a node starts with `2` actor slots on PostgreSQL queues, MaxConcurrentActorsPerSlot `50`, a connection pool of `10`, and MaxConcurrentActorMessagesPerNode `5`
- **Then** the node's budget of actor messages at once is `5`
- **And** no warning naming `MaxConcurrentActorsPerSlot` is logged

**Rule: A node warns at startup when its actors can run more messages at once than its connection pool holds**

*a budget turned off past the pool is warned about*

- **When** a node starts with `2` actor slots on PostgreSQL queues, MaxConcurrentActorsPerSlot `50`, a connection pool of `10`, and MaxConcurrentActorMessagesPerNode `0`
- **Then** the node's budget of actor messages at once is `none`
- **And** a warning naming `'pool-budget' with 2 slots x MaxConcurrentActorsPerSlot 50 = 100`, `MaxConcurrentActorMessagesPerNode turned off` and `pool of 10` is logged
- **And** a warning naming `Max Pool Size`, `MaxConcurrentActorMessagesPerNode` and `dead-lettered` is logged

*a budget set past the pool is warned about*

- **When** a node starts with `2` actor slots on PostgreSQL queues, MaxConcurrentActorsPerSlot `50`, a connection pool of `10`, and MaxConcurrentActorMessagesPerNode `40`
- **Then** a warning naming `can run 40 actor messages at once`, `MaxConcurrentActorMessagesPerNode 40` and `pool of 10` is logged

*concurrency within the pool is not warned about*

- **When** a node starts with `2` actor slots on PostgreSQL queues, MaxConcurrentActorsPerSlot `4`, a connection pool of `10`, and MaxConcurrentActorMessagesPerNode `0`
- **Then** no warning naming `MaxConcurrentActorsPerSlot` is logged

<sup>Specification: <a href='https://github.com/JasperFx/wolverine/blob/main/src/Testing/ActorTests/Specs/a_connection_pool_smaller_than_the_actors_concurrency.cs' title='Specification source'>a_connection_pool_smaller_than_the_actors_concurrency.cs</a></sup>
<!-- endSpec -->

### What to Expect From One Node {#what-to-expect-from-one-node}

These numbers come from Wolverine's own performance rig (`src/Testing/KafkaPerfRig`), on one laptop (an Apple M5 Max,
PostgreSQL 17 in Docker) with handlers that do nothing but count. So they're what Wolverine itself costs you, before
your own code does anything. Your hardware and your network to the database will change them, but the proportions should
hold up:

* **One actor handles its messages one at a time, so it has a ceiling of its own.** <Badge type="tip" text="7.5" />
  Measured on a laptop with PostgreSQL in Docker, one busy actor handled about 1,050 messages a second with Wolverine's
  lightweight saga storage, and about 1,100 when it sent its messages to itself. Before 7.5 that was about 670 and 780:
  saving the actor's state and marking the message as handled now go to the database together, which takes about
  0.4 ms after the handler instead of 0.8 ms. With Marten it was about 1,000 and 1,400 a second. Nearly all of that
  time is still the database. If one actor needs more than that, split it into several actors.
* **A node running many actors got through about 3,150 messages a second**, whether there were 1,000 or 10,000 actors, and
  whether `MaxConcurrentActorsPerSlot` was 10, 50 or 200. Only a limit of 1 was slower, at less than half. The default
  of 50 is a good place to stay. <Badge type="tip" text="7.5" /> In the 7.5 measurement, 100 actors got through about
  3,600 messages a second, and the same handlers as plain sagas about 3,250.
* **Registered actors are cheap.** 100,000 of them took about 1.3 KB of memory each, and a new node had them all loaded
  about 5 seconds after it started. A message doesn't wait for that: the first one was answered within 0.2 seconds.
* **Reminders cost a message each.** 100,000 actors with a reminder that wasn't due cost next to nothing. A thousand
  reminders coming due every second took a bit under half of one CPU core, and five thousand a second took two cores.
  Reminders usually arrived within a second or so of their time, because a slot looks for them once a second.
* **A slow actor doesn't hold up the others in its slot.** Next to one that took 50 ms for each message, the median for the
  other actors went from 0.6 to 0.7 ms, and their slowest 1% went from 1 to 5 ms.

#### Messages Between Nodes on Database Queues

A message to an actor that lives on the node that sent it skips the queue, and took about half a millisecond. A message
to an actor on *another* node goes through the slot's queue, and there the kind of queue matters a lot.

The database backed queues are polled. When this was measured, a quiet slot read its queue every 5 seconds, so a message to
an actor on another node took **2.5 seconds** at the median and up to 5 seconds at worst. Since 7.5 <Badge type="tip" text="7.5" />
an actor slot on a PostgreSQL, SQL Server, MySQL or Oracle queue reads it every 250 milliseconds. What that costs, how to
change it and what queue notifications do is in
[how often a slot reads its database queue](#how-often-a-slot-reads-its-database-queue).

If you need less than that, use a message broker for the slots, which delivers messages as they arrive.

## Describing Actor Types <Badge type="tip" text="7.0" />

A monitoring tool such as CritterWatch lists actor instances with `IActorRegistry.QueryAsync()`, and reads how each actor
type is configured from the service capabilities. An actor type is a saga, so it is in `ServiceCapabilities.Sagas`
like any other, and its `SagaDescriptor.Actor` describes it as an actor. `Actor` is null for every saga that isn't an
actor. Wolverine builds the actor types when the host starts, so `Actor` is only filled in for a started host.

Given this configuration:

<!-- snippet: sample_describing_actor_types -->
<a id='snippet-sample_describing_actor_types'></a>
```cs
opts.UseActors(actors =>
{
    actors.GlobalPartitioned(t => Backend.UseSlots(opts, t, Schema, "actors", 3));
    actors.MaxConcurrentActorsPerSlot = 20;

    actors.ForActor<DescribedCounterActor>(x =>
    {
        x.IdleTimeout = 5.Minutes();
        x.KeepCompletedFor = 1.Days();
    });

    // Heavy imports run on two slots of their own, one import at a time in each
    actors.ForActor<DescribedImportActor>(x =>
    {
        x.GlobalPartitioned(t => Backend.UseSlots(opts, t, Schema, "imports", 2));
        x.MaxConcurrentActorsPerSlot = 1;
    });

    // A well-known actor, started once
    actors.Declare(new StartDescribedCounter(DeclaredId));
});
```
<sup><a href='https://github.com/JasperFx/wolverine/blob/main/src/Testing/ActorTests/Marten/describing_actor_types_6299.cs#L52-L74' title='Snippet source file'>snippet source</a> | <a href='#snippet-sample_describing_actor_types' title='Start of snippet'>anchor</a></sup>
<!-- endSnippet -->

`SagaDescriptor.Actor` is an `ActorDescriptor` with:

| Property            | What it tells you                                                                                                        |
|---------------------|--------------------------------------------------------------------------------------------------------------------------|
| `Alias`             | The `{name}` in `actor://{name}/{id}`, from `[Actor("...")]` or the type name in lower case                              |
| `TenantPlacement`   | Whether a tenant's actors of this type all share one slot                                                                |
| `IsEventSourced`    | Whether it's an `EventSourcedActor`                                                                                      |
| `Pausable`          | Whether `IActorRegistry.PauseAsync()` may pause its actors, false for `[Actor(..., Pausable = false)]` |
| `IdleTimeout`       | How long an idle actor stays in memory before it's passivated, or null to keep it                                       |
| `KeepCompletedFor`  | How long a completed actor's registry row is kept, or null when it's deleted right away                                 |
| `ExpectProgressWithin` | How long a long-running step of this type may go without reporting progress, or null when nothing is declared |
| `Topology`          | The topology's `Name`, its `SlotCount`, `HasOwnSlots` for a type with slots of its own, `MaxConcurrentActorsPerSlot`, and the Uri of each slot's endpoint in `SlotEndpoints` and of its agent in `SlotAgents` |
| `Reminders`         | Each `[ActorReminder]`: its `Name`, `MessageType`, and its `Interval` or `Cron`                                          |
| `StepMessages`      | The message types whose handler takes an `ActorStep`, so the actors that report progress and accept `CancelStepAsync()` |
| `Declared`          | Each well-known actor from `Declare()`: the `MessageType` that starts it and the `Identity` of the actor it starts       |

Message types are reported as type descriptors, like the rest of the saga descriptor, so the capabilities serialize to
JSON and travel to a console that isn't running in the same process.

### Actors in the Event Model <Badge type="tip" text="7.5" />

The events an event-sourced actor's handlers return go into its own stream, so
[`describe-event-model`](/guide/command-line#what-the-derived-model-says-about-a-slice) lists them as the slice's
emitted events and asks nothing about their delivery. Only what the actor sends, an `OutgoingMessages`, a
`DeliveryMessage<T>` or a `TimeoutMessage`, is published (GH-7025).

`scaffold` writes a Command slice declared `.Against<T>()` an event-sourced actor (or `.StartsStream<T>()` it) as the
actor's to decide. The actor gets a `Handle` method for the command, or a `static Start` when the command starts its
stream, returning the events it appends, and an HTTP command gets an endpoint that sends the command to the actor and
answers `202 Accepted` at once:

```cs
public static class CloseDoorEndpoint
{
    [WolverinePost("/api/close-door")]
    public static (Accepted, CloseDoor) Post(CloseDoor command)
        => (TypedResults.Accepted((string?)null), command);
}
```

The command is cascaded, not invoked: Wolverine sends it to the actor's mailbox after the endpoint finishes, through the
outbox, as an endpoint that starts an actor sends its starting message. The endpoint doesn't wait for the actor, which
is why it answers 202 Accepted. A command that is a message gets no handler of its own: Wolverine routes it
to the actor, and a message type an actor handles can't be handled by anything else. Nothing loads the actor's stream
with `[WriteModel]` past its mailbox. The refusals the slice declares are thrown in the actor's method, so an HTTP caller,
who has its 202 already, never sees them (GH-7024).

<!-- spec: Actors in the Event Model -->
**Rule: The event an event-sourced actor's handler returns is appended to the actor's own stream, so the Event Model lists it as an emitted event and never as a published message**

*the event an actor returns is emitted not published*

- **When** the Event Model of a service with the `Door` actor is described
- **Then** the `OpenDoor` slice emits `DoorOpened`
- **And** the `OpenDoor` slice publishes nothing, and asks nothing about delivery

**Rule: The scaffold writes a command declared against an event-sourced actor as the actor's to decide: a Handle method on the actor, and an HTTP endpoint that sends the command to it and answers 202 Accepted**

*an http command against an actor is sent to the actor*

- **When** the scaffold writes the `CloseDoor` slice, `an HTTP command declared against the Door actor`
- **Then** the `Door` actor decides it in `public DoorClosed Handle(CloseDoor command)`
- **And** the endpoint sends `CloseDoor` to the actor and answers 202 Accepted
- **And** nothing loads the actor's stream past its mailbox

**Rule: A message declared against an event-sourced actor needs no handler of its own: Wolverine routes it to the actor's mailbox, so the scaffold only gives the actor a Handle method**

*a message against an actor is handled by the actor alone*

- **When** the scaffold writes the `LockDoor` slice, `a message declared against the Door actor`
- **Then** the `Door` actor decides it in `public DoorLocked Handle(LockDoor command)`
- **And** no handler of its own is written for `LockDoor`
- **And** nothing loads the actor's stream past its mailbox

<sup>Specification: <a href='https://github.com/JasperFx/wolverine/blob/main/src/Testing/ActorTests/Specs/actors_in_the_event_model.cs' title='Specification source'>actors_in_the_event_model.cs</a></sup>
<!-- endSpec -->

## Metrics and Tracing <Badge type="tip" text="7.0" /> {#metrics-and-tracing}

The actor runtime publishes these instruments on Wolverine's own `Wolverine` meter, next to the
[message metrics](/guide/logging#metrics). Every one is tagged with `source` (the service name):

| Instrument                            | Kind             | Tags                                                       |
|---------------------------------------|------------------|------------------------------------------------------------|
| `wolverine.actors.loaded`             | Observable gauge | `wolverine.actor.alias`, `wolverine.actor.topology`        |
| `wolverine.actors.activations`        | Counter          | `wolverine.actor.alias`                                    |
| `wolverine.actors.passivations`       | Counter          | `wolverine.actor.alias`, `wolverine.actor.passivation.reason` (`idle`, `requested`, or `limit` <Badge type="tip" text="7.5" />) |
| `wolverine.actors.completions`        | Counter          | `wolverine.actor.alias`                                    |
| `wolverine.actors.load_failures`      | Counter          | `wolverine.actor.alias`, `exception.type`                  |
| `wolverine.actors.mailbox.depth`      | Observable gauge | `wolverine.actor.topology`, `wolverine.actor.slot`, for the slots this node owns |
| `wolverine.actors.mailbox.wait`       | Histogram (ms)   | `wolverine.actor.alias`                                    |
| `wolverine.actors.reminders.fired`    | Counter          | `wolverine.actor.alias`, `wolverine.actor.reminder`        |
| `wolverine.actors.reminders.lateness` | Histogram (ms)   | `wolverine.actor.alias`, `wolverine.actor.reminder`        |
| `wolverine.actors.steps.running`      | Observable gauge | `wolverine.actor.alias`                                    |
| `wolverine.actors.steps.ended`        | Counter          | `wolverine.actor.alias`, `wolverine.actor.step.transition` |
| `wolverine.actors.mailbox.depth_at_enqueue` <Badge type="tip" text="7.5" /> | Histogram | `wolverine.actor.alias` |
| `wolverine.actors.mailbox.overflows` <Badge type="tip" text="7.5" /> | Counter | `wolverine.actor.alias`, `wolverine.actor.mailbox.overflow` |
| `wolverine.actors.mailbox.deep` <Badge type="tip" text="7.5" /> | Counter | `wolverine.actor.alias` |
| `wolverine.actors.parked` <Badge type="tip" text="7.5" /> | Counter | `wolverine.actor.alias`, `wolverine.actor.park.reason` |

An activation is an actor's state coming into memory on a node: loaded when its slot starts, or by a message. The
execution time, succeeded, failed and dead letter instruments get `wolverine.actor.alias` too when an actor handled the
message, and the handling span carries `wolverine.actor.id` and `wolverine.actor.alias`, so you can find a trace by
actor.

Every metric tag is bounded by your configuration. The actor id and the tenant are deliberately never metric tags,
because one series per actor would be unbounded; the id is on spans only.

## Actors Talking to Actors <Badge type="tip" text="7.5" /> {#actors-talking-to-actors}

### The Call Chain <Badge type="tip" text="7.5" /> {#the-call-chain}

When one actor asks another actor something, or sends it a request and carries on, the envelope says which actors it
acts for in its `actor-call-chain` header. Wolverine uses the call chain to send a reply back to the actor that asked,
and to refuse an ask that would leave actors waiting on each other in a circle.

* The value is a list of actor identities (`actor://{name}/{id}`), oldest first, separated by a single space. The last
  one is the actor that sent the envelope
* An envelope with no actor behind it carries no call chain at all
* An ask lists every actor that is waiting on its answer. A request lists only the actor that sent it, which doesn't
  wait
* The header is never copied onto the messages a handler sends or cascades. Only an ask or a request writes it
* It's an ordinary envelope header, so it travels through every slot transport and every serializer as it is

To read it, say in a log message or a diagnostic endpoint, use `ActorCallChain`:

```cs
public void Handle(CheckCredit command, Envelope envelope, ILogger logger)
{
    // The identities of the actors this envelope acts for, oldest first
    IReadOnlyList<string> chain = ActorCallChain.Of(envelope);

    // The actor that sent it, or null
    string? origin = ActorCallChain.OriginOf(envelope);

    logger.LogInformation("Credit check for {Origin}, on behalf of {Chain}", origin, string.Join(" > ", chain));
}
```

::: details The specifications
<!-- spec: The call chain an actor's message carries -->
**Rule: On every slot transport, the call chain an envelope carries reaches the actor's mailbox unchanged**

*the call chain survives postgresql slots*

- **When** a call to the switchboard `#theSwitchboard` is sent through its slot's own queue, carrying the call chain `actor://order/41 actor://customer/7`
- **Then** the switchboard `#theSwitchboard` saw the call chains `actor://order/41 actor://customer/7 | (none)`

**Rule: The call chain is never copied onto the messages a handler sends**

*a message an actor sends does not carry its call chain on*

- **When** a call to the switchboard `#theSwitchboard` is sent through its slot's own queue, carrying the call chain `actor://order/41`
- **Then** the switchboard `#theSwitchboard` saw the call chains `actor://order/41 | (none)`

<sup>Specification: <a href='https://github.com/JasperFx/wolverine/blob/main/src/Testing/ActorTests/Specs/an_actors_call_chain.cs' title='Specification source'>an_actors_call_chain.cs</a></sup>
<!-- endSpec -->

<!-- spec: The call chain an actor's message carries, on RabbitMQ slots -->
**Rule: On every slot transport, the call chain an envelope carries reaches the actor's mailbox unchanged**

*the call chain survives rabbitmq slots*

- **When** a call to the switchboard `#theSwitchboard` is sent through its slot's own queue, carrying the call chain `actor://order/41 actor://customer/7`
- **Then** the switchboard `#theSwitchboard` saw the call chains `actor://order/41 actor://customer/7 | (none)`

<sup>Specification: <a href='https://github.com/JasperFx/wolverine/blob/main/src/Testing/ActorTests/Specs/an_actors_call_chain.cs' title='Specification source'>an_actors_call_chain.cs</a></sup>
<!-- endSpec -->

<!-- spec: The call chain an actor's message carries, on SQL Server slots -->
**Rule: On every slot transport, the call chain an envelope carries reaches the actor's mailbox unchanged**

*the call chain survives sql server slots*

- **When** a call to the switchboard `#theSwitchboard` is sent through its slot's own queue, carrying the call chain `actor://order/41 actor://customer/7`
- **Then** the switchboard `#theSwitchboard` saw the call chains `actor://order/41 actor://customer/7 | (none)`

<sup>Specification: <a href='https://github.com/JasperFx/wolverine/blob/main/src/Testing/ActorTests/Specs/an_actors_call_chain.cs' title='Specification source'>an_actors_call_chain.cs</a></sup>
<!-- endSpec -->

The specifications of the other slot transports, under "Actors on ..." in [Slot transports](#turning-actors-on), each
include the call chain too.
:::

### Asking an Actor Through Its Mailbox <Badge type="tip" text="7.5" /> {#asking-an-actor-through-its-mailbox}

`AskActorAsync<T>()` asks an actor a question and waits for the answer. Unlike `InvokeAsync()`, the message goes through
the actor's mailbox: it waits its turn behind the messages already there, runs on the node that owns the actor against
the copy of the actor in memory, and the answer is sent back once the actor's state was saved. It's an extension method
on `IMessageBus` and `IMessageContext` in `Wolverine.Actors`, and the message names its actor the same way a sent message
does:

```cs
public static async Task<IResult> Get(Guid id, IMessageBus bus)
{
    try
    {
        var readings = await bus.AskActorAsync<ThermostatReadings>(new WhatAreYourReadings(id), 2.Seconds());
        return Results.Ok(readings);
    }
    catch (ActorAskRefusedException e) when (e.Reason == ActorAskRefusal.Paused)
    {
        return Results.Problem("The thermostat is paused", statusCode: 503);
    }
    catch (ActorAskTimeoutException)
    {
        return Results.Problem("The thermostat didn't answer in time", statusCode: 504);
    }
}
```

A caller can tell the four outcomes apart:

| Outcome | What the caller gets |
|---------|----------------------|
| Answered | The handler ran, the actor's state was saved, and here's the answer |
| Failed | `ActorAskFailedException`, a `WolverineRequestReplyException`, with the handler's failure. Nothing the handler did was saved. A failed ask isn't retried, apart from the one retry after a stale copy of the actor, and never goes to the dead letter queue: the failure is the caller's to handle |
| Refused | `ActorAskRefusedException`, also a `WolverineRequestReplyException`, with its `Reason`: the actor is `Paused` (or `Parked`), the ask would close a `Cycle` of waiting actors or make the chain of them too long (`ChainTooLong`), or no actor handles the message (`UnknownActorType`). Nothing ran |
| Timed out | `ActorAskTimeoutException`, a `TimeoutException`. The message may still have been handled, or may be handled later unless it expired first |

* There's no ask without a timeout. With none of its own, an ask waits `ActorOptions.DefaultAskTimeout`, 5 seconds
* An ask of an actor on another node waits 10 seconds more than that, 15 by default, when your nodes talk to each other
  through [the database control queue](#use-your-brokers-control-queues). A quiet node only reads that queue every 5
  seconds, so the shorter wait could run out with the answer already on its way. A timeout you pass yourself is never
  changed
* An ask that has expired by the time it reaches the front of the mailbox is thrown away, not run. One that is running
  when the caller's time is up has its `CancellationToken` cancelled, and the caller gets the `ActorAskTimeoutException`,
  not the cancelled handler's failure
* An ask to a paused actor is refused at once, by the node that owns it, so the caller doesn't wait out its timeout. It
  isn't kept either, so it doesn't run after the actor is resumed. Ordinary messages sent to a paused actor are still held
  and run on resume
* When the actor's slot is on another node, the answer comes back through this node's control endpoint, so asking an
  actor on another node needs `DurabilityMode.Balanced`
* `InvokeAsync()` on an actor's message is unchanged: it still runs inline, outside the mailbox

#### Use Your Broker's Control Queues {#use-your-brokers-control-queues}

<!-- Jeremy to review -->
When another node owns the actor, its answer comes back through your node's *control queue*, the same queue Wolverine's
nodes use to coordinate with each other. **We strongly recommend that you let your message broker carry it:**

<!-- snippet: sample_actors_with_broker_control_queues -->
<a id='snippet-sample_actors_with_broker_control_queues'></a>
```cs
using var host = await Host.CreateDefaultBuilder()
    .UseWolverine(opts =>
    {
        opts.PersistMessagesWithPostgresql(connectionString, "myapp");

        // The nodes talk to each other through Rabbit MQ too. Without this call they use a
        // table in the database, even though the actors' slots are on Rabbit MQ
        opts.UseRabbitMq()
            .AutoProvision()
            .EnableWolverineControlQueues();

        opts.UseActors(actors =>
        {
            actors.GlobalPartitioned(t => t.UseShardedRabbitQueues("actors", 8));
        });
    }).StartAsync();
```
<sup><a href='https://github.com/JasperFx/wolverine/blob/main/src/Samples/DocumentationSamples/ActorSamples.cs#L63-L82' title='Snippet source file'>snippet source</a> | <a href='#snippet-sample_actors_with_broker_control_queues' title='Start of snippet'>anchor</a></sup>
<!-- endSnippet -->

Rabbit MQ, Azure Service Bus and Amazon SQS all have `EnableWolverineControlQueues()`. You need the call even when your
actors' slots are already on that broker, because the slots only carry the messages *to* your actors.

Without it, the nodes talk to each other through a table in your database. That works out of the box, but it's only meant
for a low number of messages, like the ones Wolverine's nodes send each other. Each answer is a row written to, read from
and deleted from your main database. A node reads its rows once a second at best, so every answer waits for the next
read. On PostgreSQL, SQL Server and MySQL a node that's been quiet only reads them every 5 seconds.

If you can't use one of those three brokers, keep asks between nodes rare:

* Prefer [`Request()`](#request-then-continue) between actors, or send a message and handle its reply as another message.
  Neither one waits for an answer through the control queue
* [Read an actor's saved state](#reading-an-actor-s-state) when you don't need the actor's own answer
* `UseTcpForControlEndpoint()` isn't a way around this in production. It only listens on `localhost`, so it's for several
  nodes on one machine

Here is how long an ask waits over the database control queue:

<!-- spec: Actors on a cluster of two nodes/an ask of another node leaves time for the database control queue -->
**Rule: Over the database control queue, an ask of an actor on another node waits 15 seconds unless the caller says otherwise**

*an ask of another node leaves time for the database control queue*

- **Given** node `one` owns the slot of the beacon `#theBeacon`
- **And** `LightBeacon(BeaconId: #theBeacon)` has been sent from node `one`
- **When** a caller on node `two` asks `WatchTheHorizon(BeaconId: #theBeacon)` with no timeout of its own
- **Then** the caller is told the ask timed out after `15 seconds`

<sup>Specification: <a href='https://github.com/JasperFx/wolverine/blob/main/src/Testing/ActorTests/Specs/TwoNodes/actors_on_two_nodes.cs' title='Specification source'>actors_on_two_nodes.cs</a></sup>
<!-- endSpec -->

#### Actors Asking Actors

An actor's handler may ask another actor too, and Wolverine keeps that from stalling or deadlocking the actors:

* The ask's [call chain](#the-call-chain) lists every actor waiting on it. An ask whose actor is already in the chain
  (A asks B, and B asks A back, or A asks itself) is refused as a `Cycle` before anything is sent
* A chain longer than `ActorOptions.MaxAskChainLength` actors, 8 by default and counting the actor asked, is refused as
  `ChainTooLong` the same way
* A handler that is waiting on an ask gives its place under the slot's `MaxConcurrentActorsPerSlot` back for the wait,
  and takes one again before it carries on, so handlers waiting on actors in their own slot can't take every place in
  the slot. Its own mailbox stays blocked while it waits

Prefer [request, then continue](#request-then-continue) between actors when you don't need the answer before the
handler can finish: nothing waits at all.

::: details The specifications
<!-- spec: Asking an actor through its mailbox -->
**Rule: An ask waits its turn in the actor's mailbox and is answered from the actor's state**

*an ask is answered after the messages ahead of it*

- **Given** the thermostat `#theThermostat` is installed with the readings `20.5`
- **And** the thermostat `#theThermostat` is in the middle of recording `21` slowly
- **And** the reading `21.5` is waiting in the thermostat `#theThermostat`'s mailbox
- **When** a caller outside any actor asks `WhatAreYourReadings(ThermostatId: #theThermostat)`, and the thermostat `#theThermostat` is let through once the ask waits behind its other messages
- **Then** the caller is answered with the readings `20.5, 21, 21.5`

*an ask that changes the actor is saved and kept in memory*

- **Given** the thermostat `#theThermostat` is installed with the readings `20.5`
- **When** a caller outside any actor asks `TakeTemperature(ThermostatId: #theThermostat, Value: 21)`
- **Then** the caller is answered with the readings `20.5, 21`
- **And** the thermostat `#theThermostat` has the saved readings `20.5, 21`
- **And** the `Thermostat` `#theThermostat` is held in memory

**Rule: A handler's failure comes back to the caller as a failure, not as a timeout**

*a handler that throws is reported to the caller*

- **Given** the thermostat `#theThermostat` is installed with the readings `20.5`
- **When** a caller outside any actor asks `TakeTemperature(ThermostatId: #theThermostat, Value: -1)`, waiting at most `5 seconds`
- **Then** the caller is told the ask failed, with the handler's failure `A thermostat cannot read -1`
- **And** the caller was told within `4 seconds`

**Rule: A failed ask is the caller's to handle: it is not retried, and never dead-lettered**

*a failed ask is not retried and never dead lettered*

- **Given** the thermostat `#theThermostat` is installed with the readings `20.5`
- **When** a caller outside any actor asks `TakeTemperature(ThermostatId: #theThermostat, Value: -1)`
- **Then** the caller is told the ask failed, with the handler's failure `A thermostat cannot read -1`
- **And** the thermostat `#theThermostat`'s TakeTemperature handler ran `1` time(s)
- **And** no TakeTemperature is in the dead letter queue

**Rule: There is no ask without a timeout**

*an ask with no timeout of its own gives up after 5 seconds*

- **Given** the thermostat `#theThermostat` is installed with the readings `20.5`
- **And** the thermostat `#theThermostat` is in the middle of recording `21` slowly
- **When** a caller outside any actor asks `WhatAreYourReadings(ThermostatId: #theThermostat)`
- **Then** the caller is told the ask timed out after `5 seconds`

**Rule: An ask that has expired before its turn comes is thrown away, not run**

*an expired ask is not run*

- **Given** the thermostat `#theThermostat` is installed with the readings `20.5`
- **And** the thermostat `#theThermostat` is in the middle of recording `21` slowly
- **When** a caller outside any actor asks `TakeTemperature(ThermostatId: #theThermostat, Value: 22)`, waiting at most `1 second`
- **Then** the caller is told the ask timed out after `1 second`
- **When** the caller's `1 second` have passed
- **And** the thermostat `#theThermostat` is let through
- **Then** the thermostat `#theThermostat` has the saved readings `20.5, 21`
- **And** the thermostat `#theThermostat`'s TakeTemperature handler ran `0` time(s)

**Rule: An ask that is running is told to stop at the caller's deadline**

*a running ask is told to stop when the callers time is up*

- **Given** the thermostat `#theThermostat` is installed with the readings `20.5`
- **When** a caller outside any actor asks `ThinkHardAboutIt(ThermostatId: #theThermostat)`, waiting at most `1 second`
- **Then** the caller is told the ask timed out after `1 second`
- **And** the thermostat `#theThermostat`'s long answer was told to stop

**Rule: An ask to a paused actor is refused at once, and does not run after the actor is resumed**

*an ask to a paused actor is refused without waiting*

- **Given** the thermostat `#theThermostat` is installed with the readings `20.5`
- **And** an operator has paused the `Thermostat` `#theThermostat` because `The sensor is being recalibrated`
- **When** a caller outside any actor asks `TakeTemperature(ThermostatId: #theThermostat, Value: 21)`, waiting at most `5 seconds`
- **Then** the caller is told the ask was refused because the actor is `Paused`
- **And** the caller was told within `4 seconds`

*a refused ask does not run after the resume*

- **Given** the thermostat `#theThermostat` is installed with the readings `20.5`
- **And** an operator has paused the `Thermostat` `#theThermostat` because `The sensor is being recalibrated`
- **When** a caller outside any actor asks `TakeTemperature(ThermostatId: #theThermostat, Value: 21)`, waiting at most `5 seconds`
- **And** an operator resumes the `Thermostat` `#theThermostat`
- **Then** the thermostat `#theThermostat` has the saved readings `20.5`
- **And** the thermostat `#theThermostat`'s TakeTemperature handler ran `0` time(s)

**Rule: A message no actor handles cannot be asked**

*asking with a message no actor handles is refused*

- **When** a caller outside any actor asks `InstallThermostatOfAnotherKind(ThermostatId: #theThermostat)`
- **Then** the caller is told the ask was refused because the actor is `UnknownActorType`

**Rule: An actor may ask another actor from inside its own handler**

*an actor asks another actor from its handler*

- **When** `PassAlong(RelayId: #relayA, Onward: [#relayB])` is sent to start the line
- **Then** the relay `#relayA` wrote down `answered`
- **And** the relay `#relayB` wrote down `the end`

**Rule: An ask that would close a circle of waiting actors is refused before it is sent**

*an ask back to an actor that is already waiting is refused*

- **When** `PassAlong(RelayId: #relayA, Onward: [#relayB, #relayA])` is sent to start the line
- **Then** the relay `#relayB` wrote down `refused: Cycle`
- **And** the relay `#relayA` wrote down `answered`

*an actor asking itself is refused*

- **When** `PassAlong(RelayId: #relayA, Onward: [#relayA])` is sent to start the line
- **Then** the relay `#relayA` wrote down `refused: Cycle`

**Rule: A chain of waiting actors longer than the maximum is refused before it is sent**

*a chain of waiting actors longer than eight is refused*

- **When** `PassAlong(RelayId: line[0], Onward: line[1..])` is sent to start the line
- **Then** the relay `line[7]` wrote down `refused: ChainTooLong`
- **And** the relay `line[6]` wrote down `answered`
- **And** the relay `line[0]` wrote down `answered`

**Rule: An actor waiting on an ask does not hold one of its slot's places**

*four actors asking their neighbours all complete in a slot that runs two at a time*

- **When** `PassAlong(RelayId: relays[i], Onward: [relays[i + 4]])` is sent, and nobody waits for it to be handled
- **Then** the relay `relays[i]` wrote down `answered`

**Rule: A failed ask is the caller's to handle: it is not retried, and never dead-lettered**

*an ask against a stale copy is run once more against a fresh load*

- **Given** the thermostat `#theThermostat` is installed with the readings `20.5`
- **And** something outside the thermostat `#theThermostat`'s mailbox, an InvokeAsync(), has recorded `21`
- **When** a caller outside any actor asks `TakeTemperature(ThermostatId: #theThermostat, Value: 21.5)`
- **Then** the caller is answered with the readings `20.5, 21, 21.5`
- **And** the thermostat `#theThermostat` has the saved readings `20.5, 21, 21.5`

<sup>Specification: <a href='https://github.com/JasperFx/wolverine/blob/main/src/Testing/ActorTests/Specs/ask_through_the_mailbox.cs' title='Specification source'>ask_through_the_mailbox.cs</a></sup>
<!-- endSpec -->

<!-- spec: Several actors on a cluster of two nodes/a cycle is caught when the actors are on different nodes -->
**Rule: An ask that would make two actors wait on each other is refused, on whichever nodes they are**

*a cycle is caught when the actors are on different nodes*

- **When** `PassAlong(RelayId: #relayA, Onward: [#relayB, #relayA])` is sent from node `one`
- **Then** the relay `#relayB` wrote down `refused: Cycle`
- **And** the relay `#relayA` wrote down `answered`
- **And** the `Relay` `#relayB` is held in memory on node `two`, and on no other

<sup>Specification: <a href='https://github.com/JasperFx/wolverine/blob/main/src/Testing/ActorTests/Specs/TwoNodes/several_actors_on_two_nodes.cs' title='Specification source'>several_actors_on_two_nodes.cs</a></sup>
<!-- endSpec -->

<!-- spec: Actors on a cluster of two nodes/an ask from another node is answered by the owner -->
**Rule: An ask reaches the actor on whichever node owns its slot, and the answer comes back to the caller**

*an ask from another node is answered by the owner*

- **Given** node `one` owns the slot of the beacon `#theBeacon`
- **And** `LightBeacon(BeaconId: #theBeacon)` has been sent from node `one`
- **When** a caller on node `two` asks `WhereWereYouLit(BeaconId: #theBeacon)`
- **Then** the caller is answered with `lit on one, asked on one`

<sup>Specification: <a href='https://github.com/JasperFx/wolverine/blob/main/src/Testing/ActorTests/Specs/TwoNodes/actors_on_two_nodes.cs' title='Specification source'>actors_on_two_nodes.cs</a></sup>
<!-- endSpec -->
:::

#### Over HTTP and gRPC <Badge type="tip" text="7.5" /> {#over-http-and-grpc}

You don't have to write the endpoint above by hand. Wolverine generates an HTTP endpoint or a gRPC method that asks an
actor, and answers each outcome of the ask with a fixed status:

| Outcome | HTTP | gRPC |
|---------|------|------|
| Answered | `200`, with the answer as the body | `OK`, with the answer as the response |
| Refused | `409 Conflict`, ProblemDetails with the `reason` (`Paused`, `Parked`, ...) and the `actor` | `FAILED_PRECONDITION` |
| Timed out | `504 Gateway Timeout`, ProblemDetails with the `timeoutMilliseconds` and the `actor` | `DEADLINE_EXCEEDED` |
| Failed | `500 Internal Server Error`, ProblemDetails with a fixed `detail`, the `actor` and the `traceId` | `INTERNAL`, with a fixed detail |

Why those: a refused ask was turned down because of the state the actor is in, and asking again is no use until an
operator resumes it, which is what `409` and `FAILED_PRECONDITION` say; `503` and `UNAVAILABLE` would tell a client, a
load balancer or a retry policy that the server itself is down. The endpoint is a gateway to the actor that didn't
answer in time, hence `504` rather than `408`, which is about the client's request. A handler that throws is a failure
on the server's side, so `500` and `INTERNAL`; to answer a broken business rule with a `4xx` instead, validate the
request before it is asked (the `customize` argument below takes the endpoint's validation middleware like any other).

A failed ask doesn't tell the client why it failed <Badge type="tip" text="7.5" />. The handler's exception message can
carry anything from inside the service, so both answers say only `The actor's handler failed the ask. The failure is
logged on the server.` (the constant `ActorAskFailedException.DetailForClients`), as ASP.NET Core does for an
unhandled exception outside Development. The failure itself is logged at `Error` where the ask was answered, with
the actor, the message type and the trace id, which the HTTP answer also carries as `traceId` so a support request can
be matched to the log entry. The handler's own exception, stack trace and all, is logged by the node that owns the actor, as any
failed message is.

For HTTP, declare the endpoint in `MapWolverineEndpoints()`, the way `SendMessage<T>()` and `PublishMessage<T>()` forward a
message. The JSON request body is the message, which names its actor as a sent message does:

<!-- snippet: sample_asking_an_actor_over_http -->
<a id='snippet-sample_asking_an_actor_over_http'></a>
```cs
// POST the message as JSON; the boiler's answer is the response body
opts.AskActor<TakeBoilerReading, BoilerReadings>("/boilers/readings");

// With a timeout of its own, in place of ActorOptions.DefaultAskTimeout
opts.AskActor<MullItOver, BoilerReadings>("/boilers/mull", timeout: 500.Milliseconds());
```
<sup><a href='https://github.com/JasperFx/wolverine/blob/main/src/Http/Wolverine.Http.Tests/Actors/asking_an_actor_over_http_7047.cs#L98-L106' title='Snippet source file'>snippet source</a> | <a href='#snippet-sample_asking_an_actor_over_http' title='Start of snippet'>anchor</a></sup>
<!-- endSnippet -->

* `AskActor<TMessage, TAnswer>(url)` is a `POST`; `AskActor<TMessage, TAnswer>(HttpMethod, url)` takes another method
* `timeout` is the ask's, in place of `ActorOptions.DefaultAskTimeout`
* The OpenAPI description lists the `200` with `TAnswer`, and the `409`, `500` and `504` as ProblemDetails
* `customize` gets the endpoint's `HttpChain`, as it does for `SendMessage<T>()`

For gRPC, put `[AskActor]` on a method of a code-first contract whose implementation Wolverine generates (one marked
`[WolverineGrpcService]`, or registered with `IncludeCodeFirstContract<T>()`). The request is the message and the method's
response type is the answer. Without `[AskActor]` the same method invokes the request's handler inline:

<!-- snippet: sample_asking_an_actor_over_grpc -->
<a id='snippet-sample_asking_an_actor_over_grpc'></a>
```cs
// A code-first contract whose implementation Wolverine generates. [AskActor] asks the request's actor through its
// mailbox, where an unmarked method would invoke the request's handler inline
[ServiceContract]
public interface IKettleService
{
    [AskActor]
    Task<KettleReadings> TakeReading(TakeKettleReading request, CallContext context = default);

    // With a timeout of its own, in place of ActorOptions.DefaultAskTimeout
    [AskActor(TimeoutMilliseconds = 500)]
    Task<KettleReadings> Ponder(PonderTheKettle request, CallContext context = default);
}
```
<sup><a href='https://github.com/JasperFx/wolverine/blob/main/src/Testing/ActorTests/Grpc/asking_an_actor_over_grpc_7047.cs#L81-L96' title='Snippet source file'>snippet source</a> | <a href='#snippet-sample_asking_an_actor_over_grpc' title='Start of snippet'>anchor</a></sup>
<!-- endSnippet -->

* Only a unary method can ask: a streaming method marked `[AskActor]` is refused when Wolverine generates the service
* `TimeoutMilliseconds` is the ask's, in place of `ActorOptions.DefaultAskTimeout`
* `MapException<T>()` on the gRPC options still overrides any of the status codes above
* `[AskActor]` and the ask's exceptions are in core `WolverineFx` (namespace `Wolverine.Actors`), so neither
  `WolverineFx.Http` nor `WolverineFx.Grpc` references the actor package. The application turns actors on with
  `WolverineFx.Actors` as usual. Proto-first services aren't covered: write those by hand with `AskActorAsync<T>()`

::: details The specifications
<!-- spec: Asking an actor over HTTP -->
**Rule: An answered ask is the 200 response, with the actor's answer as its body**

*an answered ask is the response*

- **Given** the thermostat `#theThermostat` is installed with the readings `20.5`
- **When** POST /thermostats/temperatures asks the thermostat `#theThermostat` to take the temperature `21`
- **Then** the response status is `200`
- **And** the response body is the thermostat's answer, with the readings `20.5, 21`

**Rule: A refused ask answers 409, with the reason it was refused**

*an ask to a paused actor answers 409*

- **Given** the thermostat `#theThermostat` is installed with the readings `20.5`
- **And** an operator has paused the thermostat `#theThermostat` because `The sensor is being recalibrated`
- **When** POST /thermostats/temperatures asks the thermostat `#theThermostat` to take the temperature `21`
- **Then** the response status is `409`
- **And** the response is the problem `The actor refused the ask`, whose `reason` is `Paused`

**Rule: An ask that is not answered in time answers 504**

*an ask that is not answered in time answers 504*

- **Given** the thermostat `#theThermostat` is installed with the readings `20.5`
- **When** POST /thermostats/questions, whose ask waits 1 second, asks the thermostat `#theThermostat` to think hard about it
- **Then** the response status is `504`
- **And** the response is the problem `The actor did not answer in time`, whose `timeoutMilliseconds` is `1000`

**Rule: An ask whose handler fails answers 500, without the handler's failure, which is logged on the server**

*an ask whose handler fails answers 500*

- **Given** the thermostat `#theThermostat` is installed with the readings `20.5`
- **When** POST /thermostats/temperatures asks the thermostat `#theThermostat` to take the temperature `-1`
- **Then** the response status is `500`
- **And** the response is the problem `The actor's handler failed the ask`, whose detail is `The actor's handler failed the ask. The failure is logged on the server.` and leaves out the handler's failure `A thermostat cannot read -1`

<sup>Specification: <a href='https://github.com/JasperFx/wolverine/blob/main/src/Testing/ActorTests/Specs/asking_an_actor_over_http.cs' title='Specification source'>asking_an_actor_over_http.cs</a></sup>
<!-- endSpec -->
:::

### Request, Then Continue <Badge type="tip" text="7.5" /> {#request-then-continue}

The safe way for one actor to get an answer from another is not to wait for it. Send the request, finish the message
you're handling, and handle the reply as a new message when it comes. Nothing waits, so nothing can deadlock, and a
request in flight survives a restart or a slot moving to another node. `Request()` on `Actor` and `EventSourcedActor`
does the bookkeeping:

```cs
[Actor("shop-order")]
public class ShopOrder : Actor
{
    public Guid Id { get; set; }
    public Dictionary<Guid, Guid> Pending { get; set; } = new();
    public string Credit { get; set; } = "unknown";

    public void Handle(SubmitOrder command)
    {
        // Sent when this message succeeds. If no reply comes in 30 seconds, this order gets a
        // RequestTimedOut<CheckCredit> in its mailbox instead
        var requestId = Request(new CheckCredit(command.CustomerId), 30.Seconds());
        Pending[requestId] = command.CustomerId;
    }

    // The reply comes to this order's own mailbox, though CreditDecision has no id for the order
    public void Handle(CreditDecision decision, Envelope envelope)
    {
        // Which request this answers
        var requestId = ActorRequests.RequestIdOf(envelope);

        // A reply can arrive after its timeout was already handled
        if (requestId is not { } id || !Pending.Remove(id)) return;

        Credit = decision.Approved ? "approved" : "refused";
    }

    // No reply in time
    public void Handle(RequestTimedOut<CheckCredit> timedOut)
    {
        Pending.Remove(timedOut.RequestId);
        Credit = "no answer";
    }
}
```

* `Request()` returns the request's id. The request carries it in its `actor-request-id` header, the reply carries it
  back, and `RequestTimedOut<TRequest>` carries it with the original request. Read it from a reply with
  `ActorRequests.RequestIdOf(envelope)`
* The reply is any message the handler of the request sends back, or cascades, that your actor type handles. Wolverine
  addresses it to the actor that asked, whose identity rides in the request's [call chain](#the-call-chain), so the
  reply needs no id of its own. The handler that answers doesn't have to be an actor
* The request is sent, and its timeout written as a one-time reminder, in the actor's own transaction when the message
  succeeds. A message that fails sends no request and sets no timeout. A handler that completes its actor sends none
  of its requests
* Handling the reply cancels the timeout in the same transaction as the reply's change to the actor, so for a reply
  that comes in time, the actor handles exactly one of the reply or the timeout
* A reply that comes after the timeout was handled is still delivered. Nothing is dropped, so a reply's handler has to
  allow for coming late, and decide whether to ignore it or make up for it
* Nothing about a request is held in memory. The request, the reply and the timeout are ordinary durable messages and
  a reminder, so a handover between the request and the reply changes nothing
* If the request is dead-lettered, an actor with a `Handle(Fault<CheckCredit>)` method is told, as it is for any
  message it sends
* Generic: call `Request()` with the request's own type, so the timeout is a `RequestTimedOut<CheckCredit>` and not a
  `RequestTimedOut<object>`

#### Asking Several Actors at Once

There's no built-in fan-out. Call `Request()` once for each actor you need to hear from, keep the ids in the actor's
state, and tick each one off as its reply or its `RequestTimedOut` arrives. When none are left, carry on:

```cs
public void Handle(CheckAllCustomers command)
{
    foreach (var customer in command.Customers)
    {
        Pending[Request(new CheckCredit(customer), 30.Seconds())] = customer;
    }
}

public void Handle(CreditDecision decision, Envelope envelope)
{
    if (ActorRequests.RequestIdOf(envelope) is not { } id || !Pending.Remove(id)) return;

    Approvals += decision.Approved ? 1 : 0;
    if (Pending.Count == 0) Decided = true;
}
```

::: details The specifications
<!-- spec: Request, then continue -->
**Rule: The reply to an actor's request is delivered to that actor's own mailbox**

*the reply finds the asking actor though it does not carry its id*

- **Given** the customer `#theCustomer` has a credit account that will `Approve`
- **When** `PlaceOrder(OrderId: #theOrder, CustomerId: #theCustomer)` is received
- **Then** the order `#theOrder` has the log `approved for the customer`
- **And** the order `#theOrder` is waiting on `0` credit decision(s)

*the one who answers does not have to be an actor*

- **When** `PlaceOrderThroughTheBureau(OrderId: #theOrder, CustomerId: #theCustomer)` is received
- **Then** `CheckCreditWithTheBureau` is handled
- **And** the order `#theOrder` has the log `approved for the customer`

*asker and answerer in one slot*

- **Given** the customer `#customer` has a credit account that will `Approve`
- **When** `PlaceOrder(OrderId: #theOrder, CustomerId: #customer)` is received
- **Then** the order `#theOrder` and the credit account of `#customer` are in `the same` slot(s)
- **And** the order `#theOrder` has the log `approved for the customer`

*asker and answerer in different slots*

- **Given** the customer `#customer` has a credit account that will `Approve`
- **When** `PlaceOrder(OrderId: #theOrder, CustomerId: #customer)` is received
- **Then** the order `#theOrder` and the credit account of `#customer` are in `different` slot(s)
- **And** the order `#theOrder` has the log `approved for the customer`

**Rule: The asking actor does not wait for the reply**

*the asker handles other messages between the request and the reply*

- **Given** the customer `#theCustomer` has a credit account that will `ApproveSlowly`
- **And** `PlaceOrder(OrderId: #theOrder, CustomerId: #theCustomer)` was sent, and nobody waited for it to be handled
- **And** the credit account of `#theCustomer` has started on a credit check
- **When** `ChangeDeliveryAddress(OrderId: #theOrder, Address: "12 Elm Street")` is received
- **Then** the order `#theOrder` has the log `address changed`
- **And** the order `#theOrder` is waiting on `1` credit decision(s)

**Rule: A request and its timeout are saved with the asking actor's state, or not at all**

*a failed message sends no request and sets no timeout*

- **Given** the customer `#theCustomer` has a credit account that will `Approve`
- **And** `PlaceOrder(OrderId: #theOrder, CustomerId: #theCustomer)` has already been received
- **When** `RecheckCreditAndFail(OrderId: #theOrder)` is received
- **Then** no `CheckCredit` is sent
- **And** the order `#theOrder` has `0` timeout(s) set for a credit decision

**Rule: Nothing about a request in flight is held in memory**

*the reply finds the asker after its slot stops and starts again*

- **Given** the customer `#theCustomer` has a credit account that will `ApproveSlowly`
- **And** `PlaceOrder(OrderId: #theOrder, CustomerId: #theCustomer)` was sent, and nobody waited for it to be handled
- **And** the credit account of `#theCustomer` has started on a credit check
- **And** the slot of the `ShopOrder` `#theOrder` has stopped on this node
- **And** the slot of the `ShopOrder` `#theOrder` has started again
- **When** the credit account of `#theCustomer` is let through, and its answer is handled
- **Then** the order `#theOrder` has the log `approved for the customer`

*the timeout finds the asker after its slot stops and starts again*

- **Given** the application's clock reads `09:00`
- **And** the customer `#theCustomer` has a credit account that will `Silent`
- **And** `PlaceOrder(OrderId: #theOrder, CustomerId: #theCustomer)` has already been received
- **And** the slot of the `ShopOrder` `#theOrder` has stopped on this node
- **And** the slot of the `ShopOrder` `#theOrder` has started again
- **When** `30 seconds` passes
- **Then** the order `#theOrder` has the log `no credit decision in time for the customer`

**Rule: The asking actor handles exactly one of the reply or the news that none came in time, for a reply in time**

*no reply in time is told to the asker once*

- **Given** the application's clock reads `09:00`
- **And** the customer `#theCustomer` has a credit account that will `Silent`
- **And** `PlaceOrder(OrderId: #theOrder, CustomerId: #theCustomer)` has already been received
- **When** `5 minutes` passes
- **Then** the order `#theOrder` has the log `no credit decision in time for the customer`
- **And** the order `#theOrder` has `0` timeout(s) set for a credit decision

*a reply in time cancels the timeout*

- **Given** the application's clock reads `09:00`
- **And** the customer `#theCustomer` has a credit account that will `Approve`
- **And** `PlaceOrder(OrderId: #theOrder, CustomerId: #theCustomer)` has already been received
- **When** `5 minutes` passes
- **Then** the order `#theOrder` has the log `approved for the customer`
- **And** the order `#theOrder` has `0` timeout(s) set for a credit decision

*the timeout is cancelled together with the replys change to the state*

- **Given** the customer `#theCustomer` has a credit account that will `ApproveWithAPoisonedDecision`
- **When** `PlaceOrder(OrderId: #theOrder, CustomerId: #theCustomer)` is received
- **Then** `CreditDecision` is dead-lettered
- **And** the order `#theOrder` has the log 
- **And** the order `#theOrder` has `1` timeout(s) set for a credit decision

**Rule: An actor is still told when the request it sent was dead-lettered**

*the asker is told of a request that failed*

- **Given** the customer `#theCustomer` has a credit account that will `Fail`
- **When** `PlaceOrder(OrderId: #theOrder, CustomerId: #theCustomer)` is received
- **Then** `CheckCredit` is dead-lettered
- **And** the order `#theOrder` has the log `the credit check failed`

**Rule: The asking actor is told which request a reply or a missed timeout belongs to**

*two requests of one kind in flight are told apart*

- **Given** the customer `#customerA` has a credit account that will `Silent`
- **And** the customer `#customerB` has a credit account that will `Refuse`
- **When** `PlaceOrderWithChecks(OrderId: #theOrder, Customers: [#customerA, #customerB])` is received
- **Then** the order `#theOrder` has the log `refused for B`
- **And** the order `#theOrder` is waiting on `1` credit decision(s)

**Rule: A reply that arrives after its timeout was handled is still delivered, and the actor decides what to do with it**

*a late reply is still handled by the asker*

- **Given** the application's clock reads `09:00`
- **And** the customer `#theCustomer` has a credit account that will `ApproveSlowly`
- **And** `PlaceOrder(OrderId: #theOrder, CustomerId: #theCustomer)` was sent, and nobody waited for it to be handled
- **And** the credit account of `#theCustomer` has started on a credit check
- **And** `30 seconds` has passed
- **When** the credit account of `#theCustomer` is let through, and its answer is handled
- **Then** the order `#theOrder` has the log `no credit decision in time for the customer; approved for the customer, late`

**Rule: Fan-in is a recipe on top of Request(): ask each, keep the ids, continue when every one is answered**

*an order continues once every credit check is answered*

- **Given** the customer `#customerA` has a credit account that will `Approve`
- **And** the customer `#customerB` has a credit account that will `Approve`
- **And** the customer `#customerC` has a credit account that will `Approve`
- **When** `PlaceOrderWithChecks(OrderId: #theOrder, Customers: [#customerA, #customerB, #customerC])` is received
- **Then** the order `#theOrder` is waiting on `0` credit decision(s)
- **And** the order `#theOrder`'s log ends with `every check answered`

<sup>Specification: <a href='https://github.com/JasperFx/wolverine/blob/main/src/Testing/ActorTests/Specs/request_then_continue.cs' title='Specification source'>request_then_continue.cs</a></sup>
<!-- endSpec -->

<!-- spec: Several actors on a cluster of two nodes/asker and answerer on different nodes -->
**Rule: The reply to an actor's request comes back to that actor's own mailbox, on the node that owns it**

*asker and answerer on different nodes*

- **Given** `OpenCreditAccount(CustomerId: #theCustomer, Stance: Approve)` has been sent from node `two`
- **When** `PlaceOrder(OrderId: #theOrder, CustomerId: #theCustomer)` is sent from node `one`
- **Then** the order `#theOrder` has the log `approved for the customer`
- **And** the `ShopOrder` `#theOrder` is held in memory on node `one`, and on no other
- **And** the `CreditAccount` `#theCustomer` is held in memory on node `two`, and on no other

<sup>Specification: <a href='https://github.com/JasperFx/wolverine/blob/main/src/Testing/ActorTests/Specs/TwoNodes/several_actors_on_two_nodes.cs' title='Specification source'>several_actors_on_two_nodes.cs</a></sup>
<!-- endSpec -->
:::

#### Answering a Request from Outside Wolverine <Badge type="tip" text="7.5" /> {#answering-a-request-from-outside-wolverine}

<!-- Jeremy to review -->
A Wolverine handler that answers a request returns a message, and Wolverine knows which request it belongs to from the
headers. A person who clicks a link, or another company's system that calls your webhook, has no headers. For those,
give the request a **reply token**. Name the reply type as well as the request type, and build the request from the
token you're handed:

<!-- snippet: sample_actor_request_with_reply_token -->
<a id='snippet-sample_actor_request_with_reply_token'></a>
```cs
public void StartOrHandle(SendContract command)
{
    Id = command.ContractId;

    // Sent when this message succeeds. The token is good for one ContractSigned, until the time to sign is up
    var requestId = Request<AskForSignature, ContractSigned>(
        token => new AskForSignature(command.ContractId, command.Signer, token), TimeToSign);

    // The reply carries this id, as any reply to a request does
    Signers[requestId] = command.Signer;
}
```
<sup><a href='https://github.com/JasperFx/wolverine/blob/main/src/Testing/ActorTests/Specs/ContractActors.cs#L41-L55' title='Snippet source file'>snippet source</a> | <a href='#snippet-sample_actor_request_with_reply_token' title='Start of snippet'>anchor</a></sup>
<!-- endSnippet -->

`AskForSignature` goes to a message handler of yours, which puts the token in an email, a page or a webhook
registration. When the answer comes in, wherever it comes in, give it to `IActorRegistry` with the token:

```cs
ActorReplyResult result = await registry.ReplyToRequestAsync(token, new ContractSigned("Ann Smith"));
```

The reply goes through the mailbox of the actor that made the request, on whichever node owns it, to the same handler
method a Wolverine handler's reply would reach. Handling it cancels the timeout in the same transaction as the change to
the actor. `ReplyToRequestAsync()` waits for that, so `Accepted` means the reply was handled and saved.

| `ActorReplyOutcome` | What it means | A good HTTP answer |
|---|---|---|
| `Accepted` | The actor handled the reply | `204` |
| `UnknownToken` | It isn't a token, nobody handed it out, or the actor that made the request has completed | `404` |
| `AlreadyAnswered` | The request was answered before, with the token or by a Wolverine handler | `409` |
| `TimedOut` | The request's timeout is up, whether or not the actor has handled its `RequestTimedOut` yet | `410` |
| `WrongReplyType` | The request takes another type of reply. It's still pending | `404` or `400` |

A refused reply never reaches the actor's handler. For a complete endpoint, see the
[callback token recipe](/guide/durability/actor-recipes#callback-tokens).

What to know about it:

* **A token is a secret.** It holds 256 random bits and the actor's identity, in characters that are safe in a URL.
  Whoever has it can answer the request, so treat it as you would a password reset link. It isn't encrypted: somebody
  who decodes it can read the actor's identity, with the tenant id for a tenant's actor
* **Only a hash of it is stored.** The request's timeout is the record of the pending request, a
  [reminder](#reminders) that is named for the hash and written in the actor's own transaction, for every storage an
  actor can have. The token is taken out of the request in `RequestTimedOut<TRequest>` too, so `timedOut.Request` has an
  empty string in its place
* **The function you pass runs once, just before the actor is saved**, and not at all if the message fails. Only build
  the request in it
* **It takes one type of reply**, which the actor has to handle. A request for a reply the actor has no handler for fails
  the message that made it. If an answer can be one of several things, make that a property of the reply
* **A reply is asked, not sent.** Like [an ask](#asking-an-actor-through-its-mailbox), it throws an
  `ActorAskRefusedException` when the actor is paused or parked and an `ActorAskFailedException` when the handler fails,
  and the handler's failure isn't retried by your error handling policies or dead-lettered. The token is still good after
  either one, so the caller can try again. It waits `DefaultAskTimeout` unless you pass a `timeout`, a few seconds longer when another
  node owns the actor and the answer comes back through a database, and an
  `ActorAskTimeoutException` means nobody knows: give the reply again, and `AlreadyAnswered` tells you it had arrived
* **It isn't part of your transaction.** The reply is on its way as soon as you call `ReplyToRequestAsync()`, even in an
  endpoint with a Marten session or a `DbContext` that has yet to be saved
* **Call it from outside an actor.** An actor that answers its own request this way waits for itself until the timeout
* A Wolverine handler can still answer a request that has a token, by returning the reply as usual, and that uses up the
  token. The other way round, a handler's reply that comes after the token was used is delivered like any late reply, so
  the actor has to allow for it
* Without a token, a request works as it always has

::: details The specifications
<!-- spec: Answering a request from outside -->
**Rule: A reply given with a request's token is handled as any reply to the request is, and cancels its timeout**

*the reply is handled by the actor that made the request*

- **Given** the application's clock reads `09:00`
- **And** `SendContract(ContractId: #theContract, Signer: "Ann")` has already been received
- **When** `ContractSigned(Name: "Ann Smith", Smudged: false)` is given with the token `Ann` was sent for the contract `#theContract`
- **Then** the caller is told `Accepted`
- **And** the contract `#theContract` has the log `Ann signed as Ann Smith`
- **And** the `Contract` `#theContract` has no reminders

*an answered request does not time out*

- **Given** the application's clock reads `09:00`
- **And** `SendContract(ContractId: #theContract, Signer: "Ann")` has already been received
- **And** `ContractSigned(Name: "Ann Smith", Smudged: false)` was given with the token `Ann` was sent for the contract `#theContract`, and was `Accepted`
- **When** `4 days` passes
- **Then** the contract `#theContract` has the log `Ann signed as Ann Smith`

*each token answers the request it was made for*

- **Given** `SendContract(ContractId: #theContract, Signer: "Ann")` has already been received
- **And** `SendContract(ContractId: #theContract, Signer: "Bob")` has already been received
- **When** `ContractSigned(Name: "B. Jones", Smudged: false)` is given with the token `Bob` was sent for the contract `#theContract`
- **Then** the caller is told `Accepted`
- **And** the contract `#theContract` has the log `Bob signed as B. Jones`

**Rule: A token is good for one reply**

*a second reply with the same token is refused*

- **Given** `SendContract(ContractId: #theContract, Signer: "Ann")` has already been received
- **And** `ContractSigned(Name: "Ann Smith", Smudged: false)` was given with the token `Ann` was sent for the contract `#theContract`, and was `Accepted`
- **When** `ContractSigned(Name: "somebody else", Smudged: false)` is given with the token `Ann` was sent for the contract `#theContract`
- **Then** the caller is told `AlreadyAnswered`
- **And** the contract `#theContract` has the log `Ann signed as Ann Smith`

*of two replies at the same moment one is accepted*

- **Given** `SendContract(ContractId: #theContract, Signer: "Ann")` has already been received
- **When** `ContractSigned(Name: "Ann Smith", Smudged: false)` and `ContractSigned(Name: "Ann Smith", Smudged: false)` are given at the same moment with the token `Ann` was sent for the contract `#theContract`
- **Then** one caller is told Accepted, and the other AlreadyAnswered
- **And** the contract `#theContract` has the log `Ann signed as Ann Smith`

**Rule: A token that nobody handed out is refused**

*a made up token is refused*

- **Given** `SendContract(ContractId: #theContract, Signer: "Ann")` has already been received
- **When** `ContractSigned(Name: "Mallory", Smudged: false)` is given with a token made up for the contract `#theContract`
- **Then** the caller is told `UnknownToken`
- **And** the contract `#theContract` has the log 

*text that is not a token is refused*

- **When** `ContractSigned(Name: "Mallory", Smudged: false)` is given with the text `not a token` for a token
- **Then** the caller is told `UnknownToken`

*the token of an actor that has completed is no longer known*

- **Given** `SendContract(ContractId: #theContract, Signer: "Ann")` has already been received
- **And** `ArchiveContract(ContractId: #theContract)` has already been received
- **When** `ContractSigned(Name: "Ann Smith", Smudged: false)` is given with the token `Ann` was sent for the contract `#theContract`
- **Then** the caller is told `UnknownToken`

**Rule: A token is good until its request times out**

*a reply after the timeout was handled is refused*

- **Given** the application's clock reads `09:00`
- **And** `SendContract(ContractId: #theContract, Signer: "Ann")` has already been received
- **And** `3 days` has passed
- **When** `ContractSigned(Name: "Ann Smith", Smudged: false)` is given with the token `Ann` was sent for the contract `#theContract`
- **Then** the caller is told `TimedOut`
- **And** the contract `#theContract` has the log `Ann did not sign in time`

*a reply after the time is up is refused before the timeout was handled*

- **Given** the application's clock reads `09:00`
- **And** `SendContract(ContractId: #theContract, Signer: "Ann")` has already been received
- **And** `3 days` have passed, and no slot has looked for due reminders yet
- **When** `ContractSigned(Name: "Ann Smith", Smudged: false)` is given with the token `Ann` was sent for the contract `#theContract`
- **Then** the caller is told `TimedOut`
- **And** the contract `#theContract` has the log 

**Rule: A token only takes the type of reply its request was made for**

*a reply of another type is refused*

- **Given** `SendContract(ContractId: #theContract, Signer: "Ann")` has already been received
- **When** `ContractWithdrawn(Reason: "too slow")` is given with the token `Ann` was sent for the contract `#theContract`
- **Then** the caller is told `WrongReplyType`
- **And** the contract `#theContract` has the log 

**Rule: A reply that was not accepted leaves the token good**

*a reply of the right type is accepted after one of the wrong type*

- **Given** `SendContract(ContractId: #theContract, Signer: "Ann")` has already been received
- **And** `ContractWithdrawn(Reason: "too slow")` was given with the token `Ann` was sent for the contract `#theContract`, and was `WrongReplyType`
- **When** `ContractSigned(Name: "Ann Smith", Smudged: false)` is given with the token `Ann` was sent for the contract `#theContract`
- **Then** the caller is told `Accepted`

*the caller is told when the actors handler failed*

- **Given** `SendContract(ContractId: #theContract, Signer: "Ann")` has already been received
- **When** `ContractSigned(Name: "Ann Smith", Smudged: true)` is given with the token `Ann` was sent for the contract `#theContract`
- **And** `ContractSigned(Name: "Ann Smith", Smudged: false)` is given with the token `Ann` was sent for the contract `#theContract`
- **Then** the caller is told `ActorAskFailedException, Accepted`
- **And** the contract `#theContract` has the log `Ann signed as Ann Smith`

*a paused actor takes no reply until it is resumed*

- **Given** `SendContract(ContractId: #theContract, Signer: "Ann")` has already been received
- **And** an operator has paused the `Contract` `#theContract` because `under review`
- **When** `ContractSigned(Name: "Ann Smith", Smudged: false)` is given with the token `Ann` was sent for the contract `#theContract`
- **And** an operator resumes the `Contract` `#theContract`
- **And** `ContractSigned(Name: "Ann Smith", Smudged: false)` is given with the token `Ann` was sent for the contract `#theContract`
- **Then** the caller is told `ActorAskRefusedException, Accepted`
- **And** the contract `#theContract` has the log `Ann signed as Ann Smith`

**Rule: Only a hash of a token is stored**

*the token is not kept with the actor*

- **When** `SendContract(ContractId: #theContract, Signer: "Ann")` is received
- **Then** neither the contract `#theContract` nor its timeout holds the token `Ann` was sent

**Rule: Nothing about a token is held in memory**

*a token is good after the actors slot stops and starts again*

- **Given** `SendContract(ContractId: #theContract, Signer: "Ann")` has already been received
- **And** the slot of the `Contract` `#theContract` has stopped on this node
- **And** the slot of the `Contract` `#theContract` has started again
- **When** `ContractSigned(Name: "Ann Smith", Smudged: false)` is given with the token `Ann` was sent for the contract `#theContract`
- **Then** the caller is told `Accepted`
- **And** the contract `#theContract` has the log `Ann signed as Ann Smith`

*a used token is refused after the actors slot stops and starts again*

- **Given** `SendContract(ContractId: #theContract, Signer: "Ann")` has already been received
- **And** `ContractSigned(Name: "Ann Smith", Smudged: false)` was given with the token `Ann` was sent for the contract `#theContract`, and was `Accepted`
- **And** the slot of the `Contract` `#theContract` has stopped on this node
- **And** the slot of the `Contract` `#theContract` has started again
- **When** `ContractSigned(Name: "somebody else", Smudged: false)` is given with the token `Ann` was sent for the contract `#theContract`
- **Then** the caller is told `AlreadyAnswered`

**Rule: A Wolverine handler can still answer a request that has a token, and then the token is used**

*a handlers reply answers the request*

- **Given** `SendContract(ContractId: #theContract, Signer: "the notary")` has already been received
- **When** `ContractSigned(Name: "somebody else", Smudged: false)` is given with the token `the notary` was sent for the contract `#theContract`
- **Then** the caller is told `AlreadyAnswered`
- **And** the contract `#theContract` has the log `the notary signed as a stamp`
- **And** the `Contract` `#theContract` has no reminders

<sup>Specification: <a href='https://github.com/JasperFx/wolverine/blob/main/src/Testing/ActorTests/Specs/answering_a_request_from_outside.cs' title='Specification source'>answering_a_request_from_outside.cs</a></sup>
<!-- endSpec -->

<!-- spec: Answering a request from another node -->
**Rule: A request's token can be used on any node, and the actor handles the reply on the node that owns it**

*a reply given on another node is handled on the owner*

- **Given** node `one` owns the slot of the beacon `#theBeacon`
- **And** `LightBeacon(BeaconId: #theBeacon)` has been sent from node `one`
- **And** `AskTheKeeper(BeaconId: #theBeacon)` has been sent from node `one`
- **When** the keeper of the beacon `#theBeacon` answers on node `two`, with the request's token, that they see `a ship`
- **Then** the keeper is told `Accepted`
- **And** the messages of the beacon `#theBeacon` were handled on nodes `one, one, one`, in that order
- **And** the beacon `#theBeacon` has written down that its keeper saw `a ship`

*a token used on one node is refused on the other*

- **Given** node `one` owns the slot of the beacon `#theBeacon`
- **And** `LightBeacon(BeaconId: #theBeacon)` has been sent from node `one`
- **And** `AskTheKeeper(BeaconId: #theBeacon)` has been sent from node `one`
- **And** the keeper of the beacon `#theBeacon` has answered on node `one` that they see `a ship`
- **When** the keeper of the beacon `#theBeacon` answers on node `two`, with the request's token, that they see `a whale`
- **Then** the keeper is told `AlreadyAnswered`
- **And** the beacon `#theBeacon` has written down that its keeper saw `a ship`

<sup>Specification: <a href='https://github.com/JasperFx/wolverine/blob/main/src/Testing/ActorTests/Specs/TwoNodes/answering_a_request_from_another_node.cs' title='Specification source'>answering_a_request_from_another_node.cs</a></sup>
<!-- endSpec -->

<!-- spec: Answering a request after its actor's node stopped -->
**Rule: A request's token is still good after the actor moved to another node**

*the reply is handled on the surviving node*

- **Given** node `two` owns the slot of the beacon `#theBeacon`
- **And** `LightBeacon(BeaconId: #theBeacon)` has been sent from node `one`
- **And** `AskTheKeeper(BeaconId: #theBeacon)` has been sent from node `one`
- **And** node `two` has stopped, and node `one` has started its slot
- **When** the keeper of the beacon `#theBeacon` answers on node `one`, with the request's token, that they see `a ship`
- **Then** the keeper is told `Accepted`
- **And** the messages of the beacon `#theBeacon` were handled on nodes `two, two, one`, in that order
- **And** the beacon `#theBeacon` has written down that its keeper saw `a ship`

<sup>Specification: <a href='https://github.com/JasperFx/wolverine/blob/main/src/Testing/ActorTests/Specs/TwoNodes/answering_a_request_from_another_node.cs' title='Specification source'>answering_a_request_from_another_node.cs</a></sup>
<!-- endSpec -->
:::

#### Pushing Changes to Browsers, and Answers from Outside <Badge type="tip" text="7.5" /> {#recipes}

<!-- Jeremy to review -->
Two more things are built from what's on this page. Both are written up, with samples that run, in [Actor Recipes](/guide/durability/actor-recipes):

* [Following an actor from a browser](/guide/durability/actor-recipes#following-an-actor-from-a-browser) or a mobile
  app without polling. The actor publishes its change as a cascaded message to a SignalR group named for the actor, and
  the [progress of a long-running step](/guide/durability/actor-recipes#the-progress-of-a-long-running-step) reaches the
  client that started it the same way
* [Callback tokens](/guide/durability/actor-recipes#callback-tokens): an HTTP endpoint around a
  [reply token](#answering-a-request-from-outside-wolverine), for a person approving something or a payment provider's
  webhook

## What Actors Don't Do (Yet)

* Request/reply between actors with `InvokeAsync()` doesn't go through a mailbox. It runs against its own copy
  of the actor loaded from storage, as described in [How the State Is Kept](#how-the-state-is-kept), so it can't
  deadlock and it doesn't wait its turn either. When the calls form a cycle, though, the first actor's message fails
  its version check and ends up dead-lettered. Send messages between actors instead,
  [ask one through its mailbox](#asking-an-actor-through-its-mailbox), or use
  [request, then continue](#request-then-continue)
* Neither the application's execution timeout nor the timeout you pass to `InvokeAsync()` applies
  to an invoked actor message: it runs right there, inline, to the end. The same is true of any inline invoke. Put a
  timeout inside the handler, with a `CancellationToken`, if it needs one
* There are no read-only handlers that run beside an actor's mailbox
* A message type handled by an actor can't also be handled by anything else
* There are no streams and no supervision trees. Publish messages (or use a Marten
  subscription, or SignalR) where you'd use a stream, and Wolverine's error handling policies per message where you'd
  use a supervisor. See [What's Not Here](/introduction/from-orleans-and-akka#what-s-not-here) for more

What `InvokeAsync()` does with an actor's message, as specifications:

<!-- spec: Invoking a message for an actor -->
**Rule: InvokeAsync() runs an actor's message against a copy of the actor it loads from storage, not the copy the actor's slot holds in memory**

*an invoked message runs against its own copy from storage*

- **Given** `InstallGauge(GaugeId: #theGauge)` has already been received
- **And** `RecordPressure(GaugeId: #theGauge, Value: 20.5)` has already been received
- **When** `NoteLastSeen(GaugeId: #theGauge)` is invoked
- **Then** the invoke succeeds
- **And** the gauge `#theGauge` wrote down `nothing` as the pressure it last saw

**Rule: What an invoked message changes is saved with the actor's state**

*what an invoked message changes is saved*

- **Given** `InstallGauge(GaugeId: #theGauge)` has already been received
- **And** `RecordPressure(GaugeId: #theGauge, Value: 20.5)` has already been received
- **When** `RecordPressure(GaugeId: #theGauge, Value: 21)` is invoked
- **Then** the invoke succeeds
- **And** the gauge `#theGauge` has stored the pressures `20.5, 21.0`

**Rule: An invoked message never waits in a mailbox: it runs at once, even while the actor is handling a message from its mailbox**

*an invoke does not wait behind the actors mailbox*

- **Given** `InstallGauge(GaugeId: #theGauge)` has already been received
- **And** the gauge `#theGauge` is in the middle of a RecordPressureSlowly of `20.5` from its mailbox
- **When** `RecordPressure(GaugeId: #theGauge, Value: 21)` is invoked
- **Then** the invoke succeeds
- **And** the gauge `#theGauge` has stored the pressures `21.0`
- **And** the gauge `#theGauge` is still in the middle of its RecordPressureSlowly

**Rule: An actor's handler can invoke a message for another actor in its own slot, and does not wait for that actor's mailbox**

*an actor invokes another actor in its own slot*

- **Given** `InstallGauge(GaugeId: #theGauge)` has already been received
- **And** `InstallGauge(GaugeId: #theOtherGauge)` has already been received
- **And** the gauges `#theGauge` and `#theOtherGauge` live in the same slot
- **When** `RelayPressure(GaugeId: #theGauge, To: #theOtherGauge, Value: 21)` is received
- **Then** the gauge `#theOtherGauge` has stored the pressures `21.0`
- **And** the gauge `#theGauge` has relayed `1` pressure(s)

**Rule: Two actors that invoke each other do not deadlock: the first actor's message fails the version check, is tried once more, and is dead-lettered**

*two actors that invoke each other do not deadlock*

- **Given** `InstallGauge(GaugeId: #theGauge)` has already been received
- **And** `InstallGauge(GaugeId: #theOtherGauge)` has already been received
- **When** `Ping(GaugeId: #theGauge, Other: #theOtherGauge)` is received
- **Then** `Ping` is attempted `2` times
- **And** `Ping` is dead-lettered for `SagaConcurrencyException`
- **And** the gauge `#theGauge` has stored `0` ping(s), `0` pong(s) and `2` echo(es)
- **And** the gauge `#theOtherGauge` has stored `0` ping(s), `2` pong(s) and `0` echo(es)

**Rule: Two overlapping invokes for one actor both succeed: the one that loses the version check runs again against a fresh load**

*two overlapping invokes both succeed*

- **Given** `InstallGauge(GaugeId: #theGauge)` has already been received
- **When** RecordPressureSlowly messages of `21` and `21.5` are invoked for the gauge `#theGauge` at the same time, and both have loaded the gauge before either records its pressure
- **Then** both invokes succeed
- **And** the RecordPressureSlowly handler of the gauge `#theGauge` ran `3` times
- **And** the gauge `#theGauge` has stored the pressures `21.0, 21.5`, in either order

<sup>Specification: <a href='https://github.com/JasperFx/wolverine/blob/main/src/Testing/ActorTests/Specs/invoking_an_actors_message.cs' title='Specification source'>invoking_an_actors_message.cs</a></sup>
<!-- endSpec -->

<!-- spec: An invoked message for an actor, and timeouts -->
**Rule: The application's execution timeout does not apply to an invoked message for an actor**

*an invoke outlasts the execution timeout*

- **Given** `InstallGauge(GaugeId: #theGauge)` has already been received
- **When** `RecordPressureAfter(GaugeId: #theGauge, Value: 21, Milliseconds: 2000)` is invoked
- **Then** the invoke succeeds
- **And** the invoke took at least `2 seconds`
- **And** the gauge `#theGauge` has stored the pressures `21.0`

**Rule: The timeout given to InvokeAsync() is ignored for an actor's message**

*an invoke outlasts the timeout it was given*

- **Given** `InstallGauge(GaugeId: #theGauge)` has already been received
- **When** `RecordPressureAfter(GaugeId: #theGauge, Value: 21, Milliseconds: 2000)` is invoked with a timeout of `1 second`
- **Then** the invoke succeeds
- **And** the invoke took at least `2 seconds`
- **And** the gauge `#theGauge` has stored the pressures `21.0`

<sup>Specification: <a href='https://github.com/JasperFx/wolverine/blob/main/src/Testing/ActorTests/Specs/invoking_an_actors_message.cs' title='Specification source'>invoking_an_actors_message.cs</a></sup>
<!-- endSpec -->
