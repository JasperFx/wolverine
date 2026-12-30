# MySQL Integration

::: info
Wolverine can use the MySQL durability options with any mix of Entity Framework Core
as a higher level persistence framework
:::

Wolverine supports a MySQL/MariaDB backed message persistence strategy and even a MySQL backed messaging transport
option. To get started, add the `WolverineFx.MySql` dependency to your application:

```bash
dotnet add package WolverineFx.MySql
```

The message storage tables are created and migrated by [Weasel](https://weasel.jasperfx.net/mysql/). Its [command line tools](https://weasel.jasperfx.net/cli/) can apply, check or script them for a deployment.

## Message Persistence

To enable MySQL to serve as Wolverine's [transactional inbox and outbox](./), you just need to use the `WolverineOptions.PersistMessagesWithMySql()`
extension method as shown below in a sample:

```cs
var builder = WebApplication.CreateBuilder(args);
var connectionString = builder.Configuration.GetConnectionString("mysql");

builder.Host.UseWolverine(opts =>
{
    // Setting up MySQL-backed message storage
    // This requires a reference to Wolverine.MySql
    opts.PersistMessagesWithMySql(connectionString);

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

Let's say you're running your system under [.NET Aspire](/guide/aspire), and your AppHost declares a MySQL
database and references it from your Wolverine service:

```csharp
// In the AppHost
var database = builder.AddMySql("server").AddDatabase("wolverinedb");

builder.AddProject<Projects.MyService>("service")
    .WithReference(database)
    .WaitFor(database);
```

Aspire hands your service the connection string at `ConnectionStrings:wolverinedb`, and all you need to tell Wolverine
is that name. In the sample below, the in memory configuration is just standing in for what Aspire would supply:

<!-- snippet: sample_mysql_persistence_using_named_connection -->
<a id='snippet-sample_mysql_persistence_using_named_connection'></a>
```cs
using var host = await Host.CreateDefaultBuilder()
    .ConfigureAppConfiguration(c => c.AddInMemoryCollection(new Dictionary<string, string?>
    {
        // Under Aspire, builder.AddMySql("server").AddDatabase("wolverinedb") plus
        // .WithReference(...) in the AppHost supplies this
        ["ConnectionStrings:wolverinedb"] = Servers.MySqlConnectionString
    }))
    .UseWolverine(opts =>
    {
        opts.Durability.Mode = DurabilityMode.Solo;

        // Resolve the "wolverinedb" connection string from IConfiguration
        opts.PersistMessagesWithMySqlUsingNamedConnection("wolverinedb", "named5127");
    })
    .UseResourceSetupOnStartup()
    .StartAsync(TestContext.Current.CancellationToken);
```
<sup><a href='https://github.com/JasperFx/wolverine/blob/main/src/Persistence/MySql/MySqlTests/named_connection_5127.cs#L56-L75' title='Snippet source file'>snippet source</a> | <a href='#snippet-sample_mysql_persistence_using_named_connection' title='Start of snippet'>anchor</a></sup>
<!-- endSnippet -->

There's no need to pull the connection string out of `IConfiguration` yourself. Wolverine resolves it once the
application's container exists, but before the message store is built. If the name is missing, Wolverine fails at
startup with a single error that lists every missing connection string the application asked for.

If you're also using Aspire's *client* integration in your service with `builder.AddMySqlDataSource("wolverinedb")`, there's already a pooled
`MySqlDataSource` in your container, and you can have Wolverine use that very same data source:

<!-- snippet: sample_mysql_persistence_using_data_source_from_container -->
<a id='snippet-sample_mysql_persistence_using_data_source_from_container'></a>
```cs
// e.g. registered by Aspire's builder.AddMySqlDataSource("wolverinedb")
opts.Services.AddSingleton(dataSource);

opts.PersistMessagesWithMySqlUsingDataSourceFromContainer(schemaName: "named5127");
```
<sup><a href='https://github.com/JasperFx/wolverine/blob/main/src/Persistence/MySql/MySqlTests/named_connection_5127.cs#L98-L105' title='Snippet source file'>snippet source</a> | <a href='#snippet-sample_mysql_persistence_using_data_source_from_container' title='Start of snippet'>anchor</a></sup>
<!-- endSnippet -->

By default Wolverine resolves `MySqlDataSource` from the container when the message store is built, but you can pass a
function to pick a keyed registration instead, e.g. `s => s.GetRequiredKeyedService<MySqlDataSource>("wolverinedb")`. Wolverine does not dispose a data source it gets from
the container.

If you're using [multi-tenancy with a database per tenant](#multi-tenancy), the static tenant databases can be
resolved by name too:

<!-- snippet: sample_mysql_static_tenants_using_named_connections -->
<a id='snippet-sample_mysql_static_tenants_using_named_connections'></a>
```cs
using var host = await Host.CreateDefaultBuilder()
    .ConfigureAppConfiguration(c => c.AddInMemoryCollection(new Dictionary<string, string?>
    {
        ["ConnectionStrings:wolverinedb"] = Servers.MySqlConnectionString,
        ["ConnectionStrings:tenant1db"] = Servers.MySqlConnectionString
    }))
    .UseWolverine(opts =>
    {
        opts.Durability.Mode = DurabilityMode.Solo;

        opts.PersistMessagesWithMySqlUsingNamedConnection("wolverinedb", "named5127")
            .RegisterStaticTenantsUsingNamedConnections(tenants =>
            {
                // tenant id, then the name of its connection string
                tenants.Register("tenant1", "tenant1db");
            });
    })
    .StartAsync(TestContext.Current.CancellationToken);
```
<sup><a href='https://github.com/JasperFx/wolverine/blob/main/src/Persistence/MySql/MySqlTests/named_connection_5127.cs#L125-L146' title='Snippet source file'>snippet source</a> | <a href='#snippet-sample_mysql_static_tenants_using_named_connections' title='Start of snippet'>anchor</a></sup>
<!-- endSnippet -->

See [Aspire Integration](/guide/aspire) for the full picture.

### Reading the Connection String Yourself

If you'd rather read the connection string that Aspire injects yourself through `IConfiguration.GetConnectionString()`, that works too:

**AppHost** (`Aspire.Hosting.MySql` NuGet):
```csharp
var mysql = builder.AddMySql("mysql")
    .AddDatabase("wolverine");

builder.AddProject<Projects.MyWorker>("worker")
    .WithReference(mysql)
    .WaitFor(mysql);
```

**Service project:**
```csharp
var builder = Host.CreateApplicationBuilder(args);

// Aspire injects ConnectionStrings__wolverine automatically via WithReference()
var connectionString = builder.Configuration.GetConnectionString("wolverine")!;

builder.UseWolverine(opts =>
{
    opts.PersistMessagesWithMySql(connectionString);
    opts.Policies.UseDurableLocalQueues();
});

await builder.Build().RunAsync();
```

`WaitFor(mysql)` in the AppHost ensures MySQL is healthy before your service starts, so Wolverine's schema setup runs against an available database.

## MySQL Messaging Transport

::: info
All MySQL queues are built into a *wolverine_queues* schema at this point.
:::

The `WolverineFx.MySql` Nuget also contains a simple messaging transport that was mostly meant to be usable for teams
who want asynchronous queueing without introducing more specialized infrastructure. To enable this transport in your code,
use this option which *also* activates MySQL backed message persistence:

```cs
var builder = Host.CreateApplicationBuilder();
builder.UseWolverine(opts =>
{
    var connectionString = builder.Configuration.GetConnectionString("mysql");
    opts.UseMySqlPersistenceAndTransport(
            connectionString,

            // This argument is the database schema for the envelope storage
            // If separate logical services are targeting the same physical database,
            // you should use a separate schema name for each logical application
            // to make basically *everything* run smoother
            "myapp",

            // This schema name is for the actual MySQL queue tables. If using
            // the MySQL transport between two logical applications, make sure
            // to use the same transportSchema!
            transportSchema:"queues")

        // Tell Wolverine to build out all necessary queue or scheduled message
        // tables on demand as needed
        .AutoProvision()

        // Optional that may be helpful in testing, but probably bad
        // in production!
        .AutoPurgeOnStartup();

    // Use this extension method to create subscriber rules
    opts.PublishAllMessages().ToMySqlQueue("outbound");

    // Use this to set up queue listeners
    opts.ListenToMySqlQueue("inbound")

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

The MySQL transport is strictly queue-based at this point. The queues are configured as durable by default, meaning
that they are utilizing the transactional inbox and outbox. The MySQL queues can also be buffered:

```cs
opts.ListenToMySqlQueue("sender").BufferedInMemory();
```

Using this option just means that the MySQL queues can be used for both sending or receiving with no integration
with the transactional inbox or outbox. This is a little more performant, but less safe as messages could be
lost if held in memory when the application shuts down unexpectedly.

### Polling
Wolverine has a number of internal polling operations, and any MySQL queues will be polled on a configured interval.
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
opts.ListenToMySqlQueue("inbound").PollingInterval(2.Seconds());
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
opts.ListenToMySqlQueue("inbound")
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
opts.ListenToMySqlQueue("inbound")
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

The queue tables store the time a message was enqueued in a `timestamp` column, and the listeners pull and hand over
each batch in `timestamp` order. That column is a plain `DATETIME`, so it only has whole second precision: every message
sent within the same second has the same timestamp, and so does every scheduled message promoted to the ready queue
together, and messages with the same timestamp could otherwise be returned in any order. Deterministic queue ordering
persists a tie-breaker for those rows. It is the default for new queue tables from Wolverine 7.0 (see
[below](#new-queue-tables-only)); on 6.x, or to migrate an existing table, opt in:

```cs
opts.UseMySqlPersistenceAndTransport(connectionString)
    .EnableDeterministicQueueOrdering();
```

or, if you configure the transport through the persistence registration:

```cs
opts.PersistMessagesWithMySql(connectionString)
    .EnableMessageTransport(transport => transport.EnableDeterministicQueueOrdering());
```

This adds a `queue_order BIGINT NOT NULL AUTO_INCREMENT` column to the ready and scheduled queue tables, the unique key
MySQL requires for an `AUTO_INCREMENT` column, and composite indexes on `(timestamp, queue_order)` and
`(execution_time, queue_order)`. Dequeueing then orders by `timestamp, queue_order` for both durable and buffered
listeners, and scheduled messages that come due together are moved to the ready queue in
`execution_time, queue_order` order, so they keep their sequence. On an existing table the column and its unique key are
added in a single `ALTER TABLE`, which keeps the existing rows and gives each of them a distinct value. Their original
order cannot be reconstructed when their timestamps already tie. This gives a stable order within each queue; it does not
define a global commit order across concurrent senders, consumers, or different queues.

An explicit `EnableDeterministicQueueOrdering()` migrates existing queue tables too. With `AutoCreate.None`, apply the Wolverine resource migration before starting with the option enabled, with `dotnet run -- resources setup` or `dotnet run -- db-apply` (see [Managing Message Storage](/guide/durability/managing#choosing-an-approach)). Configure the option
consistently on every application using the same queue tables; once the schema has been upgraded, leaving the option
disabled preserves the added column and indexes. The new indexes require additional storage and write maintenance, and
the `ALTER TABLE` rebuilds the table, so expect it to take a while on a large backlog.

#### New queue tables only <Badge type="tip" text="7.0" />

From Wolverine 7.0, deterministic ordering is the default for the queue tables Wolverine **creates**. A queue
table that already exists without the `queue_order` column keeps its layout: adding the `AUTO_INCREMENT` column rebuilds the table and numbers every row. Wolverine adopts the table as
it is, no migration touches it, and the listeners dequeue it by timestamp alone, exactly as Wolverine 6.x did.
This is decided per table and per database, so a tenant database created after the upgrade gets the new layout
while the older ones keep theirs.

To turn the tie-breaker off for new tables as well, use `DisableDeterministicQueueOrdering()` or
`opts.RestoreV6Defaults()`:

```cs
opts.UseMySqlPersistenceAndTransport(connectionString)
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



### Resetting in Tests

`RebuildAsync()` / `ClearAllAsync()` on the message store clear envelope storage only -- they leave
this transport's queue and scheduled-message tables alone. To wipe both in an integration test
harness, call [`IHost.ClearAllWolverineStorageAsync()`](/guide/testing.html#resetting-all-wolverine-storage-in-tests),
which leaves the queue tables built but empty across every tenant database.

### Global Partitioning <Badge type="tip" text="7.5" />

<!-- Jeremy to review -->
MySQL queues can be the external transport for
[global partitioned messaging](/guide/messaging/partitioning#global-partitioning), and so for
[actor slots](/guide/durability/actors), as PostgreSQL and SQL Server queues can. Use `UseShardedMySqlQueues()` inside
a `GlobalPartitioned()` configuration:

```cs
opts.UseMySqlPersistenceAndTransport(connectionString, "orders")
    .AutoProvision();

opts.MessagePartitioning.ByMessage<IOrderMessage>(x => x.OrderId.ToString());

opts.MessagePartitioning.GlobalPartitioned(topology =>
{
    // Creates MySQL queues named "orders1" through "orders4"
    // with matching companion local queues for sequential processing
    topology.UseShardedMySqlQueues("orders", 4);
    topology.MessagesImplementing<IOrderMessage>();
});
```

That creates queues named `orders1` through `orders4`, each backed by its own `wolverine_queue_orders{n}` /
`wolverine_queue_orders{n}_scheduled` table pair, with companion local queues `global-orders1` through
`global-orders4`. Each shard queue is exclusive, so only one node in the cluster listens to it at a time. With
`opts.Durability.FenceExclusiveDatabaseQueueListeners = true`, each shard's listener reads its queue only while it holds
the queue's `GET_LOCK`, as on the other database queues
(see [Fencing Exclusive Database Queues](/guide/messaging/exclusive-node-processing#fencing-exclusive-database-queues)).
A node that takes a slot catches up on what was waiting in the slot's queue before it takes the local shortcut, as
described in [When a Slot Moves](/guide/messaging/partitioning#when-a-slot-moves).

## Multi-Tenancy

As of Wolverine 5.x, you can use multi-tenancy through separate databases per tenant with MySQL:

To utilize Wolverine managed multi-tenancy, you have a couple main options. The simplest is just using a static configured
set of tenant id to database connections like so:

```cs
var builder = Host.CreateApplicationBuilder();

var configuration = builder.Configuration;

builder.UseWolverine(opts =>
{
    // First, you do have to have a "main" MySQL database for messaging persistence
    // that will store information about running nodes, agents, and non-tenanted operations
    opts.PersistMessagesWithMySql(configuration.GetConnectionString("main"))

        // Add known tenants at bootstrapping time
        .RegisterStaticTenants(tenants =>
        {
            // Add connection strings for the expected tenant ids
            tenants.Register("tenant1", configuration.GetConnectionString("tenant1"));
            tenants.Register("tenant2", configuration.GetConnectionString("tenant2"));
            tenants.Register("tenant3", configuration.GetConnectionString("tenant3"));
        });

    opts.Services.AddDbContextWithWolverineManagedMultiTenancy<ItemsDbContext>((builder, connectionString, _) =>
    {
        builder.UseMySql(connectionString.Value, ServerVersion.AutoDetect(connectionString.Value),
            b => b.MigrationsAssembly("MultiTenantedEfCoreWithMySql"));
    }, AutoCreate.CreateOrUpdate);
});
```

Since the underlying [MySqlConnector library](https://mysqlconnector.net/) supports the `MySqlDataSource` concept, and you might need to use this for a variety of reasons, you can also
directly configure `MySqlDataSource` objects for each tenant. This one might be a little more involved, but let's start
by saying that you might be using Aspire to configure MySQL and both the main and tenant databases. In this usage,
Aspire will register `MySqlDataSource` services as `Singleton` scoped in your IoC container. We can build an `IWolverineExtension`
that utilizes the IoC container to register Wolverine like so:

```cs
public class OurFancyMySQLMultiTenancy : IWolverineExtension
{
    private readonly IServiceProvider _provider;

    public OurFancyMySQLMultiTenancy(IServiceProvider provider)
    {
        _provider = provider;
    }

    public void Configure(WolverineOptions options)
    {
        options.PersistMessagesWithMySql(_provider.GetRequiredService<MySqlDataSource>())
            .RegisterStaticTenantsByDataSource(tenants =>
            {
                tenants.Register("tenant1", _provider.GetRequiredKeyedService<MySqlDataSource>("tenant1"));
                tenants.Register("tenant2", _provider.GetRequiredKeyedService<MySqlDataSource>("tenant2"));
                tenants.Register("tenant3", _provider.GetRequiredKeyedService<MySqlDataSource>("tenant3"));
            });
    }
}
```

And add that to the greater application like so:

```cs
var host = Host.CreateDefaultBuilder()
    .UseWolverine()
    .ConfigureServices(services =>
    {
        services.AddSingleton<IWolverineExtension, OurFancyMySQLMultiTenancy>();
    }).StartAsync();
```

::: warning
Deleting a tenant's connection information does not stop running nodes from using that tenant's database. Taking a
tenant out of a running system is an operator action in [CritterWatch](https://github.com/JasperFx/CritterWatch). See
[Removing a Tenant from a Running System](/guide/durability/postgresql#removing-a-tenant-from-a-running-system).
:::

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
    opts.PersistMessagesWithMySql(configuration.GetConnectionString("wolverine"))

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
* The lightweight saga support for MySQL absolutely works with this model of multi-tenancy
* Wolverine is able to manage all of its database tables including the tenant table itself (`wolverine_tenants`) across both the
  main database and all the tenant databases including schema migrations
* Wolverine's transactional middleware is aware of the multi-tenancy and can connect to the correct database based on the `IMessageContext.TenantId`
  or utilize the tenant id detection in Wolverine.HTTP as well
* You can "plug in" a custom implementation of `ITenantSource<string>` to manage tenant id to connection string assignments in whatever way works for your deployed system


## Plain SQL Handlers in One Transaction <Badge type="tip" text="7.4" />

A handler or HTTP endpoint that writes with plain ADO.NET can take a `MySqlConnection` and `MySqlTransaction` (or `DbConnection` and
`DbTransaction`) as parameters. With `opts.Policies.AutoApplySqlTransactions()`, or `[SqlTransaction]` on the handler,
Wolverine commits the handler's work, the inbox "handled" mark and the outgoing messages in one transaction on the
MySQL message database. See [Plain SQL Handlers in One Transaction](/guide/durability/postgresql#sql-transactions) for
the details, which are the same for MySQL.

## Lightweight Saga Usage

See the details on [Lightweight Saga Storage](/guide/durability/sagas.html#lightweight-saga-storage) for more information.

MySQL saga storage uses the native `JSON` column type for saga state and supports optimistic concurrency with version tracking.

## Actors <Badge type="tip" text="7.0" />

<!-- Jeremy to review -->
A MySQL message store can hold [actors](/guide/durability/actors): `opts.UseActors()` adds the `wolverine_actors` and
`wolverine_actor_reminders` tables to it, and actors kept in the lightweight saga tables work as they do on PostgreSQL
and SQL Server. Put the actor topology's slots on MySQL queues in the same database with
`UseShardedMySqlQueues()` <Badge type="tip" text="7.5" />, or on a message broker:

```cs
opts.UseMySqlPersistenceAndTransport(connectionString, "orders").AutoProvision();

opts.UseActors(actors =>
{
    actors.GlobalPartitioned(t => t.UseShardedMySqlQueues("orders-actors", 8));
});

// Or on a broker:
// opts.UseRabbitMq().AutoProvision();
// opts.UseActors(actors => actors.GlobalPartitioned(t => t.UseShardedRabbitQueues("orders-actors", 8)));
```

<!-- spec: Actors in a MySQL message store -->
**Rule: An application whose message store is MySQL turns actors on, and records every actor right after its first successful message**

*an actor is registered after its first message and can be found*

- **When** `RegisterTruck(Plate: "TX-100")` is received
- **Then** the truck `TX-100` is registered as `Active`
- **And** a query for the `truck` actors lists `"TX-100"`, in the order of their identities

**Rule: A query of a MySQL registry reads a page at a time**

*a query pages through the actors*

- **Given** `RegisterTruck(Plate: "TX-100")` has already been received
- **And** `RegisterTruck(Plate: "TX-200")` has already been received
- **When** `RegisterTruck(Plate: "TX-300")` is received
- **Then** page `1` of the `truck` actors, `2` to a page, lists `"TX-100", "TX-200"` out of `3` in all
- **And** page `2` of the `truck` actors, `2` to a page, lists `"TX-300"` out of `3` in all

**Rule: A MySQL registry stores and reads back the application's time as the same moment**

*times are stored and read back as the same moment*

- **Given** the application's clock reads `12:00`
- **When** `ShipParcel(ParcelId: #theParcel, Destination: "Austin")` is received
- **Then** the registry shows the last activity of the `Parcel` `#theParcel` at `12:00`

**Rule: A MySQL registry counts actors by type and status**

*the registry counts actors by type and status*

- **Given** `RegisterTruck(Plate: "TX-100")` has already been received
- **And** `RegisterTruck(Plate: "TX-200")` has already been received
- **When** `RetireTruck(Plate: "TX-200")` is received
- **Then** the registry counts `1` `Active` `truck` actor(s)
- **And** the registry counts `1` `Completed` `truck` actor(s)

**Rule: Reminders in a MySQL message store fire in the actor's own mailbox, on the application's clock**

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

**Rule: MySQL keeps a reminder's due time in whole seconds, and a reminder whose message failed still waits for its retry**

*a failed reminder waits for its retry delay*

- **Given** the application's clock reads `09:00`
- **And** `400 milliseconds` have passed, and no slot has looked for due reminders yet
- **And** `StartSubscription(SubscriptionId: #theSubscription)` has already been received
- **And** `BillEvery(SubscriptionId: #theSubscription, Minutes: 30)` has already been received
- **And** `CardDeclined(SubscriptionId: #theSubscription)` has already been received
- **And** `30 minutes` have passed, and no slot has looked for due reminders yet
- **When** the slots next look for due reminders
- **Then** no reminder is ready to be delivered

**Rule: The registry in a MySQL message store does everything the registry does elsewhere**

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

**Rule: Reminders in a MySQL message store are durable and fire on the node that owns the actor**

*a reminder is loaded by the node that takes its slot over*

- **Given** the truck `TX-100` has a `inspection` reminder due at `09:15`
- **When** each of the two slots loads its reminders from the message store, as a node taking the slot over does
- **Then** the slot that owns the truck `TX-100` holds its `inspection` reminder, due at `09:15`, and the other slot does not

**Rule: On MySQL a reminder change commits in the same transaction as the actor's state**

*a reminder change rolls back with its message*

- **When** the truck `TX-100`'s `inspection` reminder, due at `09:15`, is written in a message's transaction, and the transaction rolls back
- **Then** the truck `TX-100` has no reminders

*a reminder change commits with its message*

- **When** the truck `TX-100`'s `inspection` reminder, due at `09:15`, is written in a message's transaction, and the transaction commits
- **Then** the truck `TX-100` has a `inspection` reminder due at `09:15`

<sup>Specification: <a href='https://github.com/JasperFx/wolverine/blob/main/src/Testing/ActorTransportTests/Specs/actors_in_a_mysql_message_store.cs' title='Specification source'>actors_in_a_mysql_message_store.cs</a></sup>
<!-- endSpec -->

## MySQL-Specific Considerations

### Advisory Locks

Wolverine uses MySQL's `GET_LOCK()` and `RELEASE_LOCK()` functions for distributed locking. These locks are session-scoped
and automatically released when the connection is closed. Lock names follow the pattern `wolverine_{lockId}`.

### Data Types

The MySQL persistence uses the following data type mappings:

| Purpose | MySQL Type |
|---------|------------|
| Message body | `LONGBLOB` |
| Saga state | `JSON` |
| Timestamps | `DATETIME` (whole second precision) |
| GUIDs | `CHAR(36)` |

### Compatibility

The MySQL persistence is compatible with:
- MySQL 8.0+
- MariaDB 10.5+

The implementation uses the [MySqlConnector](https://mysqlconnector.net/) driver via Weasel.MySql.
