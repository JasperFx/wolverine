# PostgreSQL Integration

::: info
Wolverine can happily use the PostgreSQL durability options with any mix of Entity Framework Core and/or
Marten as a higher level persistence framework
:::

Wolverine supports a PostgreSQL backed message persistence strategy and even a PostgreSQL backed messaging transport
option. To get started, add the `WolverineFx.Postgresql` dependency to your application:

```bash
dotnet add package WolverineFx.Postgresql
```

The message storage tables are created and migrated by [Weasel](https://weasel.jasperfx.net/postgresql/). Its [command line tools](https://weasel.jasperfx.net/cli/) can apply, check or script them for a deployment.

## Message Persistence

To enable PostgreSQL to serve as Wolverine's [transactional inbox and outbox](./), you just need to use the `WolverineOptions.PersistMessagesWithPostgresql()`
extension method as shown below in a sample:

<!-- snippet: sample_setup_postgresql_storage -->
<a id='snippet-sample_setup_postgresql_storage'></a>
```cs
var builder = WebApplication.CreateBuilder(args);
var connectionString = builder.Configuration.GetConnectionString("postgres");

builder.Host.UseWolverine(opts =>
{
    // Setting up Postgresql-backed message storage
    // This requires a reference to Wolverine.Postgresql
    opts.PersistMessagesWithPostgresql(connectionString!);

    // Other Wolverine configuration
});

// This is rebuilding the persistent storage database schema on startup
// and also clearing any persisted envelope state
builder.Host.UseResourceSetupOnStartup();

var app = builder.Build();

// Other ASP.Net Core configuration...

// Using JasperFx opens up command line utilities for managing
// the message storage
return await app.RunJasperFxCommands(args);
```
<sup><a href='https://github.com/JasperFx/wolverine/blob/main/src/Persistence/PersistenceTests/Samples/DocumentationSamples.cs#L174-L199' title='Snippet source file'>snippet source</a> | <a href='#snippet-sample_setup_postgresql_storage' title='Start of snippet'>anchor</a></sup>
<!-- endSnippet -->

## Connecting with Aspire or a Named Connection String <Badge type="tip" text="6.52" />

Let's say you're running your system under [.NET Aspire](/guide/aspire), and your AppHost declares a PostgreSQL
database and references it from your Wolverine service:

```csharp
// In the AppHost
var database = builder.AddPostgres("server").AddDatabase("wolverinedb");

builder.AddProject<Projects.MyService>("service")
    .WithReference(database)
    .WaitFor(database);
```

Aspire hands your service the connection string at `ConnectionStrings:wolverinedb`, and all you need to tell Wolverine
is that name. In the sample below, the in memory configuration is just standing in for what Aspire would supply:

<!-- snippet: sample_postgresql_persistence_using_named_connection -->
<a id='snippet-sample_postgresql_persistence_using_named_connection'></a>
```cs
using var host = await Host.CreateDefaultBuilder()
    .ConfigureAppConfiguration(c => c.AddInMemoryCollection(new Dictionary<string, string?>
    {
        // Under Aspire, builder.AddPostgres("server").AddDatabase("wolverinedb") plus
        // .WithReference(...) in the AppHost supplies this
        ["ConnectionStrings:wolverinedb"] = Servers.PostgresConnectionString
    }))
    .UseWolverine(opts =>
    {
        opts.Durability.Mode = DurabilityMode.Solo;

        // Resolve the "wolverinedb" connection string from IConfiguration
        opts.PersistMessagesWithPostgresqlUsingNamedConnection("wolverinedb", "named5127");
    })
    .UseResourceSetupOnStartup()
    .StartAsync(TestContext.Current.CancellationToken);
```
<sup><a href='https://github.com/JasperFx/wolverine/blob/main/src/Persistence/PostgresqlTests/named_connection_5127.cs#L56-L75' title='Snippet source file'>snippet source</a> | <a href='#snippet-sample_postgresql_persistence_using_named_connection' title='Start of snippet'>anchor</a></sup>
<!-- endSnippet -->

There's no need to pull the connection string out of `IConfiguration` yourself. Wolverine resolves it once the
application's container exists, but before the message store is built. If the name is missing, Wolverine fails at
startup with a single error that lists every missing connection string the application asked for.

If you're also using Aspire's *client* integration in your service with `builder.AddNpgsqlDataSource("wolverinedb")`, there's already a pooled
`NpgsqlDataSource` in your container, and you can have Wolverine use that very same data source:

<!-- snippet: sample_postgresql_persistence_using_data_source_from_container -->
<a id='snippet-sample_postgresql_persistence_using_data_source_from_container'></a>
```cs
// e.g. registered by Aspire's builder.AddNpgsqlDataSource("wolverinedb")
opts.Services.AddSingleton(dataSource);

opts.PersistMessagesWithPostgresqlUsingDataSourceFromContainer(schemaName: "named5127");
```
<sup><a href='https://github.com/JasperFx/wolverine/blob/main/src/Persistence/PostgresqlTests/named_connection_5127.cs#L98-L105' title='Snippet source file'>snippet source</a> | <a href='#snippet-sample_postgresql_persistence_using_data_source_from_container' title='Start of snippet'>anchor</a></sup>
<!-- endSnippet -->

By default Wolverine resolves `NpgsqlDataSource` from the container when the message store is built, but you can pass a
function to pick a keyed registration instead, e.g. `s => s.GetRequiredKeyedService<NpgsqlDataSource>("wolverinedb")`. Wolverine does not dispose a data source it gets from
the container.

If you're using [multi-tenancy with a database per tenant](#multi-tenancy), the static tenant databases can be
resolved by name too:

<!-- snippet: sample_postgresql_static_tenants_using_named_connections -->
<a id='snippet-sample_postgresql_static_tenants_using_named_connections'></a>
```cs
using var host = await Host.CreateDefaultBuilder()
    .ConfigureAppConfiguration(c => c.AddInMemoryCollection(new Dictionary<string, string?>
    {
        ["ConnectionStrings:wolverinedb"] = Servers.PostgresConnectionString,
        ["ConnectionStrings:tenant1db"] = Servers.PostgresConnectionString
    }))
    .UseWolverine(opts =>
    {
        opts.Durability.Mode = DurabilityMode.Solo;

        opts.PersistMessagesWithPostgresqlUsingNamedConnection("wolverinedb", "named5127")
            .RegisterStaticTenantsUsingNamedConnections(tenants =>
            {
                // tenant id, then the name of its connection string
                tenants.Register("tenant1", "tenant1db");
            });
    })
    .StartAsync(TestContext.Current.CancellationToken);
```
<sup><a href='https://github.com/JasperFx/wolverine/blob/main/src/Persistence/PostgresqlTests/named_connection_5127.cs#L125-L146' title='Snippet source file'>snippet source</a> | <a href='#snippet-sample_postgresql_static_tenants_using_named_connections' title='Start of snippet'>anchor</a></sup>
<!-- endSnippet -->

See [Aspire Integration](/guide/aspire) for the full picture.

## Rotating Credentials on Connections <Badge type="tip" text="7.1" /> {#rotating-credentials-on-connections}

Npgsql asks a data source for the password each time it opens a new physical connection. So if you hand Wolverine an
`NpgsqlDataSource` built with `NpgsqlDataSourceBuilder.UsePeriodicPasswordProvider()`, rotating credentials such as
Entra ID or AWS IAM tokens just work. That's what `PersistMessagesWithPostgresql(NpgsqlDataSource)`,
`PersistMessagesWithPostgresqlUsingDataSourceFromContainer()` and `RegisterStaticTenantsByDataSource()` are for.

When Wolverine builds the data source itself from a connection string, use `ConfigureDataSource()` to configure the
`NpgsqlDataSourceBuilder` first. Wolverine applies it to the main message store when it is configured with a
connection string, and to every tenant database it finds by connection string, whether the tenants are static, your
own `ITenantedSource<string>`, or in the master table. Data sources you pass to Wolverine yourself are left alone.

```csharp
using Azure.Core;
using Azure.Identity;
using Npgsql;

var credential = new DefaultAzureCredential();
var scopes = new TokenRequestContext(["https://ossrdbms-aad.database.windows.net/.default"]);

builder.UseWolverine(opts =>
{
    // No password in the connection string
    opts.PersistMessagesWithPostgresql("Host=myserver.postgres.database.azure.com;Database=orders;Username=orders-app")
        .ConfigureDataSource(dataSource =>
        {
            // Asks for a new token every 55 minutes, and retries after 5 seconds if that fails
            dataSource.UsePeriodicPasswordProvider(async (_, cancellation) =>
            {
                var token = await credential.GetTokenAsync(scopes, cancellation);
                return token.Token;
            }, TimeSpan.FromMinutes(55), TimeSpan.FromSeconds(5));
        })
        // The tenant databases listed in the master table get the same callback
        .UseMasterTableTenancy(_ => { });
});
```

The PostgreSQL messaging transport and the NServiceBus and MassTransit interoperability transports open their
connections from the message store's data source, so they pick this up too. EF Core `DbContext` connections and
Marten's own data sources are configured in those libraries, not here. With Marten and a database per tenant, the
master message database Wolverine builds from `MainDatabaseConnectionString` has its own
[`ConfigureDataSource`](/guide/durability/marten/multi-tenancy#rotating-credentials-on-the-master-database).

## Optimizing the Message Store <Badge type="tip" text="5.3" />

For PostgreSQL, Wolverine can partition the inbox table by envelope status, with `incoming`, `scheduled` and `handled`
partitions and the status in the primary key. It is an opt-in:

<!-- snippet: sample_enabling_inbox_partitioning -->
<a id='snippet-sample_enabling_inbox_partitioning'></a>
```cs
var host = await Host.CreateDefaultBuilder()
    .UseWolverine(opts =>
    {
        opts.Durability.EnableInboxPartitioning = true;
```
<sup><a href='https://github.com/JasperFx/wolverine/blob/main/src/Persistence/PostgresqlTests/compliance_using_table_partitioning.cs#L26-L33' title='Snippet source file'>snippet source</a> | <a href='#snippet-sample_enabling_inbox_partitioning' title='Start of snippet'>anchor</a></sup>
<!-- endSnippet -->

::: tip Opt-in <Badge type="tip" text="7.0" />
Partitioning is off by default, as it was in 5.x and 6.x. The 7.0 previews turned it on for PostgreSQL, and 7.0 turned
it off again (GH-6176): marking a message handled moves its row from the `incoming` partition to the `handled` one, a
delete and an insert rather than an in-place update, and in the pre-release performance round (GH-6093) that made a
durable local queue fall behind its publishers under load, taking the median time from publishing a message to its
handler from about 1 ms to about 1.4 seconds. Turn it on for an inbox that keeps a large handled history (a long
`KeepAfterMessageHandling`), where keeping those rows out of the `incoming` partition is worth that cost, and measure
it under your own load first.
:::

**Turning it on rebuilds an existing inbox.** PostgreSQL cannot partition a table in place, so with
`AutoCreate.CreateOrUpdate` the first node to start with partitioning on copies the table aside, drops it, creates it
again partitioned and copies the rows back, in one transaction, in the main database and every tenant database alike.
The transaction takes an `ACCESS EXCLUSIVE` lock on the inbox first, so the copy sees every committed row and **every
read and write of the inbox waits until the rebuild commits**. That takes as long as the copies take, so it grows with
the number of rows, including the Handled rows kept for `KeepAfterMessageHandling`. As a guide, an inbox of 100,000
rows with 500-byte bodies was rebuilt in well under a second on a laptop's PostgreSQL in Docker. Wolverine serializes
its migrations with an advisory lock, so a second node starting at the same time waits and then finds nothing left to
do. Plan the rollout around it:

* **Nodes without the setting don't know the inbox is partitioned** and don't use the partition-aware statements, and
  one that starts afterwards rebuilds the inbox unpartitioned again. Turn it on for every node at once.
* **With `AutoCreate.None`** nothing is migrated, but Wolverine still writes to the inbox as if it were partitioned.
  Apply the migration first (`dotnet run -- resources setup`, `db-apply` or your own process).
* **Turning it off again** rebuilds the inbox unpartitioned, under the same exclusive lock. Where one message is stored
  more than once, it keeps the row that supersedes the others: the Handled row, then the Incoming one, then the
  Scheduled one.

::: warning
Partitioning also weakens the inbox's uniqueness guarantee. The primary key gains the `status` column,
so PostgreSQL only enforces uniqueness *within* a status partition and one message identity can legally
exist as both `Incoming` and `Scheduled` at the same time -- for example when a broker redelivers a
message while the previous attempt is parked as a scheduled retry. When the scheduled message poller
finds such a pair it discards the scheduled copy in favor of the row that supersedes it -- in the
`incoming` partition or in the `handled` one -- and logs a warning naming the envelope. Where the
superseding row is a handled one the pending retry is dropped and never executed, deliberately:
promoting past it would re-execute a message that already completed, into a row that could never be
marked handled because that too is a cross-partition move onto the key the retained row still holds.

Where the superseding row is an incoming one it is executed in the retry's place. The discarded copy carries the retry state of the earlier attempt,
so the surviving row is executed with the attempt count it was stored with rather than the one the
retry had reached, so the retry budget restarts and the message can be attempted more times than the
endpoint's error policy nominally allows. Under `MessageIdentity.IdOnly` the identity is the envelope id
alone, so such a pair is resolved across listening endpoints rather than within one. This is the same
weakened uniqueness that keeps deduplication claims in their own table; see
[Idempotency](./idempotency).

A message retained after handling by `KeepAfterMessageHandling` -- the setting whose purpose is to absorb
a broker redelivery -- sits in the `handled` partition, where the primary key no longer blocks an insert of
the same identity. The inbox insert checks the `handled` partition itself, so a redelivery arriving inside
that retention window is still discarded as a duplicate, with the same `DuplicateIncomingEnvelopeException`
an unpartitioned inbox raises. The one gap left is timing: a redelivery stored at the very moment the first
copy is being marked handled can still slip in beside it and run a second time, which an unpartitioned
inbox would refuse. That copy is cleaned up when it is marked handled in turn.

The `Incoming`/`Scheduled` pair does not raise `DuplicateIncomingEnvelopeException`, which is the only path
to `MaximumBrokerRedeliveries` -- that setting dead-letters a delivery the inbox rejected as a duplicate and
the listener could not settle, rather than bounding duplicate execution, so it does not bound that pair.
:::

## Connection Stability for Leader Election

::: tip
The single most impactful change you can make for cluster stability in cloud or Kubernetes environments is appending `Keepalive=30;Tcp Keepalive=true` to your Wolverine PostgreSQL connection string. Everything else in this section is context for *why*.
:::

Wolverine's [leader election](leadership-and-troubleshooting) holds a **session-level PostgreSQL advisory lock**. That lock identifies the cluster leader; only the node holding it evaluates the assignment grid and dispatches `AssignAgent` / `ReassignAgent` commands. Note that the leader *assigns* the durability agents rather than running them all itself -- each message database's durability agent is assigned to exactly one node, which need not be the leader (see [Scheduled Message Polling](leadership-and-troubleshooting#scheduled-message-polling)). Session-level advisory locks live and die with the Postgres backend session -- the moment the leader's session is terminated server-side (TCP RST, idle-connection cull, `pg_terminate_backend`, managed-PG failover, Azure Flexible Server maintenance, k8s service-mesh idle timeout, NAT/conntrack eviction, ELB idle close, etc.) the lock is released and another node can legitimately acquire it.

Wolverine pings the lock-holding connection every `Durability.HealthCheckPollingTime` (default 10 seconds) with `SELECT 1` to detect server-side session loss. When the ping fails the current leader emits:

```
Lost advisory-lock connection for database <name>; clearing held lock ids <ids>
Node <NodeNumber> stepping down from leadership: the leadership advisory lock was released server-side
```

A new election runs on the next tick. If the new leader's `EvaluateAssignmentsAsync` cycle observes both the freshly-elected leader and the ex-leader as still claiming the `wolverine://leader/` agent in the assignment grid (transient window between step-down and the ex-leader's row being cleared), the split-brain healer fires:

```
Detected duplicate agent wolverine://leader/ reported running on Node X and Node Y
— sending StopRemoteAgent to the older copy to heal split-brain residue.
```

**Seeing these log lines occasionally is normal.** Seeing them every minute means the connection between your app pods and PostgreSQL is being dropped at sub-`HealthCheckPollingTime` intervals -- Wolverine is detecting and recovering from those drops correctly, but the steady state is wrong.

### Configure TCP keepalives on the Wolverine connection string

Linux's default `tcp_keepalive_time = 7200s` (two hours) is longer than any cloud network path will tolerate. Tell Npgsql to set its own keepalive interval:

```csharp
var connectionString = "Host=...;Database=...;Username=...;Password=...;"
                     + "Keepalive=30;Tcp Keepalive=true";

builder.Host.UseWolverine(opts =>
{
    opts.PersistMessagesWithPostgresql(connectionString);
});
```

30 seconds is a good default -- short enough to survive every common cloud idle timeout (Azure Flexible Server's 30-min default, AWS NAT Gateway's 350s, k8s service mesh's typical 60–90s) without flooding the network. If you can pair it with server-side `tcp_keepalives_idle = 30` in `postgresql.conf`, even better, but the client-side setting is sufficient on its own.

### Avoid PgBouncer / RDS Proxy in transaction-pooling mode

Session-level advisory locks **require session identity**. Transaction-pooling poolers (PgBouncer's `pool_mode = transaction`, RDS Proxy's transaction mode, etc.) multiplex multiple application connections onto a smaller pool of backend sessions on a per-transaction basis, so the backend session that took the lock isn't the same one that later checks it. This *will* break leader election -- usually quietly, with split-brain symptoms.

If you need pooling between Wolverine and PostgreSQL, use **session pooling** (`pool_mode = session`). Or -- preferred for Wolverine specifically -- bypass the pooler entirely and connect directly to the database. The connection count Wolverine itself uses for advisory locks and durability operations is modest; pooling rarely pays off for the Wolverine ↔ PG hop in particular.

### Match managed-PG idle eviction to `HealthCheckPollingTime`

If you can configure your managed-PG service's idle-connection eviction (`idle_in_transaction_session_timeout`, vendor-specific connection-idle parameters), make sure the eviction window is **longer** than `Durability.HealthCheckPollingTime`. The 10-second default ping easily survives any reasonable idle timeout, but in environments with very aggressive eviction (some Azure Flex / RDS proxy configurations evict at 15–30s) you may need:

```csharp
opts.Durability.HealthCheckPollingTime = 5.Seconds();
```

The trade-off is more `SELECT 1` round-trips per node per minute, which is negligible.

### Kubernetes service mesh and NetworkPolicy

Istio, Linkerd, and other sidecars commonly default to a 60–90 second TCP idle timeout on outbound connections. Bump the idle timeout for the Wolverine ↔ PG hop above the longest legitimate gap between Wolverine database operations. With the keepalive recommendations above the gap is at most ~10 seconds, so any value over a couple of minutes is fine. If you've recently migrated from VMs to k8s and are now seeing leadership churn (very common report), the service mesh idle timeout is almost always the culprit.

### Defensive retry for transient pool poisoning

Heavy connection churn from rapid leadership cycling can occasionally leave the Npgsql pool with a half-disposed connector that surfaces later as `System.ObjectDisposedException: 'System.Threading.ManualResetEventSlim'` from inside `NpgsqlConnector.ResetCancellation`. This is downstream of the connection-stability issue, not a separate bug, and goes away once you've stabilised the leadership churn. Until then, broaden your `OnException` policy to catch it so the durability agent doesn't spam:

```csharp
opts.Policies.OnException<NpgsqlException>(ex => ex.IsTransient)
    .Or<ObjectDisposedException>()           // defensive: stale pool entries during connection churn
    .RetryOnce()
    .Then.RetryWithCooldown(1.Seconds(), 3.Seconds())
    .AndPauseProcessing(10.Seconds());
```

<Badge type="tip" text="7.5" /> For the transient failures themselves, `opts.Policies.OnTransientPostgresqlFailure()` is a
narrower opt-in rule, and you don't need Marten for it. It matches a transient `NpgsqlException` and the
`ObjectDisposedException` on `NpgsqlTransaction`, inside EF Core's own exceptions too, but not this one on
`ManualResetEventSlim`, so keep the `Or<ObjectDisposedException>()` above if you see it. See
[Transient Database Failures](/guide/handlers/error-handling#transient-database-failures). <!-- Jeremy to review -->

## PostgreSQL Messaging Transport <Badge type="tip" text="2.5" />

::: info
All PostgreSQL queues are built into a *wolverine_queues* schema at this point. 
:::

The `WolverineFx.PostgreSQL` Nuget also contains a simple messaging transport that was mostly meant to be usable for teams
who want asynchronous queueing without introducing more specialized infrastructure. To enable this transport in your code,
use this option which *also* activates PostgreSQL backed message persistence:

<!-- snippet: sample_using_postgres_transport -->
<a id='snippet-sample_using_postgres_transport'></a>
```cs
var builder = Host.CreateApplicationBuilder();
builder.UseWolverine(opts =>
{
    var connectionString = builder.Configuration.GetConnectionString("postgres");
    opts.UsePostgresqlPersistenceAndTransport(
            connectionString!,

            // This argument is the database schema for the envelope storage
            // If separate logical services are targeting the same physical database,
            // you should use a separate schema name for each logical application
            // to make basically *everything* run smoother
            "myapp",

            // This schema name is for the actual PostgreSQL queue tables. If using
            // the PostgreSQL transport between two logical applications, make sure
            // to use the same transportSchema!
            transportSchema: "queues")

        // Tell Wolverine to build out all necessary queue or scheduled message
        // tables on demand as needed
        .AutoProvision()

        // Optional: persist a sequence on queue rows so timestamp ties have a stable order.
        .EnableDeterministicQueueOrdering()

        // Optional that may be helpful in testing, but probably bad
        // in production!
        .AutoPurgeOnStartup();

    // Use this extension method to create subscriber rules
    opts.PublishAllMessages().ToPostgresqlQueue("outbound");

    // Use this to set up queue listeners
    opts.ListenToPostgresqlQueue("inbound")

        .CircuitBreaker(cb =>
        {
            // fine tune the circuit breaker
            // policies here
        })

        // Optionally specify how many messages to
        // fetch into the listener at any one time
        .MaximumMessagesToReceive(50)

        // Override how often to poll for new messages when the queue is idle.
        .PollingInterval(1.Seconds());
});

using var host = builder.Build();
await host.StartAsync();
```
<sup><a href='https://github.com/JasperFx/wolverine/blob/main/src/Persistence/PostgresqlTests/DocumentationSamples.cs#L13-L67' title='Snippet source file'>snippet source</a> | <a href='#snippet-sample_using_postgres_transport' title='Start of snippet'>anchor</a></sup>
<!-- endSnippet -->

The PostgreSQL transport is strictly queue-based at this point. The queues are configured as durable by default, meaning
that they are utilizing the transactional inbox and outbox. The PostgreSQL queues can also be buffered:

<!-- snippet: sample_setting_postgres_queue_to_buffered -->
<a id='snippet-sample_setting_postgres_queue_to_buffered'></a>
```cs
opts.ListenToPostgresqlQueue("sender").BufferedInMemory();
```
<sup><a href='https://github.com/JasperFx/wolverine/blob/main/src/Persistence/PostgresqlTests/Transport/compliance_tests.cs#L64-L67' title='Snippet source file'>snippet source</a> | <a href='#snippet-sample_setting_postgres_queue_to_buffered' title='Start of snippet'>anchor</a></sup>
<!-- endSnippet -->

Using this option just means that the PostgreSQL queues can be used for both sending or receiving with no integration
with the transactional inbox or outbox. This is a little more performant, but less safe as messages could be
lost if held in memory when the application shuts down unexpectedly. 

### Polling
PostgreSQL queue listeners poll their queue tables on a configured interval. You can optionally have Wolverine wake up
idle listeners as soon as a message lands by using PostgreSQL's `LISTEN/NOTIFY` feature, but read the trade offs in
[Queue Notifications with LISTEN/NOTIFY](#queue-notifications-with-listen-notify) before you turn that on.

The default polling interval is set in the `DurabilitySettings` class and can be configured at runtime as below:

```cs
var builder = Host.CreateApplicationBuilder();
builder.UseWolverine(opts =>
{
    // Health check message queue/dequeue
    opts.Durability.HealthCheckPollingTime = TimeSpan.FromSeconds(10);
    
    // Node reassigment checks
    opts.Durability.NodeReassignmentPollingTime = TimeSpan.FromSeconds(5);
    
    // User queue poll frequency
    opts.Durability.ScheduledJobPollingTime = TimeSpan.FromSeconds(5);
}
```

You can also override the polling interval for a specific queue:

```cs
opts.ListenToPostgresqlQueue("inbound").PollingInterval(2.Seconds());
```

When not set, the queue falls back to the global `DurabilitySettings.ScheduledJobPollingTime`.
The queues of actor slots are the exception: since 7.5 they're read
[every 250 milliseconds](/guide/durability/actors#how-often-a-slot-reads-its-database-queue) unless you set this, or turn
on [queue notifications](#queue-notifications-with-listen-notify).

#### Draining a Backlog <Badge type="tip" text="7.3" />

A poll that comes back with a full batch, `MaximumMessagesToReceive()` rows, means more is probably waiting, so the
listener does not wait out the polling interval before the next one. While the listener holds no more than
`BufferingLimits.Restart` messages in memory, it polls again at once, and a backlog drains as fast as your handlers
can work through it. Above that number the handlers are behind, so the listener backs off for up to 250ms, checking
every 10ms whether they have caught up, and leaves the rest of the backlog in the queue table for other nodes to take.
Before 7.3 the listener always waited 250ms after a full batch, which held each listener to four batches a second
(80 messages a second with the default batch size of 20) however fast its handlers were.

A batch counts as full by the rows that left the queue, so an envelope the inbox already held, which the poll
discards rather than handling twice, does not make a full batch look like the last one. 7.3 also dropped a statement
from every durable poll that looked through the whole inbox for such duplicates, including the `Handled` rows kept
for `KeepAfterMessageHandling`. Each poll now checks only the ids in its own batch.

The durable inbox's `BufferingLimits` are the knob for how a backlog is shared out:

```cs
opts.ListenToPostgresqlQueue("inbound")
    .UseDurableInbox(new BufferingLimits(200, 100))
    .MaximumMessagesToReceive(50);
```

Lower limits spread a backlog across more of your nodes, and leave less behind when a node dies. A node that is killed
can leave up to about `BufferingLimits.Restart` messages, 500 with the default limits of 1,000 and 500, that it had
already moved into the inbox. Those are not lost, but they wait for inbox recovery instead of going back to the queue.

#### Scheduled Message Polling <Badge type="tip" text="7.0" />

Each queue listener also runs a second loop that moves due scheduled messages into the queue and deletes expired
rows, and by default that loop waits the same polling interval. If you lower `PollingInterval()` for faster pickup,
you can keep the scheduled message loop on a slower interval of its own:

```cs
opts.ListenToPostgresqlQueue("inbound")
    .PollingInterval(100.Milliseconds())
    .ScheduledMessagePollingInterval(1.Seconds());
```

When not set, the scheduled message loop falls back to the queue's `PollingInterval()`, and then to
`DurabilitySettings.ScheduledJobPollingTime`.

### Queue Notifications with LISTEN/NOTIFY <Badge type="tip" text="6.50" />

Out of the box, a PostgreSQL queue listener only finds out about new messages when it polls. When a queue is busy, that
doesn't matter much because the listener goes right back for more as soon as it finishes a batch. When a queue is
*idle* though, a new message sits in the table until the next poll, so your delivery latency is basically your polling
interval. You can make the polling interval smaller, but then every listener is hitting the database more often
whether or not there's anything there.

As an alternative, you can opt into PostgreSQL `LISTEN/NOTIFY` wake ups for the queue listeners like this:

<!-- snippet: sample_enabling_postgresql_queue_notifications -->
<a id='snippet-sample_enabling_postgresql_queue_notifications'></a>
```cs
var builder = Host.CreateApplicationBuilder();
builder.UseWolverine(opts =>
{
    var connectionString = builder.Configuration.GetConnectionString("postgres");
    opts.UsePostgresqlPersistenceAndTransport(connectionString!, "myapp", transportSchema: "queues")
        .AutoProvision()

        // Wake up idle queue listeners with PostgreSQL LISTEN/NOTIFY instead of
        // waiting for the next poll. This holds one extra, long-lived database
        // connection per database per running process!
        .EnableQueueNotifications();

    opts.PublishAllMessages().ToPostgresqlQueue("outbound");
    opts.ListenToPostgresqlQueue("inbound");
});

using var host = builder.Build();
await host.StartAsync();
```
<sup><a href='https://github.com/JasperFx/wolverine/blob/main/src/Persistence/PostgresqlTests/DocumentationSamples.cs#L72-L91' title='Snippet source file'>snippet source</a> | <a href='#snippet-sample_enabling_postgresql_queue_notifications' title='Start of snippet'>anchor</a></sup>
<!-- endSnippet -->

With that turned on, every time Wolverine puts a message into a PostgreSQL queue table -- a direct send, a move from
the outbox, or a scheduled message coming due -- it also issues a `pg_notify()` for that queue. The listeners for that
queue get woken up and immediately poll. The notification is *only* a wake up call. It doesn't carry the message, and
polling still runs on its normal schedule as a safety net, so a lost notification just means that message gets picked
up by the next regular poll like it would have been anyway.

Since 7.5, the queues of [actor slots](/guide/durability/actors#how-often-a-slot-reads-its-database-queue) are read every
250 milliseconds without notifications. With them, a slot goes back to the normal schedule, `ScheduledJobPollingTime`,
and only reads every 250 milliseconds while its node has lost the notification connection.

This feature is completely off by default, and honestly, it should stay off unless you know you need it.

#### The Advantages

* **Much lower latency on idle queues.** In local benchmarking with a 750ms polling interval, the median time from
  sending to handling a message on an idle queue dropped from about 650ms to under 3ms.
* **You can poll less often.** Since new messages wake the listeners up anyway, you can afford a longer
  `PollingInterval()` on your queues, which means less chatter against your database when things are quiet.
* **It's safe to turn on and off.** There's no schema change, and polling remains the actual delivery mechanism. If the
  notification connection drops, Wolverine logs a warning, keeps polling, and reconnects in the background.

#### The Downsides

::: warning
The biggest cost of this feature is **database connections**. Wolverine holds one dedicated, long-lived connection
open for `LISTEN` for *every* PostgreSQL database that has active queue listeners, in *every* running process of your
application. That connection is never returned to the pool while the application is running.
:::

Do the math for your own system before you enable this:

* A single application running 4 nodes against one database uses 4 extra connections. That's probably fine.
* A multi-tenanted application with a database per tenant gets one notification connection per tenant database per
  node. 50 tenant databases across 6 nodes is **300 additional connections** that are open all the time, whether or
  not any messages are moving.

Those connections count against PostgreSQL's `max_connections` and against whatever connection limit your managed
PostgreSQL provider puts on you, and that's often a much tighter limit than you'd think on the smaller cloud tiers.
The notification connection is also taken out of the same Npgsql connection pool that Wolverine uses for everything
else, so it permanently reduces the connections available for actual message handling by one. A data source with
`Maximum Pool Size=1` simply cannot work with this feature.

::: tip
The notification connections show up in `pg_stat_activity` with an `application_name` of
`wolverine_qnotify_{transport schema}`, so you can easily count how many you're really using:

```sql
select count(*) from pg_stat_activity where application_name like 'wolverine_qnotify_%';
```
:::

A few more things to be aware of:

* **Sending gets a little slower.** Every message written to a queue table costs an extra `pg_notify()` round trip to
  the database. That was measured at about 8.6% lower send throughput in a local, single sender benchmark. Your
  mileage will vary.
* **NOTIFY doesn't scale forever.** PostgreSQL serializes the commits of every transaction that issues a `NOTIFY`
  across the whole database server with a global lock. With a lot of processes sending messages at a high rate, that
  lock can become a real bottleneck. And for what it's worth, a queue that busy is already being polled constantly, so
  it gets very little benefit from notifications in the first place.
* **Connection poolers.** `LISTEN` requires a dedicated session, so PgBouncer, RDS Proxy, or anything else running in
  *transaction* pooling mode won't deliver notifications. You'll need session pooling (or a direct connection) for
  the notification connection, and that pins a server connection for its whole lifetime.
* **Everybody has to opt in.** Notifications are published by the *sender*. If one application sends to the queue with
  this option turned on and another sends without it, the second application's messages are only found by polling.
  Likewise, anything outside of Wolverine that writes directly into the queue tables needs to call
  `pg_notify('wolverine_queue_wakeup', '{transport schema}.{queue table name}')` itself to get the faster delivery.

#### When Should You Use This?

My advice is to reach for this when you've got a small number of databases, queues that sit idle a lot of the time,
and a real need for low latency on those queues -- think of request/reply style workflows or user facing operations
running through a PostgreSQL queue. If you're running a lot of tenant databases, are tight on database connections,
or your queues are busy all the time anyway, leave this off and tune `PollingInterval()` instead.

### Deterministic Queue Ordering

PostgreSQL's `now()` returns the same timestamp for every row written in one transaction. The queue listeners
sort dequeued rows by timestamp, but messages with the same timestamp could otherwise be returned in either
order. Deterministic queue ordering persists a tie-breaker for those rows. It is the default for new queue
tables from Wolverine 7.0 (see [below](#new-queue-tables-only)); on 6.x, or to migrate an existing table, opt in:

```cs
opts.UsePostgresqlPersistenceAndTransport(connectionString)
    .EnableDeterministicQueueOrdering();
```

This adds an identity `queue_order` column to the ready and scheduled queue tables and composite indexes
for timestamp and execution-time ordering. It applies to both durable and buffered listeners and keeps
scheduled messages in sequence when they are promoted to the ready queue. Existing queue rows are retained
and receive distinct sequence values during migration. Their original order cannot be reconstructed when
their timestamps already tie. This gives a stable order within each queue batch; it does not define global
transaction commit order across concurrent senders, consumers, or different queues.

An explicit `EnableDeterministicQueueOrdering()` migrates existing queue tables too. With `AutoCreate.None`, apply the Wolverine resource migration before starting with the option enabled, with `dotnet run -- resources setup` or `dotnet run -- db-apply` (see [Managing Message Storage](/guide/durability/managing#choosing-an-approach)). Configure the option consistently on every application using the same queue schema; once the
schema has been upgraded, leaving the option disabled preserves the added columns and indexes. The legacy
single-column indexes remain and the opt-in adds composite indexes, which require additional storage and
write maintenance.

Adding an identity column to a populated PostgreSQL table rewrites it under an exclusive lock, which is
why 7.0 only gives the column to the tables it creates.

#### New queue tables only <Badge type="tip" text="7.0" />

From Wolverine 7.0, deterministic ordering is the default for the queue tables Wolverine **creates**. A queue
table that already exists without the `queue_order` column keeps its layout: adding an identity column to it would rewrite the whole table under an exclusive lock. Wolverine adopts the table as
it is, no migration touches it, and the listeners dequeue it by timestamp alone, exactly as Wolverine 6.x did.
This is decided per table and per database, so a tenant database created after the upgrade gets the new layout
while the older ones keep theirs.

To turn the tie-breaker off for new tables as well, use `DisableDeterministicQueueOrdering()` or
`opts.RestoreV6Defaults()`:

```cs
opts.UsePostgresqlPersistenceAndTransport(connectionString)
    .DisableDeterministicQueueOrdering();
```

#### Converting an existing queue table

To move an existing table to the new layout, do it deliberately:

1. Stop sending to the queue and let the listeners drain it, until both the ready and the scheduled queue
   tables are empty.
2. Either drop the two tables and let Wolverine create them again on the next start, or call
   `EnableDeterministicQueueOrdering()` explicitly. An explicit call migrates existing tables, as it did in 6.x,
   and adding the column to an empty table is cheap.
3. Configure every application that shares the queue tables the same way.


The PostgreSQL queue tables carry a btree index on the dequeue ordering column so that the
`ORDER BY ... LIMIT n FOR UPDATE SKIP LOCKED` pull each poll performs is an ordered index scan rather
than a scan + sort of the whole table. The legacy timestamp index remains in place; opting into
deterministic ties adds a composite index to cover the sequence ordering too.

Unlike the [Sql Server transport's `OptimizeQueueThroughput()`](./sqlserver.html#optimizing-queue-throughput),
there is no clustered-storage opt-in for PostgreSQL: PostgreSQL tables are heaps (there is no clustered
index to align with the dequeue order), so the index above already captures essentially all of the
available benefit. For very high-churn queues the main operational lever is PostgreSQL autovacuum -- 
busy queue tables accumulate dead tuples from the constant insert/delete cycle, so ensure autovacuum
is keeping up (and consider per-table autovacuum tuning) rather than reaching for a storage-layout change.

::: info Control queue
Wolverine has an internal control queue (`dbcontrol`) used for internal operations.
This queue is hardcoded to poll every second and should not be changed to ensure the stability of the application.
:::

### Global Partitioning <Badge type="tip" text="6.24" />

PostgreSQL queues can be used as the external transport for
[global partitioned messaging](/guide/messaging/partitioning#global-partitioning). This gives you
cluster-wide sequential processing by group id with **no extra infrastructure** -- the shards are
just more tables in the database you already have.

Use `UseShardedPostgresqlQueues()` inside a `GlobalPartitioned()` configuration:

```cs
using var host = await Host.CreateDefaultBuilder()
    .UseWolverine(opts =>
    {
        opts.UsePostgresqlPersistenceAndTransport(connectionString)
            .AutoProvision();

        opts.MessagePartitioning.ByMessage<IOrderMessage>(x => x.OrderId.ToString());

        opts.MessagePartitioning.GlobalPartitioned(topology =>
        {
            // Creates PostgreSQL queues named "orders1" through "orders4"
            // with matching companion local queues for sequential processing
            topology.UseShardedPostgresqlQueues("orders", 4);
            topology.MessagesImplementing<IOrderMessage>();
        });
    }).StartAsync();
```

That creates queues named `orders1` through `orders4` -- each backed by its own
`wolverine_queue_orders{n}` / `wolverine_queue_orders{n}_scheduled` table pair -- with companion
local queues `global-orders1` through `global-orders4`. Each shard queue is marked exclusive, so
only one node in the cluster listens to it at a time.

If you only want the *publishing* half -- sharded queues with no companion local queues, so every
message really does round-trip through the database -- use the `MessagePartitioningRules` variant
instead:

```cs
opts.MessagePartitioning.PublishToShardedPostgresqlQueues("orders", 4, topology =>
{
    topology.MessagesImplementing<IOrderMessage>();
    topology.MaxDegreeOfParallelism = PartitionSlots.Five;
});
```

`PublishToShardedPostgresqlQueues()` still *listens* to the shard queues on the publishing node. If
another application consumes the queues, use `PublishOnlyToShardedPostgresqlQueues()` so this node only
provisions and publishes to them:

```cs
opts.MessagePartitioning.PublishOnlyToShardedPostgresqlQueues("orders", 4, topology =>
{
    topology.MessagesImplementing<IOrderMessage>();
});
```

::: info Long base names
PostgreSQL truncates identifiers at `NAMEDATALEN` (63 characters by default). Wolverine runs every
queue table name through Weasel's deterministic shortening helper, so a long sharded base name still
produces distinct, in-range table names for each shard.
:::

::: warning Multi-tenancy
Under [database-per-tenant storage](#multi-tenancy) the shard queue tables are provisioned in
**every** tenant database and slot routing is unchanged -- a group id maps to the same slot number
regardless of tenant. Listening is then assigned per `(queue, database)` pair by the sticky listener
agent family rather than per queue.
:::

### Resetting in Tests

`RebuildAsync()` / `ClearAllAsync()` on the message store clear envelope storage only -- they leave
this transport's queue and scheduled-message tables alone. To wipe both in an integration test
harness, call [`IHost.ClearAllWolverineStorageAsync()`](/guide/testing.html#resetting-all-wolverine-storage-in-tests),
which leaves the queue tables built but empty across every tenant database.

## NServiceBus Interoperability <Badge type="tip" text="6.0" />

Wolverine can exchange messages with an [NServiceBus](https://particular.net/nservicebus) endpoint that uses the
[PostgreSQL transport](https://docs.particular.net/transports/sql/) by reading and writing the NServiceBus queue
tables directly -- the same database-backed interop available for [SQL Server](/guide/durability/sqlserver.html#nservicebus-interoperability).
One table per queue with a JSON `Headers` column and a raw `Body` column; Wolverine's own durable inbox/outbox still
lives in its PostgreSQL message store, only the *queue* tables belong to NServiceBus.

Because NServiceBus normally owns and provisions its own tables, `AutoProvision` is **off by default** for these endpoints.

```cs
using Wolverine.Postgresql.Transport.NServiceBus;

builder.UseWolverine(opts =>
{
    // Wolverine's durable inbox/outbox lives in PostgreSQL
    opts.PersistMessagesWithPostgresql(connectionString, "wolverine");

    // Opt into the NServiceBus PostgreSQL interop transport (autoProvision: true only if you
    // want Wolverine to create the queue tables itself; NServiceBus usually owns them).
    opts.UseNServiceBusPostgresqlInterop(autoProvision: false);

    // Send Wolverine messages to the "nsb" NServiceBus endpoint table
    opts.PublishMessage<OrderPlaced>().ToNServiceBusPostgresqlQueue("nsb");

    // Listen for messages NServiceBus sends to Wolverine's own "wolverine" table,
    // and use it as the reply address Wolverine stamps onto outgoing messages
    opts.ListenToNServiceBusPostgresqlQueue("wolverine").UseForReplies();

    // Let NServiceBus send interface-typed messages that Wolverine binds to concrete types
    opts.Policies.RegisterInteropMessageAssembly(typeof(IOrderContract).Assembly);
});
```

The queue tables are modeled and migrated through Weasel like every other Wolverine transport table, and the destructive
receive uses `FOR UPDATE SKIP LOCKED` ordered by the NServiceBus `seq` column. A few PostgreSQL-specific notes:

* NServiceBus uses lowercase column names; Wolverine's send/receive SQL matches them with unquoted identifiers.
* NServiceBus addresses queues as the schema-qualified `"schema"."table"`; Wolverine maps the reply address back to the
  bare queue name so request/reply works in both directions. Like NServiceBus, it splits on the first dot outside the
  quotes, so a dotted endpoint name such as `"public"."Sales.Endpoint"` maps to the `Sales.Endpoint` queue.
* Queue names keep their case. NServiceBus quotes its queue table names, so `Sales.Endpoint` and `sales.endpoint` are
  different tables, and a reply to a mixed-case endpoint goes to that endpoint's own table, even one Wolverine was
  never configured with. Two configured queues whose names differ only in case are refused at startup; see
  [Endpoint Names That Differ Only in Case](/guide/messaging/transports/#endpoint-names-that-differ-only-in-case).
* A deferred message (a handler failure in `Inline` mode, or a listener shutting down with messages still in hand) is
  put back by inserting a copy with its original `seq`, so it keeps its place in the queue. The insert is retried with
  backoff for up to `DurabilitySettings.DrainTimeout`, a retry never adds a second copy, and an insert that still fails
  is logged as a `DatabaseQueueReinsertFailedException` naming the message id.

### Delivery Guarantees and the Receive Transaction <Badge type="tip" text="7.0" />

By default the receive is a destructive `DELETE ... RETURNING` that commits as soon as the messages are read, with the
same consequences as on [SQL Server](/guide/durability/sqlserver.html#delivery-guarantees-and-the-receive-transaction):

* In the default `BufferedInMemory` mode, delivery is **at most once**. A popped batch waits in memory until it is
  handled, and anything still in that buffer when the process dies is lost.
* In `Inline` mode (`ProcessInline()`), the row is already gone while the handler runs, so a process that crashes
  mid-handler **loses the message**.

If you can't afford to lose a message, opt an `Inline` listener into a *receive transaction*, the way NServiceBus's own
PostgreSQL transport receives:

<!-- snippet: sample_nservicebus_postgresql_receive_transaction -->
<a id='snippet-sample_nservicebus_postgresql_receive_transaction'></a>
```cs
// Keep each message's row, locked, until its handler is done with it
opts.ListenToNServiceBusPostgresqlQueue(_queueName)
    .ProcessInline()
    .UseReceiveTransaction();
```
<sup><a href='https://github.com/JasperFx/wolverine/blob/main/src/Persistence/PostgresqlTests/Transport/NServiceBus/nservicebus_postgresql_receive_transaction_5815.cs#L316-L321' title='Snippet source file'>snippet source</a> | <a href='#snippet-sample_nservicebus_postgresql_receive_transaction' title='Start of snippet'>anchor</a></sup>
<!-- endSnippet -->

With `UseReceiveTransaction()`, Wolverine pops one message inside a database transaction and keeps that transaction
open while the handler runs. A successful handler commits it and deletes the row. A requeue, or a failure that hands the
message back, rolls it back, and the row returns with its original `seq` at the head of the queue. If the process dies
or its connection drops mid-handler, PostgreSQL rolls back on its own and the message is received again, and a message
still in flight when a shutdown's drain times out is rolled back too. Other consumers pass the locked row by with
`SKIP LOCKED`, and plain reads still see it.

This is **at least once** delivery: the handler's own database work isn't part of the receive transaction, so a crash
between the handler finishing and the commit means the message is handled again. Make these handlers idempotent. The Event Model's
[delivery observations](/guide/command-line#delivery-guarantees-and-ordering) report such a listener as acknowledging
after handling, so it counts as at least once there too.

What it costs:

* Messages are received **one at a time** per listener. `MaximumMessagesToReceive()` is ignored.
* Each message in flight holds a **database connection and an open transaction** for as long as its handler runs. Size
  your connection pool with it in mind.
* Wolverine puts no timeout on the transaction, but PostgreSQL's `idle_in_transaction_session_timeout` does apply. It is
  off by default; if your server or role sets it, a handler that runs longer than it has its session ended, and its
  message is rolled back and received again. Keep it longer than your slowest handler.
* It only works with `ProcessInline()`. Wolverine refuses to start with an [`InvalidListenerConfigurationException`](/errors/invalid-listener-configuration-exception) if
  `UseReceiveTransaction()` is used with any other listener mode.

A requeued message keeps its attempt count, so attempt-bounded error policies such as
`Requeue(3).Then.MoveToErrorQueue()` stop where they should. A re-inserted copy carries the count in a
`Wolverine.Attempts` header; NServiceBus's own `NServiceBus.Retries` header counts only its delayed retries, so
Wolverine leaves it alone. A receive transaction's rollback leaves the row untouched, so the listener remembers the
count by message id instead. That memory lasts for the listener's lifetime and holds up to 10,000 messages, oldest
forgotten first, so a requeue that comes back to a different node or after a restart starts counting again.

Tenant propagation works exactly as it does for SQL Server: NServiceBus carries the tenant id in a message
header, and Wolverine maps it to and from `Envelope.TenantId` when you add `MapTenantIdToHeader` /
`MapTenantIdFromHeader` to the endpoints. See the
[SQL Server multi-tenancy section](/guide/durability/sqlserver.html#multi-tenancy) for the full explanation and sample.

The [SQL Server NServiceBus interoperability guide](/guide/durability/sqlserver.html#nservicebus-interoperability)
shows the complete bidirectional setup inline -- the shared message contracts, the NServiceBus host configuration, and
a handler -- all of which applies here apart from swapping the `*SqlServer*` configuration calls for the `*Postgresql*`
ones shown above. See the [interop tutorial](/tutorials/interop) for the bigger picture.

## MassTransit Interoperability <Badge type="tip" text="6.0" />

Wolverine can also interoperate with a [MassTransit](https://masstransit.io) application that uses the
[PostgreSQL SQL transport](https://masstransit.io/documentation/transports/sql). Unlike NServiceBus' documented
table contract, MassTransit's SQL transport is a function-driven, two-table model
(`transport.message` + `transport.message_delivery`) that MassTransit **owns and migrates itself**, so Wolverine
interoperates by calling MassTransit's stored functions -- `send_message` to publish, `fetch_messages` to lease, and
`delete_message`/`unlock_message` to ack/nack -- rather than reading and writing a table directly. MassTransit must be
running (or have run) to migrate the `transport` schema; Wolverine never provisions it (beyond optionally calling
`create_queue_v2` for a queue it listens to).

```cs
using Wolverine.Postgresql.Transport.MassTransit;

builder.UseWolverine(opts =>
{
    // Wolverine's durable inbox/outbox lives in PostgreSQL
    opts.PersistMessagesWithPostgresql(connectionString, "wolverine");

    // Opt into the MassTransit PostgreSQL interop transport. autoProvision: true makes Wolverine
    // call create_queue_v2 for its own listening queues.
    opts.UseMassTransitPostgresqlInterop(autoProvision: true);

    // Send Wolverine messages to a MassTransit queue
    opts.PublishMessage<OrderPlaced>().ToMassTransitPostgresqlQueue("masstransit");

    // Listen to the queue MassTransit sends to, and use it for replies
    opts.ListenToMassTransitPostgresqlQueue("wolverine").UseForReplies();

    opts.Policies.RegisterInteropMessageAssembly(typeof(IOrderContract).Assembly);
});
```

Wolverine writes the bare message JSON into the `body` column and the envelope fields into the message columns,
emitting the MassTransit `urn:message:{Namespace}:{TypeName}` message type. Incoming messages are leased through
`fetch_messages` and acked/nacked with the `(message_delivery_id, lock_id)` pair MassTransit hands back. Message
types are resolved against the assemblies you register with `RegisterInteropMessageAssembly`.

## Multi-Tenancy

As of Wolverine 4.0, you have two ways to use multi-tenancy through separate databases per tenant with PostgreSQL:

1. Using [Marten's multi-tenancy support](https://martendb.io/configuration/multitenancy.html) and the `IntegrateWithWolverine()` option
2. Directly configure PostgreSQL databases with Wolverine managed multi-tenancy <Badge type="tip" text="4.0" />

In both cases, if utilizing the PostgreSQL transport with multi-tenancy through separate databases per tenant, the PostgreSQL
queues will be built and monitored for each tenant database as well as any main, non-tenanted database. Also, Wolverine is able to utilize
completely different message storage for its transactional inbox and outbox for each unique database including any main database.
Wolverine is able to activate additional durability agents for itself for any tenant databases added at runtime for tenancy modes
that support dynamic discovery. 

::: info
If several tenant ids point at the same database, Wolverine still runs just one queue listener (and one durability agent)
for that database, not one per tenant id.
:::

To utilize Wolverine managed multi-tenancy, you have a couple main options. The simplest is just using a static configured
set of tenant id to database connections like so:

<!-- snippet: sample_static_tenant_registry_with_postgresql -->
<a id='snippet-sample_static_tenant_registry_with_postgresql'></a>
```cs
var builder = Host.CreateApplicationBuilder();

var configuration = builder.Configuration;

builder.UseWolverine(opts =>
{
    // First, you do have to have a "main" PostgreSQL database for messaging persistence
    // that will store information about running nodes, agents, and non-tenanted operations
    opts.PersistMessagesWithPostgresql(configuration.GetConnectionString("main")!)

        // Add known tenants at bootstrapping time
        .RegisterStaticTenants(tenants =>
        {
            // Add connection strings for the expected tenant ids
            tenants.Register("tenant1", configuration.GetConnectionString("tenant1")!);
            tenants.Register("tenant2", configuration.GetConnectionString("tenant2")!);
            tenants.Register("tenant3", configuration.GetConnectionString("tenant3")!);
        });
    
    opts.Services.AddDbContextWithWolverineManagedMultiTenancy<ItemsDbContext>((builder, connectionString, _) =>
    {
        builder.UseNpgsql(connectionString.Value, b => b.MigrationsAssembly("MultiTenantedEfCoreWithPostgreSQL"));
    }, AutoCreate.CreateOrUpdate);
});
```
<sup><a href='https://github.com/JasperFx/wolverine/blob/main/src/Persistence/EfCoreTests.MultiTenancy/MultiTenancyDocumentationSamples.cs#L27-L53' title='Snippet source file'>snippet source</a> | <a href='#snippet-sample_static_tenant_registry_with_postgresql' title='Start of snippet'>anchor</a></sup>
<!-- endSnippet -->

Since the underlying [Npgsql library](https://www.npgsql.org/) supports the `DbDataSource` concept, and you might need to use this for a variety of reasons, you can also
directly configure `NpgsqlDataSource` objects for each tenant. This one might be a little more involved, but let's start
by saying that you might be using Aspire to configure PostgreSQL and both the main and tenant databases. In this usage,
Aspire will register `NpgsqlDataSource` services as `Singleton` scoped in your IoC container. We can build an `IWolverineExtension`
that utilizes the IoC container to register Wolverine like so:

<!-- snippet: sample_ourfancypostgresqlmultitenancy -->
<a id='snippet-sample_ourfancypostgresqlmultitenancy'></a>
```cs
public class OurFancyPostgreSQLMultiTenancy : IWolverineExtension
{
    private readonly IServiceProvider _provider;

    public OurFancyPostgreSQLMultiTenancy(IServiceProvider provider)
    {
        _provider = provider;
    }

    public void Configure(WolverineOptions options)
    {
        options.PersistMessagesWithPostgresql(_provider.GetRequiredService<NpgsqlDataSource>())
            .RegisterStaticTenantsByDataSource(tenants =>
            {
                tenants.Register("tenant1", _provider.GetRequiredKeyedService<NpgsqlDataSource>("tenant1"));
                tenants.Register("tenant2", _provider.GetRequiredKeyedService<NpgsqlDataSource>("tenant2"));
                tenants.Register("tenant3", _provider.GetRequiredKeyedService<NpgsqlDataSource>("tenant3"));
            });
    }
}
```
<sup><a href='https://github.com/JasperFx/wolverine/blob/main/src/Persistence/EfCoreTests.MultiTenancy/MultiTenancyDocumentationSamples.cs#L163-L185' title='Snippet source file'>snippet source</a> | <a href='#snippet-sample_ourfancypostgresqlmultitenancy' title='Start of snippet'>anchor</a></sup>
<!-- endSnippet -->

And add that to the greater application like so:

<!-- snippet: sample_adding_our_fancy_postgresql_multi_tenancy -->
<a id='snippet-sample_adding_our_fancy_postgresql_multi_tenancy'></a>
```cs
var host = Host.CreateDefaultBuilder()
    .UseWolverine()
    .ConfigureServices(services =>
    {
        services.AddSingleton<IWolverineExtension, OurFancyPostgreSQLMultiTenancy>();
    }).StartAsync();
```
<sup><a href='https://github.com/JasperFx/wolverine/blob/main/src/Persistence/EfCoreTests.MultiTenancy/MultiTenancyDocumentationSamples.cs#L151-L159' title='Snippet source file'>snippet source</a> | <a href='#snippet-sample_adding_our_fancy_postgresql_multi_tenancy' title='Start of snippet'>anchor</a></sup>
<!-- endSnippet -->

::: tip
Taking a tenant out of a running system is covered in
[Removing a Tenant from a Running System](#removing-a-tenant-from-a-running-system) below.
:::

If you need to be able to add new tenants at runtime or just have more tenants than is comfortable living in static configuration
or plenty of other reasons I could think of, you can also use Wolverine's "master table tenancy" approach where tenant id
to database connection string information is kept in a separate database table. 

Here's a possible usage of that model:

<!-- snippet: sample_using_postgresql_backed_master_table_tenancy -->
<a id='snippet-sample_using_postgresql_backed_master_table_tenancy'></a>
```cs
var builder = Host.CreateApplicationBuilder();

var configuration = builder.Configuration;
builder.UseWolverine(opts =>
{
    // You need a main database no matter what that will hold information about the Wolverine system itself
    // and..
    opts.PersistMessagesWithPostgresql(configuration.GetConnectionString("wolverine")!)

        // ...also a table holding the tenant id to connection string information
        .UseMasterTableTenancy(seed =>
        {
            // These registrations are 100% just to seed data for local development
            // Maybe you want to omit this during production?
            // Or do something programmatic by looping through data in the IConfiguration?
            seed.Register("tenant1", configuration.GetConnectionString("tenant1")!);
            seed.Register("tenant2", configuration.GetConnectionString("tenant2")!);
            seed.Register("tenant3", configuration.GetConnectionString("tenant3")!);
        });

});
```
<sup><a href='https://github.com/JasperFx/wolverine/blob/main/src/Persistence/EfCoreTests.MultiTenancy/MultiTenancyDocumentationSamples.cs#L96-L119' title='Snippet source file'>snippet source</a> | <a href='#snippet-sample_using_postgresql_backed_master_table_tenancy' title='Start of snippet'>anchor</a></sup>
<!-- endSnippet -->

::: info
Wolverine's "master table tenancy" model was unsurprisingly based on Marten's [Master Table Tenancy](https://martendb.io/configuration/multitenancy.html#master-table-tenancy-model) feature
and even shares a little bit of supporting code now.
:::

Here's some more important background on the multi-tenancy support:

* Wolverine is spinning up a completely separate "durability agent" across the application to recover stranded messages in
  the transactional inbox and outbox, and that's done automatically for you
* The lightweight saga support for PostgreSQL absolutely works with this model of multi-tenancy
* Wolverine is able to manage all of its database tables including the tenant table itself (`wolverine_tenants`) across both the
  main database and all the tenant databases including schema migrations
* Wolverine's transactional middleware is aware of the multi-tenancy and can connect to the correct database based on the `IMessageContext.TenantId`
  or utilize the tenant id detection in Wolverine.HTTP as well
* You can "plug in" a custom implementation of `ITenantSource<string>` to manage tenant id to connection string assignments in whatever way works for your deployed system

### Removing a Tenant from a Running System <Badge type="tip" text="7.0" />

Deleting a tenant's row from the master table does not stop running nodes from using that tenant's database: every node
keeps its durability agent and any queue listener for that database until it restarts, and once the database is dropped
those poll it with errors. Taking a tenant out of a running fleet is an operator action in
[CritterWatch](https://github.com/JasperFx/CritterWatch), which first has every node deregister the tenant (stop its
database's durability agent and listeners and forget its message store), then removes the tenancy entry, and only then
drops the database. The same applies to Marten and Polecat master table tenancy. If other tenant ids still use the same database,
its durability agent and listeners keep running and only the removed tenant's mapping goes.

After a tenant is deregistered, a message or lookup for it fails with `RemovedTenantException`, an
`UnknownTenantIdException`. Adding the tenant again through Wolverine's `AddTenantAsync` admits it again on that node;
a tenant re-added only through Marten's or Polecat's own tenancy is not picked up until the process restarts.


## Lightweight Saga Usage <Badge type="tip" text="3.0" />

See the details on [Lightweight Saga Storage](/guide/durability/sagas.html#lightweight-saga-storage) for more information.

## Plain SQL Handlers in One Transaction {#plain-sql-handlers}

Marten and the [EF Core transactional middleware](/guide/durability/efcore/transactional-middleware) commit a handler's
work, the "handled" mark in the inbox and the outgoing messages together. A handler that opens its own connection does
not get that by itself: its work commits first and the mark follows in another statement, so a process that dies between
the two handles the message again after it restarts.

::: tip
If you already use Marten, you do not need any of this. Queue the SQL on the session with
[`QueueSqlCommand`](/guide/durability/marten/operations) and it joins Marten's own transaction.
:::

### Letting Wolverine Open the Transaction <Badge type="tip" text="7.4" /> {#sql-transactions}

Starting with Wolverine 7.4, Wolverine can open the transaction for you. Turn it on for every handler that takes a
`DbConnection` or `DbTransaction` parameter, or the provider's own types like `NpgsqlConnection` and
`NpgsqlTransaction`. `AutoApplySqlTransactions()` is in the `Wolverine.RDBMS` namespace:

<!-- snippet: sample_auto_apply_sql_transactions -->
<a id='snippet-sample_auto_apply_sql_transactions'></a>
```cs
// Every handler that takes a DbConnection or DbTransaction, or a provider's
// own type like NpgsqlTransaction, runs in one database transaction
opts.Policies.AutoApplySqlTransactions();
```
<sup><a href='https://github.com/JasperFx/wolverine/blob/main/src/Persistence/PostgresqlTests/Transactions/sql_transactions_for_plain_sql_handlers_6819.cs#L55-L61' title='Snippet source file'>snippet source</a> | <a href='#snippet-sample_auto_apply_sql_transactions' title='Start of snippet'>anchor</a></sup>
<!-- endSnippet -->

Those handlers then just take the connection and the transaction as parameters:

<!-- snippet: sample_handler_with_a_sql_transaction -->
<a id='snippet-sample_handler_with_a_sql_transaction'></a>
```cs
public static class SqlTxRecordPaymentHandler
{
    // Wolverine opens the connection and transaction, and commits this work, the
    // "handled" mark of the message and the outgoing PaymentRecorded together
    public static async Task<SqlTxPaymentRecorded> Handle(SqlTxRecordPayment command, NpgsqlConnection connection,
        NpgsqlTransaction transaction)
    {
        await using var insert = new NpgsqlCommand(
            "insert into sql_tx_6819.payments (id, amount) values ($1, $2)", connection, transaction);
        insert.Parameters.AddWithValue(command.Id);
        insert.Parameters.AddWithValue(command.Amount);
        await insert.ExecuteNonQueryAsync();

        return new SqlTxPaymentRecorded(command.Id);
    }
}
```
<sup><a href='https://github.com/JasperFx/wolverine/blob/main/src/Persistence/PostgresqlTests/Transactions/sql_transactions_for_plain_sql_handlers_6819.cs#L286-L305' title='Snippet source file'>snippet source</a> | <a href='#snippet-sample_handler_with_a_sql_transaction' title='Start of snippet'>anchor</a></sup>
<!-- endSnippet -->

Or opt in one handler at a time with the `[SqlTransaction]` attribute from `Wolverine.RDBMS`:

<!-- snippet: sample_sql_transaction_attribute -->
<a id='snippet-sample_sql_transaction_attribute'></a>
```cs
// Just this handler. DbConnection and DbTransaction work as well as the provider's own types
[SqlTransaction]
public static async Task Handle(SqlTxFailsTheFirstTime message, DbConnection connection,
    DbTransaction transaction)
{
    await using var insert = connection.CreateCommand();
    insert.Transaction = transaction;
    insert.CommandText = "insert into sql_tx_eager_6819.payments (id, amount) values (@id, 10)";
    var id = insert.CreateParameter();
    id.ParameterName = "id";
    id.Value = message.Id;
    insert.Parameters.Add(id);
    await insert.ExecuteNonQueryAsync();

    lock (_attempts)
    {
        var attempt = _attempts[message.Id] = _attempts.GetValueOrDefault(message.Id) + 1;
        if (attempt == 1) throw new SqlTxFirstAttemptFailure();
    }
}
```
<sup><a href='https://github.com/JasperFx/wolverine/blob/main/src/Persistence/PostgresqlTests/Transactions/sql_transactions_for_plain_sql_handlers_6819.cs#L368-L391' title='Snippet source file'>snippet source</a> | <a href='#snippet-sample_sql_transaction_attribute' title='Start of snippet'>anchor</a></sup>
<!-- endSnippet -->

For each message, Wolverine opens a connection to its message database and begins a transaction. It stores the
messages the handler sends through that transaction. After the handler, it marks the incoming message as handled in the
same transaction, commits, and then sends the outgoing messages. If the handler throws, nothing is committed, and
Wolverine's error handling takes over as usual, retries included. A few rules:

* It's opt-in. Nothing changes for a handler unless you call `AutoApplySqlTransactions()` or use `[SqlTransaction]`.
* Don't commit or roll back the transaction yourself, and don't dispose the connection.
* Your tables have to be in the same database as Wolverine's message storage. With database-per-tenant storage,
  that's the tenant's database: the work, the "handled" mark and the outgoing messages all land there. With one
  message database shared by every tenant, it's that database, and the handler can read the tenant from
  `IMessageContext.TenantId`.
* `AutoApplySqlTransactions()` leaves `[NonTransactional]` handlers and handlers that already get a transaction from
  Marten, Polecat, Fisher or EF Core alone. Don't use `[SqlTransaction]` on those either.
* A saga in the [lightweight saga tables](#sagas-in-the-same-transaction) joins its storage's transaction. A saga kept
  anywhere else is refused when the application starts.
* [Middleware](/guide/handlers/middleware) that takes the connection or transaction joins it too
  <Badge type="tip" text="7.4" />, whichever policy added it and in whatever order the policies were registered, and so
  do the handler type's own `Before` and `After` methods. `After` methods that use the transaction run before the
  commit, even one an `IHttpPolicy` added after the transaction was placed.
* Eager idempotency (`AutoApplyTransactions(IdempotencyStyle.Eager)`) works too. The idempotency record goes into the
  same transaction.
* If another node already handled the message, which can happen after a
  [paused node comes back](/guide/durability/leadership-and-troubleshooting#messages-a-paused-node-was-still-working-on),
  the commit is refused and Wolverine discards the duplicate.
* This works the same way with SQL Server (`SqlConnection` and `SqlTransaction`), MySQL (`MySqlConnection` and
  `MySqlTransaction`), SQLite (`SqliteConnection` and `SqliteTransaction`) and Oracle (`OracleConnection` and
  `OracleTransaction`).

In short, this is what the SQL transaction covers:

| Where | What happens |
|-------|--------------|
| Message handlers | The work, the inbox "handled" mark and the outgoing messages commit together |
| [HTTP endpoints](#sql-transactions-http) | The work and the published messages commit together, before the response |
| PostgreSQL, SQL Server, MySQL, SQLite and Oracle message stores | All the same |
| [`[Deduplicated]` handlers](#sql-transactions-deduplication) | The claim commits in the transaction (message handlers on a single message database) |
| [Batched handlers](#batched-handlers-in-one-transaction) | The "handled" mark of every member commits in the transaction |
| [Sagas](#sagas-in-the-same-transaction) in the lightweight saga tables | The saga's state joins the transaction. Other saga storage is refused at startup |
| Database per tenant, or one database for every tenant | The transaction is on the tenant's database, or the shared one |
| Middleware, whichever policy added it | Joins the transaction; `After` methods run before the commit |

#### HTTP Endpoints <Badge type="tip" text="7.4" /> {#sql-transactions-http}

The same policy and attribute cover Wolverine.HTTP endpoints. An endpoint can take the connection and transaction
itself, or stay a pure function and return a [side effect](/guide/handlers/side-effects) that takes them:

<!-- snippet: sample_http_endpoint_with_a_sql_transaction -->
<a id='snippet-sample_http_endpoint_with_a_sql_transaction'></a>
```cs
public static class SqlTxCreateWidgetEndpoint
{
    // A pure function: the SQL is a side effect, and Wolverine commits it together with the
    // WidgetCreated message in one transaction before the response goes out
    [WolverinePost("/gh-6886/widgets")]
    public static (CreationResponse<Guid>, InsertWidget, SqlTxWidgetCreated6886) Post(SqlTxCreateWidget command)
    {
        return (
            new CreationResponse<Guid>($"/gh-6886/widgets/{command.Id}", command.Id),
            new InsertWidget(command.Id, command.Name),
            new SqlTxWidgetCreated6886(command.Id)
        );
    }
}

public record InsertWidget(Guid Id, string Name) : ISideEffect
{
    // Wolverine hands the side effect the connection and transaction it opened
    public async Task ExecuteAsync(NpgsqlConnection connection, NpgsqlTransaction transaction)
    {
        await using var insert = new NpgsqlCommand(
            "insert into sql_tx_http_6886.widgets (id, name) values ($1, $2)", connection, transaction);
        insert.Parameters.AddWithValue(Id);
        insert.Parameters.AddWithValue(Name);
        await insert.ExecuteNonQueryAsync();
    }
}
```
<sup><a href='https://github.com/JasperFx/wolverine/blob/main/src/Http/Wolverine.Http.Tests/Persistence/sql_transactions_for_http_endpoints_6886.cs#L194-L224' title='Snippet source file'>snippet source</a> | <a href='#snippet-sample_http_endpoint_with_a_sql_transaction' title='Start of snippet'>anchor</a></sup>
<!-- endSnippet -->

Wolverine commits the side effect's SQL and the published message together, before it writes the response. An HTTP
request has no inbox row, so there is no "handled" mark to write. If the endpoint or the side effect throws, nothing is
committed. The connection and transaction parameters are never read from the request: they don't show up in the
OpenAPI description, and a concrete type like `NpgsqlConnection` is never taken for the request body.

#### Deduplication <Badge type="tip" text="7.4" /> {#sql-transactions-deduplication}

A [`[Deduplicated]`](/guide/durability/idempotency) message handler claims its logical id inside the same
transaction, so the claim commits with the handler's work and rolls back with it. There is nothing to release when the
handler fails:

<!-- snippet: sample_deduplicated_handler_with_a_sql_transaction -->
<a id='snippet-sample_deduplicated_handler_with_a_sql_transaction'></a>
```cs
// The claim on the logical id commits with the insert, or not at all
[Deduplicated]
public static async Task Handle(SqlTxDeduplicatedPayment message, NpgsqlConnection connection,
    NpgsqlTransaction transaction)
{
    await using var insert = new NpgsqlCommand(
        "insert into sql_tx_dedup_6886.payments (name) values ($1)", connection, transaction);
    insert.Parameters.AddWithValue(message.Name);
    await insert.ExecuteNonQueryAsync();

    lock (Received) Received.Add(message.Name);
}
```
<sup><a href='https://github.com/JasperFx/wolverine/blob/main/src/Persistence/PostgresqlTests/Transactions/sql_transactions_with_deduplication_6886.cs#L176-L191' title='Snippet source file'>snippet source</a> | <a href='#snippet-sample_deduplicated_handler_with_a_sql_transaction' title='Start of snippet'>anchor</a></sup>
<!-- endSnippet -->

That needs a single, non-tenanted message database. HTTP endpoints, sagas and database-per-tenant message storage
claim on a connection of their own and give the claim back if the handler fails, as they do without a SQL
transaction.

#### Batched Handlers <Badge type="tip" text="7.4" /> {#batched-handlers-in-one-transaction}

A [batched message handler](/guide/handlers/batching) writes the whole batch in one transaction. When the items
arrived on a durable listener, each has its own inbox row, and the "handled" mark of every one of them commits in the
same transaction:

<!-- snippet: sample_batch_handler_with_a_sql_transaction -->
<a id='snippet-sample_batch_handler_with_a_sql_transaction'></a>
```cs
public static class SqlTxBatchItemHandler
{
    private static int _batches;
    public static int Batches => _batches;
    public static void Reset() => _batches = 0;

    // The whole batch in one transaction, along with the "handled" mark of every item
    public static async Task Handle(SqlTxBatchItem[] items, NpgsqlConnection connection,
        NpgsqlTransaction transaction)
    {
        Interlocked.Increment(ref _batches);

        foreach (var item in items)
        {
            await using var insert = new NpgsqlCommand(
                "insert into sql_tx_batch_6886.items (id) values ($1)", connection, transaction);
            insert.Parameters.AddWithValue(item.Id);
            await insert.ExecuteNonQueryAsync();
        }
    }
}
```
<sup><a href='https://github.com/JasperFx/wolverine/blob/main/src/Persistence/PostgresqlTests/Transactions/sql_transactions_for_batched_handlers_6886.cs#L137-L161' title='Snippet source file'>snippet source</a> | <a href='#snippet-sample_batch_handler_with_a_sql_transaction' title='Start of snippet'>anchor</a></sup>
<!-- endSnippet -->

If the batch handler throws, nothing is committed, and the batch's error handling takes over as usual.

#### Sagas <Badge type="tip" text="7.4" /> {#sagas-in-the-same-transaction}

A saga stored in the [lightweight saga tables](/guide/durability/sagas#lightweight-saga-storage) already loads and
saves its state in a transaction on Wolverine's message database. A saga handler that takes the connection and
transaction joins that transaction instead of opening another one:

<!-- snippet: sample_saga_with_a_sql_transaction -->
<a id='snippet-sample_saga_with_a_sql_transaction'></a>
```cs
public class SqlTxOrderSaga : Saga
{
    public Guid Id { get; set; }
    public decimal Amount { get; set; }
    public bool Shipped { get; set; }

    // The new saga, this insert, the "handled" mark and SqlTxOrderStarted all commit
    // in the saga storage's own transaction
    public static async Task<(SqlTxOrderSaga, SqlTxOrderStarted)> Start(StartSqlTxOrder command,
        NpgsqlConnection connection, NpgsqlTransaction transaction)
    {
        await using var insert = new NpgsqlCommand(
            "insert into sql_tx_saga_6886.orders (id, amount) values ($1, $2)", connection, transaction);
        insert.Parameters.AddWithValue(command.Id);
        insert.Parameters.AddWithValue(command.Amount);
        await insert.ExecuteNonQueryAsync();

        return (new SqlTxOrderSaga { Id = command.Id, Amount = command.Amount }, new SqlTxOrderStarted(command.Id));
    }

    public async Task Handle(ShipSqlTxOrder command, NpgsqlConnection connection, NpgsqlTransaction transaction)
    {
        Shipped = true;

        await using var update = new NpgsqlCommand(
            "update sql_tx_saga_6886.orders set shipped = true where id = $1", connection, transaction);
        update.Parameters.AddWithValue(Id);
        await update.ExecuteNonQueryAsync();

        if (command.Fail) throw new SqlTxShippingFailure();
    }
}
```
<sup><a href='https://github.com/JasperFx/wolverine/blob/main/src/Persistence/PostgresqlTests/Transactions/sql_transactions_for_saga_handlers_6886.cs#L198-L233' title='Snippet source file'>snippet source</a> | <a href='#snippet-sample_saga_with_a_sql_transaction' title='Start of snippet'>anchor</a></sup>
<!-- endSnippet -->

The handler's SQL, the saga's new state, the "handled" mark of the incoming message and the outgoing messages all
commit together. If the handler throws, none of it is committed. A saga whose state is kept by Marten, Polecat,
Fisher, EF Core, RavenDB or in memory runs in that store's own transaction, so Wolverine refuses to start rather than
quietly open a second one. Use that store's session in the saga handler instead.

### Writing the Middleware Yourself

Before 7.4, or for anything the built-in support doesn't cover, a small
[conventional middleware](/guide/handlers/middleware) in your own application can do
the same with a plain Npgsql transaction:

<!-- snippet: sample_plain_sql_transaction_middleware -->
<a id='snippet-sample_plain_sql_transaction_middleware'></a>
```cs
public static class PlainSqlTransaction
{
    // Wolverine passes both return values on to the handler and to the methods below
    public static async Task<(NpgsqlConnection, NpgsqlTransaction)> BeforeAsync(MessageContext context,
        CancellationToken cancellation)
    {
        // A single message database. With database-per-tenant storage, Storage is not an IMessageDatabase
        var database = (IMessageDatabase)context.Storage;
        var connection = (NpgsqlConnection)await database.DataSource.OpenConnectionAsync(cancellation);

        try
        {
            var transaction = await connection.BeginTransactionAsync(cancellation);

            // From here on, the messages this handler sends are stored through the same transaction
            await context.EnlistInOutboxAsync(new DatabaseEnvelopeTransaction(database, transaction));

            return (connection, transaction);
        }
        catch
        {
            await connection.DisposeAsync();
            throw;
        }
    }

    // Only runs if the handler succeeded. TimeProvider is the application's clock, the one Wolverine reads too
    public static async Task AfterAsync(MessageContext context, NpgsqlConnection connection,
        NpgsqlTransaction transaction, Envelope envelope, IWolverineRuntime runtime, TimeProvider time,
        CancellationToken cancellation)
    {
        // False when the message did not come through the durable inbox
        var inInbox = envelope.WasPersistedInInbox;

        if (inInbox)
        {
            var database = (IMessageDatabase)context.Storage;
            var keepUntil = time.GetUtcNow().Add(runtime.Options.Durability.KeepAfterMessageHandling);

            await database.MarkIncomingEnvelopeAsHandledInTransactionAsync(connection, transaction, envelope,
                keepUntil, cancellation);
        }

        await transaction.CommitAsync(cancellation);

        // Tells Wolverine that the message is already marked. It sends the stored messages next
        if (inInbox) envelope.Status = EnvelopeStatus.Handled;
    }

    // Closing the connection rolls back a transaction that was not committed
    public static ValueTask FinallyAsync(NpgsqlConnection connection) => connection.DisposeAsync();
}
```
<sup><a href='https://github.com/JasperFx/wolverine/blob/main/src/Persistence/PostgresqlTests/plain_sql_handler_in_one_transaction.cs#L187-L242' title='Snippet source file'>snippet source</a> | <a href='#snippet-sample_plain_sql_transaction_middleware' title='Start of snippet'>anchor</a></sup>
<!-- endSnippet -->

Apply it to the handlers that take an `NpgsqlTransaction`:

<!-- snippet: sample_applying_plain_sql_transaction_middleware -->
<a id='snippet-sample_applying_plain_sql_transaction_middleware'></a>
```cs
// Only the handlers that ask for an NpgsqlTransaction
opts.Policies.AddMiddleware(typeof(PlainSqlTransaction), chain => chain.HandlerCalls()
    .Any(call => call.Method.GetParameters().Any(p => p.ParameterType == typeof(NpgsqlTransaction))));
```
<sup><a href='https://github.com/JasperFx/wolverine/blob/main/src/Persistence/PostgresqlTests/plain_sql_handler_in_one_transaction.cs#L52-L58' title='Snippet source file'>snippet source</a> | <a href='#snippet-sample_applying_plain_sql_transaction_middleware' title='Start of snippet'>anchor</a></sup>
<!-- endSnippet -->

Those handlers then run their SQL on the connection and transaction they are given, and return or publish messages as
usual. They must not commit the transaction themselves:

<!-- snippet: sample_plain_sql_handler -->
<a id='snippet-sample_plain_sql_handler'></a>
```cs
public static class RecordPaymentHandler
{
    public static async Task<PaymentRecorded> Handle(RecordPayment command, NpgsqlConnection connection,
        NpgsqlTransaction transaction)
    {
        await using var insert = new NpgsqlCommand(
            "insert into plain_sql.payments (id, amount) values ($1, $2)", connection, transaction);
        insert.Parameters.AddWithValue(command.Id);
        insert.Parameters.AddWithValue(command.Amount);
        await insert.ExecuteNonQueryAsync();

        // Stored in the same transaction, and sent after the commit
        return new PaymentRecorded(command.Id);
    }
}
```
<sup><a href='https://github.com/JasperFx/wolverine/blob/main/src/Persistence/PostgresqlTests/plain_sql_handler_in_one_transaction.cs#L248-L266' title='Snippet source file'>snippet source</a> | <a href='#snippet-sample_plain_sql_handler' title='Start of snippet'>anchor</a></sup>
<!-- endSnippet -->

A few things to know:

* The "handled" mark only applies to messages that came through the [durable inbox](/guide/durability/#using-the-inbox-for-incoming-messages),
  and outgoing messages are only stored for durable destinations.
* Your tables have to be in the same database as Wolverine's message storage.
* The sample works with a single message database, not with database-per-tenant message storage. There
  `context.Storage` is the multi-tenanted store, not an `IMessageDatabase`, and the cast throws an
  `InvalidCastException`. The [built-in support](#sql-transactions) resolves the tenant's database for you.
* The transaction only covers the database. A call to another service can still happen twice, so give it an idempotency key.
* If another node already handled the message, which can happen after a [paused node comes back](/guide/durability/leadership-and-troubleshooting#messages-a-paused-node-was-still-working-on),
  `MarkIncomingEnvelopeAsHandledInTransactionAsync()` throws a `DuplicateIncomingEnvelopeException` before the commit.
  Your work is rolled back and Wolverine discards the duplicate.

## Integration with Marten

The PostgreSQL message persistence and transport is automatically included with the `AddMarten().IntegrateWithWolverine()`
configuration syntax.

### Aligning the migration advisory lock with Marten

Wolverine takes a session-scoped PostgreSQL advisory lock around `MigrateAsync` to serialize schema migrations
across concurrent processes (preventing duplicate `CREATE SCHEMA IF NOT EXISTS` races that surface as
`23505` errors against `pg_namespace_nspname_index`). The default lock id is `4006`. Marten uses `4004`
by default for its own migrations.

When `IntegrateWithWolverine()` is in use, both frameworks target the same schema. To make them serialize
against the *same* advisory lock -- useful when many test fixtures or service replicas boot in parallel -- 
align the two ids:

```csharp
services.AddMarten(opts =>
{
    opts.Connection(connectionString);
    opts.ApplyChangesLockId = 4004; // default
})
.IntegrateWithWolverine();

builder.Host.UseWolverine(opts =>
{
    opts.PersistMessagesWithPostgresql(connectionString)
        // Reuse Marten's lock so Marten and Wolverine migrations serialize together
        .OverrideMigrationLockId(4004);
});
```



### Advisory locks and Marten's async-daemon gap detection

Marten's async daemon (9.16.1+) will not skip a stale event-sequence gap while any Postgres session
that *might* have reserved those sequence numbers is still alive -- concretely, any session whose open
transaction predates the gap ([marten#4953](https://github.com/JasperFx/marten/issues/4953)). A
session that parks inside an open transaction for the life of the process therefore looks like a
permanent "possible reserver" and can hold the high-water mark -- and every async projection -- behind a
genuinely dead gap indefinitely.

Wolverine's long-held locks are deliberately shaped to stay out of that candidate set:

- **Leader election and node coordination** hold *session-scoped* advisory locks on a dedicated,
  transaction-free connection. In `pg_stat_activity` those sessions read `state = 'idle'` with a NULL
  `xact_start`, so Marten's liveness probe never counts them.
- Those sessions are tagged `application_name = 'wolverine-advisory-lock:<database>'` so a
  `pg_stat_activity` scan attributes them at a glance.
- The *transaction-scoped* advisory lock used by the scheduled-message poll lives only for the few
  statements of each poll cycle and commits promptly.

Two rules for combined Marten + Wolverine deployments:

1. **Don't rely on `idle_in_transaction_session_timeout` as a dead-gap backstop.** Older guidance
   suggested it; if you have any component holding a transaction-scoped lock in a long-lived open
   transaction, that setting kills the session (and the lock with it). Prefer upgrading Marten to
   9.16.1+ and, where needed, its `SkipStaleGapsDespiteLiveTransactionsAfter` setting.
2. **Never add keepalive queries inside a long-lived open transaction** in your own code. A periodic
   `select 1` bumps `pg_stat_activity.state_change`, which makes the session look active to Marten's
   liveness fence and re-promotes it to candidate reserver -- permanently defeating the mitigation. If a
   session must hold an open transaction, it should stay completely silent; better yet, hold long-lived
   exclusivity as a session-scoped lock on a connection with no transaction at all, the way Wolverine's
   `AdvisoryLock` does.
