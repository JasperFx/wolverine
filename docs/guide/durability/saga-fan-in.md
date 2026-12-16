# Fan-Out, Fan-In and Sizing <Badge type="tip" text="7.0" />

<!-- Jeremy to review -->
Fan-out and fan-in is the shape where a saga sends out a pile of work at once, say one message per file to back up,
then waits for every one of the replies before it moves on. The fan-out half is trivial: return an `OutgoingMessages`
with one message per item. The fan-in half is where you have to think a little, because all of those replies come back
for the *same* saga at roughly the same time, and each one wants to load, change and save the same saga state.

This page covers three things:

1. Keeping the replies from fighting over the saga
2. The bookkeeping: the pending set, duplicate replies and an empty fan-out
3. How big a fan-out one saga should take on, and what to do past that

The [Fan-Out / Fan-In sample](https://github.com/JasperFx/CritterStackSamples/tree/main/SagasVsDurableWorkflows/SagaWorkflows/FanOutFanIn)
in CritterStackSamples is the code behind most of this page. It's Durable Functions' "cloud backup" sample rebuilt as
a Wolverine saga.

## Keeping the replies from fighting

<!-- Jeremy to review -->
Every reply for one saga loads the same saga, changes it and saves it. If two replies run at the same time, one of
them saves over the other's change. The optimistic concurrency check (`IRevisioned` on Marten, Polecat or Fisher, and
always on for the lightweight saga tables) catches that and throws a `ConcurrencyException`, and you *can* retry the
loser. That's fine when conflicts are rare. With a real fan-in they aren't rare at all: when we rebuilt the backup
sample with 25 files and leaned on `IRevisioned` plus a `RetryWithCooldown`, 8 and then 9 of the 25 replies used up
their retries and were dead lettered, and the backup never finished.

The real fix is to stop the replies for one saga from running at the same time in the first place. There are two ways
to do that.

### Make the saga an actor

<!-- Jeremy to review -->
In Wolverine 7.0 the simplest answer is an [actor](/guide/durability/actors). An actor is a saga that Wolverine runs on
exactly one node, in a mailbox of its own, one message at a time. You write it exactly like any other saga, but derive
from `Actor` instead of `Saga`, name it with `[Actor]`, and turn actors on with `UseActors()`:

<!-- snippet: sample_fan_in_actor_configuration -->
<a id='snippet-sample_fan_in_actor_configuration'></a>
```cs
opts.Services.AddMarten(m =>
{
    m.Connection(Servers.PostgresConnectionString);
    m.DatabaseSchemaName = Schema;
}).IntegrateWithWolverine(x => x.TransportSchemaName = $"{Schema}_queues");

// The backup actors live on four slots. Each slot belongs to one node at a time,
// and each actor in it has a mailbox of its own
opts.UseActors(actors => actors.GlobalPartitioned(t => t.UseShardedPostgresqlQueues("backups", 4)));

// A file that can't be read isn't worth retrying
opts.OnException<IOException>().MoveToErrorQueue();
```
<sup><a href='https://github.com/JasperFx/wolverine/blob/main/src/Testing/ActorTests/Marten/fan_in_actor_5666.cs#L36-L51' title='Snippet source file'>snippet source</a> | <a href='#snippet-sample_fan_in_actor_configuration' title='Start of snippet'>anchor</a></sup>
<!-- endSnippet -->

Here's the backup as an actor. There is nothing in it, and nothing in the configuration above, about concurrency:

