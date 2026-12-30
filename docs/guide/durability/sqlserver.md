# Sql Server Integration

Wolverine supports a Sql Server backed message persistence strategy and even a Sql Server backed messaging transport
option. To get started, add the `WolverineFx.SqlServer` dependency to your application:

```bash
dotnet add package WolverineFx.SqlServer
```

The message storage tables are created and migrated by [Weasel](https://weasel.jasperfx.net/sqlserver/). Its [command line tools](https://weasel.jasperfx.net/cli/) can apply, check or script them for a deployment.

## Message Persistence

To enable Sql Server to serve as Wolverine's [transactional inbox and outbox](./), you just need to use the `WolverineOptions.PersistMessagesWithSqlServer()`
extension method as shown below in a sample (that also uses Entity Framework Core):

<!-- snippet: sample_registering_efcore_middleware -->
<a id='snippet-sample_registering_efcore_middleware'></a>
```cs
builder.Host.UseWolverine(opts =>
{
    // Setting up Sql Server-backed message storage
    // This requires a reference to Wolverine.SqlServer
    opts.PersistMessagesWithSqlServer(connectionString, "wolverine");

    // Set up Entity Framework Core as the support
    // for Wolverine's transactional middleware
    opts.UseEntityFrameworkCoreTransactions();

    // Let Wolverine build and migrate the tables of the registered
    // DbContext types along with its own, instead of EF Core migrations
    opts.UseEntityFrameworkCoreWolverineManagedMigrations();

    // Wrap every handler and endpoint that uses a DbContext
    // in the EF Core transactional middleware
    opts.Policies.AutoApplyTransactions();

    // Enrolling all local queues into the
    // durable inbox/outbox processing
    opts.Policies.UseDurableLocalQueues();
});
```
<sup><a href='https://github.com/JasperFx/wolverine/blob/main/src/Samples/DocumentationSamples/EFCoreSample/Program.cs#L72-L96' title='Snippet source file'>snippet source</a> | <a href='#snippet-sample_registering_efcore_middleware' title='Start of snippet'>anchor</a></sup>
<!-- endSnippet -->

The full sample is [EFCoreSample](https://github.com/JasperFx/CritterStackSamples/tree/main/EFCoreSample) in the CritterStackSamples repository.

### Optimized Envelope IDs for SQL Server <Badge type="tip" text="6.49" />

::: tip
**If SQL Server is the only message storage in your application, Wolverine now does this for you.** At startup,
when every message store in the application is SQL Server and you haven't set `WolverineOptions.EnvelopeIdGeneration`
yourself, Wolverine switches to envelope ids that SQL Server keeps in order. There's nothing to configure and no
schema change.
:::

Wolverine's SQL Server inbox, outbox, and dead letter tables are clustered on the envelope id. Wolverine's default
envelope ids are created in an order that .NET and PostgreSQL see as sequential, but SQL Server compares a
`uniqueidentifier` starting from its *last* six bytes, so as far as SQL Server is concerned those ids arrive in random
order. On a busy system that means constant page splits. One user
[measured](https://github.com/JasperFx/wolverine/issues/4902) a production inbox that was 99% fragmented with its
pages only half full, so every scan of that table read about twice the pages it needed to.

So this plain registration is all it takes:

<!-- snippet: sample_sql_server_only_application_gets_sql_server_ordered_ids -->
<a id='snippet-sample_sql_server_only_application_gets_sql_server_ordered_ids'></a>
```cs
// SQL Server is the only message storage, so Wolverine switches to
// EnvelopeIdGeneration.NewIdSqlServerOrder at startup all by itself
opts.PersistMessagesWithSqlServer(Servers.SqlServerConnectionString, "ordered_ids");
```
<sup><a href='https://github.com/JasperFx/wolverine/blob/main/src/Persistence/SqlServerTests/sql_server_ordered_envelope_ids.cs#L37-L43' title='Snippet source file'>snippet source</a> | <a href='#snippet-sample_sql_server_only_application_gets_sql_server_ordered_ids' title='Start of snippet'>anchor</a></sup>
<!-- endSnippet -->

Under the covers, every message store tells Wolverine which envelope id layout it would like, and if they *all*
agree, Wolverine uses it. The SQL Server message store -- which also backs the SQL Server transport, EF Core with SQL
Server, and Polecat -- asks for `EnvelopeIdGeneration.NewIdSqlServerOrder`, which is the same NewId algorithm and
uniqueness as the default with the timestamp moved to where SQL Server sorts on it. If any other message store in the
application doesn't agree, say a PostgreSQL ancillary store, Wolverine keeps the default ids. You'll see a log
message at startup when the switch happens.

::: warning
The one time you *don't* want this is when your SQL Server-only application sends messages to other Wolverine
services that store their envelopes in PostgreSQL (Marten, for example). The envelope id travels with each message,
and the *receiving* service uses that same id as the key in its own inbox. On PostgreSQL these SQL Server-ordered ids
index even worse than completely random GUIDs. In that case, opt out by setting the id generation explicitly:

<!-- snippet: sample_opting_out_of_sql_server_ordered_ids_explicitly -->
<a id='snippet-sample_opting_out_of_sql_server_ordered_ids_explicitly'></a>
```cs
// This application sends messages to Wolverine services that store
// their envelopes in PostgreSQL, so keep the default ids
opts.EnvelopeIdGeneration = EnvelopeIdGeneration.NewId;
```
<sup><a href='https://github.com/JasperFx/wolverine/blob/main/src/Persistence/SqlServerTests/sql_server_ordered_envelope_ids.cs#L72-L78' title='Snippet source file'>snippet source</a> | <a href='#snippet-sample_opting_out_of_sql_server_ordered_ids_explicitly' title='Start of snippet'>anchor</a></sup>
<!-- endSnippet -->
:::

The `PersistMessagesWithSqlServer()` and `UseSqlServerPersistenceAndTransport()` registrations also have an overload
that takes `optimizeEnvelopeIdsForSqlServer`. Passing `false` is another way to opt out:

<!-- snippet: sample_persist_messages_with_sql_server_opting_out_of_sql_server_ordered_ids -->
<a id='snippet-sample_persist_messages_with_sql_server_opting_out_of_sql_server_ordered_ids'></a>
```cs
opts.PersistMessagesWithSqlServer(Servers.SqlServerConnectionString,
    optimizeEnvelopeIdsForSqlServer: false, schema: "ordered_ids");
```
<sup><a href='https://github.com/JasperFx/wolverine/blob/main/src/Persistence/SqlServerTests/sql_server_ordered_envelope_ids.cs#L94-L99' title='Snippet source file'>snippet source</a> | <a href='#snippet-sample_persist_messages_with_sql_server_opting_out_of_sql_server_ordered_ids' title='Start of snippet'>anchor</a></sup>
<!-- endSnippet -->

<!-- snippet: sample_sql_server_persistence_and_transport_and_sql_server_ordered_ids -->
<a id='snippet-sample_sql_server_persistence_and_transport_and_sql_server_ordered_ids'></a>
```cs
opts.UseSqlServerPersistenceAndTransport(Servers.SqlServerConnectionString,
    optimizeEnvelopeIdsForSqlServer: false, schema: "ordered_ids");
```
<sup><a href='https://github.com/JasperFx/wolverine/blob/main/src/Persistence/SqlServerTests/sql_server_ordered_envelope_ids.cs#L136-L141' title='Snippet source file'>snippet source</a> | <a href='#snippet-sample_sql_server_persistence_and_transport_and_sql_server_ordered_ids' title='Start of snippet'>anchor</a></sup>
<!-- endSnippet -->

and passing `true` forces the SQL Server-ordered ids even when some other message store in your application has no
opinion:

<!-- snippet: sample_persist_messages_with_sql_server_and_sql_server_ordered_ids -->
<a id='snippet-sample_persist_messages_with_sql_server_and_sql_server_ordered_ids'></a>
```cs
// Forces SQL Server-ordered ids even when another message store has no preference
opts.PersistMessagesWithSqlServer(Servers.SqlServerConnectionString,
    optimizeEnvelopeIdsForSqlServer: true, schema: "ordered_ids");
```
<sup><a href='https://github.com/JasperFx/wolverine/blob/main/src/Persistence/SqlServerTests/sql_server_ordered_envelope_ids.cs#L114-L120' title='Snippet source file'>snippet source</a> | <a href='#snippet-sample_persist_messages_with_sql_server_and_sql_server_ordered_ids' title='Start of snippet'>anchor</a></sup>
<!-- endSnippet -->

An explicit `opts.EnvelopeIdGeneration` always wins over all of this. See
[envelope ID generation](/guide/messages#envelope-id-generation) for all the options.

::: warning Messages from non-Wolverine producers don't get ordered ids
`EnvelopeIdGeneration` only governs the ids that Wolverine *creates*. When a durable listener receives a message from
some other producer -- raw JSON, a binary-mode CloudEvent, anything without Wolverine's own `id` header -- Wolverine
gives that message an id derived from the broker's own identity for it (a Kafka topic, partition and offset, for
example) so that the inbox can recognize a redelivery of the same message. See
[Messages from producers that aren't Wolverine](/guide/durability/idempotency#messages-from-producers-that-aren-t-wolverine).

That id has to be the same every time the message is delivered, so it's a hash, and a hash is just as random to SQL
Server's clustered index as any other GUID. If your SQL Server inbox takes a high volume of messages from
non-Wolverine producers, expect those rows to fragment the inbox table in exactly the way described above, no matter
how you configure `EnvelopeIdGeneration`. The rows only live for `DurabilitySettings.KeepAfterMessageHandling`
after they're handled, so the damage is bounded, but you may want to keep an eye on index maintenance for the
inbox table in that case. If you control the producer, having it send a sequential GUID in the `id` header avoids
the problem entirely.
:::

## Connecting with Aspire or a Named Connection String <Badge type="tip" text="6.52" />

Let's say you're running your system under [.NET Aspire](/guide/aspire), and your AppHost declares a SQL Server
database and references it from your Wolverine service:

```csharp
// In the AppHost
var database = builder.AddSqlServer("server").AddDatabase("wolverinedb");

builder.AddProject<Projects.MyService>("service")
    .WithReference(database)
    .WaitFor(database);
```

Aspire hands your service the connection string at `ConnectionStrings:wolverinedb`, and all you need to tell Wolverine
is that name. In the sample below, the in memory configuration is just standing in for what Aspire would supply:

<!-- snippet: sample_sqlserver_persistence_using_named_connection -->
<a id='snippet-sample_sqlserver_persistence_using_named_connection'></a>
```cs
using var host = await Host.CreateDefaultBuilder()
    .ConfigureAppConfiguration(c => c.AddInMemoryCollection(new Dictionary<string, string?>
    {
        // Under Aspire, builder.AddSqlServer("server").AddDatabase("wolverinedb") plus
        // .WithReference(...) in the AppHost supplies this
        ["ConnectionStrings:wolverinedb"] = Servers.SqlServerConnectionString
    }))
    .UseWolverine(opts =>
    {
        opts.Durability.Mode = DurabilityMode.Solo;

        // Resolve the "wolverinedb" connection string from IConfiguration
        opts.PersistMessagesWithSqlServerUsingNamedConnection("wolverinedb", "named5127");
    })
    .UseResourceSetupOnStartup()
    .StartAsync(TestContext.Current.CancellationToken);
```
<sup><a href='https://github.com/JasperFx/wolverine/blob/main/src/Persistence/SqlServerTests/named_connection_5127.cs#L54-L73' title='Snippet source file'>snippet source</a> | <a href='#snippet-sample_sqlserver_persistence_using_named_connection' title='Start of snippet'>anchor</a></sup>
<!-- endSnippet -->

There's no need to pull the connection string out of `IConfiguration` yourself. Wolverine resolves it once the
application's container exists, but before the message store is built. If the name is missing, Wolverine fails at
startup with a single error that lists every missing connection string the application asked for.

There's also an overload of `PersistMessagesWithSqlServerUsingNamedConnection()` that takes the same
`optimizeEnvelopeIdsForSqlServer` flag described in [Optimized Envelope IDs for SQL Server](#optimized-envelope-ids-for-sql-server).

If you're using [multi-tenancy with a database per tenant](#multi-tenancy-1), the static tenant databases can be
resolved by name too:

<!-- snippet: sample_sqlserver_static_tenants_using_named_connections -->
<a id='snippet-sample_sqlserver_static_tenants_using_named_connections'></a>
```cs
using var host = await Host.CreateDefaultBuilder()
    .ConfigureAppConfiguration(c => c.AddInMemoryCollection(new Dictionary<string, string?>
    {
        ["ConnectionStrings:wolverinedb"] = Servers.SqlServerConnectionString,
        ["ConnectionStrings:tenant1db"] = Servers.SqlServerConnectionString
    }))
    .UseWolverine(opts =>
    {
        opts.Durability.Mode = DurabilityMode.Solo;

        opts.PersistMessagesWithSqlServerUsingNamedConnection("wolverinedb", "named5127")
            .RegisterStaticTenantsUsingNamedConnections(tenants =>
            {
                // tenant id, then the name of its connection string
                tenants.Register("tenant1", "tenant1db");
            });
    })
    .StartAsync(TestContext.Current.CancellationToken);
```
<sup><a href='https://github.com/JasperFx/wolverine/blob/main/src/Persistence/SqlServerTests/named_connection_5127.cs#L93-L114' title='Snippet source file'>snippet source</a> | <a href='#snippet-sample_sqlserver_static_tenants_using_named_connections' title='Start of snippet'>anchor</a></sup>
<!-- endSnippet -->

See [Aspire Integration](/guide/aspire) for the full picture.

### Reading the Connection String Yourself

If you'd rather read the connection string that Aspire injects yourself through `IConfiguration.GetConnectionString()`, that works too:

**AppHost** (`Aspire.Hosting.SqlServer` NuGet):
```csharp
var sqlserver = builder.AddSqlServer("sqlserver")
    .AddDatabase("wolverine");

builder.AddProject<Projects.MyWorker>("worker")
    .WithReference(sqlserver)
    .WaitFor(sqlserver);
```

**Service project:**
```csharp
var builder = Host.CreateApplicationBuilder(args);

// Aspire injects ConnectionStrings__wolverine automatically via WithReference()
var connectionString = builder.Configuration.GetConnectionString("wolverine")!;

builder.UseWolverine(opts =>
{
    opts.PersistMessagesWithSqlServer(connectionString);
    opts.Policies.UseDurableLocalQueues();
});

await builder.Build().RunAsync();
```

`WaitFor(sqlserver)` in the AppHost ensures SQL Server is healthy before your service starts, so Wolverine's schema setup runs against an available database.

## Rotating Credentials on Connections <Badge type="tip" text="7.1" /> {#rotating-credentials-on-connections}

SQL Server connections are pooled and short-lived, so a rotating credential works if SqlClient can ask for it each
time it opens a new physical connection. For the common Entra ID cases, put the authentication mode in the connection
string (`Authentication=Active Directory Default`, `Active Directory Managed Identity` and so on), and SqlClient gets
and renews the tokens itself.

When you need something else, such as an Azure `TokenCredential` for a specific identity, use
`ConfigureConnections()`. Wolverine calls it for every `SqlConnection` it creates from a connection string, before the
connection is opened. That covers the message store, every tenant database, and the SQL Server messaging transport.
This example sets `SqlConnection.AccessTokenCallback` from a `TokenCredential`:

```csharp
using Azure.Core;
using Azure.Identity;
using Microsoft.Data.SqlClient;

var credential = new ManagedIdentityCredential(ManagedIdentityId.FromUserAssignedClientId("<client id>"));
var scopes = new TokenRequestContext(["https://database.windows.net/.default"]);

builder.UseWolverine(opts =>
{
    // No user or password in the connection string
    opts.PersistMessagesWithSqlServer("Server=tcp:myserver.database.windows.net;Database=orders;Encrypt=True")
        .ConfigureConnections(connection =>
        {
            // SqlClient calls this when it opens a new physical connection
            connection.AccessTokenCallback = async (_, cancellation) =>
            {
                var token = await credential.GetTokenAsync(scopes, cancellation);
                return new SqlAuthenticationToken(token.Token, token.ExpiresOn);
            };
        })
        .EnableMessageTransport(transport => transport.AutoProvision());
});
```

If you use `UseSqlServerPersistenceAndTransport()`, call `ConfigureConnections()` on the expression it returns. It is
the same setting.

The callback applies to connections Wolverine creates. It does not reach `DbContext` connections when you use EF Core.
Configure those in your `UseSqlServer()` options.

From Wolverine 7.1, the callback also reaches the connections opened to create a missing tenant database, which EF Core
multi-tenancy can ask for: the admin connection to `master`, the re-check after a failed `CREATE DATABASE`, and the wait
for the new database to accept logins. Wolverine hands it to Weasel's `SqlServerMigrator.ConfigureConnection` (Weasel
10.0.3). When none of the connection strings carries a login, EF Core multi-tenancy creates the database this way rather
than through EF Core's own database creator, which builds its `master` connection from the connection string alone.

With Polecat, configure the callback on the Polecat store instead, with `ConfigureConnections()` on its `StoreOptions`
(Polecat 6.1). From Wolverine 7.1, `IntegrateWithWolverine()` applies the store's callback to the message stores it builds
for that store too, including the master and per-tenant stores of a database-per-tenant store and an ancillary store's:

```cs
builder.Services.AddPolecat(opts =>
    {
        // No user or password in the connection string
        opts.ConnectionString = "Server=tcp:myserver.database.windows.net;Database=orders;Encrypt=True";
        opts.ConfigureConnections(connection =>
        {
            connection.AccessTokenCallback = async (_, cancellation) =>
            {
                var token = await credential.GetTokenAsync(scopes, cancellation);
                return new SqlAuthenticationToken(token.Token, token.ExpiresOn);
            };
        });
    })
    .IntegrateWithWolverine();
```

## Sql Server Messaging Transport

::: info
The Sql Server transport was originally conceived as a way to handle much more volume through the scheduled message
functionality of Wolverine over using local queues backed by the transactional inbox.
:::

The `WolverineFx.SqlServer` Nuget also contains a simple messaging transport that was mostly meant to be usable for teams
who want asynchronous queueing without introducing more specialized infrastructure. To enable this transport in your code,
use this option which *also* activates Sql Server backed message persistence:

<!-- snippet: sample_using_sql_server_transport -->
<a id='snippet-sample_using_sql_server_transport'></a>
```cs
var builder = Host.CreateApplicationBuilder();
builder.UseWolverine(opts =>
{
    var connectionString = builder.Configuration.GetConnectionString("sqlserver");
    opts.UseSqlServerPersistenceAndTransport(connectionString!, "myapp")

        // Tell Wolverine to build out all necessary queue or scheduled message
        // tables on demand as needed
        .AutoProvision()

        // Optional that may be helpful in testing, but probably bad
        // in production!
        .AutoPurgeOnStartup();

    // Use this extension method to create subscriber rules
    opts.PublishAllMessages().ToSqlServerQueue("outbound");

    // Use this to set up queue listeners
    opts.ListenToSqlServerQueue("inbound")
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
<sup><a href='https://github.com/JasperFx/wolverine/blob/main/src/Persistence/SqlServerTests/Transport/DocumentationSamples.cs#L13-L51' title='Snippet source file'>snippet source</a> | <a href='#snippet-sample_using_sql_server_transport' title='Start of snippet'>anchor</a></sup>
<!-- endSnippet -->

<!-- Jeremy to review -->
If you already register the message persistence with `PersistMessagesWithSqlServer()`, you can turn on the transport
from there instead with `EnableMessageTransport()`, just like `PersistMessagesWithPostgresql().EnableMessageTransport()`
for the PostgreSQL transport. The queue tables go in the same database, and by default the same schema, as the envelope
storage, and `TransportSchemaName()` moves them to a schema of their own: <Badge type="tip" text="7.0" />

<!-- snippet: sample_enable_sql_server_transport_from_persistence -->
<a id='snippet-sample_enable_sql_server_transport_from_persistence'></a>
```cs
_host = await Host.CreateDefaultBuilder()
    .UseWolverine(opts =>
    {
        opts.Discovery.DisableConventionalDiscovery().IncludeType(typeof(Gh6287Handler));
        opts.Durability.Mode = DurabilityMode.Solo;

        opts.PersistMessagesWithSqlServer(Servers.SqlServerConnectionString, SchemaName)
            .EnableMessageTransport(transport =>
            {
                // Put the queue tables in their own schema rather than the envelope storage schema
                transport.TransportSchemaName(TransportSchema).AutoProvision();
            });

        opts.PublishMessage<Gh6287Message>().ToSqlServerQueue(QueueName);
        opts.ListenToSqlServerQueue(QueueName);
    }).StartAsync();
```
<sup><a href='https://github.com/JasperFx/wolverine/blob/main/src/Persistence/SqlServerTests/Transport/Bug_6287_enable_message_transport_from_persistence.cs#L38-L57' title='Snippet source file'>snippet source</a> | <a href='#snippet-sample_enable_sql_server_transport_from_persistence' title='Start of snippet'>anchor</a></sup>
<!-- endSnippet -->

The Sql Server transport is strictly queue-based at this point. The queues are configured as durable by default, meaning
that they are utilizing the transactional inbox and outbox. The Sql Server queues can also be buffered:

<!-- snippet: sample_setting_sql_server_queue_to_buffered -->
<a id='snippet-sample_setting_sql_server_queue_to_buffered'></a>
```cs
opts.ListenToSqlServerQueue("sender").BufferedInMemory();
```
<sup><a href='https://github.com/JasperFx/wolverine/blob/main/src/Persistence/SqlServerTests/Transport/compliance_tests.cs#L63-L66' title='Snippet source file'>snippet source</a> | <a href='#snippet-sample_setting_sql_server_queue_to_buffered' title='Start of snippet'>anchor</a></sup>
<!-- endSnippet -->

Using this option just means that the Sql Server queues can be used for both sending or receiving with no integration
with the transactional inbox or outbox. This is a little more performant, but less safe as messages could be
lost if held in memory when the application shuts down unexpectedly.

### Polling
The Sql Server transport polls queues on a configured interval. The default interval is controlled globally by
`DurabilitySettings.ScheduledJobPollingTime` (default: 5 seconds).

You can override the polling interval for a specific queue:

```cs
opts.ListenToSqlServerQueue("inbound").PollingInterval(2.Seconds());
```

When not set, the queue falls back to the global `DurabilitySettings.ScheduledJobPollingTime`.
The queues of actor slots are the exception: since 7.5 they're read
[every 250 milliseconds](/guide/durability/actors#how-often-a-slot-reads-its-database-queue) unless you set this.

#### Draining a Backlog <Badge type="tip" text="7.3" />

A SQL Server queue listener polls again as soon as a poll takes any rows from the queue, full batch or not, and waits
out the polling interval only when the queue is empty, so a backlog drains as fast as the polls and your handlers
allow. A poll whose rows were all envelopes the inbox already held, and which it discarded rather than handling them
twice, still counts as rows taken. Before 7.3 a batch like that made the listener wait a whole polling interval with a
backlog still in the queue. 7.3 also dropped a statement from every durable poll that looked through the whole inbox
for such duplicates, including the `Handled` rows kept for `KeepAfterMessageHandling`. Each poll now checks only the ids
in its own batch.

Unlike the PostgreSQL, MySQL and Oracle listeners, the SQL Server listener does not look at how many messages it
already holds in memory before its next poll. The durable inbox's back pressure stops it once it holds more than
`BufferingLimits.Maximum`, and starts it again at `BufferingLimits.Restart`:

```cs
opts.ListenToSqlServerQueue("inbound")
    .UseDurableInbox(new BufferingLimits(200, 100))
    .MaximumMessagesToReceive(50);
```

Lower limits spread a backlog across more of your nodes, and leave less behind when a node dies. A node that is killed
can leave about `BufferingLimits.Maximum` messages, 1,000 with the default limits, that it had already moved into the
inbox. Those are not lost, but they wait for inbox recovery instead of going back to the queue.

#### Scheduled Message Polling <Badge type="tip" text="7.0" />

Each queue listener also runs a second loop that moves due scheduled messages into the queue and deletes expired
rows, and by default that loop waits the same polling interval. If you lower `PollingInterval()` for faster pickup,
you can keep the scheduled message loop on a slower interval of its own:

```cs
opts.ListenToSqlServerQueue("inbound")
    .PollingInterval(100.Milliseconds())
    .ScheduledMessagePollingInterval(1.Seconds());
```

When not set, the scheduled message loop falls back to the queue's `PollingInterval()`, and then to
`DurabilitySettings.ScheduledJobPollingTime`.

### Optimizing Queue Throughput <Badge type="tip" text="6.16" />

The classic layout of the Sql Server queue and scheduled-message tables, and the default up to Wolverine 6.x,
is a clustered primary key on the message `id` (a random `Guid`). That layout is simple and safe, but on busy
queues with non-trivial depth it has two costs: inserts land on random pages (causing page splits and fragmentation), and
the dequeue query (`SELECT TOP(n) ... ORDER BY timestamp`) has no supporting index, so each poll
scans and sorts the whole table.

The higher-throughput storage layout mirrors the design used by mature SQL-based
queues (including Wolverine's own NServiceBus interop transport): the tables are **clustered on a
monotonic `seq` identity column** so dequeues are an ordered clustered-index seek and the matching
deletes remove physically contiguous rows, while the message `id` keeps a unique non-clustered index
so duplicate sends still fail fast for idempotency. A filtered index also speeds up the expiry sweep.
It is the default for the queue tables Wolverine creates from 7.0 (see [below](#new-queue-tables-only)); on
6.x, or to rebuild existing tables, opt in:

```cs
opts.UseSqlServerPersistenceAndTransport(connectionString)
    // Use the clustered-identity queue table layout for much higher dequeue
    // throughput and far more consistent tail latency on deep queues
    .OptimizeQueueThroughput();
```

In Wolverine's own benchmarks this raised batched-drain throughput by well over an order of magnitude
and turned worst-case deep-queue dequeue latency from hundreds of milliseconds into single-digit
milliseconds.

::: warning
This setting changes the physical schema of the queue tables. Setting it explicitly, with
`OptimizeQueueThroughput()` or `UseClassicQueueLayout()`, for an **existing** database rebuilds the ready and scheduled queue tables the next time the schema is applied: in one
transaction, Wolverine copies the rows out, recreates the table in the new layout and inserts the rows
back in queue order, so messages already waiting keep their order and the new `seq` (or `queue_order`)
identity follows it. The table is locked for the duration. Queue tables are normally transient, so this
is usually cheap, but you should switch during a maintenance window -- ideally with the queues drained -- 
and on every application that shares the queue tables. Two applications that disagree would rebuild the
tables back and forth, which is why the 7.0 *default* never rebuilds anything.

This applies to Wolverine's native Sql Server queue tables only. The NServiceBus interoperability
transport already uses the equivalent clustered layout (it must match the NServiceBus on-disk schema),
so no opt-in is needed there.
:::

#### New queue tables only <Badge type="tip" text="7.0" />

From Wolverine 7.0, the high-throughput layout is the default for the queue tables Wolverine **creates**,
and the classic layout gets the [`queue_order` tie-breaker](#deterministic-queue-ordering) by default. A
queue table that already exists keeps the layout it has: moving it to the other layout rebuilds it, and
adding an identity numbers every row, both under an exclusive lock. Wolverine adopts the existing table as it
is, no migration touches it, and the listeners use the dequeue SQL for the layout they find. This is decided
per table and per database, so a tenant database created after the upgrade gets the new layout while the
older ones keep theirs. The same goes the other way: with the classic defaults back, a table on the
high-throughput layout is kept as it is.

To get the Wolverine 6.x layout for new tables, use `UseClassicQueueLayout()` and
`DisableDeterministicQueueOrdering()`, or `opts.RestoreV6Defaults()` for both:

```cs
opts.UseSqlServerPersistenceAndTransport(connectionString)
    .UseClassicQueueLayout()
    .DisableDeterministicQueueOrdering();
```

Note that `UseClassicQueueLayout()` is an explicit setting, so like `OptimizeQueueThroughput()` it rebuilds
existing tables that are on the other layout. `RestoreV6Defaults()` only changes the default, and so never
does.

#### Converting an existing queue table

To move an existing table to the high-throughput layout, do it deliberately:

1. Stop sending to the queue and let the listeners drain it, until both the ready and the scheduled queue
   tables are empty.
2. Either drop the two tables and let Wolverine create them again on the next start, or call
   `OptimizeQueueThroughput()` explicitly for one deployment, which rebuilds them as described above. On an
   empty table the rebuild is cheap.
3. Configure every application that shares the queue tables the same way.

### Deterministic Queue Ordering

With the default table layout, the Sql Server queue listeners dequeue by the `timestamp` column, a
`datetimeoffset` filled in by `SYSDATETIMEOFFSET()`. Messages sent one at a time almost never share a
timestamp, but `SYSDATETIMEOFFSET()` is evaluated once per statement, so every row written by one
statement gets the same value. That is exactly what happens when scheduled messages come due: each
promotion moves a batch of them into the ready queue in a single statement. Rows with the same
timestamp have no defined order relative to each other. Deterministic queue ordering persists a
tie-breaker for those rows. It is the default for new classic queue tables from Wolverine 7.0 (see
[New queue tables only](#new-queue-tables-only)); on 6.x, or to add it to existing classic tables, opt in:

```cs
opts.UseSqlServerPersistenceAndTransport(connectionString)
    .EnableDeterministicQueueOrdering();
```

This adds a `queue_order bigint IDENTITY` column to the ready and scheduled queue tables, plus composite
`(timestamp, queue_order)` and `(execution_time, queue_order)` indexes next to the existing single-column
indexes. It applies to both durable and buffered listeners and keeps scheduled messages in sequence when
they are promoted to the ready queue. The column is added to existing tables in place; SQL Server numbers
the rows already in the table, so every existing message gets a distinct value, but their original order
cannot be reconstructed when their timestamps already tie. This gives a stable order within each queue; it
does not define a global commit order across concurrent senders, consumers, or different queues.

Queues using [`OptimizeQueueThroughput()`](#optimizing-queue-throughput) are not changed by this option.
Those tables already dequeue by their `seq` identity column, which is insertion order, and promote
scheduled messages by `execution_time` with `seq` as the tie-breaker. SQL Server allows only one identity
column per table, so no `queue_order` column is added there.

Without the option, Wolverine still hands each dequeued batch to the listener in `timestamp` order (or
`seq` order for the high-throughput layout) and promotes scheduled messages in `execution_time` order.
Neither of those needs a schema change.

The option is disabled by default so existing applications do not receive an automatic queue schema
change. With `AutoCreate.None`, apply the Wolverine resource migration before starting with the option enabled, with `dotnet run -- resources setup` or `dotnet run -- db-apply` (see [Managing Message Storage](/guide/durability/managing#choosing-an-approach)). Configure the option consistently on every application using the same queue schema; once the
schema has been upgraded, turning the option off again leaves the added column and indexes in place.
The composite indexes take additional storage and write maintenance.

For a safe rollout, deploy the compatible version with this option disabled to every application sharing
the queue schema. Then apply the opt-in schema migration and enable the option on all consumers. Rolling
back to a binary that predates this change requires suppressing its automatic queue schema migrations,
because its older table model may remove the added column and indexes.

If you want to use Sql Server as a queueing mechanism between multiple applications, you'll need:

1. To target the same Sql Server database, even if the two applications target different database schemas
2. Be sure to configure the `transportSchema` of the Sql Server transport to be the same between the two applications

Here's an example from the Wolverine tests. Note the `transportSchema` configuration:

<!-- snippet: sample_sql_server_as_queue_between_two_apps -->
<a id='snippet-sample_sql_server_as_queue_between_two_apps'></a>
```cs
_sender = await Host.CreateDefaultBuilder()
    .UseWolverine(opts =>
    {
        opts.UseSqlServerPersistenceAndTransport(
                Servers.SqlServerConnectionString, 
                "sender",
                
                // If using Sql Server as a queue between multiple applications,
                // be sure to use the same transportSchema setting
                transportSchema:"transport")
            .AutoProvision()
            .AutoPurgeOnStartup();

        opts.PublishMessage<SqlServerFoo>().ToSqlServerQueue("foobar");
        opts.PublishMessage<SqlServerBar>().ToSqlServerQueue("foobar");
        opts.Policies.DisableConventionalLocalRouting();
        opts.Discovery.DisableConventionalDiscovery();

    }).StartAsync();
_listener = await Host.CreateDefaultBuilder()
    .UseWolverine(opts =>
    {
        opts.UseSqlServerPersistenceAndTransport(Servers.SqlServerConnectionString, 
                "listener",
                
                transportSchema:"transport")
            .AutoProvision()
            .AutoPurgeOnStartup();
        opts.PublishMessage<SqlServerBar>().ToSqlServerQueue("foobar");
        opts.ListenToSqlServerQueue("foobar");
        opts.Discovery.DisableConventionalDiscovery()
            .IncludeType<FooBarHandler>();
    }).StartAsync();
```
<sup><a href='https://github.com/JasperFx/wolverine/blob/main/src/Persistence/SqlServerTests/Transport/with_multiple_hosts.cs#L21-L56' title='Snippet source file'>snippet source</a> | <a href='#snippet-sample_sql_server_as_queue_between_two_apps' title='Start of snippet'>anchor</a></sup>
<!-- endSnippet -->

### Global Partitioning <Badge type="tip" text="6.24" />

Sql Server queues can be used as the external transport for
[global partitioned messaging](/guide/messaging/partitioning#global-partitioning). This gives you
cluster-wide sequential processing by group id with **no extra infrastructure** -- the shards are
just more tables in the database you already have.

Use `UseShardedSqlServerQueues()` inside a `GlobalPartitioned()` configuration:

```cs
using var host = await Host.CreateDefaultBuilder()
    .UseWolverine(opts =>
    {
        opts.UseSqlServerPersistenceAndTransport(connectionString)
            .AutoProvision();

        opts.MessagePartitioning.ByMessage<IOrderMessage>(x => x.OrderId.ToString());

        opts.MessagePartitioning.GlobalPartitioned(topology =>
        {
            // Creates Sql Server queues named "orders1" through "orders4"
            // with matching companion local queues for sequential processing
            topology.UseShardedSqlServerQueues("orders", 4);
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
opts.MessagePartitioning.PublishToShardedSqlServerQueues("orders", 4, topology =>
{
    topology.MessagesImplementing<IOrderMessage>();
    topology.MaxDegreeOfParallelism = PartitionSlots.Five;
});
```

**Sharded queues opt into the [high-throughput table layout](#optimizing-queue-throughput) by
default**, because ordered per-slot processing is exactly the case the `seq`-clustered layout was
designed for. That opt-in is per queue, so it does *not* change the layout of any other queue in the
transport, and it does not flip the transport-wide `OptimizeQueueThroughput()` setting. Turn it off
for the shard queues if you need them to match the default layout:

```cs
topology.UseShardedSqlServerQueues("orders", 4, t => t.OptimizeThroughput = false);
```

An individual non-sharded queue can also opt in or out directly through
`SqlServerQueue.OptimizeThroughput`, which falls back to the transport-wide setting when it is not
set explicitly.

::: warning Multi-tenancy
Under [database-per-tenant storage](#multi-tenancy-1) the shard queue tables are provisioned in
**every** tenant database and slot routing is unchanged -- a group id maps to the same slot number
regardless of tenant.
:::

### Resetting in Tests

`RebuildAsync()` / `ClearAllAsync()` on the message store clear envelope storage only -- they leave
this transport's queue and scheduled-message tables alone. To wipe both in an integration test
harness, call [`IHost.ClearAllWolverineStorageAsync()`](/guide/testing.html#resetting-all-wolverine-storage-in-tests),
which leaves the queue tables built but empty across every tenant database.

## NServiceBus Interoperability <Badge type="tip" text="6.0" />

Wolverine can exchange messages with an [NServiceBus](https://particular.net/nservicebus) endpoint that uses the
[SQL Server transport](https://docs.particular.net/transports/sql/) by reading and writing the NServiceBus queue
tables directly. This is Particular's documented
[native integration](https://docs.particular.net/transports/sql/native-integration) contract: one table per queue,
a JSON `Headers` column, and a raw `Body` column.

The transport reuses Wolverine's own SQL Server message store for the durable inbox/outbox; only the *queue* tables
belong to NServiceBus. Because NServiceBus normally owns and provisions its own tables, `AutoProvision` is **off by
default** for these endpoints.

Start with the message contracts shared by both applications. In a real system these usually live in a
small contracts assembly referenced by both the Wolverine and NServiceBus hosts:

```cs
// Shared between the Wolverine and NServiceBus applications.
public interface IOrderContract
{
    Guid Id { get; set; }
}

public class OrderPlaced : IOrderContract
{
    public Guid Id { get; set; }
}

public class OrderConfirmed
{
    public Guid Id { get; set; }
}
```

Configure the Wolverine application to read and write the NServiceBus queue tables:

```cs
using Wolverine;
using Wolverine.SqlServer;
using Wolverine.SqlServer.Transport.NServiceBus;

builder.UseWolverine(opts =>
{
    // Wolverine's durable inbox/outbox lives in SQL Server
    opts.PersistMessagesWithSqlServer(connectionString, "wolverine");

    // Opt into the NServiceBus SQL Server interop transport. Pass autoProvision: true only
    // if you want Wolverine to create the queue tables itself (NServiceBus usually owns them).
    opts.UseNServiceBusSqlServerInterop(autoProvision: false);

    // Send Wolverine messages to the "nsb" NServiceBus endpoint table
    opts.PublishMessage<OrderPlaced>().ToNServiceBusSqlServerQueue("nsb");

    // Listen for messages NServiceBus sends to Wolverine's own "wolverine" table,
    // and use it as the reply address Wolverine stamps onto outgoing messages
    opts.ListenToNServiceBusSqlServerQueue("wolverine").UseForReplies();

    // Let NServiceBus send interface-typed messages that Wolverine binds to concrete types
    opts.Policies.RegisterInteropMessageAssembly(typeof(IOrderContract).Assembly);
});
```

The NServiceBus application is configured normally with its own SQL Server transport pointed at the same
database. NServiceBus owns and provisions the queue tables; Wolverine just reads and writes them:

```cs
using NServiceBus;

var endpointConfiguration = new EndpointConfiguration("nsb");
endpointConfiguration.UseSerialization<NewtonsoftJsonSerializer>();

var transport = new SqlServerTransport(connectionString)
{
    TransportTransactionMode = TransportTransactionMode.SendsAtomicWithReceive
};
endpointConfiguration.UseTransport(transport);

// NServiceBus creates its queue tables on startup
endpointConfiguration.EnableInstallers();
```

An NServiceBus handler receives the Wolverine-produced message like any other NServiceBus message and can
reply straight back to Wolverine's listening table:

```cs
public class OrderPlacedHandler : IHandleMessages<OrderPlaced>
{
    public Task Handle(OrderPlaced message, IMessageHandlerContext context)
    {
        return context.Reply(new OrderConfirmed { Id = message.Id });
    }
}
```

Wolverine translates between its `Envelope` and the NServiceBus wire format with the standard NServiceBus headers
(`NServiceBus.EnclosedMessageTypes`, `MessageId`, `ConversationId`, `CorrelationId`, `ReplyToAddress`, `ContentType`,
and `TimeSent`). Message-type identity is mapped two ways: outgoing messages carry their concrete type plus their
implemented interfaces so an NServiceBus handler registered against a shared interface still binds, and incoming
`EnclosedMessageTypes` are resolved against the assemblies you register with `RegisterInteropMessageAssembly`.

::: tip
The `Body` written by NServiceBus' JSON serializer begins with a UTF-8 byte order mark. Wolverine strips it on
receive so the payload deserializes cleanly with either the default `System.Text.Json` or a Newtonsoft serializer.
:::

### Delivery Guarantees and the Receive Transaction <Badge type="tip" text="7.0" />

By default, Wolverine receives from the NServiceBus queue table with a destructive `DELETE ... OUTPUT` that commits as
soon as the messages are read. That has consequences you should know about before you pick a listener mode:

* In the default `BufferedInMemory` mode, delivery is **at most once**. A popped batch waits in memory until it is
  handled, and anything still in that buffer when the process dies is lost.
* In `Inline` mode (`ProcessInline()`), the row is already gone while the handler runs, so a process that crashes
  mid-handler **loses the message**.
* A message that is deferred (a handler failure in `Inline` mode, or a listener shutting down with messages still in
  hand) is put back by inserting a copy. That insert is retried with backoff for up to `DurabilitySettings.DrainTimeout`,
  a retry never adds a second copy, and an insert that still fails is logged as a `DatabaseQueueReinsertFailedException`
  naming the message id. The copy goes to the back of the queue, since the `RowVersion` column it is ordered by is an
  identity column.

If you can't afford to lose a message, opt an `Inline` listener into a *receive transaction*, which is how NServiceBus's
own SQL Server transport receives:

<!-- snippet: sample_nservicebus_sql_server_receive_transaction -->
<a id='snippet-sample_nservicebus_sql_server_receive_transaction'></a>
```cs
// Keep each message's row, locked, until its handler is done with it
opts.ListenToNServiceBusSqlServerQueue(_queueName)
    .ProcessInline()
    .UseReceiveTransaction();
```
<sup><a href='https://github.com/JasperFx/wolverine/blob/main/src/Persistence/SqlServerTests/Transport/NServiceBus/nservicebus_sql_server_receive_transaction_5815.cs#L331-L336' title='Snippet source file'>snippet source</a> | <a href='#snippet-sample_nservicebus_sql_server_receive_transaction' title='Start of snippet'>anchor</a></sup>
<!-- endSnippet -->

With `UseReceiveTransaction()`, Wolverine pops one message inside a database transaction and keeps that transaction
open while the handler runs:

* When the handler succeeds, the transaction commits and the row is deleted for good. A message moved to Wolverine's
  dead letter storage is committed the same way, after it has been stored.
* When the message is requeued, or the handler fails in a way that hands it back, the transaction rolls back. The row
  comes back exactly as it was, `RowVersion` and all, so the message keeps its place at the head of the queue.
* When the process dies or its connection is lost mid-handler, SQL Server rolls the transaction back on its own, and the
  message is received again.
* A message still in flight when a shutdown's drain times out is rolled back, so another node can pick it up.

This is **at least once** delivery, not exactly once. The handler's own database work isn't enlisted in the receive
transaction, so a crash after the handler did its work but before the commit means the message is handled again. Make
these handlers idempotent. The Event Model's
[delivery observations](/guide/command-line#delivery-guarantees-and-ordering) report such a listener as acknowledging
after handling, so it counts as at least once there too.

The receive transaction isn't free, which is why it's opt-in:

* Messages are received **one at a time** per listener. `MaximumMessagesToReceive()` is ignored.
* Each message in flight holds a **database connection and an open transaction** for as long as its handler runs.
  Wolverine puts no timeout on that transaction, so a slow handler is fine, but size your connection pool with it in
  mind.
* The row stays exclusively locked until the transaction ends. Other consumers skip it with `READPAST`, and so does
  Wolverine's own queue count, but a plain `SELECT` against the queue table waits behind it.
* It only works with `ProcessInline()`. Wolverine refuses to start with an [`InvalidListenerConfigurationException`](/errors/invalid-listener-configuration-exception) if
  `UseReceiveTransaction()` is used with any other listener mode, rather than quietly falling back to the destructive
  receive.

A requeued message keeps its attempt count, so attempt-bounded error policies such as
`Requeue(3).Then.MoveToErrorQueue()` stop where they should. A re-inserted copy carries the count in a
`Wolverine.Attempts` header; NServiceBus's own `NServiceBus.Retries` header counts only its delayed retries, so
Wolverine leaves it alone. A receive transaction's rollback leaves the row untouched, so the listener remembers the
count by message id instead. That memory lasts for the listener's lifetime and holds up to 10,000 messages, oldest
forgotten first, so a requeue that comes back to a different node or after a restart starts counting again.

Queue names keep their case, so a reply to a mixed-case NServiceBus endpoint such as `Sales.Endpoint` goes to that
table even on a database with a case-sensitive collation. Under SQL Server's default case-insensitive collations two
names that differ only in case are one table, so Wolverine allows such a pair; with a case-sensitive collation, give
the queues names that differ by more than case.

### Multi-Tenancy

NServiceBus implements multi-tenancy as a *persistence* concern rather than a transport one: the SQL Server
transport queue tables live in a single shared database, and the tenant identity travels as a user-defined
**message header** (the Particular [SQL persistence multi-tenancy sample](https://docs.particular.net/persistence/sql/multi-tenant)
uses `tenant_id`). A receiving NServiceBus endpoint reads that header in its `MultiTenantConnectionBuilder`
to open the correct tenant database.

Wolverine maps that header to and from its own `Envelope.TenantId` so the two systems stay tenant-aware across
the boundary. Opt in per endpoint with `MapTenantIdToHeader` on the sending side and `MapTenantIdFromHeader`
on the listening side, passing the header name your NServiceBus endpoint is configured with (defaults to
`tenant_id`):

```cs
builder.UseWolverine(opts =>
{
    opts.PersistMessagesWithSqlServer(connectionString, "wolverine");
    opts.UseNServiceBusSqlServerInterop();

    // Stamp Wolverine's Envelope.TenantId onto the NServiceBus "tenant_id" header
    opts.PublishMessage<OrderPlaced>().ToNServiceBusSqlServerQueue("nsb")
        .MapTenantIdToHeader();

    // Surface the NServiceBus "tenant_id" header back as Envelope.TenantId
    opts.ListenToNServiceBusSqlServerQueue("wolverine")
        .MapTenantIdFromHeader()
        .UseForReplies();
});
```

Now when Wolverine sends with a tenant id (for example `bus.PublishAsync(message, new DeliveryOptions { TenantId = "tenant-green" })`),
the NServiceBus endpoint receives the `tenant_id` header and resolves the matching tenant database; and any
message NServiceBus sends with that header arrives at Wolverine with `Envelope.TenantId` already populated.
The default (non-)tenant is never written as a header, so single-tenant traffic is unaffected.

A full, runnable bidirectional example (both frameworks hosted side by side, including the multi-tenant case)
is maintained in Wolverine's interop test suite. See the [interop tutorial](/tutorials/interop) for the bigger picture.

#### Dedicated interop database under multi-tenanted storage <Badge type="tip" text="6.16" />

The NServiceBus header-based tenancy above is about NServiceBus' *own* persistence. A different situation arises
when **Wolverine's** message storage is multi-tenanted with [a separate database per tenant](#multi-tenancy-1): there,
the NServiceBus interop queue tables still live on the **one shared database** NServiceBus reads from -- they must
*not* be replicated into each tenant database.

By default the interop transport binds to Wolverine's `Main` SQL Server message store. To pin it instead to a single,
dedicated database that is fully decoupled from the tenanted storage, pass an explicit `connectionString` to
`UseNServiceBusSqlServerInterop`:

```cs
builder.UseWolverine(opts =>
{
    // Wolverine's message storage is multi-tenanted: a database per tenant
    opts.PersistMessagesWithSqlServer(mainConnectionString)
        .UseMasterTableTenancy(tenants =>
        {
            tenants.Register("tenant_one", tenantOneConnectionString);
            tenants.Register("tenant_two", tenantTwoConnectionString);
        });

    // ...but the NServiceBus interop queues live on ONE shared database. Pin the transport to it
    // so Wolverine never tries to create the queue tables per tenant database.
    opts.UseNServiceBusSqlServerInterop(autoProvision: true, connectionString: nsbSharedConnectionString);

    opts.PublishMessage<OrderPlaced>().ToNServiceBusSqlServerQueue("nsb");
});
```

With the explicit connection string set, the interop queue tables are created, sent to, and listened on against
that one database only -- regardless of which tenant a message is sent under. (This is independent of the per-message
`tenant_id` header mapping above, which you can still apply if the receiving NServiceBus endpoint is itself
tenant-partitioned.)

## Plain SQL Handlers in One Transaction <Badge type="tip" text="7.4" />

A handler or HTTP endpoint that writes with plain ADO.NET can take a `SqlConnection` and `SqlTransaction` (or
`DbConnection` and `DbTransaction`) as parameters. With `opts.Policies.AutoApplySqlTransactions()`, or
`[SqlTransaction]` on the handler, Wolverine commits the handler's work, the inbox "handled" mark and the outgoing messages in one transaction. See
[Plain SQL Handlers in One Transaction](/guide/durability/postgresql#sql-transactions) for the details, which are the
same for SQL Server.

## Lightweight Saga Usage <Badge type="tip" text="3.0" />

See the details on [Lightweight Saga Storage](/guide/durability/sagas.html#lightweight-saga-storage) for more information.

If you are using string-identified sagas with the lightweight storage, be aware that the default `varchar(100)`
identity column can cause performance issues due to SQL Server's implicit `varchar`/`nvarchar` conversion on
query parameters. See [SQL Server String Identity and nvarchar](/guide/durability/sagas.html#sql-server-string-identity-and-nvarchar)
for the opt-in fix.

## Multi-Tenancy <Badge type="tip" text="4.0" />

You can utilize multi-tenancy through separate databases for each tenant with SQL Server and Wolverine. If utilizing the SQL Server transport 
with multi-tenancy through separate databases per tenant, the SQL Server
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

<!-- snippet: sample_static_tenant_registry_with_sqlserver -->
<a id='snippet-sample_static_tenant_registry_with_sqlserver'></a>
```cs
var builder = Host.CreateApplicationBuilder();

var configuration = builder.Configuration;

builder.UseWolverine(opts =>
{
    // First, you do have to have a "main" PostgreSQL database for messaging persistence
    // that will store information about running nodes, agents, and non-tenanted operations
    opts.PersistMessagesWithSqlServer(configuration.GetConnectionString("main")!)

        // Add known tenants at bootstrapping time
        .RegisterStaticTenants(tenants =>
        {
            // Add connection strings for the expected tenant ids
            tenants.Register("tenant1", configuration.GetConnectionString("tenant1")!);
            tenants.Register("tenant2", configuration.GetConnectionString("tenant2")!);
            tenants.Register("tenant3", configuration.GetConnectionString("tenant3")!);
        });
    
    // Just to show that you *can* use more than one DbContext
    opts.Services.AddDbContextWithWolverineManagedMultiTenancy<ItemsDbContext>((builder, connectionString, _) =>
    {
        // You might have to set the migration assembly
        builder.UseSqlServer(connectionString.Value, b => b.MigrationsAssembly("MultiTenantedEfCoreWithSqlServer"));
    }, AutoCreate.CreateOrUpdate);

    opts.Services.AddDbContextWithWolverineManagedMultiTenancy<OrdersDbContext>((builder, connectionString, _) =>
    {
        builder.UseSqlServer(connectionString.Value, b => b.MigrationsAssembly("MultiTenantedEfCoreWithSqlServer"));
    }, AutoCreate.CreateOrUpdate);
});
```
<sup><a href='https://github.com/JasperFx/wolverine/blob/main/src/Persistence/EfCoreTests.MultiTenancy/MultiTenancyDocumentationSamples.cs#L58-L91' title='Snippet source file'>snippet source</a> | <a href='#snippet-sample_static_tenant_registry_with_sqlserver' title='Start of snippet'>anchor</a></sup>
<!-- endSnippet -->

::: tip
Taking a tenant out of a running system is covered in
[Removing a Tenant from a Running System](#removing-a-tenant-from-a-running-system) below.
:::

If you need to be able to add new tenants at runtime or just have more tenants than is comfortable living in static configuration
or plenty of other reasons I could think of, you can also use Wolverine's "master table tenancy" approach where tenant id
to database connection string information is kept in a separate database table.

Here's a possible usage of that model:

<!-- snippet: sample_using_sqlserver_backed_master_table_tenancy -->
<a id='snippet-sample_using_sqlserver_backed_master_table_tenancy'></a>
```cs
var builder = Host.CreateApplicationBuilder();

var configuration = builder.Configuration;
builder.UseWolverine(opts =>
{
    // You need a main database no matter what that will hold information about the Wolverine system itself
    // and..
    opts.PersistMessagesWithSqlServer(configuration.GetConnectionString("wolverine")!)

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
<sup><a href='https://github.com/JasperFx/wolverine/blob/main/src/Persistence/EfCoreTests.MultiTenancy/MultiTenancyDocumentationSamples.cs#L124-L146' title='Snippet source file'>snippet source</a> | <a href='#snippet-sample_using_sqlserver_backed_master_table_tenancy' title='Start of snippet'>anchor</a></sup>
<!-- endSnippet -->

::: info
Wolverine's "master table tenancy" model was unsurprisingly based on Marten's [Master Table Tenancy](https://martendb.io/configuration/multitenancy.html#master-table-tenancy-model) feature
and even shares a little bit of supporting code now.
:::

Here's some more important background on the multi-tenancy support:

* Wolverine is spinning up a completely separate "durability agent" across the application to recover stranded messages in
  the transactional inbox and outbox, and that's done automatically for you
* The lightweight saga support for Sql Server absolutely works with this model of multi-tenancy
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
drops the database. The same applies to Polecat master table tenancy. If other tenant ids still use the same database,
its durability agent and listeners keep running and only the removed tenant's mapping goes.

After a tenant is deregistered, a message or lookup for it fails with `RemovedTenantException`, an
`UnknownTenantIdException`. Adding the tenant again through Wolverine's `AddTenantAsync` admits it again on that node;
a tenant re-added only through Polecat's own tenancy is not picked up until the process restarts.
