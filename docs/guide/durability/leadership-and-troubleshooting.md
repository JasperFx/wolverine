# Troubleshooting and Leadership Election

::: info
The main reason to care about this topic is to be able to troubleshoot why messages left stranded by a failed node
are not being recovered in a timely manner
:::

For some technical background, the Wolverine transactional inbox today works through a process of [leadership election](https://en.wikipedia.org/wiki/Leader_election), where only one node 
at any one time is the leader. The recovery of messages from dormant nodes that shut down somehow before they could
finish sending their outgoing or processing all their incoming messages is done through a persistent background agent
assigned to one node by the leader node. 

Long story short, if the message recovery isn't happening very quickly, it's likely some kind of issue with the leadership
election failing to start or to fail over from the previous leader dropping off. 

::: tip
There is no harm in deleting rows from this table. It is strictly a log
:::

There is a table in the relational message stores (PostgreSQL, SQL Server, MySQL, SQLite, and Oracle) called `wolverine_node_records`
that just has a record of detected events relevant to the leader election. All of this information is also logged
through the standard .Net `ILogger`, but it might be easier to understand the data in this table. 

Next, check the `wolverine_nodes` and `wolverine_node_assignments` to see where Wolverine thinks all of the running
agents are across the active nodes. The actual leadership agent is `wolverine://leader`, and you can spot the current
leader by the matching row in the `wolverine_node_assignments` table that refers to the "leader" agent. 

If you are frequently stopping and starting a local process -- especially if you are doing that through a debugger -- you
may want to utilize the `Solo` durability mode explained below:

::: tip
Running on PostgreSQL and seeing frequent **"Lost advisory-lock connection"**, **"stepping down from leadership"**, or **"Detected duplicate agent wolverine://leader/"** log lines in a steady-state cluster? The leader election itself is healthy -- it's detecting and recovering from server-side session loss correctly -- but the underlying database connection is being dropped by something in the network path (managed-PG idle eviction, k8s service mesh, NAT/conntrack, connection pooler in transaction-pooling mode, etc.). See [Connection Stability for Leader Election](postgresql#connection-stability-for-leader-election) for the configuration knobs that fix it.
:::


::: tip
To keep the durability agents, listeners or projections off some of your nodes -- an HTTP-only tier, say -- see
[Node Roles](/guide/durability/node-roles).
:::

## A Node Joining the Cluster <Badge type="tip" text="7.4.3" />

A `Balanced` node registers itself in `wolverine_nodes` before its listeners start, so the node number it stamps on
messages already exists. That row also names the node's control queue, and the leader can send the node a command to
start an agent as soon as it sees the row. With a broker control queue (Rabbit MQ, Azure Service Bus or Amazon SQS
through `EnableWolverineControlQueues()`), the queue did not exist yet at that point: Rabbit MQ dropped the command
without an error, and the agent ran nowhere until the leader gave up waiting on it, five minutes later by default
(`Durability.AgentProgressStallTimeout`). Most likely to happen when a node joins while its broker connection is slow.

Since 7.4.3 a node connects to the broker that holds its control queue and creates that queue first, then registers,
then starts its listeners. The Rabbit MQ control queue is declared then even without `AutoProvision()`, as its
listener always declared it anyway. The database control queues need none of this, because their table exists before
the node registers.

## A Start Command That Gets Lost <Badge type="tip" text="7.5" /> {#a-start-command-that-gets-lost}

<!-- Jeremy to review -->
The leader starts an agent on another node by sending it a command, and a command can get lost, for instance while the
network between the nodes and the database is failing. While the leader waits for the answer, it asks the node every
`opts.Durability.AgentProgressPollInterval` (default: 10 seconds) which of those agents are running.

Since 7.5 the node also says which of them it is still starting, or has queued to start. An agent it's neither running
nor starting on two answers in a row isn't coming, so the leader stops waiting and logs a warning with
`neither running nor starting` in it. The next assignment check after `opts.Durability.CheckAssignmentPeriod` times two,
counted from the lost command, places the agent again. With the defaults the agent runs again 60 to 75 seconds after the
command got lost. Before 7.5 the leader waited the whole `AgentProgressStallTimeout`, so it took more than five minutes.

A start that's just slow is waited for as before, and so is one that waits behind others on the same node. During a
rolling upgrade a node that's still on an older version doesn't report what it's starting, and the leader waits for it
as it did before.

## Agents That Do Not Start or Stop <Badge type="tip" text="7.5" />

A node waits at most `opts.Durability.AgentProgressStallTimeout` (default: 5 minutes) for one agent to start or stop.
After that it logs an error with the name of the agent and goes on with its other agents. The start itself is left
running. If it was only slow, the agent runs as soon as it is done.

If the start is still out after three times that long (`opts.Durability.MaxAgentStartFailuresBeforeRelease`), or fails
three times in a row, the node gives up the agent. The leader then assigns it to another node that can run it. When
there is no such node, it stays where it is.

A start that never returns is usually waiting for its database. Look at the node that the leader's
`confirmed ... of ... requested agents` warning names, and in PostgreSQL at `pg_stat_activity` and `pg_locks` for what
its sessions are waiting for.

## Shutting Down a Node <Badge type="tip" text="7.5" /> {#shutting-down-a-node}

<!-- Jeremy to review -->
A node in a cluster (`DurabilityMode.Balanced`) that gets its stop signal stops its listeners and waits for the messages
it is handling (`opts.Durability.DrainTimeout`), releases what it owns in the message stores, stops its agents, releases
the leadership if it had it, and deletes its node row. Its agents are placed on the other nodes once it is gone.

<!-- Jeremy to review -->
The node goes on writing its heartbeat until its row is deleted, however long the drain takes. Before 7.5 the
heartbeat stopped as soon as the shutdown began, so a drain that took longer than `opts.Durability.StaleNodeTimeout`
got the node ejected as stale while it was still finishing a message: the leader gave its agents to another node and
released its messages, and the same message could run there at the same time (GH-7021).

For what the node that takes over a [global partition](/guide/messaging/partitioning#when-a-slot-moves) slot does about
the messages still waiting for it, see [When a Slot Moves](/guide/messaging/partitioning#when-a-slot-moves).

From 7.5 you can opt in to having the node **leave the cluster first**, while it still runs: it gives up the leadership
and hands its agents over to the other nodes, one shard database at a time, before the rest of the shutdown goes on:

```csharp
opts.Durability.HandOverAgentsOnShutdown = true;
```

Without that setting a node stops exactly as it did before 7.5. Who succeeds a leader that stops doesn't change either
way: whichever of the remaining nodes takes the leadership lock first, unless you opt in to newest-first succession
below.

### Newest-First Leader Succession <Badge type="tip" text="7.5" /> {#newest-first-leader-succession}

<!-- Jeremy to review -->
By default the oldest node that stays usually succeeds a leader that leaves the cluster, because the leaving node tells
the oldest one first, and whichever node takes the leadership lock first leads. During a rolling deploy the oldest nodes
are the ones still running the old release, so an old-release node tends to lead until the deploy is done. That matters
when the leader's code decides something about the new release, such as where a new projection version runs.

You can opt in to having the **newest** node that stays succeed a leader that leaves instead:

```csharp
opts.Durability.LeaderSuccession = LeaderSuccession.NewestFirst;
```

Set it the same way on every node of the cluster. With it on:

* A leader that leaves the cluster (with `HandOverAgentsOnShutdown`, or `IAgentRuntime.LeaveClusterAsync()`) tells the
  newest node that can lead first. A warm-up node, or a node that can't lead, is never in line.
* An older node that notices there is no leader while a node is leaving leaves the leadership to the newest one for one
  health check period (`opts.Durability.HealthCheckPollingTime`, at least five seconds) before it tries to take the lock
  itself, so the cluster still gets a leader if the newest node can't lead.
* A leader that stops without leaving the cluster first, or dies, is still succeeded by whichever node takes the
  leadership lock first. So is the first leader of a cluster that starts.

The choice is made by the nodes themselves before they ask the message store for the leadership lock, so it works the
same on every message store. The default, `LeaderSuccession.OldestFirst`, is the behaviour before 7.5.

All of that has to fit in the time your platform gives a process to stop. On Kubernetes that is
`terminationGracePeriodSeconds`, 30 seconds by default, and after it the process is killed. A node that is killed leaves
its row behind, and its agents run nowhere until the other nodes notice. If you see that in your logs as
`Ejected stale node`, raise the grace period.

See [A Node That Stops Can Hand Its Agents Over](/guide/durability/marten/distribution#a-node-that-stops-hands-its-agents-over)
for how the hand-over works, how long it may take, and how to start it from a `preStop` hook.

## Pausing a Projection Version Everywhere <Badge type="tip" text="7.5" /> {#pausing-a-projection-version-everywhere}

An agent restriction pauses or pins one agent by its exact URI. A projection in a multi-tenant or multi-database event
store runs as one agent per database, or per tenant, so pausing it that way pauses one database's copy and leaves the
others running. A **version-wide pause** is one restriction that pauses one version of a projection or subscription
shard in every database and for every tenant of its event store, including databases and tenants added while the pause
stands:

```cs
var agents = host.GetRuntime().Agents;
var store = new EventStoreIdentity("main", "marten"); // IEventStore.Identity

// Stop version 2 of the Trips projection everywhere. Every agent it covers has stopped when this returns
await agents.PauseProjectionVersionAsync(store, "Trips", version: 2);

// ...and start it everywhere again
await agents.ResumeProjectionVersionAsync(store, "Trips", version: 2);
```

The pause is an ordinary `Paused` agent restriction whose URI is a pattern rather than an agent:
`event-subscriptions-version://{storeType}/{storeName}/{projection}/{shardKey}/v{version}`.
`EventSubscriptionAgentFamily.VersionPatternUriFor()` builds it, so you can also put it in an `AgentRestrictions` change
yourself with `PauseAgent()`, next to other pins and pauses, and apply it with `ApplyRestrictionsAsync()`. Nothing in
any node-persistence table changes.

`ApplyRestrictionsAsync()` places the agents among the nodes that are alive when it does so <Badge type="tip" text="7.6" />:
it reads the nodes again after its health check, and leaves out a node that has written no health check for
`StaleNodeTimeout`. Before 7.6 it used the nodes it had read before the health check, so a node that had just gone
silent could still be given an agent. A pin then moved a healthy agent to that node, and the call waited for a start
that never came.

A few things to know about how it behaves:

* It covers exactly one version of one shard. Version 1 of the same projection, the shard of another projection and
  the same projection in another event store keep running.
* The leader checks it against every agent on every assignment evaluation, so a tenant database added while the
  version is paused never starts that version's agent.
* Resuming the version removes the version-wide pause only. If you had also paused one of its agents on its own, that
  pause stays until you resume that agent. Resuming one agent while its version is paused does not start it.
* `Solo` mode honours it too.

### From the command line

The `agents` command lists the restrictions and pauses or resumes a version without starting the application. It
writes the restriction to the node storage the cluster shares, and the leader acts on it at its next assignment
evaluation:

```bash
# List the restrictions, and how many known agents each version-wide pause covers
dotnet run -- agents

# Pause or resume version 2 of the Trips projection everywhere
dotnet run -- agents pause Trips --version 2
dotnet run -- agents resume Trips --version 2

# More than one event store: choose one by name, or as name:type
dotnet run -- agents pause Trips --version 2 --store main

# Pause or resume one agent by its URI
dotnet run -- agents pause event-subscriptions://marten/main/localhost.tenant1/trips/all/v2
```

`--shard-key` chooses a shard other than `All`.

### While older nodes are still running

A node running a Wolverine older than 7.5 reads a version-wide pause as a pause of an agent that does not exist, so on
its own the pause would mean nothing to an older leader during a rolling upgrade. Every 7.5 node advertises the
`wolverine://features/agent-restriction-patterns` capability, and while any live node lacks it, pausing a version also
writes an ordinary exact pause for each agent of that version that exists at that moment. An older leader honours
those. Resuming the version removes them again, and only them: they are recognised by an id derived from the pattern
and the agent URI.

The cost is one restriction row per agent covered when the pause is written, which for a version pause is one per
database per tenant of that projection shard, written in the same batch as the pause itself and only while the cluster
is mixed. They are not written again later, so an agent that appears afterwards, such as a tenant database added
while an older node leads, is covered only by the pattern and can run until a 7.5 node leads again. Pausing the version
again writes rows for whatever agents exist then.

### Pattern restrictions for your own agent families

The version pause is one use of a general mechanism. An `IAgentFamily` can also implement `IAgentFamilyPatterns`, with
a `PatternScheme` of its own and a `Covers(pattern, agentUri)` method, and a `Paused` restriction whose URI uses that
scheme then pauses every agent of the family it covers. Wolverine registers the grammar of every family that implements
it. Code that asks whether an agent is paused should call `AgentRestrictions.IsPaused(agentUri)`, which applies both
exact and pattern restrictions; `FindPausedAgentUris()` still returns every paused row's URI exactly as stored, pattern
URIs included.

## Node Health Checks and Hosts That Pause

Every Wolverine node writes its own health check to the message store every
`opts.Durability.HealthCheckPollingTime` (default: 10 seconds), and reads everybody else's while it's at it. When a
node's last health check is older than `opts.Durability.StaleNodeTimeout` (default: 1 minute), the other nodes stop
routing work to it right away. After `opts.Durability.StaleNodeEjectionThreshold` (default: 2) consecutive checks in
that state, the node gets **ejected**: its node row is deleted, every inbox and outbox envelope it owned is released for
recovery, and its agents are reassigned to the surviving nodes. Peers log
`Ejected stale node ... after 2 consecutive missed health checks` when that happens
([GH-4852](https://github.com/JasperFx/wolverine/issues/4852)).

<!-- Jeremy to review -->
<Badge type="tip" text="7.3" /> The ejection releases those envelopes in every message database the node could have
written to: the main database, every tenant database of a multi-tenanted store, and every ancillary store. Before 7.3,
the ancillary stores waited for their own orphaned-message sweep. A database that can't be reached at the moment of the
ejection doesn't hold the ejection up. Wolverine logs a warning naming it, and that database's orphaned-message sweep
releases the envelopes once it can reach it again
([#6864](https://github.com/JasperFx/wolverine/issues/6864)).

Long story short, with the defaults a node that stops writing health checks is ejected after a little over a minute.
That's exactly what you want for a node that crashed. It's not what you want for a node that's still alive but was
**paused**, because Wolverine then recovers work that node is still holding in memory. If the node really was alive,
it re-registers its own row on its next health check and logs that it was ejected while live. When it re-registers,
it restores the assignments of the agents it's still running only where no other node holds them. An agent a
surviving node already took over stays with that node, and the returning node's reconciliation sweep stops its own
copy after `opts.Durability.LocalAgentReconciliationThreshold` consecutive health checks. With that threshold at 0 the
sweep is off and the copy keeps running.

### When the database goes away <Badge type="tip" text="7.5" /> {#when-the-database-goes-away}

<!-- Jeremy to review -->
No node can write its health check while the message database is down. After an outage of about `StaleNodeTimeout` or
longer, every node looks silent to whichever node gets through first. Before 7.5, if that was the leader, it started all
the agents of the cluster on itself, while the other nodes were still running them, and gave them back a few seconds
later.

Since 7.5 a node that couldn't write its own health check for a while doesn't count the silence of the others in that
time. It logs a warning, and the others get one full health check round (`HealthCheckPollingTime`) to write theirs. "A
while" is one `HealthCheckPollingTime` less than `StaleNodeTimeout`, so 50 seconds with the defaults, and never less
than two `HealthCheckPollingTime`. A health check that hung until the database was back is written a second time at
once, because it carries the time from before the outage.

A node that really died during the outage is found one round later than before: its agents are placed again 10 to 20
seconds after the database is back instead of within 10, and its row is ejected one check after that. When the
database goes away again before a full round has passed, the round starts over. These cases work as before:

* A node that was already silent for longer than `StaleNodeTimeout` when the outage began stays gone.
* A node that was [leaving the cluster](#shutting-down-a-node) is still judged by `LeavingNodeStaleTimeout` alone.
* The leadership lock is checked on every health check. A leader that was frozen, and was replaced in the meantime, steps
  down on its first health check after it wakes up.

Actors whose slots are on a broker other than Kafka or Pulsar are
[held](/guide/durability/actors#a-node-that-was-out-of-touch) on every node after an outage that long, until the node has
read that its slots are still its own. That takes about one `HealthCheckPollingTime` once the database is back.

### Hosts that pause

Let's say you're running Wolverine on a platform that occasionally freezes your whole container or VM for a few
seconds at a time -- or for a minute or more. Serverless container platforms do this to small replicas, burstable VMs
do it when they run out of CPU credits, and a long full garbage collection does much the same thing from inside the
process. Azure Container Apps on the Consumption workload profile, for example, freezes small replicas at fixed points
after the underlying VM starts
([microsoft/azure-container-apps#1892](https://github.com/microsoft/azure-container-apps/issues/1892)).

You can recognize it by a few things showing up at the same moment:

* **Kestrel complains about thread pool starvation.** You'll see `the heartbeat has been running for ... This could be
  caused by thread pool starvation`, but a stack capture taken during the stall shows idle thread pool workers rather
  than blocked ones. Nothing in your code is blocking -- the whole process just wasn't running.
* **Every database connection the node was opening times out together.** The connect timeout kept counting while the
  process was frozen.
* **Other nodes eject the paused node**, and shortly afterward the same node logs that it re-registered its row.

### Riding it out

First, if the platform lets you, size the replicas so they don't get paused in the first place. On the Azure
Container Apps Consumption profile, that means more memory per replica. Past that, give Wolverine and your database
client enough slack to survive the pauses you do see:

<!-- snippet: sample_riding_out_paused_hosts -->
<a id='snippet-sample_riding_out_paused_hosts'></a>
```cs
var builder = Host.CreateApplicationBuilder();

builder.UseWolverine(opts =>
{
    // Npgsql gives up opening a connection after 15 seconds by default.
    // A little more room lets a connection opened just before a pause
    // finish once the host wakes up again
    opts.Services.AddMarten("Host=localhost;Database=app;Timeout=30")
        .IntegrateWithWolverine();

    // Don't let the other nodes eject this one just because the
    // hosting platform froze it for a minute or so
    opts.Durability.StaleNodeTimeout = 2.Minutes();
});

using var host = builder.Build();
await host.StartAsync();
```
<sup><a href='https://github.com/JasperFx/wolverine/blob/main/src/Samples/DocumentationSamples/DurabilityModes.cs#L150-L169' title='Snippet source file'>snippet source</a> | <a href='#snippet-sample_riding_out_paused_hosts' title='Start of snippet'>anchor</a></sup>
<!-- endSnippet -->

Set `StaleNodeTimeout` comfortably above the longest pause you've seen, and the connect timeout above the typical one.
The trade-off is failover time: a node that really did crash keeps its agents and envelopes until the longer timeout
runs out.

### Messages a paused node was still working on <Badge type="tip" text="7.3" />

<!-- Jeremy to review -->
When a node is ejected, the inbox messages it hadn't finished are released for recovery, and that's the right call
for a node that crashed. A node that was only paused -- a long garbage collection, a frozen VM -- comes back still
holding some of those same messages in memory, and keeps working on them. In that case the durable inbox gives you
**at-least-once** delivery, not exactly-once: a released message can be recovered and handled somewhere else while the
paused node finishes its own copy.

Within a single node, Wolverine now takes care of this for you. If the node's own inbox recovery claims a message
that the node is still running or still has queued, Wolverine keeps the claim but doesn't queue the message a second
time, and the copy that's already in memory finishes the job and marks it handled as usual. That covers the ordinary
inbox recovery as well as the recovery of listeners that only run on one node, like `ListenerScope.Exclusive` listeners
([#6805](https://github.com/JasperFx/wolverine/issues/6805)).

Across nodes, it depends on how your handler commits its work:

* Handlers that commit through Marten, Polecat, Fisher, EF Core or RavenDB mark the inbox message as handled inside
  the same transaction as your work. If another node already handled that message, the transaction fails rather than
  committing the work a second time, and the duplicate is discarded. Polecat and Fisher <Badge type="tip" text="7.4" />
  got this check in Wolverine 7.4 ([#6866](https://github.com/JasperFx/wolverine/issues/6866)).
* So do [plain SQL handlers](/guide/durability/postgresql#plain-sql-handlers) that mark the message handled with
  `IMessageDatabase.MarkIncomingEnvelopeAsHandledInTransactionAsync()` before they commit, as the sample middleware does.
* Every other handler should be idempotent. See [Idempotent Message Delivery](/guide/durability/idempotency) for the
  tools Wolverine gives you for that.

The durable outbox is covered too. The ejection also released the outgoing messages the paused node had committed but
not sent yet, and another node may have recovered and sent them while it was paused. When the node comes back, the first
health check that finds its row gone stops it from sending any outgoing message it was still holding in memory from
before. Instead, it hands its own outbox rows back for recovery, so each of those messages is sent once by whichever
node recovers it ([#6863](https://github.com/JasperFx/wolverine/issues/6863)). The node logs a warning saying it was
ejected while it was still running, and then rejoins the cluster as before. A send that was already under way when the
node resumed, before that first health check, can still reach the destination a second time, so the outbox side is
still at-least-once.

The best defense is still the one in the section above: set `StaleNodeTimeout` above the longest pause you expect,
so a paused node isn't ejected in the first place.

## Solo Mode

Let's say that you're working on an individual development machine and frequently stopping and starting the application.
You'd ideally like the transactional inbox and outbox processing to kick in fast, but that subsystem has some known hiccups
recovering from exactly the kind of ungraceful process shutdown that happens when developers suddenly kill off the application
running in a debugger. 

To alleviate the issues that developers have had in the past with this mode, Wolverine 1.10 introduced the "Solo" mode
where the system can be optimized to run as if there's never more than one running node:

<!-- snippet: sample_configuring_the_solo_mode -->
<a id='snippet-sample_configuring_the_solo_mode'></a>
```cs
var builder = Host.CreateApplicationBuilder();

builder.UseWolverine(opts =>
{
    opts.Services.AddMarten("some connection string")

        // This adds quite a bit of middleware for
        // Marten
        .IntegrateWithWolverine();

    // You want this maybe!
    opts.Policies.AutoApplyTransactions();

    if (builder.Environment.IsDevelopment())
    {
        // But wait! Optimize Wolverine for usage as
        // if there would never be more than one node running
        opts.Durability.Mode = DurabilityMode.Solo;
    }
});

using var host = builder.Build();
await host.StartAsync();
```
<sup><a href='https://github.com/JasperFx/wolverine/blob/main/src/Samples/DocumentationSamples/DurabilityModes.cs#L54-L80' title='Snippet source file'>snippet source</a> | <a href='#snippet-sample_configuring_the_solo_mode' title='Start of snippet'>anchor</a></sup>
<!-- endSnippet -->

Running your Wolverine application like this means that Wolverine is able to more quickly start the transactional inbox
and outbox at start up time, and also to immediately recover any persisted incoming or outgoing messages from the previous
execution of the service on your local development box.

### Solo Mode Without the Durability Agent <Badge type="tip" text="7.5" /> {#solo-mode-without-the-durability-agent}

<!-- Jeremy to review -->
At startup, a Solo node clears out the node records left by earlier runs and releases the ownership of every persisted
incoming and outgoing message, since it's the only node there is. All of that lives in Wolverine's message storage.

With `opts.Durability.DurabilityAgentEnabled = false`, Wolverine doesn't apply the message storage schema on startup.
Before 7.5, a Solo node with the agent off failed to start against a database where nothing else had applied the
schema yet, because it tried to clear a node table that wasn't there (`42P01` on PostgreSQL). Now that node checks
for the message storage first. If it isn't there, the node skips that startup work, starts anyway, and logs one line
at `Information` saying why. With the storage in place, Solo startup does exactly what it always did.

The node still can't persist messages without the storage, so apply it with `resources setup` or
`IHost.SetupResources()` before you use the durable inbox or outbox on that node.

## Capacity-Aware Agent Assignment <Badge type="tip" text="6.40" />

Let's say you're running a multi-tenanted system with a database per tenant, and Wolverine is spreading a few thousand
Marten async daemon agents across your cluster. Out of the box, the leader divides those agents up evenly by node count
and hopes for the best. That works fine when every agent costs about the same, but honestly, that's very often not the
case -- one node draws the three busiest tenant databases and spends its life in garbage collection while its neighbors
sit there mostly idle.

Capacity-aware assignment lets each node tell the leader how loaded it actually is, and the leader takes that into
account when it decides where agents should run:

<!-- snippet: sample_capacity_aware_assignment -->
<a id='snippet-sample_capacity_aware_assignment'></a>
```cs
using var host = await Host.CreateDefaultBuilder()
    .UseWolverine(opts =>
    {
        opts.PersistMessagesWithPostgresql("some connection string");

        // Let the leader take each node's advertised load into account
        // when it decides where agents run
        opts.Durability.CapacityAwareAssignment = true;

        // Required! There's deliberately no default here
        opts.Durability.NodeLoadMonitor = new MemoryPressureLoadMonitor();

        // Optional, these are the defaults
        opts.Durability.NodeOverloadThreshold = 90;
        opts.Durability.OverloadShedBatchSize = 1;
    }).StartAsync();
```
<sup><a href='https://github.com/JasperFx/wolverine/blob/main/src/Samples/DocumentationSamples/CapacityAwareAssignment.cs#L12-L31' title='Snippet source file'>snippet source</a> | <a href='#snippet-sample_capacity_aware_assignment' title='Start of snippet'>anchor</a></sup>
<!-- endSnippet -->

::: warning
Since Wolverine 7.0, the relational message stores always create the nullable `load_factor` column on the
`wolverine_nodes` table, so turning this on is a configuration change only. Every statement that names that column is
still gated on the flag, so leaving it off reads and writes nothing. If you call `opts.RestoreV6Defaults()` or set
`opts.Durability.AlwaysProvisionOptionalSchemaObjects = false`, the column is only created when this flag is on: then, if
you're running with `AutoCreate.None` -- or in a process that doesn't have DDL rights against your database -- apply the
schema migration *before* you flip the flag on.
:::

### You Have to Supply the Load Monitor

There's deliberately no default `INodeLoadMonitor`. What "load" even means is specific to what your application does --
memory for a node running thousands of daemon shards, queue depth or handler latency for a node doing ordinary message
work -- and any built in default would just be a guess that looks authoritative while being wrong for most deployments.

Starting up with `CapacityAwareAssignment` on and no monitor is a startup exception rather than a quiet fallback, and
that's worth explaining because the failure mode here is nastier than it first looks. A node that advertises *nothing*
is read by the leader as having unlimited headroom. So a missing or broken monitor doesn't make the feature inert on
that node, it makes that node the cluster's favorite place to put new work.

For the memory case there's `MemoryPressureLoadMonitor` in the box, which reports this process's resident memory as a
percentage of the memory limit it's actually running under. A rising reading is taken immediately while a falling one
decays gradually, so one lucky GC can't mask sustained pressure.

::: warning
`MemoryPressureLoadMonitor` needs a memory limit to actually exist. On a bare VM, or a container started without
`--memory`, there's no ceiling to measure against and it returns null rather than inventing a denominator. If you're
running somewhere that the limit is known to your application but not visible to the process, there's a constructor
overload that takes the limit in bytes.
:::

Writing your own is a single method:

<!-- snippet: sample_writing_a_node_load_monitor -->
<a id='snippet-sample_writing_a_node_load_monitor'></a>
```cs
public class QueueDepthLoadMonitor : INodeLoadMonitor
{
    private readonly IWorkTracker _tracker;

    // Do whatever dependency injection you need in your own constructor,
    // just remember that this is a singleton
    public QueueDepthLoadMonitor(IWorkTracker tracker)
    {
        _tracker = tracker;
    }

    public QueueDepthLoadMonitor() : this(new NullWorkTracker())
    {
    }

    public double? CurrentLoad()
    {
        // This is called on every heartbeat, so it needs to be cheap and it
        // absolutely cannot block
        var depth = _tracker.CurrentDepth;

        // Return null if you genuinely have no signal right now. Careful though,
        // the leader reads "no reading" as "this node has headroom" -- so don't
        // use null as a way of saying "lightly loaded"
        if (depth < 0) return null;

        // 0-100, where 100 means "completely full"
        return Math.Clamp(100.0 * depth / _tracker.Capacity, 0, 100);
    }
}
```
<sup><a href='https://github.com/JasperFx/wolverine/blob/main/src/Samples/DocumentationSamples/CapacityAwareAssignment.cs#L51-L84' title='Snippet source file'>snippet source</a> | <a href='#snippet-sample_writing_a_node_load_monitor' title='Start of snippet'>anchor</a></sup>
<!-- endSnippet -->

And then just hand Wolverine your implementation:

<!-- snippet: sample_custom_node_load_monitor -->
<a id='snippet-sample_custom_node_load_monitor'></a>
```cs
using var host = await Host.CreateDefaultBuilder()
    .UseWolverine(opts =>
    {
        opts.PersistMessagesWithPostgresql("some connection string");

        opts.Durability.CapacityAwareAssignment = true;
        opts.Durability.NodeLoadMonitor = new QueueDepthLoadMonitor();
    }).StartAsync();
```
<sup><a href='https://github.com/JasperFx/wolverine/blob/main/src/Samples/DocumentationSamples/CapacityAwareAssignment.cs#L36-L47' title='Snippet source file'>snippet source</a> | <a href='#snippet-sample_custom_node_load_monitor' title='Start of snippet'>anchor</a></sup>
<!-- endSnippet -->

### The Two Thresholds

`NodeOverloadThreshold` (90 by default) is the line where a node starts *shedding* agents. The line where it starts
*receiving* them again sits 10 points lower. In between the two, a node neither sheds nor receives -- it just keeps
running what it already has.

A single threshold is probably what you expected, so it's worth saying why there are two. If the shed line and the
receive line were the same number, a node sitting right at the threshold would shed an agent, drop below the line,
immediately look like a valid target again, and get the agent right back on the next evaluation. The band gives the
reading somewhere to settle.

If 10 points is the wrong band for you, set `NodeAcceptThreshold` to the load below which a node receives agents again.
Leave it null to keep the default of `NodeOverloadThreshold - 10`, and keep it below the overload threshold.

`OverloadShedBatchSize` (1 by default) caps how many agents per scheme come off an overloaded node in any one
evaluation. Shedding only ever happens when some *other* node can take the work, too. An overloaded node with nowhere
to shed to keeps what it's running, because a node that's struggling is still better than no node at all.

### How Hard That Line Is Depends on Where the Agent Can Go

This part surprises people, so it's worth being explicit about. The overload threshold is a hard rule in some
distribution paths and only a strong preference in others.

For plain even distribution, it's a hard line. Every node is a candidate there, so refusing the overloaded ones can only
ever delay an agent, and waiting is better than piling more work onto a node that's already in trouble.

For the capability-aware paths -- group affinity for multi-database event stores, blue/green deployments across mixed
capabilities, and the durability agent spread -- it's a preference instead. Those candidate sets have already been
narrowed down by what each node actually declares it can run, and stacking a second hard constraint on top can empty a
set completely. An empty candidate set in those paths isn't "the agent waits a bit," it's a shard database with nothing
running against it and no self-heal until somebody restarts something. So a node with headroom always wins, but an
overloaded node still beats nothing at all.

::: tip
Group affinity will move a whole partition off an overloaded node, but only when another candidate can take the entire
thing. A shard database's agents are never split up just to relieve memory pressure.
:::

### When Nobody Has Headroom

If every node in the cluster is over the line, the leader deliberately leaves agents unassigned rather than piling them
onto a node that's already struggling.

That's the right call, but be aware that it's a *quiet* symptom compared to a crash loop. Nothing is throwing, nothing
is restarting, and the only outward sign is that some work isn't happening. If you're enabling this feature, it's worth
setting up an alert on agents that stay unassigned across several evaluations.

To make that easier to tell apart from other problems, the leader logs an Information message naming the agents waiting
for capacity (once per change in that count, not on every evaluation), and each waiting agent in the `AssignmentGrid`
handed to `IWolverineObserver.AssignmentsChanged()` carries `UnplacedReason.AwaitingCapacity`. An agent with no node
that can run it shows `NoCapableNode`, a paused one `Paused`, and one held back by a newly elected leader
`TakeoverHold`.

### Which Databases Support This

All of them. PostgreSQL, Sql Server, MySQL, Oracle, Sqlite, RavenDb, and Azure Cosmos Db all persist and read back a
node's advertised load.

::: tip
If you somehow end up with a message store that *doesn't* support the load advertisement, Wolverine logs a warning at
startup rather than letting you believe the feature is working. It'll still run, it just won't have any capacity
information to work with.
:::

### Where This Is Headed

Fair warning that this is the first piece of something bigger rather than a finished story. Today, the cluster has an
opinion about how much work a node should take instead of just dividing by node count and hoping. The obvious next step
is for it to have an opinion about how many nodes there should *be*, which is real dynamic scaling support. I don't
want to promise a date on that, but this is the foundation it would be built on, so the knob isn't meant to read as a
one-off.

## Metrics <Badge type="tip" text="3.6" />

::: tip
These metrics can be used to understand when a Wolverine system is distressed when these numbers grow larger
:::

Wolverine emits observable gauge metrics for the size of the persisted inbox, outbox, and scheduled message counts:

1. `wolverine.inbox.count` - number of persisted, `Incoming` envelopes in the durable inbox
2. `wolverine.outbox.count` - number of persisted, `Outgoing` envelopes in the durable outbox
3. `wolverine.scheduled.count` - number of persisted, `Scheduled` envelopes in the durable inbox

In all cases, if you are using some sort of multi-tenancy where envelopes are stored in separate databsases per tenant,
the metric names above will be suffixed with ".[database name]".

You can disable or modify the polling of these metrics by these settings:

<!-- snippet: sample_configuring_persistence_metrics -->
<a id='snippet-sample_configuring_persistence_metrics'></a>
```cs
using var host = await Host.CreateDefaultBuilder()
    .UseWolverine(opts =>
    {
        // This does assume that you have *some* kind of message
        // persistence set up
        
        // This is enabled by default, but just showing that
        // you *could* disable it
        opts.Durability.DurabilityMetricsEnabled = true;

        // The default is 5 seconds, but maybe you want it slower
        // because this does have to do a non-trivial query
        opts.Durability.UpdateMetricsPeriod = 10.Seconds();
    }).StartAsync();
```
<sup><a href='https://github.com/JasperFx/wolverine/blob/main/src/Persistence/PersistenceTests/Samples/DocumentationSamples.cs#L219-L235' title='Snippet source file'>snippet source</a> | <a href='#snippet-sample_configuring_persistence_metrics' title='Start of snippet'>anchor</a></sup>
<!-- endSnippet -->

### Metrics polling with many tenant databases <Badge type="tip" text="6.18" />

The counts behind these metrics come from polling each message database, which matters at high database
counts: with database-per-tenant multi-tenancy, hundreds of tenant databases means hundreds of queries
every `UpdateMetricsPeriod`.

Two things bound that cost:

1. **Each node only polls the databases it owns.** A database's metrics are gathered by its durability
   agent, and Wolverine's agent distribution assigns that agent to exactly one node. Databases join and
   leave a node's sweep automatically as agents are redistributed.
2. **Each node polls one database at a time.** Rather than a timer per database all firing together, a
   single sweeper per node walks that node's databases sequentially, spreading them across the
   `UpdateMetricsPeriod` window. **At most one metrics query -- and one pooled connection for it -- is in
   flight per node, regardless of how many databases that node owns** (see
   [GH-3375](https://github.com/JasperFx/wolverine/issues/3375)).

::: tip
Before 6.18 every database ran its own in-phase poller, so the metrics polling itself could become
significant connection pressure at high database counts -- hundreds of near-simultaneous queries each
pinning a connection, plus open/close churn if your connection strings use a short
`Connection Idle Lifetime`. If you are on an older version and see that pattern, upgrading is the fix.
:::

Each database is still polled once per `UpdateMetricsPeriod`; the sweeper changes how the queries are
spaced, not how often any one database is sampled. If you want to reduce the cost further:

1. **Disable the durability metrics** entirely with `opts.Durability.DurabilityMetricsEnabled = false`
   if you don't consume the inbox/outbox/scheduled gauges. Nothing else in Wolverine depends on them -- 
   this only turns off the observability polling, never the durability agents themselves.
2. **Raise `opts.Durability.UpdateMetricsPeriod`** (default: 5 seconds) to something like 1–5 minutes.
   Queue-depth gauges at tenant-database granularity rarely need 5-second resolution, and the polling
   cost scales directly with the frequency. Raising it also widens the window the sweeper spaces a
   node's databases across.

## Scheduled Message Polling <Badge type="tip" text="6.20" />

A durable scheduled message is just a persisted envelope with a future `execution_time`, so something has
to periodically ask each message database "is anything due yet?". That polling happens every
`opts.Durability.ScheduledJobPollingTime` (default: 5 seconds), and **which node does the polling depends
on the database's role**:

| Store | Polled by | Starts |
|-------|-----------|--------|
| Main and ancillary stores | **Every node** running the `Messaging` [workload](/guide/durability/node-roles) | Immediately at startup |
| Tenant databases (database-per-tenant) | **Only the node that owns that database's durability agent** | Once agent assignment completes |

Either way a due message executes exactly once. Where every node polls, the poll takes a per-database lock
first, so only one node does the work; the rest find the lock taken and move on.

### Why tenant databases are polled by only one node

Before 6.20, *every* node polled *every* tenant database. The lock meant the work was only done once, but it
didn't stop the connection: each losing node still opened a connection, started a transaction, failed to
take the lock, and rolled back -- every 5 seconds, against every tenant database. With hundreds of tenant
databases that parks a connection per database per node, and adding a node *multiplied* the polling load
rather than dividing it (see [GH-3376](https://github.com/JasperFx/wolverine/issues/3376)).

Tenant scheduled polling now rides the per-database durability agent, which Wolverine's agent distribution
assigns to exactly one node. The tenant polling load is now spread across your nodes instead of duplicated
on each of them, and adding a node divides it.

Main and ancillary stores deliberately keep polling from every node. There are only a handful of them and
every node already holds connections to them anyway -- for heartbeats, leader election, and the control
queues -- so there is nothing to save, and polling from every node means scheduled messages start flowing
the moment a host boots rather than waiting on leader election.

### What this means for your deployment

* **Connection footprint from scheduled polling scales with the number of databases, not `databases × nodes`.**
* **Tenant scheduled polling pauses briefly during failover.** If a node goes down, its tenant databases
  aren't polled until their durability agents are reassigned to a surviving node. Nothing is lost -- the
  messages are still persisted, and execute once the new owner picks them up. This is the same behavior
  the durable inbox/outbox recovery already has. Main and ancillary stores are unaffected.
* **Tenant databases added at runtime** get scheduled polling automatically as soon as their durability
  agent is assigned.
* **`Solo` mode** runs every agent on the single node, so that node polls every database.
* **Hosts with `opts.Durability.DurabilityAgentEnabled = false`** have no agents at all, so they keep
  polling every database from every node regardless of role.

The tenant durability agents are ordinary Wolverine agents, so you can see who owns what the same way you
inspect any other assignment -- they use the `wolverinedb://` URI scheme. If tenant scheduled messages seem
late, confirm the database's agent is actually assigned and running somewhere before looking at
`ScheduledJobPollingTime`.

### Draining a Burst of Due Messages <Badge type="tip" text="7.0" /> {#draining-a-burst-of-due-messages}

Each poll promotes due messages a batch of `opts.Durability.RecoveryBatchSize` (default: 100) at a time. Before
7.0 a poll took one batch and stopped, so a burst of messages that all came due at once (a batch of saga timeouts,
market open, a backlog after an outage) went out at about 20 messages a second per message database with the
default settings, no matter how fast your handlers were. 2,000 messages due at the same moment took over a minute
and a half to start ([GH-6002](https://github.com/JasperFx/wolverine/issues/6002)).

Now a poll keeps taking batches for as long as each one comes back full. Each batch still takes and releases the
scheduled job lock in its own short transaction, so no lock or transaction is held from one batch to the next. A
poll stops at the first of these:

* A batch comes back short, so nothing due is left
* It has taken `opts.Durability.ScheduledJobMaxBatchesPerPoll` batches (default: 100)
* It has run for `ScheduledJobPollingTime`, so one poll never runs into the next and other nodes get a turn at the
  lock for the rest of a large burst
* A local queue it just fed is at its buffering limit or isn't accepting messages, so a slow handler doesn't pull an
  unbounded backlog into one node's memory

Whatever is left goes out on the next poll, from whichever node gets there first. Setting
`ScheduledJobMaxBatchesPerPoll` to 1, or calling `opts.RestoreV6Defaults()`, brings back the old one batch per poll
behavior:

```cs
using var host = await Host.CreateDefaultBuilder()
    .UseWolverine(opts =>
    {
        // The default is 100 batches of RecoveryBatchSize per poll.
        // 1 is the pre-7.0 behavior of one batch per poll
        opts.Durability.ScheduledJobMaxBatchesPerPoll = 20;
    }).StartAsync();
```

This applies to every message store: PostgreSQL, SQL Server, MySQL, Oracle, SQLite, RavenDB, and CosmosDB.
`DurabilityMode.ServerlessWithOutbox` has no scheduled job polling at all; its durability pass already releases due
messages a batch at a time until it runs out of work or time.

If your scheduled message latency requirements are loose, raising `ScheduledJobPollingTime` is still the
cheapest way to cut the remaining polling cost:

```cs
using var host = await Host.CreateDefaultBuilder()
    .UseWolverine(opts =>
    {
        // The default is 5 seconds. Raising this trades scheduled message
        // latency for fewer polling queries against every message database.
        opts.Durability.ScheduledJobPollingTime = 1.Minutes();
    }).StartAsync();
```

### Draining a Recovery Backlog <Badge type="tip" text="7.3" /> {#draining-a-recovery-backlog}

The same goes for the messages an interruption leaves behind in the transactional outbox and in the durable inbox.
Before 7.3, each recovery poll sent one page of `RecoveryBatchSize` outbox messages per destination and then waited
for the next poll, which held a backlog to about 20 messages a second per destination. 14,000 messages took about
12 minutes to go out even after the destination was healthy again
([#6768](https://github.com/JasperFx/wolverine/pull/6768)). Inbox recovery kept going while the listener had room,
but stopped as soon as the listener's buffer was full and waited a whole poll, so with handlers slower than the
recovery loop a listener got about one buffer's worth of its backlog per poll
([GH-6779](https://github.com/JasperFx/wolverine/issues/6779)).

Now one recovery pass drains a destination, a page at a time, using the same loop as the scheduled job poll above.
Each destination drains on its own lane, so a slow destination never holds up any other. Every page is still claimed
before it is handed over, so two nodes never send or run the same message. A pass keeps taking pages while each one
comes back full, and stops at the first of these:

* A page comes back short, so nothing is left
* It has taken `opts.Durability.OutboxRecoveryMaxPagesPerPass` pages for an outbox destination (default: 100), or
  `opts.Durability.InboxRecoveryMaxPagesPerPass` pages for a listener (default: 1,000; null for no limit). For a listener
  that only runs on one node, a page is one sweep of as many messages as the listener has room for
* Inbox only: it has recovered as many messages as the recovery poll counted for that listener
* It has run for `ScheduledJobPollingTime`. That one setting is the time budget of the scheduled job poll, of each
  outbox recovery pass, and of each inbox recovery pass
* It found no room for the next page, and none came before its time was up (see below)
* The sending agent latched, or the listener stopped accepting messages

If a recovery poll comes around while a destination's pass is still running, the pass goes straight on with that
poll's work when it finishes, rather than waiting for the poll after.

#### Recovery never fills up memory

Recovery checks for room before it claims each page, and while there is no room it waits, for up to
`ScheduledJobPollingTime`, rather than claiming more:

* **Inbox:** the listener has room while the next page fits under its `BufferingLimits.Maximum`. Once it's full,
  recovery waits for the listener to work its queue down to `BufferingLimits.Restart` before it hands it more, the same
  way back pressure restarts a listener. A listener never holds more than its `BufferingLimits` because of recovery
* **Outbox:** every sending agent now counts the messages it holds in memory: waiting to be sent, waiting in a batch, or
  being sent right now. Recovery claims another page only while that count is below
  `opts.Durability.OutboxRecoveryMaxInFlight` (default: 1,000). A destination that is slower than recovery can claim
  never has much more than that, plus one page, of recovered messages in memory; the rest stays in the outbox until the
  destination catches up. Without that limit, a transport that batches its sends (Kafka, Azure Service Bus, Amazon SQS
  and SNS, Google Pub/Sub, Redis Streams, MQTT, TCP and HTTP) would take a whole pass's worth of pages into memory at
  once, and a slow destination would fall further behind with every poll

Messages your own code publishes count against `OutboxRecoveryMaxInFlight` too, so recovery gives way to them. The
limit only ever holds back recovery; it never slows down your own sends.

```cs
using var host = await Host.CreateDefaultBuilder()
    .UseWolverine(opts =>
    {
        // The default is 100 pages of RecoveryBatchSize per pass.
        // 1 is the pre-7.3 behavior of one page per poll
        opts.Durability.OutboxRecoveryMaxPagesPerPass = 20;

        // The default is 1,000. How many messages a sending agent may hold in
        // memory before outbox recovery waits for it to send some of them
        opts.Durability.OutboxRecoveryMaxInFlight = 5000;

        // The default is 1,000 pages per pass for each listener's inbox
        // recovery. null takes away the page limit altogether
        opts.Durability.InboxRecoveryMaxPagesPerPass = 200;
    }).StartAsync();
```

Calling `opts.RestoreV6Defaults()` brings back what 6.x did. The outbox goes back to one page per pass. The inbox gets no
page limit on the relational stores (PostgreSQL, SQL Server, MySQL, Oracle, SQLite, and Marten, Polecat, Fisher and EF
Core on top of them) or for listeners that only run on one node, and one page per pass on RavenDB and CosmosDB. A value
you set yourself applies to every store. This applies to every message store:
PostgreSQL, SQL Server, MySQL, Oracle, SQLite, Marten, Polecat, Fisher, EF Core, RavenDB and CosmosDB, and to the inbox
recovery of listeners that only run on one node (`ListenerScope.Exclusive` and `PinnedToLeader`).

#### Which node handles recovered messages <Badge type="tip" text="7.3" />

<!-- Jeremy to review -->
Inbox recovery for a message database runs on the node that holds that database's durability agent, and the messages it
recovers are handed to that node's own listeners. With a single message database, that means one node does all of the
recovery work, however many nodes are in the cluster: adding nodes does not make a backlog drain any faster. With a
separate message database per tenant, each database's durability agent can run on a different node, so recovery spreads
across the cluster that way.

This is deliberate. Every page is claimed before it is handed over, so two nodes never run the same recovered message,
and the durable inbox's own idempotency checks still apply to every message recovery hands over. If a backlog drains too
slowly, look at the listener's `BufferingLimits` and the `InboxRecoveryMaxPagesPerPass` setting above before adding nodes
([#6788](https://github.com/JasperFx/wolverine/issues/6788)).

#### Recovered outbox messages for a non-durable endpoint <Badge type="tip" text="7.5" />

<!-- Jeremy to review -->
The node that recovers another node's outbox sends those messages through its own endpoint for the destination, and
that endpoint may not be durable on this node. A Rabbit MQ queue that this node listens to with
`ProcessInParallelWithNativeAcks()` or `ProcessInline()` sends inline, for example, and a `BufferedInMemory()` endpoint
sends from memory. Neither has an outbox behind it.

Before 7.5, recovery handed each message to that endpoint and deleted its outbox row straight away. If the broker refused
the send, the endpoint retried it in memory a few times and then gave up, and by then the row was gone, so the message was
lost ([GH-6996](https://github.com/JasperFx/wolverine/issues/6996)).

Now recovery sends those messages straight through the endpoint's transport and deletes each row only once the send has
gone through. A message the transport can never send, like one it can't serialize or one addressed to a tenant nobody
registered, goes to dead letter storage instead. The first send that fails ends that recovery pass: that message and the
rest of its page are released back to any node and wait in the outbox for the next recovery poll
(`opts.Durability.ScheduledJobPollingTime`). A destination that keeps refusing costs one failed send per poll, not a
burst of retries, and recovery keeps trying until the destination takes the messages or they expire.

Sending failure policies (`opts.SendingFailure`, or an endpoint's own) aren't used for these recovered messages, because the
outbox row is what retries them. An endpoint that is durable on the recovering node works as it always did.

"Gone through" means the transport's send returned. For Rabbit MQ, that only proves the broker has the message when
[publisher confirms](/guide/messaging/transports/rabbitmq/performance#publisher-confirms-are-off-by-default) are on.

## When a Tenant's Database Refuses Writes <Badge type="tip" text="6.42" />

If you're using a separate database per tenant, sooner or later one of them will be unreachable while the
rest of your system is perfectly healthy. Wolverine keeps running for everybody else, but you're going to
see two exception types in your logs while that's going on, and it's worth knowing which one is telling you
something.

### `TenantedInboxWriteException`

This is the real one. Wolverine could not write incoming envelopes to one or more tenant message stores:

```
Failed to store 1 incoming envelope(s) across 1 message store(s)
```

Three things on it are worth reading:

* `TenantIds` tells you **which** tenants were affected. Start here.
* `IncludesMainStore` tells you whether the main store was one of the failures. If it's `false`, this is
  scoped to tenant databases and your listener is still running for everyone else. If it's `true`, nothing
  can be persisted at all and the listener pauses for inbox recovery.
* `Unpersisted` holds the envelopes that did not land, and the inner exception is the store's own failure.

Those envelopes are deferred back to the broker, so they'll be redelivered and retried. Nothing is lost.

### `TenantDatabaseBrakedException`

This one is the inner exception of a `TenantedInboxWriteException`, and it does **not** mean what it looks
like:

```
The message store for tenant 'red' refused a recent write and is in its retry cool-down,
so this write was not attempted. See DurabilitySettings.TenantWriteBrakeCycle.
```

Read that last clause carefully -- *this write was not attempted*. The database wasn't contacted at all.
Some **earlier** write to that tenant failed within the last cool-down cycle, and Wolverine is holding the
rest back rather than hammering a database that just told it no.

::: warning
Don't diagnose from this exception. The actual failure belongs to a different envelope, and it'll be in your
log a cycle or so earlier. Look for the `TenantedInboxWriteException` whose inner exception is a real
database error -- a timeout, a refused connection -- and troubleshoot that one instead.
:::

::: tip
Expect a lot of these, and don't read the volume as the problem getting worse. A deferred envelope goes
straight back to the broker and comes straight back again, so while a tenant is down its stranded messages
retry continuously. That's the steady state, and the whole point of the brake is that each of those turns is
now free instead of costing a database connection.
:::

### Tuning the cool-down

One probe per cycle is let through to find out whether the database is back, and a success releases the brake
immediately.

```csharp
opts.Durability.TenantWriteBrakeCycle = 2.Seconds();
```

Raise it if you'd rather not have a struggling database probed so often, and accept that Wolverine will take
a little longer to notice it has recovered. The main store is never braked -- a main store failure pauses the
listener for inbox recovery, which is its own back-off, and holding it back would only delay the recovery
probe.