<!-- snippet: sample_fan_in_actor -->
<a id='snippet-sample_fan_in_actor'></a>
```cs
public record BackUpFolder([property: SagaIdentity] Guid BackupId, string[] Files);

// The work for one file, done by an ordinary handler wherever it runs
public record CopyFile(Guid BackupId, string Path);

// The reply, back to the actor that asked
public record FileCopied([property: SagaIdentity] Guid BackupId, string Path, long Bytes);

public record FolderBackedUp(Guid BackupId, int FilesCopied, long TotalBytes, string[] Failed);

// An actor is a saga with a mailbox: Wolverine runs this backup's messages one at a time, on the one
// node that owns it, so the replies below never race each other for the saga document
[Actor("backup")]
[WolverineIgnore] // Only so the other hosts in this test assembly, which don't use actors, still start
public class BackupActor : Actor, IRevisioned
{
    public Guid Id { get; set; }

    // The pending set. Removing a path as its reply arrives also makes a duplicate reply harmless
    public List<string> Pending { get; set; } = [];
    public List<string> Failed { get; set; } = [];
    public int FilesCopied { get; set; }
    public long TotalBytes { get; set; }

    public static (BackupActor, OutgoingMessages) Start(BackUpFolder command)
    {
        var backup = new BackupActor { Id = command.BackupId, Pending = [..command.Files] };

        // Fan out: one message per file
        var messages = new OutgoingMessages();
        messages.AddRange(command.Files.Select(file => new CopyFile(command.BackupId, file)));

        // Nothing will ever reply to an empty folder, so finish now
        if (command.Files.Length == 0) messages.Add(backup.finishWhenDone()!);

        return (backup, messages);
    }

    // Fan in
    public FolderBackedUp? Handle(FileCopied copied)
    {
        if (!Pending.Remove(copied.Path)) return null;

        FilesCopied++;
        TotalBytes += copied.Bytes;
        return finishWhenDone();
    }

    // A copy that failed for good comes back as its fault, into the same mailbox
    public FolderBackedUp? Handle(Fault<CopyFile> fault)
    {
        if (!Pending.Remove(fault.Message.Path)) return null;

        Failed.Add(fault.Message.Path);
        return finishWhenDone();
    }

    private FolderBackedUp? finishWhenDone()
    {
        if (Pending.Count > 0) return null;

        MarkCompleted();
        return new FolderBackedUp(Id, FilesCopied, TotalBytes, [..Failed]);
    }
}
```
<sup><a href='https://github.com/JasperFx/wolverine/blob/main/src/Testing/ActorTests/Marten/fan_in_actor_5666.cs#L114-L182' title='Snippet source file'>snippet source</a> | <a href='#snippet-sample_fan_in_actor' title='Start of snippet'>anchor</a></sup>
<!-- endSnippet -->

Every `FileCopied` for one backup lands in that backup's own mailbox and runs one after the other, so there's nothing
to retry. Different backups still run in parallel, in their own mailboxes, spread over the slots and the nodes that own
them. The copies themselves are ordinary messages to an ordinary handler, so they run in parallel wherever that handler
runs. The 25 file test that broke the `IRevisioned` approach passes as an actor with no retry policy at all.

