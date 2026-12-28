# Projection/Subscription Distribution <Badge type="tip" text="3.0" />

When Wolverine is combined with Marten into the full "Critter Stack" combination, and you're using
the asynchronous projection or any event subscriptions with Marten, you can achieve potentially greater
scalability for your system by better distributing the background work of these asynchronous event workers
by letting Wolverine distribute the load evenly across a running cluster as shown below:

<!-- snippet: sample_opt_into_wolverine_managed_subscription_distribution -->
<a id='snippet-sample_opt_into_wolverine_managed_subscription_distribution'></a>
```cs
opts.Services.AddMarten(m =>
    {
        m.DisableNpgsqlLogging = true;
        m.Connection(Servers.PostgresConnectionString);
        m.DatabaseSchemaName = "csp";

        m.Projections.Add<TripProjection>(ProjectionLifecycle.Async);
        m.Projections.Add<DayProjection>(ProjectionLifecycle.Async);
        m.Projections.Add<DistanceProjection>(ProjectionLifecycle.Async);
    })
    .IntegrateWithWolverine(m =>
    {
        // This makes Wolverine distribute the registered projections
        // and event subscriptions evenly across a running application
        // cluster
        m.UseWolverineManagedEventSubscriptionDistribution = true;
    });
```
<sup><a href='https://github.com/JasperFx/wolverine/blob/main/src/Persistence/MartenTests/Distribution/Support/SingleTenantContext.cs#L60-L79' title='Snippet source file'>snippet source</a> | <a href='#snippet-sample_opt_into_wolverine_managed_subscription_distribution' title='Start of snippet'>anchor</a></sup>
<!-- endSnippet -->

::: warning
This option **replaces** Marten's own daemon coordination -- remove any `AddAsyncDaemon(DaemonMode.HotCold)`,
`AddAsyncDaemon(DaemonMode.Solo)`, or `MartenDaemonModeIsSolo()` call. Wolverine sets Marten's async mode to
`ExternallyManaged` itself, so no daemon registration is needed at all.

