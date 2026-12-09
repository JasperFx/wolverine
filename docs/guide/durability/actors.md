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

## Turning Actors On

<!-- Jeremy to review -->
Actors ship in their own NuGet package, `WolverineFx.Actors`, which brings in the `Actor` and `EventSourcedActor`
base classes, `IActorRegistry` and the `UseActors()` extension method:

```bash
dotnet add package WolverineFx.Actors
```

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
<sup><a href='https://github.com/JasperFx/wolverine/blob/main/src/Samples/DocumentationSamples/ActorSamples.cs#L21-L55' title='Snippet source file'>snippet source</a> | <a href='#snippet-sample_using_actors' title='Start of snippet'>anchor</a></sup>
<!-- endSnippet -->

<!-- Jeremy to review -->
The actor topology is an ordinary global partitioned topology, so anything that works there works here: PostgreSQL or
SQL Server queues as in the sample above, or Rabbit MQ, Amazon SQS, Azure Service Bus, Kafka and the rest through their
own `UseSharded...()` methods. Wolverine adds every message type your actors handle to it for you.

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
* `UseActors()` adds two tables to your main message store, `wolverine_actors` and `wolverine_actor_reminders`, on
  PostgreSQL and SQL Server. Applications that don't use actors get no schema change at all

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
<sup><a href='https://github.com/JasperFx/wolverine/blob/main/src/Samples/DocumentationSamples/ActorSamples.cs#L103-L147' title='Snippet source file'>snippet source</a> | <a href='#snippet-sample_device_actor' title='Start of snippet'>anchor</a></sup>
<!-- endSnippet -->

Everything else is the [saga](/guide/durability/sagas) you already know: the actor's identity comes from the message
with the same conventions, `NotFound` methods handle messages for an actor that doesn't exist, and `MarkCompleted()`
ends the actor. Sending a message to an actor is just sending a message:

```cs
await bus.SendAsync(new DeviceReading(deviceId, 21.5));
```

Wolverine works out which actor the message is for, stamps the actor's identity on the envelope and sends it to the
slot that owns that actor.

## Identity and Placement

Every actor has a Uri identity, `actor://{name}/{id}`, or `actor://{name}/{tenant}/{id}` for an actor that belongs to a
tenant. The same id in two different tenants is two different actors.

The actor's slot is a hash of that whole identity, so a tenant's actors spread out over the whole cluster. If you'd
rather keep all of a tenant's actors on the same node (each one still in its own mailbox), opt in with
`[Actor("device", TenantPlacement = true)]`.

::: warning
An actor's slot has to depend only on its identity, or two nodes could load the same actor. Wolverine sets the
`GroupId` of every message to an actor itself, and refuses a message to an actor that was sent with a different
`GroupId` of its own.
:::

## How the State Is Kept

The first message for an actor loads it from storage like any saga. After that, the node that owns the actor keeps it
in memory, and the next message runs against that copy. The state is still saved on every message, so the database
always has the latest state.

The saga storage's optimistic concurrency check is what keeps two copies of one actor from ever overwriting each
other. That's why Wolverine refuses an actor type at startup if its storage doesn't have one:

* The lightweight saga tables for PostgreSQL and SQL Server always check the saga's version
* A Marten, Polecat or Fisher document actor must implement `JasperFx.IRevisioned`
* An [actor stored through EF Core](#actors-in-ef-core) must have a concurrency token mapped on its entity type, such as
  `Version` with `.IsConcurrencyToken()` <Badge type="tip" text="7.0" />
* An [event-sourced actor](#event-sourced-actors) always checks its stream version

If a message for an actor fails for any reason, Wolverine throws away the copy in memory, and the retry (or the next
message) loads the actor from the database again. If something outside the actor's mailbox changed the actor, the
version check fails, the stale copy is thrown away, and Wolverine retries the message once against a fresh load.

::: tip
`InvokeAsync()` on a message for an actor still works, but it runs right there and then, outside the actor's
mailbox. Send messages to actors instead.
:::

When a slot moves to another node, the old owner stops taking messages, waits for the running messages to finish (up
to `DurabilitySettings.DrainTimeout`), forgets every actor in that slot, and only then lets the slot go.

<!-- Jeremy to review -->
If a handler is still running when the drain gives up, the new owner may already be running the same actor. The old
handler's save then fails the version check, its copy is thrown away, and its message is retried against the state
the new owner saved, so the actor's messages are still applied exactly once to its state.

## The Registry

Wolverine records every actor in the `wolverine_actors` table right after its first successful message. When a slot
starts on a node, that node loads the slot's registered actors into memory in the background, and an actor that
hasn't been loaded yet is loaded by its next message.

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
<sup><a href='https://github.com/JasperFx/wolverine/blob/main/src/Samples/DocumentationSamples/ActorSamples.cs#L60-L75' title='Snippet source file'>snippet source</a> | <a href='#snippet-sample_actor_registry_usage' title='Start of snippet'>anchor</a></sup>
<!-- endSnippet -->

The controls answer with an `ActorControlResult` that says what actually happened: `Accepted`, `NotFound`,
`AlreadyCompleted`, `UnknownActorType` or `Refused`. `StopAsync()` puts a stop message in the actor's own mailbox, so
the actor never stops halfway through its own work.

By default every registered actor stays in memory. An idle timeout (`ForActor<T>(x => x.IdleTimeout = ...)`, above)
passivates actors of that type after they've sat idle that long. A passivated actor stays registered, its reminders keep
firing, and its next message loads it again.

You can also declare well-known actors by the message that starts them. Each one is started once, however many nodes
start at the same time, and once it completes it never runs again:

```cs
actors.Declare(new StartBackfill("orders"));
```

## Reminders

A reminder wakes an actor up later by putting a message in its own mailbox. Reminders are durable, they always fire on
the node that owns the actor, and moving a reminder forward is written in the same transaction as the actor's state, so
a reminder can't fire without its effect being saved.

The `DeviceActor` above shows both kinds. `[ActorReminder]` declares a recurring reminder on the actor type, and every
actor of that type gets it when it's created. Inside a handler, `ScheduleReminder()` schedules a one-time reminder, a
reminder that repeats at an interval, or one on a cron schedule, and `CancelReminder()` cancels one by name. Scheduling
a reminder under a name that's already used replaces it, which is exactly what "push this device's 'went quiet' check
back another 15 minutes" needs. `IActorRegistry.RemindersAsync(actor)` lists an actor's reminders.

If your whole cluster was down when a reminder came due, it fires once when its actor's slot starts again, not once for
every occurrence it missed. A reminder whose message fails is tried again after `ReminderRetryDelay`, and completing an
actor deletes its reminders. Plain scheduled messages and saga `TimeoutMessage`s work for actors exactly as they do for
any saga.

## Event-Sourced Actors

Derive from `EventSourcedActor` instead to keep the actor's state as its own event stream in Marten, Polecat or Fisher.
It's an [event-sourced saga](/guide/durability/event-sourced-sagas) with all the same conventions, plus everything an
actor gets: its own mailbox on its own node, the registry and reminders. The stream version is the fence.

<!-- Jeremy to review -->
An event-sourced actor stays in memory between messages too. Wolverine plugs the actor's slot into the event store's
own write cache for `FetchForWriting`, the one Marten, Polecat and Fisher share. When a message for the actor runs,
the store is handed the copy the slot keeps in memory, so it reads only the stream's version and not the snapshot.
After a successful commit the store hands the copy back, brought forward past the events the message appended.

The first message after the actor's slot starts on a node loads it from the store, and so does the next message after
any failure, because a copy is only handed back after a commit. The version check on every append is still there,
so an event appended to the actor's stream from outside the actor is never missed: the next message sees it.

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
<sup><a href='https://github.com/JasperFx/wolverine/blob/main/src/Samples/DocumentationSamples/ActorSamples.cs#L150-L204' title='Snippet source file'>snippet source</a> | <a href='#snippet-sample_stepped_import_actor' title='Start of snippet'>anchor</a></sup>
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
<sup><a href='https://github.com/JasperFx/wolverine/blob/main/src/Samples/DocumentationSamples/ActorSamples.cs#L207-L237' title='Snippet source file'>snippet source</a> | <a href='#snippet-sample_long_running_step' title='Start of snippet'>anchor</a></sup>
<!-- endSnippet -->

`IActorRegistry.CancelStepAsync(actor)` cancels the running step right away, because a "please stop" message would just
wait in the mailbox behind the step it's trying to stop. `IActorRegistry.ProgressOf(actor)` gives you the latest
`ActorProgress`, and any `IActorProgressObserver` you register in the container is told when a step starts, makes
progress, completes, fails or is cancelled.

Make each run of a job its own actor (say, `actor://import/{runId}`), so a dry run and the real run never collide. For
heavy work, give the actor type slots of its own with only one actor running in each, as `ImportActor` gets in the
configuration at the top of this page. Pinning one actor to one node isn't supported, so an import should read its
file from shared storage, not from one node's local disk.

## Actors in EF Core <Badge type="tip" text="7.0" />

<!-- Jeremy to review -->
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
<sup><a href='https://github.com/JasperFx/wolverine/blob/main/src/Testing/ActorTests/EfCore/efcore_actors_6355.cs#L219-L268' title='Snippet source file'>snippet source</a> | <a href='#snippet-sample_efcore_actor_dbcontext' title='Start of snippet'>anchor</a></sup>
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
<sup><a href='https://github.com/JasperFx/wolverine/blob/main/src/Testing/ActorTests/EfCore/efcore_actors_6355.cs#L270-L307' title='Snippet source file'>snippet source</a> | <a href='#snippet-sample_efcore_stepped_import_actor' title='Start of snippet'>anchor</a></sup>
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
* An event-sourced actor can't be stored through EF Core, because EF Core has no event store

## Keeping Completed Actors

A completed actor's registry row is deleted, except for a declared actor, which keeps a `Completed` row so it never runs
again. `KeepCompletedFor` keeps the rows of completed actors of a type for a while, say as a history of runs, and each
slot purges its own expired rows. An actor type that keeps its completed saga state with `[RetainWhenCompleted]` keeps
its registry rows for as long.

## Describing Actor Types <Badge type="tip" text="7.0" />

<!-- Jeremy to review -->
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
| `IdleTimeout`       | How long an idle actor stays in memory before it's passivated, or null to keep it                                       |
| `KeepCompletedFor`  | How long a completed actor's registry row is kept, or null when it's deleted right away                                 |
| `Topology`          | The topology's `Name`, its `SlotCount`, `HasOwnSlots` for a type with slots of its own, `MaxConcurrentActorsPerSlot`, and the Uri of each slot's endpoint in `SlotEndpoints` |
| `Reminders`         | Each `[ActorReminder]`: its `Name`, `MessageType`, and its `Interval` or `Cron`                                          |
| `StepMessages`      | The message types whose handler takes an `ActorStep`, so the actors that report progress and accept `CancelStepAsync()` |
| `Declared`          | Each well-known actor from `Declare()`: the `MessageType` that starts it and the `Identity` of the actor it starts       |

Message types are reported as type descriptors, like the rest of the saga descriptor, so the capabilities serialize to
JSON and travel to a console that isn't running in the same process.

## What Actors Don't Do (Yet)

* Request/reply between actors with `InvokeAsync()` can deadlock when the two actors share a slot or the calls form a
  cycle. Send messages between actors instead
* There are no read-only handlers that run beside an actor's mailbox
* A message type handled by an actor can't also be handled by anything else