<!-- Jeremy to review -->
An actor hears about a failed step without `opts.PublishFaultEvents()` <Badge type="tip" text="7.0" />: like any saga,
an actor with a `Handle(Fault<T>)` or `Compensate(T, ...)` method asks for the fault of every `T` it sends. See
[Hearing About Failed Steps](/guide/durability/sagas#hearing-about-failed-steps).

Reach for an actor when the saga is mostly a coordinator that hears back from a lot of parallel work: a fan-in, or the [agent loop](/guide/durability/saga-patterns#an-agent-loop) waiting on
parallel tool calls. See [Actors](/guide/durability/actors) for the rest of what an actor gets you, including keeping
the saga in memory between messages.

### Partition the replies by saga id

<!-- Jeremy to review -->
If the saga isn't an actor, route its replies through
[partitioned sequential messaging](/guide/messaging/partitioning) grouped by the saga's identity. Wolverine then
handles the replies for one saga one at a time, and the replies for different sagas in parallel.

`UseInferredMessageGrouping()` tells Wolverine to work out the group id from the saga identity on each message. A reply
or a `Fault<T>` that has no saga identity member of its own is grouped by the saga-id header Wolverine stamps on the
envelope, so it lands with the rest of its saga's messages. On a single node, partitioned local queues are enough:

<!-- snippet: sample_fan_in_partitioned_local_queues -->
<a id='snippet-sample_fan_in_partitioned_local_queues'></a>
```cs
// Fan-in. Many replies for one saga at once would mostly lose that concurrency check, over and over.
// Instead, send the replies through partitioned local queues grouped by saga id: the replies for one saga
// are handled one at a time, and different sagas still run in parallel
opts.MessagePartitioning
    .UseInferredMessageGrouping()
    .PublishToPartitionedLocalMessaging("fan-in", 4, topology =>
    {
        topology.Message<FanOutFanIn.FileBackedUp>();
        topology.Message<AgentLoop.ToolFinished>();
        topology.ConfigureQueues(queue => queue.UseDurableInbox());
    });
```
<sup><a href='https://github.com/JasperFx/wolverine/blob/main/src/Samples/DocumentationSamples/SagaWorkflows/SagaWorkflowsHost.cs#L53-L67' title='Snippet source file'>snippet source</a> | <a href='#snippet-sample_fan_in_partitioned_local_queues' title='Start of snippet'>anchor</a></sup>
<!-- endSnippet -->

In a cluster, two nodes could still handle replies for the same saga at the same time. Use
[global partitioning](/guide/messaging/partitioning#global-partitioning) instead, so that each partition belongs to one
node at a time and every reply for a saga goes to the node that owns its partition:

<!-- snippet: sample_fan_in_global_partitioning -->
<a id='snippet-sample_fan_in_global_partitioning'></a>
```cs
// Fan-in across several nodes. Each of the four "fan-in" queues in PostgreSQL is owned by one node
// at a time, and a reply goes to the node that owns its saga's queue. On that node it waits in a
// local queue, one at a time per saga, exactly like the single node version above
opts.MessagePartitioning
    .UseInferredMessageGrouping()
    .GlobalPartitioned(topology =>
    {
        topology.UseShardedPostgresqlQueues("fan-in", 4);

        topology.Message<FanOutFanIn.FileBackedUp>();
        topology.Message<AgentLoop.ToolFinished>();
    });
```
<sup><a href='https://github.com/JasperFx/wolverine/blob/main/src/Samples/DocumentationSamples/SagaWorkflows/SagaWorkflowsHost.cs#L87-L102' title='Snippet source file'>snippet source</a> | <a href='#snippet-sample_fan_in_global_partitioning' title='Start of snippet'>anchor</a></sup>
<!-- endSnippet -->

Any transport's sharded queues work there (`UseShardedRabbitQueues()`, `UseShardedAzureServiceBusQueues()` and the
rest); PostgreSQL and SQL Server queues need no broker at all.

You do have to name each reply type in the topology, and that is configured away from the saga itself. That's the one
real downside compared to an actor. Keep `IRevisioned` and the `ConcurrencyException` retry policy as well, as a
safety net for anything that reaches the saga outside the topology: the
[Combining Strategies](/guide/durability/sagas#combining-strategies) section of the saga guide explains how the two fit
together.

### Which one?

<!-- Jeremy to review -->
| | Actor | Partitioned replies |
|---|---|---|
| Where you configure it | On the saga type, plus `UseActors()` once | A topology listing every reply type, away from the saga |
| One message at a time for one saga | Always, for every message the saga handles | Only for the message types in the topology |
| Across a cluster | Yes, an actor lives on one node | Only with `GlobalPartitioned()` |
| Saga kept in memory between messages | Yes | No |
| What it needs | `WolverineFx.Actors`, and a durability mode with node coordination | Nothing beyond the partitioning rules |

If the saga is new, start with an actor. If you already have the saga and just need its fan-in to stop fighting, the
partitioned replies are a smaller change.

## The bookkeeping

<!-- Jeremy to review -->
Here's the ordinary saga version of the backup from the sample, with the parts that matter for any fan-in:

<!-- snippet: sample_fan_in_backup_saga -->
<a id='snippet-sample_fan_in_backup_saga'></a>
```cs
public record BackupDirectory(Guid BackupId, string RootDirectory);

public record BackupFile(Guid BackupId, string Path);
public record FileBackedUp(Guid BackupId, string Path, long Bytes);

public record BackupCompleted(Guid BackupId, int FilesCopied, long TotalBytes, string[] Failed);

public class Backup : Saga, IRevisioned
{
    public Guid Id { get; set; }

    // Every reply for this backup lands on the same document. IRevisioned turns a lost update into a
    // ConcurrencyException, which Program.cs retries. Saga.Version is the revision (Wolverine 7 refuses
    // a saga that declares its own), so nothing more is needed here.

    // What a workflow tool keeps as a list of pending tasks. Removing a path as its reply arrives also makes a
    // duplicate reply harmless
    public List<string> Pending { get; set; } = [];
    public List<string> Failed { get; set; } = [];
    public int FilesCopied { get; set; }
    public long TotalBytes { get; set; }

    // The listing is the first activity; doing it here is fine because it is a read, safe to repeat on a retry
    public static (Backup, OutgoingMessages) Start(BackupDirectory command, BackupStorage storage)
    {
        var files = storage.List(command.RootDirectory);
        var backup = new Backup { Id = command.BackupId, Pending = [..files] };

        // Fan out: one message per file, processed in parallel by BackupFileHandler wherever it runs
        var messages = new OutgoingMessages();
        messages.AddRange(files.Select(file => new BackupFile(command.BackupId, file)));

        // Task.WhenAll over nothing finishes at once. Here nothing would ever reply, so say so now
        if (files.Length == 0) messages.Add(backup.finishWhenDone()!);

        return (backup, messages);
    }

    // Fan in
    public BackupCompleted? Handle(FileBackedUp copied)
    {
        if (!Pending.Remove(copied.Path)) return null;

        FilesCopied++;
        TotalBytes += copied.Bytes;
        return finishWhenDone();
    }

    // A file that could not be copied after its retries comes back as its Fault<T> (Wolverine asks for it because
    // this method exists). Durable Functions would fail the whole orchestration at Task.WhenAll; this carries on
    public BackupCompleted? Handle(Fault<BackupFile> fault)
    {
        if (!Pending.Remove(fault.Message.Path)) return null;

        Failed.Add(fault.Message.Path);
        return finishWhenDone();
    }

    private BackupCompleted? finishWhenDone()
    {
        if (Pending.Count > 0) return null;

        MarkCompleted();
        return new BackupCompleted(Id, FilesCopied, TotalBytes, [..Failed]);
    }
}
```
<sup><a href='https://github.com/JasperFx/wolverine/blob/main/src/Samples/DocumentationSamples/SagaWorkflows/Backup.cs#L17-L84' title='Snippet source file'>snippet source</a> | <a href='#snippet-sample_fan_in_backup_saga' title='Start of snippet'>anchor</a></sup>
<!-- endSnippet -->

**The pending set.** The saga remembers what it's still waiting for, here the paths of the files it hasn't heard back
about. Each reply removes its own item, and the saga finishes when the set is empty. Counting replies against an
expected total also works, until the same reply arrives twice.

**Duplicate replies.** Messaging is at-least-once, so a reply can show up twice. Because the pending set has to hold
the item for its reply to count, `if (!Pending.Remove(copied.Path)) return null;` makes a duplicate harmless. Remove the
item first, then count it.

**Failed branches.** A copy that fails for good comes back as its `Fault<BackupFile>`, because the saga declares a
`Handle(Fault<BackupFile>)` (see [Hearing About Failed Steps](/guide/durability/sagas#hearing-about-failed-steps)).
It takes the item out of the pending set just like a success does, so one bad file can't stall the whole backup. A
`Compensate(BackupFile, ...)` method works the same way, if you'd rather think of it as compensation.

**An empty fan-out.** If there's nothing to fan out, nothing will ever reply, and a saga that waits for the last reply
waits forever. `Start` has to notice that itself and finish straight away, as the `files.Length == 0` check does.
(`Task.WhenAll` over an empty list in a workflow tool just returns, which is why this one is easy to miss.)

**Stragglers.** If a reply might never come at all, say from a system that drops requests now and then, schedule a
[timeout message](/guide/durability/sagas#timeout-messages) in `Start` and finish with whatever has arrived when it
fires, as the [scatter-gather](/guide/durability/sagas#scatter-gather-pattern) example does.

## Sizing

<!-- Jeremy to review -->
Every reply rewrites the whole saga. With a document saga, that's the whole document, so a saga that keeps a list of
10,000 pending paths writes that list 10,000 times as the replies come in: O(N²) bytes for N items. A few hundred
items is nothing to worry about. Past a few thousand, change the shape:

**Keep counters, not lists.** If you don't need to know *which* items are outstanding, keep `Expected`, `Succeeded` and
`Failed` counts instead of lists of items. The saga stays the same small size however big the fan-out is. You give up
the pending set's protection against duplicate replies, so make the reply's handler idempotent some other way, or
accept that a duplicate is counted twice. [Idempotent handlers](/guide/durability/idempotency) on the work messages
keep duplicates from being sent back in the first place.

**Split it into child sagas.** Break the work into chunks of a few hundred items each, give each chunk a saga of its
own, and have the parent wait for the chunks instead of for the items. [Parent and child sagas](/guide/durability/saga-children)
do the bookkeeping: `StartChild<TChild>()` per chunk, one report per chunk back to the parent, and cancelling the whole
thing is one `CancelChildren()`.

**Record results somewhere else.** If you need per-item results, write them to their own table or documents from the
handler that does the work, and let the saga track only progress. The saga doesn't have to be the place the results
live.

**Consider an actor with stepped work.** For something like "process every row of this million row file", a fan-out
may not be the right shape at all. An actor can work through the input a chunk per message and send itself the next
step, with its cursor saved in the same transaction as each chunk's work. See
[Long-Running Work](/guide/durability/actors#long-running-work) in the actors guide.

An event-sourced saga appends a small event for each reply rather than rewriting itself, but Wolverine keeps an inline
snapshot of it, and that snapshot is rewritten on every append. The same advice about the size of the state applies.