Combining the two would leave competing coordinators running against the same daemon, so Wolverine **throws at
startup** rather than let the projections silently stall. See [GH-3388](https://github.com/JasperFx/wolverine/issues/3388).
That includes a test fixture: `MartenDaemonModeIsSolo()` added after the application's own registrations would put
Marten's coordinator in front of Wolverine's, so a reset between tests paused the wrong one ([GH-6605](https://github.com/JasperFx/wolverine/issues/6605)).
:::

::: tip
In a test host, use `services.RunWolverineInSoloMode()` instead of a store-side solo daemon. Wolverine's managed
distribution runs every projection on the one node in Solo mode and the host starts faster. Bobcat's `ResetAsync()`
pauses Wolverine's coordinator around each reset and resumes it afterwards.

```cs
await using var host = await AlbaHost.For<Program>(x => x.ConfigureServices(services =>
{
    services.DisableAllExternalWolverineTransports();

    // Not services.MartenDaemonModeIsSolo(): Wolverine runs the projections
    services.RunWolverineInSoloMode();
}));
```
:::

With this option, Wolverine is going to ensure that every single known asynchronous [event projection](https://martendb.io/events/projections/) and every [event
subscription](https://martendb.io/events/subscriptions.html) is running on exactly one running node within your application cluster. Moreover, Wolverine will purposely stop and
restart projections or subscriptions to purposely spread the running load across your entire cluster of running nodes.

In the case of using multi-tenancy through separate databases per tenant with Marten, this Wolverine "agent distribution"
will assign the work by tenant databases, meaning that all the running projections and subscriptions for a single tenant
database will always be running on a single application node. This was done with the theory that this affinity would hopefully
reduce the number of used database connections over all.

If a node is taken offline, Wolverine will detect that the node is no longer accessible and try to move start the missing
projection/subscription agents on another active node. 

_If you run your application on only a single server, Wolverine will of course run all projections and subscriptions
on just that one server._

Some other facts about this integration:

* Wolverine's agent distribution does indeed work with per-tenant database multi-tenancy
* Wolverine does automatic health checking at the running node level so that it can fail over assigned agents
* Wolverine can detect when new nodes come online and redistribute work
* Wolverine is able to support blue/green deployment and only run projections or subscriptions on active nodes
  where a capability is present. This just means that you can add all new projections or subscriptions, or even just
  new versions of a projection or subscription on some application nodes in order to do try ["blue/green deployment."](https://en.wikipedia.org/wiki/Blue%E2%80%93green_deployment)
* This capability does depend on Wolverine's built-in [leadership election](https://en.wikipedia.org/wiki/Leader_election) -- which fortunately got a _lot_ better in Wolverine 3.0

[Managed Projection Distribution with the Critter Stack](https://jasperfx.net/news/managed-projection-distribution) explains the reasoning, and [Rebuilding Projections Without Downtime](https://jasperfx.net/news/rebuilding-projections-without-downtime) covers blue/green deployments with warm-up nodes.

## Database-Affine Distribution for Multi-Database Stores <Badge type="tip" text="6.x" />

By default Wolverine spreads subscription and projection agents *evenly* across the cluster (with blue/green
capability matching). That is the right choice for a single-database event store.

It is *not* the right choice for a store backed by many databases. The clearest case is a Marten store that combines
[sharded multi-tenancy](https://martendb.io/configuration/multitenancy.html#sharded-multi-tenancy-with-database-pooling)
with [per-tenant event partitioning](https://martendb.io/events/multitenancy.html#per-tenant-event-partitioning). There,
many tenants are co-located in one shard database and each draws its own event sequence, so Wolverine fans agents out
one-per-`(shard, tenant)` rather than one-per-database. With hundreds of tenants scattered across many shard databases,
an even per-agent spread makes *every* node open a connection pool to *nearly every* shard database -- so the pool count
grows as `nodes × databases` and quickly exhausts a shared server's `max_connections`.

So Wolverine keys the distribution off the store itself, with no configuration needed: when a store reports that it is
backed by multiple databases (its `IEventStore.DatabaseCardinality` is static- or dynamic-multiple -- sharded tenancy or
database-per-tenant), that store's agents are assigned with **database affinity** -- every agent for a given database is
kept together on a single node, so a node only opens pools to the databases it actually owns and the pool count scales
with the number of databases, not `nodes × databases`. The grouping key is the
`[event store type]/[event store name]/[database]` prefix of the agent `Uri` (see below), so all of a database's
agents share one group. Whole groups are still spread across the cluster largest-first, so total agent counts stay
balanced. A single-database store in the same application keeps the default even distribution -- each store is
distributed in its own pass.

### Which databases does this node own? <Badge type="tip" text="7.0" />

Per-node work like a readiness check or a progress query only needs the databases whose agents run on this node.
Ask the runtime with `LocallyOwnedDatabases()`, and ask it with the Marten database itself:

<!-- snippet: sample_which_databases_does_this_node_own -->
<a id='snippet-sample_which_databases_does_this_node_own'></a>
```cs
var locallyOwned = host.GetRuntime().LocallyOwnedDatabases();
var databases = await host.Services.GetRequiredService<IDocumentStore>().Storage.AllDatabases();

// Only the shard databases whose agents run on this node
var mine = databases.Where(d => locallyOwned.Contains(d)).ToList();
```
<sup><a href='https://github.com/JasperFx/wolverine/blob/main/src/Persistence/MartenTests/Distribution/sharded_two_databases_affine_colocation.cs#L184-L190' title='Snippet source file'>snippet source</a> | <a href='#snippet-sample_which_databases_does_this_node_own' title='Start of snippet'>anchor</a></sup>
<!-- endSnippet -->

`Contains()` compares the database's `Id`, which is what the agent `Uri` carries. Don't compare Marten's shard
`Identifier`, that never matches anything.

What you get back depends on the durability mode:

* `Balanced`: the databases of the agents running here right now. `IsNone` can just mean the leader hasn't assigned
  anything to this node yet. Assignments move as nodes come and go, so ask again instead of holding on to the result.
* `Solo`: every database, because every agent runs on the one node. `IsEvery` is true and `Contains()` is always true.
* `Serverless`, `ServerlessWithOutbox` and `MediatorOnly`: no agents run at all, so `IsNone` is the answer and it
  never changes. Don't wait for it to.

## Uri Structure

The `Uri` structure for event subscriptions or projections is:

```
event-subscriptions://[event store type]/[event store name]/[database server].[database name]/[relative path of the shard]
```

For an example from the tests: `event-subscriptions://marten/main/localhost.postgres/day/all` where:

* "marten" means that its a [Marten](https://martendb.io) based event store (we are planning on at least a SQL Server backed event store some day besides Marten)
* "main" refers to this projection being in the main `DocumentStore` Marten store that is added from `IServiceCollection.AddMarten()`. Otherwise this value would be the type name of an ancillary store
  type in all lower case
* "localhost" is the database server
* "postgres" is the name of the database
* "day/all" refers to a projection with the `ShardName` of "Day:All"

To pause one version of a projection in every database and for every tenant at once, rather than one agent `Uri` at a
time, see [Pausing a Projection Version Everywhere](/guide/durability/leadership-and-troubleshooting#pausing-a-projection-version-everywhere) <Badge type="tip" text="7.5" />.

## Requirements

This functionality requires Wolverine to both track running nodes and to send messages between running nodes within your
clustered Wolverine service. One way or another, Wolverine needs some kind of "control queue" mechanism for this internal
messaging. Not to worry though, because Wolverine will utilize in a very basic "database control queue" specifically for
this if you are using the `AddMarten().IntegrateWithWolverine()` integration or any database backed message persistence as a default
if you are not using any kind of external messaging broker that supports Wolverine control queues. 

At the point of this writing, the Rabbit MQ and Azure Service Bus transport options both create a "control queue" for each
executing Wolverine node that Wolverine can use for this communication in a more efficient way than the database backed 
control queue mechanism. 

Other requirements:

* `WolverineOptions.Durability.Mode` must be `Balanced` **to spread the work across multiple nodes**, since that is
  what enables leader election and the control queue. In `Solo` mode every projection and subscription agent still
  runs -- just all of them on the single node, which is why `Solo` is a reasonable development-time setting (see
  below). `Serverless` and `MediatorOnly` start no agents at all.
* In `Balanced` mode you cannot disable external transports with `StubAllExternalTransports()`, because the nodes
  need the control queue to communicate

If you are seeing any issues with timeouts due to the Wolverine load distribution, you can try:

1. Pre-generating any Marten types to speed up the "cold start" time
2. Use the `WolverineOptions.Durability.Mode = Solo` setting at development time
3. Try to use an external broker for faster communication between nodes

## With Ancillary Marten Stores <Badge type="tip" text="5.0" />

Wolverine can also distribute projections and subscriptions running in [ancillary stores](/guide/durability/marten/ancillary-stores) as well. In this case,
you do have to enable the Wolverine managed distribution on the main Marten store registration, but that applies to
all known ancillary stores. 

<!-- snippet: sample_using_distributed_projections_with_ancillary_stores -->
<a id='snippet-sample_using_distributed_projections_with_ancillary_stores'></a>
```cs
var host = await Host.CreateDefaultBuilder()
    .UseWolverine(opts =>
    {
        opts.Durability.HealthCheckPollingTime = 1.Seconds();
        opts.Durability.CheckAssignmentPeriod = 1.Seconds();

        opts.UseMessagePackSerialization();

        opts.Services.AddMarten(m =>
            {
                m.DisableNpgsqlLogging = true;
                m.Connection(Servers.PostgresConnectionString);
                m.DatabaseSchemaName = "csp2";

                m.Projections.Add<TripProjection>(ProjectionLifecycle.Async);
                m.Projections.Add<DayProjection>(ProjectionLifecycle.Async);
                m.Projections.Add<DistanceProjection>(ProjectionLifecycle.Async);
            })
            .IntegrateWithWolverine(m =>
            {
                // This makes Wolverine distribute the registered projections
                // and event subscriptions evenly across a running application
                // cluster
                m.UseWolverineManagedEventSubscriptionDistribution = true;
            });

        opts.Services.AddSingleton<ILoggerProvider>(new OutputLoggerProvider(output));

        opts.Services.AddMartenStore<ITripStore>(m =>
        {
            m.DisableNpgsqlLogging = true;
            m.Connection(Servers.PostgresConnectionString);
            m.DatabaseSchemaName = "csp3";

            m.Projections.Add<TripProjection>(ProjectionLifecycle.Async);
            m.Projections.Add<DayProjection>(ProjectionLifecycle.Async);
            m.Projections.Add<DistanceProjection>(ProjectionLifecycle.Async);
        }).IntegrateWithWolverine();

    }).StartAsync();
```
<sup><a href='https://github.com/JasperFx/wolverine/blob/main/src/Persistence/MartenTests/Distribution/with_ancillary_stores.cs#L58-L100' title='Snippet source file'>snippet source</a> | <a href='#snippet-sample_using_distributed_projections_with_ancillary_stores' title='Start of snippet'>anchor</a></sup>
<!-- endSnippet -->


## When a Projection Fails <Badge type="tip" text="7.0" />

Starting with Marten 10, Polecat 6 and Fisher 2, an async projection that throws while applying an event
*parks* the identity that failed instead of skipping the event or pausing the whole shard. The daemon drops
that one identity's slice from the batch, writes a parked row for it in the same transaction that moves the
shard's progression, and keeps right on going with every other identity. Any later events for the parked
identity are held back until you replay or discard it, and its document stays at its last good state. Nothing
is lost, because the held events are still sitting in the event store. The same goes for an event the store
can't deserialize, which parks its stream for a single-stream projection.

What that means for a projection that Wolverine is distributing across your cluster:

* A park is not a failure of the agent. The shard keeps running, so Wolverine's health check stays healthy and
  none of the paused shard machinery below kicks in. One bad document no longer stops every other document the
  projection builds.
* The parked rows live in the database, not in the node's memory, so a parked identity stays parked when
  Wolverine moves the shard to another node, and the shard's new owner is the one that replays it.
* Replaying or discarding a parked identity has to happen inside the shard that runs it. With Wolverine deciding
  which node that is, the easiest way in is the `projections parked` command, or a durable
  `RequestParkedActionAsync()` request that whichever node owns the shard picks up on its next heartbeat.
* The shard reports what it has parked in `ShardState.ParkedCount` and the `{prefix}.{projection}.{shard}.parked`
  family of metrics. Watch those, because a park doesn't make any noise in Wolverine's own agent health.

Not everything can park though. These all fall back to *pausing* the shard instead:

* An event projection or a flat-table projection
* A composite projection
* A subscription
* A multi-stream projection whose identities can only be found by scanning every event
* A systemic database failure, like a missing column
* A shard that hits the cap on parked identities, or a batch that would park too many identities at once. Those
  show up with the `ParkedLimitReached` failure category

See [Parking a Failing Projection Identity](https://shared-libs.jasperfx.net/events/parked-identities) in the JasperFx
documentation for which projections park, the guard rails, and the replay and discard API.

::: tip
If you'd rather have the 9.x behavior back, `StoreOptions.RestoreV9Defaults()` in Marten (`RestoreV5Defaults()`
in Polecat, `RestoreV1Defaults()` in Fisher) puts skipping back: the failing event is dead-lettered and the shard
moves on. You can also set the error actions yourself through `opts.Projections.Errors`, for example
`opts.Projections.Errors.ApplyErrors = ProjectionErrorAction.Pause;` if you want the shard to stop cold.
:::

A paused shard makes no further progress, and Wolverine deliberately does not restart it -- restarting would
fail on the exact same event, so the shard would thrash instead of advance.

Wolverine surfaces the paused shard so it does not simply go quiet:

* The agent's health check reports the failure **category**, the sequence number and type of the event it
  died on, and the root exception type -- enough to act on without going to dig through logs.
* `IWolverineObserver.AgentPaused(Uri agentUri, ShardFailure? failure)` fires once per transition into the
  failed state (and again if the shard recovers and later fails anew). Implement it on a custom observer to
  raise your own alert; [CritterWatch](https://critterwatch.io) uses this hook.
* A `NodeRecordType.AgentPaused` record is written to the node-record log with the classified reason, so
  the failure is readable after the fact and from another process.
* `IEventSubscriptionAgent.Failure` exposes the same `ShardFailure` value directly. It is a plain,
  serializable record -- category, the failing event, the exception message and full detail -- not an
  `Exception`, so it survives being shipped to a monitoring UI.

The category tells you what to do about it:

| Category | What it means |
|----------|---------------|
| `ApplyEvent` | Your projection code threw on an event -- the classic "poison pill". Needs a code fix, or `SkipApplyErrors`. |
| `EventSerialization` | The store could not deserialize or upcast a stored event body. Needs a serializer or data fix. |
| `UnknownEventType` | A stored event alias resolves to no known .NET type in *this* deployment -- usually a missing registration or a rollback. |
| `ProgressionOutOfOrder` | The shard's progression row moved underneath it, which almost always means two processes are running the same shard. |
| `Other` | A database outage, a timeout, or a bug. No single event can be blamed. |

Only `Other` is treated as potentially self-healing, so it is the only category Wolverine's stall detector
will auto-restart. The rest are left alone until you resolve the underlying problem, at which point
restarting or rewinding the agent picks it back up.

### Shards paused on a transient failure come back on their own <Badge type="tip" text="6.51" />

The category alone can't tell you whether waiting will fix things. A connection pool that ran dry during a big
rebuild and a missing column both come out as `Other`. So the daemon also classifies every failure as
*transient* or not, from the exception itself, on `ShardFailure.IsTransient`. Timeouts, dropped connections,
failovers, deadlocks and exhausted connection pools are transient. A missing column or a bug in your projection
is not.

When the daemon pauses a shard on a transient failure, Wolverine restarts it for you after a while, so you don't
have to bounce the pod once the database recovers:

* The first restart comes `HealthCheckPollingTime` after the failure. Every further restart of the same shard
  doubles that wait, up to a ceiling, so a shard failing on a starved connection pool doesn't keep adding load to
  exactly that pool. The count starts over once the shard has run cleanly for longer than the ceiling.
* Only a *paused* shard is restarted. A projection rebuild stops shards and leaves their old failure in place, so
  Wolverine leaves a stopped shard alone, and never touches a shard whose projection is being rebuilt.
* `ProgressionOutOfOrder` is never restarted here, whatever the exception says. It means two processes are running
  the same shard, and a restart would add a third. See [below](#a-shard-stopped-on-progressionoutoforder) for what
  happens once the other copy is gone.
* CritterWatch (or anything else wired to `OnRestarted`) is told about the restart, so the "paused" alert
  doesn't just sit there until the shard happens to read healthy again.

```csharp
// The longest wait between restarts of one shard. Default: 5 minutes
opts.Durability.TransientFailureRestartMaxBackoff = 2.Minutes();
```

::: tip
On a [warm-up node](#warming-up-a-new-release-on-its-own-nodes), the restarted shard comes back in rebuild mode
and picks up from its committed progress, so a warm-up that hits a pool timeout halfway through its replay
carries on from where it was rather than starting over.
:::

::: info
How good the transient classification is depends on your database driver. Npgsql gets this right out of the
box. Polecat and Fisher register their own rules for SQL Server and SQLite errors, because neither
`Microsoft.Data.SqlClient` nor `Microsoft.Data.Sqlite` reports transient errors on its own.
:::

### A shard stopped on ProgressionOutOfOrder <Badge type="tip" text="7.4.1" /> {#a-shard-stopped-on-progressionoutoforder}

<!-- Jeremy to review -->
A `ProgressionOutOfOrder` failure means two copies of one shard were running at the same time, on two nodes or in
two processes. The daemon stops the copy that lost the race. That copy stays registered on its node, and that node may
still own the shard's assignment row, but it isn't running and nothing restarts it on its own. Each node's
reconciliation sweep (`opts.Durability.LocalAgentReconciliationThreshold`) sorts out what's left:

* When a node runs a copy whose assignment row belongs to another node, it asks that node whether it really runs the
  shard. If the owner is running it, the local copy is stopped, just like before. If the owner says it isn't (a shard
  stopped on a failure doesn't count as running), the node takes the assignment row for its own running copy instead
  of stopping it. The old owner's sweep then stops its dead copy. If the owner doesn't answer, the row stays where it
  is and the local copy is stopped.
* A node holding a shard stopped on `ProgressionOutOfOrder` asks every other live node whether it runs that shard.
  When every node answers that it doesn't, and no other node's assignment row claims it, the node restarts the
  shard. It waits at least `HealthCheckPollingTime` after the failure first, doubling that for each further attempt,
  and gives up after three restarts that end in the same failure, at which point the shard is left alone for you to
  look at. The count starts over once the shard has run cleanly for `TransientFailureRestartMaxBackoff`. Every
  restart is logged as a warning, and CritterWatch is told about it the same way as the transient-failure restarts
  above.

Before 7.4.1, the sweep stopped the healthy copy whenever the failed copy owned the row, which left the shard running
nowhere until the next deployment ([GH-6892](https://github.com/JasperFx/wolverine/issues/6892)).

<!-- Jeremy to review -->
Both questions travel over the nodes' control endpoint. With the default database control messaging, a quiet node
checks its control queue every five seconds, so a question and its answer can take up to about ten seconds between
them. Before 7.5, a node only waited five seconds for the answer, so with database control messaging a live node could
keep looking like it hadn't answered, and a shard stopped on `ProgressionOutOfOrder` could stay stopped. A node now
waits long enough for both of those polls. The TCP control endpoint (`opts.UseTcpForControlEndpoint()`) was never
affected ([GH-7011](https://github.com/JasperFx/wolverine/issues/7011), from
[marten#6056](https://github.com/JasperFx/marten/issues/6056)).

### Rebuilding, rewinding or rebuilding one document from a tool <Badge type="tip" text="7.0" />

Under Wolverine-managed distribution, every projection or subscription shard runs as an agent on exactly one node, <!-- Jeremy to review -->
and that agent implements `IEventSubscriptionAgent`, the seam a monitoring tool like CritterWatch uses to act on a
shard without knowing which event store is behind it. Beside `Failure`, it has:

* `RebuildAsync(token)` to rebuild the projection from scratch
* `RewindAsync(sequenceFloor, timestamp, token)` to rewind this shard, and only this shard, to a sequence or a point in
  time and let it run forward from there
* `RebuildIdentityAsync(identity, token)` to rebuild the projected document of one identity from its events while
  the shard keeps running. It uses the shard's own tenant, so you pass only the identity, and it returns the
  `IdentityRebuildResult` from JasperFx.Events. It only works for a single-stream aggregation that has committed at
  least once and isn't being rebuilt, and throws `IdentityRebuildRefusedException` otherwise

All three have to run on the node that runs the shard, so call them from a message handler through
`IMessageContext.InvokeOnAgentOrForwardAsync<IEventSubscriptionAgent>(agentUri, ...)`, which runs the action when the
agent is local and forwards the message to the owning node when it isn't.

## A Node That Stops Can Hand Its Agents Over <Badge type="tip" text="7.5" /> {#a-node-that-stops-hands-its-agents-over}

<!-- Jeremy to review -->
By default, a node that gets its stop signal in a rolling deploy, a scale-in or a node drain stops all of its agents at
the end of its shutdown, and the leader places them on the other nodes once the node is gone. With a large agent universe,
that is a pause for every projection on that node, from the moment the first agent stops until the leader's next
evaluation after the last one did.

From 7.5 you can opt in to having a node leave the cluster in an orderly way before it shuts down:

```csharp
builder.Host.UseWolverine(opts =>
{
    // Opt in: a stopping node hands its agents over to the other nodes first.
    // Default is false, which stops a node exactly as before
    opts.Durability.HandOverAgentsOnShutdown = true;
});
```

With that on, a node that gets its stop signal:

1. Marks itself as leaving in its node row. The leader places nothing on it any more, and it refuses starts that were
   already on their way. A start still in progress at that moment reverts itself once it completes, and one the node had
   already given up on (`AgentProgressStallTimeout`) is neither waited for nor handed over.
2. If it is the leader, lets the moves it has begun finish and gives up the leadership. A leaving node never becomes the
   leader. Who takes over is unchanged: whichever of the remaining nodes takes the leadership lock first. The leaving node
   tells the oldest of them first so it doesn't have to wait for its next health check. With
   [newest-first succession](/guide/durability/leadership-and-troubleshooting#newest-first-leader-succession)
   <Badge type="tip" text="7.5" /> it tells the newest instead, and the older nodes leave the leadership to it.
3. The leader has it hand its agents over, one group at a time. For a multi-database store a group is a shard database:
   its agents stop on the leaving node and start on their new node, and then the next database goes. A few databases move
   at the same time, and every other one keeps running where it is until its turn.
4. Once there is nothing left to hand over, or the time for it is up, the node goes on with its normal shutdown. Agents it
   still had by then are placed again when it is gone.

A node doesn't wait when it has no agents, when it is the last node, or when nothing else can run what it has, like the
previous version of a projection on the last node of the previous release. Durability agents move along, but the
shutdown doesn't wait for them.

Two copies of a shard can never run at the same time, so a database is still paused while it moves: for as long as its
shards take to stop, one control message, and the start on the other node.

Only the node that leaves needs the setting. The other 7.5 nodes, and the leader, always cooperate with a node that says
it is leaving.

### A leaving node that goes silent

A node that said it was leaving and then stops writing its health check has most likely been killed at the end of its
grace period, so the other nodes give up on it sooner than on a healthy node:

```csharp
// How long a leaving node may go without a health check before the others count it as gone
// and place its agents elsewhere. Default: 20 seconds, and never longer than StaleNodeTimeout
opts.Durability.LeavingNodeStaleTimeout = TimeSpan.FromSeconds(20);
```

A leaving node writes its health check several times within that period until its row is gone. If it was only paused --
a long garbage collection, a host that froze it -- and comes back after its peers took over its agents, it stops the
copies another node runs by then, and the hand-over that was under way ends instead of starting those agents on yet
another node. What nobody took over yet is claimed again and handed over afresh.

### How long it may take

```csharp
// How long a stopping node may take to leave the cluster, everything included.
// default: null, two thirds of HostOptions.ShutdownTimeout, so 20 seconds
opts.Durability.NodeHandOverTimeout = TimeSpan.FromSeconds(60);
```

An application with a handful of agents is done in a few seconds. With hundreds of databases, give it more time, and have
Kubernetes wait at least as long. The easiest way is to raise the shutdown timeout of the host, because the hand-over
takes its share of it, and everything it does -- a leader finishing its moves, the hand-overs still under way when the time
is up -- stays inside `NodeHandOverTimeout`, so the rest of the shutdown keeps its share:

```csharp
builder.Services.Configure<HostOptions>(x => x.ShutdownTimeout = TimeSpan.FromSeconds(90));
```

```yaml
spec:
  template:
    spec:
      # Longer than HostOptions.ShutdownTimeout. After this the pod is killed, whatever it was doing.
      terminationGracePeriodSeconds: 100
```

`NodeHandOverTimeout = TimeSpan.Zero` turns the hand-over off again, even with `HandOverAgentsOnShutdown` on.

### Starting it from a preStop hook

The hand-over begins on the stop signal. To empty a node while it still takes HTTP requests, start it earlier:

```csharp
app.MapPost("/internal/leave", (IWolverineRuntime runtime, CancellationToken cancellation)
    => runtime.Agents.LeaveClusterAsync(cancellation));
```

```yaml
lifecycle:
  preStop:
    exec:
      command: ["curl", "-s", "-X", "POST", "http://localhost:8080/internal/leave"]
```

`LeaveClusterAsync()` works whether or not `HandOverAgentsOnShutdown` is on: calling it is asking for exactly this, and
the shutdown that follows waits for the leave it began instead of starting another. It completes when the agents are gone
or `NodeHandOverTimeout` has passed. The node keeps handling messages and requests until the host stops. There is no way
back: it takes agents again after a restart, so don't expose the endpoint outside the pod. The time a `preStop` hook takes
counts towards `terminationGracePeriodSeconds`.

### In a rolling deploy

By default a new pod is up before an old one stops, and the leader gives it its share of the agents right away. Then the
old pod stops, and its agents move as well. Setting `AssignmentSettlePeriod` (below) to a little more than the time
between those two makes the new pod wait and take over what the old one hands over, so the agents of the other nodes stay
where they are.

Leadership succession doesn't know which nodes are about to be replaced, so in a rolling deploy the leadership may move
more than once: the oldest remaining nodes are usually the next ones to go. Each leader that leaves finishes what it began
and hands over like any other node, so that costs a leadership move each time, not a pause of the agents. To have the
newest node, which usually runs the new release, take over instead, opt in to
[newest-first succession](/guide/durability/leadership-and-troubleshooting#newest-first-leader-succession)
<Badge type="tip" text="7.5" /> with `opts.Durability.LeaderSuccession = LeaderSuccession.NewestFirst`.

During the upgrade to 7.5 itself, nodes on an older version stop the way they always did. A 7.5 node that leaves a cluster
with an older leader is recognized as a node without workloads: the leader moves its agents on its next evaluation, with
the reassignments it already had.

## Waiting for the Node Set to Settle <Badge type="tip" text="6.x" />

A rolling deploy brings pods up one at a time. The leader assigns agents against whatever nodes exist at
that instant, so every pod that joins afterwards triggers another rebalance that moves agents again. On a
large agent universe -- database-per-tenant Marten with one subscription agent per tenant per projection -- 
each of those waves is thousands of agent starts and stops, and the fleet is below full throughput until
the last one lands.

`AssignmentSettlePeriod` makes the leader wait for the node set to go quiet before it assigns:

```csharp
opts.Durability.AssignmentSettlePeriod = TimeSpan.FromSeconds(30);  // default: TimeSpan.Zero, off
opts.Durability.MaxAssignmentSettleTime = TimeSpan.FromMinutes(1);  // default
opts.Durability.AssignmentSettleNodeCount = 0;                      // default, off
```

Only nodes *joining* are waited out. A node that leaves has taken its agents with it, so that work is
running nowhere -- and from 7.5, a node that is leaving with `HandOverAgentsOnShutdown` on
[hands its agents over](#a-node-that-stops-hands-its-agents-over) at that moment -- so a departure is assigned immediately and cancels any wait in progress, which is what keeps
a real node loss (or a leader takeover) as responsive as it was before. `MaxAssignmentSettleTime` bounds the
wait from the first join, so a cluster that keeps gaining nodes -- an autoscaler ramping up, or a node
flapping -- is still served.

`AssignmentSettleNodeCount` ends the wait early: once that many nodes are live the leader assigns without
waiting the period out. Use it on a cold start of a deployment whose replica count you know, where the timer
is then only the fallback for a pod that never arrives. Leave it off for a rolling deploy -- the outgoing
pods are still live and counted, so the target is met on the first tick and nothing is ever waited out.

The cost of a non-zero settle period is that a cold start runs no agents at all until it elapses, which is
why the default is off. Size it against the rollout it is meant to absorb: tens of seconds for a deploy whose pods
come up within a minute of each other.

### The first node of a cold cluster <Badge type="tip" text="6.49" />

Even with the settle period off, the very first node of a cold cluster holds its placement back for one
evaluation. With nobody else in the node table yet, every distribution would hand that node the whole agent
universe, and each node that registers afterwards would then be served out of the first node's own lane as a
stop-then-start of everything it had already started. One tick is enough for pods that start together to
register and take their share from the outset.

```csharp
opts.Durability.LeaderColdStartHoldEvaluations = 1;  // default; 0 turns it off
```

The hold only applies while the first node is alone and only when the wave it is holding is larger than
`AgentStartBatchSize`, so a single node that genuinely runs a handful of agents is not made to wait for peers
that are never coming. A rollout whose pods arrive over a longer period is what `AssignmentSettlePeriod` is for.

## Keeping a Node Out of Leadership <Badge type="tip" text="6.49" />

Any node can be elected leader and run the agent assignment, including a warm-up node of a blue/green
rollout -- whose own store enumerates the *new* version's agents, which makes it the least representative
node in the cluster to evaluate from. A node can opt out:

```csharp
opts.Durability.LeadershipEligible = false;  // default: true
```

An ineligible node still heartbeats, ejects stale peers, reconciles and sweeps its own agents, and runs
whatever assignments the leader gives it. It simply never contends for the leadership lock, and steps down
if the setting changed underneath an existing lease. At least one node of the cluster must be eligible, or
nothing is ever assigned.

## Warming Up a New Release on Its Own Nodes <Badge type="tip" text="6.51" />

Let's say your next release bumps the version of a big async projection, and rebuilding that projection from
scratch takes hours. You don't want your users looking at a half built read model in the meantime, so the
natural thing to do is to stand up the new release ("green") next to the release that's currently serving
traffic ("blue"), let green catch the new projection versions up off to the side, and only then cut over.

::: tip
If all you need is that the prior version stays readable while the next one is built, one ordinary deployment is enough.
See [Building a New Projection Version on the Same Nodes](#building-a-new-projection-version-on-the-same-nodes).
:::

The catch is that green has to be part of the same Wolverine cluster to get those projection agents assigned to
it at all -- and a normal Wolverine node in that cluster will also happily pick up messages from its listeners,
recover persisted envelopes, and run scheduled messages with the *new* code. If that new code appends an event
type the blue release doesn't know about yet, every async projection on blue that reads that event type stops
with an `UnknownEventTypeException`. Ask us how we know.

Instead, start the green nodes as warm-up nodes:

```csharp
// Only on the green nodes, and only until you cut over to them
opts.Durability.NodeRole = NodeRole.Warmup;  // default: NodeRole.Serving
```

A warm-up node takes part in the agent cluster through its control queue, and otherwise stays out of the way:

* It never becomes the leader (it implies `LeadershipEligible = false` from above)
* It is only ever assigned the projection agents that *no* serving node declares -- in other words, the new
  versions of your bumped projections. The shared, un-bumped projections stay put on blue, so green joining or
  leaving the cluster doesn't shuffle them around
* It never runs event subscriptions, only projections. A subscription is a side effect by definition, and blue
  keeps running all of them until the cut over
* It runs its projection agents in the daemon's *rebuild* mode, so `RaiseSideEffects()` never fires and no
  messages are published from those projections. Unlike a real rebuild, the agent keeps following the event
  store, and a restarted warm-up node picks up where it left off instead of starting over
* It listens to its own control endpoint and nothing else. No application listeners, no inbox or outbox
  recovery, no durability agents, no polling for scheduled messages, no recurring schedules, no exclusive or
  leader-pinned listeners

To cut over, restart the green nodes as `NodeRole.Serving` -- usually that's just flipping a configuration value
in your deployment. The projection agents then carry on in normal continuous mode from the same progress, and
regular blue/green behavior takes over from there.

::: warning
Upgrade your *serving* nodes to a Wolverine version that understands node roles before you roll out a warm-up
node. The role travels to the leader as a marker in the node's capabilities, so there's no database schema
change involved, but the leader is always one of your serving nodes, and an older leader will simply ignore the
marker and assign agents to green like it always has.
:::

::: tip
If every serving node goes away while green is still warming up, nothing gets reassigned at all: a warm-up node
never leads, so there's no leader to do the assignment. Green keeps exactly what it was running. That's on
purpose -- a crash during a warm-up should never quietly turn the new release into production.
:::

### What Wolverine can't turn off for you

Wolverine can only enforce the role inside its own runtime. The rest of your application is still running on a
warm-up node, so you'll want to walk through this checklist yourself:

* **Your own hosted services.** Any `BackgroundService` or `IHostedService` that polls for work (file imports,
  say) will happily run on green. Check the role and bail out early:

  ```csharp
  public class FileImportPoller(IWolverineRuntime runtime) : BackgroundService
  {
      protected override async Task ExecuteAsync(CancellationToken stoppingToken)
      {
          if (runtime.Options.Durability.NodeRole == NodeRole.Warmup) return;

          // poll for files...
      }
  }
  ```

* **HTTP traffic.** Keep the green pods out of your load balancer, i.e. the Kubernetes `Service` selector, until
  you cut over. Your health check endpoints still need to answer of course.
* **Calling `IMessageBus.InvokeAsync()` from your own code.** That runs the handler inline on whatever node calls
  it, warm-up node or not.
* **Inline side effects in an `EventProjection`.** Rebuild mode stops `RaiseSideEffects()`, but anything your own
  projection code does directly inside an `Apply()` method runs regardless of the mode.

## Deploying a Projection Version Without Starting It {#deploying-a-projection-version-without-starting-it}

A projection version registered with Marten's `StartWhenReleased()` is deployed, but doesn't build until you
[release it](https://martendb.io/events/projections/rebuilding#deploying-a-new-version-without-starting-it).
Wolverine doesn't assign a held version to any node. Every node looks for releases on its heartbeat, so once you
release the version, it starts on a node that has it, without a restart. That also works for warm-up nodes, and in a
cluster where only the green nodes know the version.

## Building a New Projection Version on the Same Nodes {#building-a-new-projection-version-on-the-same-nodes}

With Marten's [`KeepPriorVersion()`](https://martendb.io/events/projections/rebuilding) one deployment runs two versions
of a projection: the one your users read, and the next one that is being built from history. You don't need warm-up nodes
or a second deployment for that. The new version is ordinary work for the cluster, and Wolverine places it so that it
stays out of the way:

* **While the release is rolled out**, some nodes know the new version and others don't. Each new node only gets the
  share of the build it will have once every node runs the release, rather than the whole build at once. The rest waits,
  as `UnplacedReason.AwaitingRollout`. Nobody notices, because everything is still served from the prior version.
* **What is served moves as little as possible.** When a node goes away during the rollout, its agents go to a node that
  stays, instead of to one that is about to be replaced as well.
* **When a node has too much**, by count or by [load](/guide/durability/leadership-and-troubleshooting#capacity-aware-agent-assignment),
  it gives up agents that build before agents that are served.
* **What is served starts first.** A node starts its agents in batches, and whatever it has to build waits until everything
  that is served has started.
* **With [database affinity](#database-affine-distribution-for-multi-database-stores)**, a build goes to the node that has
  the database open already, as long as that node has room for it.

::: warning
In a canary deployment that stays at, say, one new node out of ten, that node builds a tenth of the new version. The rest
waits for the other nodes. Finish the rollout to build all of it.
:::

How many shards build at the same time is up to Marten, per database and per database server over all nodes. See
[building without getting in the way](https://martendb.io/events/projections/rebuilding#building-without-getting-in-the-way).

### Two settings for the rollout itself

Turn these on, on every node:

```csharp
opts.Durability.HandOverAgentsOnShutdown = true;
opts.Durability.LeaderSuccession = LeaderSuccession.NewestFirst;
```

* With `HandOverAgentsOnShutdown` a node that is replaced [hands its agents over](#a-node-that-stops-hands-its-agents-over)
  while it still runs, and starts with what is served. Without it, they are only placed on another node once it is gone.
* With [newest-first succession](/guide/durability/leadership-and-troubleshooting#newest-first-leader-succession) a leader
  that is replaced passes the leadership to the newest node, which has the new release. By default it usually goes to the
  oldest one, which is about to be replaced too. The leader divides the build, so when the release also brings a newer
  Wolverine, this way it is the new code that does so.

Both are about what a node does when it leaves, so the release that is *being replaced* has to have them. Turn them on
one release before the one with the new projection version.

### Scaling out for the build

Three metrics tell you how much work there is:

| Metric | Published by | Meaning |
| --- | --- | --- |
| `marten.projection.build.events_behind` | each node | Events that the new versions on that node still have to process. Tagged by `projection` and `version` |
| `marten.projection.build.shards` | each node | Shards of the new versions on that node that are behind, including the ones that wait for their turn |
| `wolverine.agents.unplaced` | the leader | Agents without a node. Tagged by `source`, `wolverine.agent.scheme` and `wolverine.agent.unplaced_reason` |

None of them has a tag for the tenant or the database, so the number of series stays the same however many you have. The
first two are on the `Marten` meter and the last one is on the `Wolverine` meter.

This is an example for [KEDA](https://keda.sh), with the metrics in Prometheus. The names are the same whether Prometheus
scrapes your application or gets the metrics through OTLP:

```yaml
apiVersion: keda.sh/v1alpha1
kind: ScaledObject
metadata:
  name: trips
spec:
  scaleTargetRef:
    name: trips # your Deployment
  minReplicaCount: 3 # what serves your users without a build
  maxReplicaCount: 8 # what your database servers can take
  fallback:
    failureThreshold: 5
    replicas: 3
    behavior: currentReplicasIfHigher # keep going when Prometheus is away
  advanced:
    horizontalPodAutoscalerConfig:
      behavior:
        scaleUp:
          policies:
            - type: Pods
              value: 1
              periodSeconds: 120
        scaleDown:
          stabilizationWindowSeconds: 900
          policies:
            - type: Pods
              value: 1
              periodSeconds: 300
  triggers:
    # One replica for every 10 million events that new projection versions still have to process
    - type: prometheus
      metadata:
        serverAddress: http://prometheus.monitoring.svc:9090
        query: sum(marten_projection_build_events_behind{job="trips"})
        threshold: "10000000"
    # One more replica as long as agents wait because every node is full. Only with capacity-aware assignment
    - type: prometheus
      metadata:
        serverAddress: http://prometheus.monitoring.svc:9090
        query: |
          count(target_info{job="trips"}) + 1
            and on() sum(wolverine_agents_unplaced{job="trips",wolverine_agent_unplaced_reason="AwaitingCapacity"}) > 0
        threshold: "1"
```

The numbers are yours to choose. A few things to know when you do:

* **More nodes only help when the nodes are the bottleneck.** If the build is held back by the limit per database server,
  then the shards on a new node wait just as long. Raise the limit first, or leave `maxReplicaCount` where it is.
* **Don't scale on `AwaitingRollout`.** Those agents wait for the deployment to finish, not for more nodes.
* **Scale in slowly.** Every node that leaves hands its agents to the others. A build continues from its last committed
  progress, but a lot of those moves right after each other is work for nothing.
* **Don't go to zero replicas.** Somebody has to run the projections that report the metrics.

## Memory at Scale: Tenants x Projections <Badge type="tip" text="7.0" />

If you combine this distribution with per-tenant event partitioning or lots of tenant databases, Wolverine ends
up running one agent per projection per tenant. 2,000 tenants times 20 async projections is 40,000 agents spread
across your cluster, and it's natural to assume that the agent count is what's eating your memory. It mostly isn't.

An idle, caught up agent is cheap. We measured roughly 13 KB of live objects per agent, and only about 1.3 KB of that
is Wolverine's own bookkeeping. The rest is the async daemon's per-shard machinery, and Wolverine-managed
distribution and Marten's own `AddAsyncDaemon()` use the same memory for the same set of shards.

What costs real memory is a shard that is *behind*. A shard that's behind keeps loading pages of events ahead of
itself until it holds `MaximumHopperSize` events in memory, and that's 2 x `BatchSize` by default, or 1,000 events
with the default `BatchSize` of 500. That's a perfectly sensible bound for one shard, but it's a bound *per shard*,
so the rough math for your peak memory is:

```
(number of shards behind) x MaximumHopperSize x (size of one deserialized event)
```

The easiest way to get a lot of shards behind at the same time is to bump the version of a projection in a
multi-tenant system, because the new version starts over from zero for *every* tenant at once.

### Put a budget on what the tenant agents can load

If you're using per-tenant event partitioning (`UseTenantPartitionedEvents`), you can cap the total instead with
`TenantLoadBudget`:

<!-- snippet: sample_budget_what_tenant_agents_can_load -->
<a id='snippet-sample_budget_what_tenant_agents_can_load'></a>
```cs
using var host = await Host.CreateDefaultBuilder()
    .UseWolverine(opts =>
    {
        opts.Services.AddMarten(m =>
            {
                m.Connection(Servers.PostgresConnectionString);

                // One agent per projection per tenant
                m.Events.TenancyStyle = TenancyStyle.Conjoined;
                m.Events.UseTenantPartitionedEvents = true;

                m.Projections.Add<TripProjection>(ProjectionLifecycle.Async);
                m.Projections.Add<DayProjection>(ProjectionLifecycle.Async);

                // The most events this node's tenant agents may hold
                // loaded, but not yet committed, across every projection
                // and database of this store. 0, the default, is unbounded
                m.Projections.TenantLoadBudget = 50_000;

                // Stop handing out new pages at 90% of the GC's high
                // memory load threshold, whatever the budget still allows.
                // 0.9 is the default, and null turns it off
                m.Projections.TenantLoadMemoryThreshold = 0.9;
            })
            .IntegrateWithWolverine(m => m.UseWolverineManagedEventSubscriptionDistribution = true);
    }).StartAsync();
```
<sup><a href='https://github.com/JasperFx/wolverine/blob/main/src/Persistence/MartenTests/Distribution/Support/SingleTenantContext.cs#L174-L202' title='Snippet source file'>snippet source</a> | <a href='#snippet-sample_budget_what_tenant_agents_can_load' title='Start of snippet'>anchor</a></sup>
<!-- endSnippet -->

`TenantLoadBudget` is how many events the store's tenant agents may hold in memory on one node, loaded but not yet
committed, across every projection and every database of that store. Each agent reserves a page against the budget
before it loads. While there's room, loads go straight through. When there isn't, the agents get in line and are
let in one page at a time, in turn, so every tenant keeps moving and none of them falls behind indefinitely. A
waiting agent stays running and assigned to its node -- it just doesn't load anything until it's its turn.

`TenantLoadMemoryThreshold` watches the process itself. Once memory use reaches that fraction of the GC's high
memory load threshold (0.9 by default), no new pages are handed out until the events already in flight drain, no
matter how much of the budget is left. Set it to `null` if you only want the event count.

::: tip
The budget is off by default. There's no magic number here, because it depends on how big your events are and how
much memory your nodes have, but you can't set it so low that you stop the daemon. A load is always allowed when
nothing else is in flight, so a budget that's too small just slows things down.
:::

::: warning
The budget only covers per-tenant agents, which is what you get with `UseTenantPartitionedEvents`. With database
per tenant multi-tenancy and no tenant partitioning, Wolverine runs one agent per projection per *database*, and
each of those is bounded by its own `MaximumHopperSize` and the per-database settings below. Also, set the budget
in your `AddMarten()` configuration. It's read when the store's first daemon is built, and changing it later does
nothing.
:::

### Sizing the hopper

Since JasperFx 3.0, `MaximumHopperSize` defaults to 2 x `BatchSize` instead of a flat 5,000
([jasperfx#1076](https://github.com/JasperFx/jasperfx/issues/1076)), which gives each shard one page being worked
and one page ready to go. That's usually what you want, but you can still tune either one per projection:

<!-- snippet: sample_size_the_projection_hopper_for_many_tenants -->
<a id='snippet-sample_size_the_projection_hopper_for_many_tenants'></a>
```cs
using var host = await Host.CreateDefaultBuilder()
    .UseWolverine(opts =>
    {
        opts.Services.AddMarten(m =>
            {
                m.Connection(Servers.PostgresConnectionString);

                // Keep the in-memory prefetch at about 2 x BatchSize
                // for every async projection
                m.Projections.Add<TripProjection>(ProjectionLifecycle.Async, o =>
                {
                    o.BatchSize = 250;
                    o.MaximumHopperSize = 500;
                });

                m.Projections.Add<DayProjection>(ProjectionLifecycle.Async, o =>
                {
                    o.BatchSize = 250;
                    o.MaximumHopperSize = 500;
                });

                // These are per database, and they pace work rather than
                // bound memory. 4 is the default for both
                m.Projections.MaxConcurrentEventLoadsPerDatabase = 4;
                m.Projections.MaxConcurrentBatchWritesPerDatabase = 4;
            })
            .IntegrateWithWolverine(m => m.UseWolverineManagedEventSubscriptionDistribution = true);
    }).StartAsync();
```
<sup><a href='https://github.com/JasperFx/wolverine/blob/main/src/Persistence/MartenTests/Distribution/Support/SingleTenantContext.cs#L138-L168' title='Snippet source file'>snippet source</a> | <a href='#snippet-sample_size_the_projection_hopper_for_many_tenants' title='Start of snippet'>anchor</a></sup>
<!-- endSnippet -->

If you'd rather keep that next to the projection itself, the same `AsyncOptions` are available as `Options` inside
the projection's constructor:

```csharp
public class TripProjection : SingleStreamProjection<Trip, Guid>
{
    public TripProjection()
    {
        Options.BatchSize = 250;
        Options.MaximumHopperSize = 500;
    }
}
```

::: warning
If you've set `MaximumHopperSize` explicitly, don't just shrink `BatchSize` by itself. The hopper stays where you
set it, so a shard holds 50 small pages instead of 10 big ones, and it drains more slowly with the extra per-page
overhead. In our testing, dropping `BatchSize` to 100 without touching `MaximumHopperSize` actually *raised* peak
memory.
:::

### The other knobs, and what they do and don't bound

Most of the other daemon settings pace the work rather than cap how much of it sits in memory:

* `MaxConcurrentBatchWritesPerDatabase` (on `StoreOptions.Projections`, default 4) is the throttle that loaded
  pages queue up behind. It's per *database*, so 500 databases means up to 2,000 concurrent writes across the
  cluster. Raising it only helps if your database server can keep up, and it doesn't bound memory
* `MaxConcurrentEventLoadsPerDatabase` (default 4) bounds how many loads run at once, not how many loaded pages a
  shard keeps. Lowering it slows down how fast the hoppers fill, but they still fill
* `SerializeTenantProjectionBatches` (on `StoreOptions.Projections`, default false) is the other half of the
  tenant budget. The budget covers events that are loaded, while this covers batches that are *built* and waiting
  to be written. With it on, the tenant agents of one projection build and commit their batches one at a time on
  each node, so you hold one built batch per projection instead of one per tenant. The price is throughput,
  because one projection's tenants no longer build in parallel. Like the budget, it only applies to per-tenant
  agents
* `MaxConcurrentSideEffectGateWarmupsPerDatabase` (default 0, meaning unbounded) only applies to projections that
  have `GateSideEffectsBehindPriorVersion` on in their `AsyncOptions`, which is the default since JasperFx 3.0. With
  that on, it caps how many new-version shards per database warm up and load at the same time
* `CacheLimitPerTenant` (per projection, default 0) turns on an aggregate cache per tenant. Keep it at 0 or very
  small, because whatever you set gets multiplied by tenants times projections
* `RebuildFlushThreshold` (per projection, default 0) only matters in rebuild mode, and it defers writes by
  holding documents in memory per shard. Leave it at 0 for this kind of workload
* `opts.Durability.MaxAgentStartParallelism` made no measurable difference to peak memory in our testing

### Move the warm-up off your serving nodes

If the shards that are behind are the new versions of projections in a blue/green rollout, you can also keep them
off the nodes that serve your traffic altogether. Start the new release as warm-up nodes with
`opts.Durability.NodeRole = NodeRole.Warmup` as described in
[Warming Up a New Release on Its Own Nodes](#warming-up-a-new-release-on-its-own-nodes), and the rebuilding shards'
hoppers live on those nodes instead of on blue. You still want the hopper sizing above on the warm-up nodes, but now
a big warm-up can't take down the nodes that are serving your users.

## Agent Start Retries <Badge type="tip" text="6.x" />

An agent's very first assignment can race the subsystems it depends on coming up -- an event-subscription
shard evaluated before its store's high-water detection is running, for instance, which on a multi-store
host could leave a different shard idle on every boot. Wolverine retries a failed agent start locally a
couple of times before leaving it to the next assignment reevaluation:

```csharp
opts.Durability.AgentStartRetryAttempts = 2;                       // default
opts.Durability.AgentStartRetryDelay = TimeSpan.FromMilliseconds(250);  // default, multiplied by attempt number
```

Set `AgentStartRetryAttempts` to `0` to disable the local retry entirely. A failure that outlives the
retries is logged and picked up again on the next `CheckAssignmentPeriod` tick, exactly as before.
