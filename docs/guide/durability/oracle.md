# Oracle Integration

::: info
Wolverine can use the Oracle durability options with any mix of Entity Framework Core
as a higher level persistence framework
:::

Wolverine supports an Oracle backed message persistence strategy and even an Oracle backed messaging transport
option. To get started, add the `WolverineFx.Oracle` dependency to your application:

```bash
dotnet add package WolverineFx.Oracle
```

The message storage tables are created and migrated by [Weasel](https://weasel.jasperfx.net/oracle/). Its [command line tools](https://weasel.jasperfx.net/cli/) can apply, check or script them for a deployment.

## Message Persistence

To enable Oracle to serve as Wolverine's [transactional inbox and outbox](./), you just need to use the `WolverineOptions.PersistMessagesWithOracle()`
extension method as shown below in a sample:

```cs
var builder = WebApplication.CreateBuilder(args);
var connectionString = builder.Configuration.GetConnectionString("oracle");

builder.Host.UseWolverine(opts =>
{
    // Setting up Oracle-backed message storage
    // This requires a reference to Wolverine.Oracle
    opts.PersistMessagesWithOracle(connectionString);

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

## Connecting with Aspire or a Named Connection String <Badge type="tip" text="6.52" />

Let's say you're running your system under [.NET Aspire](/guide/aspire), and your AppHost declares a Oracle
database and references it from your Wolverine service:

```csharp
// In the AppHost
var database = builder.AddOracle("server").AddDatabase("wolverinedb");

builder.AddProject<Projects.MyService>("service")
    .WithReference(database)
    .WaitFor(database);
```

Aspire hands your service the connection string at `ConnectionStrings:wolverinedb`, and all you need to tell Wolverine
is that name. In the sample below, the in memory configuration is just standing in for what Aspire would supply:

<!-- snippet: sample_oracle_persistence_using_named_connection -->
<a id='snippet-sample_oracle_persistence_using_named_connection'></a>
```cs
using var host = await Host.CreateDefaultBuilder()
    .ConfigureAppConfiguration(c => c.AddInMemoryCollection(new Dictionary<string, string?>
    {
        // Under Aspire, builder.AddOracle("server").AddDatabase("wolverinedb") plus
        // .WithReference(...) in the AppHost supplies this
        ["ConnectionStrings:wolverinedb"] = Servers.OracleConnectionString
    }))
    .UseWolverine(opts =>
    {
        opts.Durability.Mode = DurabilityMode.Solo;

        // Resolve the "wolverinedb" connection string from IConfiguration
        opts.PersistMessagesWithOracleUsingNamedConnection("wolverinedb", "named5127");
    })
    .UseResourceSetupOnStartup()
    .StartAsync(TestContext.Current.CancellationToken);
```
<sup><a href='https://github.com/JasperFx/wolverine/blob/main/src/Persistence/Oracle/OracleTests/named_connection_5127.cs#L56-L75' title='Snippet source file'>snippet source</a> | <a href='#snippet-sample_oracle_persistence_using_named_connection' title='Start of snippet'>anchor</a></sup>
<!-- endSnippet -->

There's no need to pull the connection string out of `IConfiguration` yourself. Wolverine resolves it once the
application's container exists, but before the message store is built. If the name is missing, Wolverine fails at
startup with a single error that lists every missing connection string the application asked for.

If you're using [multi-tenancy with a database per tenant](#multi-tenancy), the static tenant databases can be
resolved by name too:

<!-- snippet: sample_oracle_static_tenants_using_named_connections -->
<a id='snippet-sample_oracle_static_tenants_using_named_connections'></a>
```cs
using var host = await Host.CreateDefaultBuilder()
    .ConfigureAppConfiguration(c => c.AddInMemoryCollection(new Dictionary<string, string?>
    {
        ["ConnectionStrings:wolverinedb"] = Servers.OracleConnectionString,
        ["ConnectionStrings:tenant1db"] = Servers.OracleConnectionString
    }))
    .UseWolverine(opts =>
    {
        opts.Durability.Mode = DurabilityMode.Solo;

        opts.PersistMessagesWithOracleUsingNamedConnection("wolverinedb", "named5127")
            .RegisterStaticTenantsUsingNamedConnections(tenants =>
            {
                // tenant id, then the name of its connection string
                tenants.Register("tenant1", "tenant1db");
            });
    })
    .StartAsync(TestContext.Current.CancellationToken);
```
<sup><a href='https://github.com/JasperFx/wolverine/blob/main/src/Persistence/Oracle/OracleTests/named_connection_5127.cs#L90-L111' title='Snippet source file'>snippet source</a> | <a href='#snippet-sample_oracle_static_tenants_using_named_connections' title='Start of snippet'>anchor</a></sup>
<!-- endSnippet -->

See [Aspire Integration](/guide/aspire) for the full picture.

### Reading the Connection String Yourself

If you'd rather read the connection string that Aspire injects yourself through `IConfiguration.GetConnectionString()`, that works too:

**AppHost** (`Aspire.Hosting.Oracle` NuGet):
```csharp
var oracle = builder.AddOracle("oracle")
    .AddDatabase("wolverine");

builder.AddProject<Projects.MyWorker>("worker")
    .WithReference(oracle)
    .WaitFor(oracle);
```

**Service project:**
```csharp
var builder = Host.CreateApplicationBuilder(args);

// Aspire injects ConnectionStrings__wolverine automatically via WithReference()
var connectionString = builder.Configuration.GetConnectionString("wolverine")!;

builder.UseWolverine(opts =>
{
    opts.PersistMessagesWithOracle(connectionString);
    opts.Policies.UseDurableLocalQueues();
});

await builder.Build().RunAsync();
```

`WaitFor(oracle)` in the AppHost ensures Oracle is healthy before your service starts. If you are using Entity Framework Core with Oracle, install `Aspire.Oracle.EntityFrameworkCore` and call `builder.AddOracleDatabaseDbContext<MyDbContext>("wolverine")` to register the `DbContext`.

## Rotating Credentials on Connections <Badge type="tip" text="7.1" /> {#rotating-credentials-on-connections}

Wolverine builds its Oracle connections from the connection string you give it. To supply a password or a token that
isn't in the connection string, use `ConfigureDataSource()`. Wolverine then builds an ODP.NET `OracleDataSource` with
an `OracleDataSourceBuilder`, runs your callback on the builder first, and opens every connection from that data
source. This covers the message store, every tenant database, the Oracle messaging transport and the lightweight saga
storage.

```csharp
using Oracle.ManagedDataAccess.Client;

builder.UseWolverine(opts =>
{
    // No password in the connection string
    opts.PersistMessagesWithOracle("User Id=orders;Data Source=myhost:1521/ORDERS")
        .ConfigureDataSource(dataSource =>
        {
            // Or UseTokenAuthentication() / UseAccessToken() for OCI IAM or Entra ID tokens
            dataSource.UsePassword(Environment.GetEnvironmentVariable("ORDERS_DB_PASSWORD")!);
        });
});
```

EF Core `DbContext` connections aren't covered. Configure those in your `UseOracle()` options.

## Oracle Messaging Transport

::: info
All Oracle queues are built into a *WOLVERINE_QUEUES* schema by default.
:::

The `WolverineFx.Oracle` Nuget also contains a simple messaging transport that was mostly meant to be usable for teams
who want asynchronous queueing without introducing more specialized infrastructure. To enable this transport in your code,
use the `EnableMessageTransport()` option which also requires Oracle backed message persistence:

```cs
var builder = Host.CreateApplicationBuilder();
builder.UseWolverine(opts =>
{
    var connectionString = builder.Configuration.GetConnectionString("oracle");
    opts.PersistMessagesWithOracle(
            connectionString,

            // This argument is the database schema for the envelope storage
            // If separate logical services are targeting the same physical database,
            // you should use a separate schema name for each logical application
            // to make basically *everything* run smoother
            "MYAPP")

        // Enable the Oracle messaging transport
        .EnableMessageTransport(transport =>
        {
            // Configure the schema name for transport queue tables
            transport.TransportSchemaName("QUEUES");

            // Tell Wolverine to build out all necessary queue or scheduled message
            // tables on demand as needed
            transport.AutoProvision();

            // Optional that may be helpful in testing, but probably bad
            // in production!
            transport.AutoPurgeOnStartup();
        });

    // Use this extension method to create subscriber rules
    opts.PublishAllMessages().ToOracleQueue("outbound");

    // Use this to set up queue listeners
    opts.ListenToOracleQueue("inbound")

        .CircuitBreaker(cb =>
        {
            // fine tune the circuit breaker
            // policies here
        })

        // Optionally specify how many messages to
        // fetch into the listener at any one time
        .MaximumMessagesToReceive(50);
});

using var host = builder.Build();
await host.StartAsync();
```

The Oracle transport is strictly queue-based at this point. The queues are configured as durable by default, meaning
that they are utilizing the transactional inbox and outbox. The Oracle queues can also be buffered:

```cs
opts.ListenToOracleQueue("sender").BufferedInMemory();
```

Using this option just means that the Oracle queues can be used for both sending or receiving with no integration
with the transactional inbox or outbox. This is a little more performant, but less safe as messages could be
lost if held in memory when the application shuts down unexpectedly.

### Polling
Wolverine has a number of internal polling operations, and any Oracle queues will be polled on a configured interval.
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
});
```

You can also override the polling interval for a specific queue:

```cs
opts.ListenToOracleQueue("inbound").PollingInterval(2.Seconds());
```

When not set, the queue falls back to the global `DurabilitySettings.ScheduledJobPollingTime`.
The queues of actor slots are the exception: since 7.5 they're read
[every 250 milliseconds](/guide/durability/actors#how-often-a-slot-reads-its-database-queue) unless you set this.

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
opts.ListenToOracleQueue("inbound")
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
opts.ListenToOracleQueue("inbound")
    .PollingInterval(100.Milliseconds())
    .ScheduledMessagePollingInterval(1.Seconds());
```

When not set, the scheduled message loop falls back to the queue's `PollingInterval()`, and then to
`DurabilitySettings.ScheduledJobPollingTime`.

::: info Control queue
Wolverine has an internal control queue (`dbcontrol`) used for internal operations.
This queue is hardcoded to poll every second and should not be changed to ensure the stability of the application.
:::

### Deterministic Queue Ordering

Each Oracle queue listener takes the oldest messages first and hands each batch to Wolverine in `timestamp`
order. Scheduled messages are moved to the ready queue in `execution_time` order. The `timestamp` column
defaults to `SYSTIMESTAMP AT TIME ZONE 'UTC'`, which has microsecond precision, so two messages sent
separately rarely share a value. Ties are still possible: messages written within the same microsecond,
messages written by a single statement, or rows whose timestamps were set explicitly. Messages with the
same timestamp could otherwise be returned in either order. Deterministic queue ordering persists a
tie-breaker for those rows. It is the default for new queue tables from Wolverine 7.0 (see
[below](#new-queue-tables-only)); on 6.x, or to migrate an existing table, opt in:

```cs
opts.PersistMessagesWithOracle(connectionString, "MYAPP")
    .EnableMessageTransport(transport =>
    {
        transport.EnableDeterministicQueueOrdering();
    });
```

This adds a `queue_order NUMBER(19) GENERATED BY DEFAULT AS IDENTITY` column to the ready and scheduled
queue tables, plus composite indexes on `(timestamp, queue_order)` and `(execution_time, queue_order)`.
It applies to both durable and buffered listeners, including the queue tables in every tenant database,
and keeps scheduled messages that share an execution time in sequence when they are promoted to the
ready queue. Existing queue rows are retained, and Oracle gives each of them a distinct `queue_order`
value when the column is added. Their original order cannot be reconstructed when their timestamps
already tie. This gives a stable order within each queue; it does not define global transaction commit
order across concurrent senders, consumers, or different queues. The identity is backed by an Oracle
sequence, which hands out increasing values on a single instance. On Oracle RAC, sequence values are
not ordered across instances by default.

An explicit `EnableDeterministicQueueOrdering()` migrates existing queue tables too. With `AutoCreate.None`, apply the Wolverine resource migration before starting with the option enabled, with `dotnet run -- resources setup` or `dotnet run -- db-apply` (see [Managing Message Storage](/guide/durability/managing#choosing-an-approach)). Configure the option consistently on every application using the same queue schema; once the
schema has been upgraded, leaving the option disabled preserves the added column and indexes. The
existing `execution_time` index on the scheduled table remains and the opt-in adds the composite indexes,
which take additional storage and write maintenance. Adding the identity column to a populated table
updates every existing row, so apply the migration while the queues are small or quiet.

#### New queue tables only <Badge type="tip" text="7.0" />

From Wolverine 7.0, deterministic ordering is the default for the queue tables Wolverine **creates**. A queue
table that already exists without the `queue_order` column keeps its layout: adding an identity column updates every existing row. Wolverine adopts the table as
it is, no migration touches it, and the listeners dequeue it by timestamp alone, exactly as Wolverine 6.x did.
This is decided per table and per database, so a tenant database created after the upgrade gets the new layout
while the older ones keep theirs.

To turn the tie-breaker off for new tables as well, use `DisableDeterministicQueueOrdering()` or
`opts.RestoreV6Defaults()`:

```cs
opts.PersistMessagesWithOracle(connectionString, "MYAPP")
    .EnableMessageTransport(transport => transport.DisableDeterministicQueueOrdering());
```

#### Converting an existing queue table

To move an existing table to the new layout, do it deliberately:

1. Stop sending to the queue and let the listeners drain it, until both the ready and the scheduled queue
   tables are empty.
2. Either drop the two tables and let Wolverine create them again on the next start, or call
   `EnableDeterministicQueueOrdering()` explicitly. An explicit call migrates existing tables, as it did in 6.x,
   and adding the column to an empty table is cheap.
3. Configure every application that shares the queue tables the same way.


### Resetting in Tests

`RebuildAsync()` / `ClearAllAsync()` on the message store clear envelope storage only -- they leave
this transport's queue and scheduled-message tables alone. To wipe both in an integration test
harness, call [`IHost.ClearAllWolverineStorageAsync()`](/guide/testing.html#resetting-all-wolverine-storage-in-tests),
which leaves the queue tables built but empty across every tenant database.

### Global Partitioning <Badge type="tip" text="7.5" />

<!-- Jeremy to review -->
Oracle queues can be the external transport for
[global partitioned messaging](/guide/messaging/partitioning#global-partitioning), and so for
[actor slots](/guide/durability/actors), as PostgreSQL, SQL Server and MySQL queues can. Use `UseShardedOracleQueues()`
inside a `GlobalPartitioned()` configuration:

```cs
opts.PersistMessagesWithOracle(connectionString, "ORDERS")
    .EnableMessageTransport(t => t.AutoProvision());

opts.MessagePartitioning.ByMessage<IOrderMessage>(x => x.OrderId.ToString());

opts.MessagePartitioning.GlobalPartitioned(topology =>
{
    // Creates Oracle queues named "ORDERS1" through "ORDERS4"
    // with matching companion local queues for sequential processing
    topology.UseShardedOracleQueues("orders", 4);
    topology.MessagesImplementing<IOrderMessage>();
});
```

That creates queues named `ORDERS1` through `ORDERS4` (Oracle queue names are upper case), each backed by its own
`WOLVERINE_QUEUE_ORDERS{n}` / `WOLVERINE_QUEUE_ORDERS{n}_SCHEDULED` table pair in the transport schema, with companion
local queues `global-orders1` through `global-orders4`. Each shard queue is exclusive, so only one node in the cluster
listens to it at a time. With `opts.Durability.FenceExclusiveDatabaseQueueListeners = true`, and for the slots of an
actor topology in `Balanced` mode by default, each shard's listener reads its queue only while it holds the queue's
`DBMS_LOCK` lock, which needs `GRANT EXECUTE ON SYS.DBMS_LOCK` (see [Advisory Locks](#advisory-locks)). A node that
takes a slot catches up on what was waiting in the slot's queue before it takes the local shortcut, as described in
[When a Slot Moves](/guide/messaging/partitioning#when-a-slot-moves).

## Multi-Tenancy

As of Wolverine 5.x, you can use multi-tenancy through separate databases per tenant with Oracle.

To utilize Wolverine managed multi-tenancy, you have a couple main options. The simplest is just using a static configured
set of tenant id to database connections like so:

```cs
var builder = Host.CreateApplicationBuilder();

var configuration = builder.Configuration;

builder.UseWolverine(opts =>
{
    // First, you do have to have a "main" Oracle database for messaging persistence
    // that will store information about running nodes, agents, and non-tenanted operations
    opts.PersistMessagesWithOracle(configuration.GetConnectionString("main"))

        // Add known tenants at bootstrapping time
        .RegisterStaticTenants(tenants =>
        {
            // Add connection strings for the expected tenant ids
            tenants.Register("tenant1", configuration.GetConnectionString("tenant1"));
            tenants.Register("tenant2", configuration.GetConnectionString("tenant2"));
            tenants.Register("tenant3", configuration.GetConnectionString("tenant3"));
        });
});
```

If you need to be able to add new tenants at runtime or just have more tenants than is comfortable living in static configuration
or plenty of other reasons I could think of, you can also use Wolverine's "master table tenancy" approach where tenant id
to database connection string information is kept in a separate database table.

Here's a possible usage of that model:

```cs
var builder = Host.CreateApplicationBuilder();

var configuration = builder.Configuration;
builder.UseWolverine(opts =>
{
    // You need a main database no matter what that will hold information about the Wolverine system itself
    // and..
    opts.PersistMessagesWithOracle(configuration.GetConnectionString("wolverine"))

        // ...also a table holding the tenant id to connection string information
        .UseMasterTableTenancy(seed =>
        {
            // These registrations are 100% just to seed data for local development
            // Maybe you want to omit this during production?
            // Or do something programmatic by looping through data in the IConfiguration?
            seed.Register("tenant1", configuration.GetConnectionString("tenant1"));
            seed.Register("tenant2", configuration.GetConnectionString("tenant2"));
            seed.Register("tenant3", configuration.GetConnectionString("tenant3"));
        });

});
```

Here's some more important background on the multi-tenancy support:

* Wolverine is spinning up a completely separate "durability agent" across the application to recover stranded messages in
  the transactional inbox and outbox, and that's done automatically for you
* The lightweight saga support for Oracle absolutely works with this model of multi-tenancy
* Wolverine is able to manage all of its database tables including the tenant table itself (`wolverine_tenants`) across both the
  main database and all the tenant databases including schema migrations
* Wolverine's transactional middleware is aware of the multi-tenancy and can connect to the correct database based on the `IMessageContext.TenantId`
  or utilize the tenant id detection in Wolverine.HTTP as well
* You can "plug in" a custom implementation of `ITenantSource<string>` to manage tenant id to connection string assignments in whatever way works for your deployed system

::: warning
Deleting a tenant's connection information does not stop running nodes from using that tenant's database. Taking a
tenant out of a running system is an operator action in [CritterWatch](https://github.com/JasperFx/CritterWatch). See
[Removing a Tenant from a Running System](/guide/durability/postgresql#removing-a-tenant-from-a-running-system).
:::

## Plain SQL Handlers in One Transaction <Badge type="tip" text="7.4" />

A handler or HTTP endpoint that writes with plain ADO.NET can take a `OracleConnection` and `OracleTransaction` (or `DbConnection` and
`DbTransaction`) as parameters. With `opts.Policies.AutoApplySqlTransactions()`, or `[SqlTransaction]` on the handler,
Wolverine commits the handler's work, the inbox "handled" mark and the outgoing messages in one transaction on the
Oracle message database. See [Plain SQL Handlers in One Transaction](/guide/durability/postgresql#sql-transactions) for
the details, which are the same for Oracle.

## Lightweight Saga Usage

See the details on [Lightweight Saga Storage](/guide/durability/sagas.html#lightweight-saga-storage) for more information.

## Oracle-Specific Considerations

### Schema Names

Oracle schema names are always stored in upper case by Wolverine. The default schema name for envelope storage is `WOLVERINE`,
and the default schema name for transport queues is `WOLVERINE_QUEUES`.

### Advisory Locks

Wolverine uses row-level locks (`SELECT ... FOR UPDATE NOWAIT`) against a `wolverine_locks` table for distributed locking
to coordinate scheduled message processing across nodes. Each lock is keyed by an integer lock id.

The one exception is the [database queue fence](/guide/messaging/exclusive-node-processing#fencing-exclusive-database-queues)
<Badge type="tip" text="7.0" /> for exclusive queue listeners. It holds a session-scoped `DBMS_LOCK`
lock, because a row lock would be released by the first pop to commit, and so it needs
`GRANT EXECUTE ON SYS.DBMS_LOCK` for the application's user. <!-- Jeremy to review -->

The fence is opt-in for an ordinary exclusive listener (`opts.Durability.FenceExclusiveDatabaseQueueListeners = true`),
but <Badge type="tip" text="7.5" /> on by default for the slots of an
[actor topology](/guide/durability/actors#a-node-that-hangs) in `Balanced` mode, as it is on the other databases.
Either way, a node with a fenced Oracle queue listener checks the grant when the Oracle transport connects, and
**fails at startup** without it, with an error that names the database user, the `GRANT` to run, and the opt-out,
`opts.Durability.FenceExclusiveDatabaseQueueListeners = false`. Before 7.5 such a node started and its fenced listener
never read its queue. <!-- Jeremy to review -->
The check fails at once, not after `BrokerInitializationTimeout`: no retry can give the user a grant, so it throws a
[`PermanentBrokerStartupException`](/guide/messaging/transports/#a-failure-no-retry-can-fix), which the broker
startup retries rethrow immediately.

### Migrating While Other Nodes Write <Badge type="tip" text="7.4" />

By default, Oracle doesn't wait for locks during DDL. An `ALTER TABLE` or `CREATE INDEX` on a table that another session
has an open transaction on fails at once with `ORA-00054`. That's what happens when a Wolverine node migrates its message
storage on startup while other nodes, such as the 6.x nodes of a rolling upgrade, keep writing to the inbox.

From Wolverine 7.4, the message store migration sets `DDL_LOCK_TIMEOUT` to 60 seconds for its own session, so each
statement waits up to a minute for the other transactions to finish, as PostgreSQL and SQL Server do. The setting
goes back to Oracle's default before the connection returns to the pool.

### Data Types

The Oracle persistence uses the following data type mappings:

| Purpose | Oracle Type |
|---------|------------|
| Message body | `BLOB` |
| GUIDs | `RAW(16)` |
| Timestamps | `TIMESTAMP WITH TIME ZONE` |
| String identifiers | `NVARCHAR2` |

### Compatibility

The Oracle persistence requires:
- Oracle Database 19c+
- Uses the [Oracle.ManagedDataAccess.Core](https://www.nuget.org/packages/Oracle.ManagedDataAccess.Core) driver via Weasel.Oracle
