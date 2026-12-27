# Multi-Tenancy with Wolverine

Multi-tenancy, serving multiple customers (tenants) from a single deployed application, is a first class concern
in Wolverine. Whether you need tenant-specific databases, isolated message brokers, or simply need to propagate
a tenant identifier through your messaging pipeline, Wolverine has you covered across every layer of the stack.

This tutorial provides a holistic overview of how multi-tenancy works in Wolverine and ties together the detailed
reference documentation for each subsystem. Along the way it uses one small running example, a Todo service where every tenant has
its own PostgreSQL database. All of its code is in the [MultiTenantedTodoService sample](https://github.com/JasperFx/wolverine/tree/main/src/Samples/TutorialSamples/MultiTenantedTodoService)
with its tests.

::: tip
For additional context and real-world examples, see Jeremy Miller's blog post
[Multi-Tenancy in the Critter Stack](https://jeremydmiller.com/2026/04/01/multi-tenancy-in-the-critter-stack/).
:::

The live stream of the same name covers storage, messaging, HTTP tenant detection and EF Core:

@[youtube](u53mAICPCcI)

## How Tenant IDs Flow Through Wolverine

At its core, Wolverine treats the **tenant id** as message-level metadata. When a message is published or sent,
Wolverine attaches the active tenant id to the message envelope. When that message is received by a handler,
the tenant id is extracted and made available to the entire processing pipeline, including persistence middleware,
EF Core `DbContext` resolution, Marten session scoping, and cascading messages.

This means that once a tenant id is established at any entry point (HTTP request, incoming message, or explicit code),
it automatically propagates through the entire downstream workflow without any manual plumbing.

## Entry Points: Establishing the Tenant ID

### From HTTP Requests

Wolverine.HTTP provides several built-in strategies to detect the tenant id from incoming HTTP requests:

- **Request header** (e.g. `x-tenant-id`)
- **Claim** from the authenticated user
- **Query string** parameter
- **Route argument**
- **Subdomain**
- **Fallback/default** value

These strategies are composable, and you can implement custom detection via the `ITenantDetection` interface.

The Todo service puts the tenant in the route, and refuses any request without one:

<!-- snippet: sample_configuring_tenant_id_detection_for_todo_service -->
<a id='snippet-sample_configuring_tenant_id_detection_for_todo_service'></a>
```cs
// Let's add in Wolverine HTTP endpoints to the routing tree
app.MapWolverineEndpoints(opts =>
{
    // Letting Wolverine HTTP automatically detect the tenant id!
    opts.TenantId.IsRouteArgumentNamed("tenant");

    // Assert that the tenant id was successfully detected,
    // or pull the rip cord on the request and return a
    // 400 w/ ProblemDetails
    opts.TenantId.AssertExists();

    opts.WarmUpRoutes = RouteWarmup.Eager;

    configure?.Invoke(opts);
});
```
<sup><a href='https://github.com/JasperFx/wolverine/blob/main/src/Samples/TutorialSamples/MultiTenantedTodoService/Program.cs#L110-L127' title='Snippet source file'>snippet source</a> | <a href='#snippet-sample_configuring_tenant_id_detection_for_todo_service' title='Start of snippet'>anchor</a></sup>
<!-- endSnippet -->

After that, an endpoint doesn't have to do anything about tenancy. The Marten session it's given is already
for the tenant's database:

<!-- snippet: sample_get_all_todos -->
<a id='snippet-sample_get_all_todos'></a>
```cs
// The "tenant" route argument would be the route
[WolverineGet("/todoitems/{tenant}")]
public static Task<IReadOnlyList<Todo>> Get(string tenant, IQuerySession session)
{
    return session.Query<Todo>().ToListAsync();
}
```
<sup><a href='https://github.com/JasperFx/wolverine/blob/main/src/Samples/TutorialSamples/MultiTenantedTodoService/TodoEndpoints.cs#L19-L27' title='Snippet source file'>snippet source</a> | <a href='#snippet-sample_get_all_todos' title='Start of snippet'>anchor</a></sup>
<!-- endSnippet -->

See [Multi-Tenancy and ASP.Net Core](/guide/http/multi-tenancy) for full configuration details.

### From Incoming Messages

When Wolverine receives a message from any transport (RabbitMQ, Azure Service Bus, SQS, etc.), the tenant id
is automatically extracted from the message envelope metadata. No additional configuration is needed. The
tenant id is propagated automatically when messages are sent.

### Programmatically

You can explicitly set the tenant id when publishing or invoking messages:

<!-- snippet: sample_invoking_by_tenant -->
<a id='snippet-sample_invoking_by_tenant'></a>
```cs
private static async Task invoking_by_tenant(IMessageBus bus)
{
    // Invoke inline
    await bus.InvokeForTenantAsync("tenant1", new CreateTodo("Release Wolverine 1.0"));

    // Invoke with an expected result (request/response)
    var created =
        await bus.InvokeForTenantAsync<TodoCreated>("tenant2", new CreateTodo("Update the Documentation"));
}
```
<sup><a href='https://github.com/JasperFx/wolverine/blob/main/src/Samples/TutorialSamples/MultiTenantedTodoService/Tests/messaging_by_tenant.cs#L12-L23' title='Snippet source file'>snippet source</a> | <a href='#snippet-sample_invoking_by_tenant' title='Start of snippet'>anchor</a></sup>
<!-- endSnippet -->

<!-- snippet: sample_publish_by_tenant -->
<a id='snippet-sample_publish_by_tenant'></a>
```cs
private static async Task publish_by_tenant(IMessageBus bus)
{
    await bus.PublishAsync(new CreateTodo("Fix that last broken test"),
        new DeliveryOptions { TenantId = "tenant3" });
}
```
<sup><a href='https://github.com/JasperFx/wolverine/blob/main/src/Samples/TutorialSamples/MultiTenantedTodoService/Tests/messaging_by_tenant.cs#L25-L32' title='Snippet source file'>snippet source</a> | <a href='#snippet-sample_publish_by_tenant' title='Start of snippet'>anchor</a></sup>
<!-- endSnippet -->

See [Multi-Tenancy in Message Handlers](/guide/handlers/multi-tenancy) for more details.

## Accessing the Tenant ID in Handlers

Wolverine can inject the current tenant id directly into your handler methods via the `TenantId` value type:

<!-- snippet: sample_injecting_tenant_id -->
<a id='snippet-sample_injecting_tenant_id'></a>
```cs
public static class SomeCommandHandler
{
    // Wolverine is keying off the type, the parameter name
    // doesn't really matter
    public static void Handle(SomeCommand command, TenantId tenantId)
    {
        Debug.WriteLine($"I got a command {command} for tenant {tenantId.Value}");
    }
}
```
<sup><a href='https://github.com/JasperFx/wolverine/blob/main/src/Testing/CoreTests/Acceptance/multi_tenancy.cs#L147-L158' title='Snippet source file'>snippet source</a> | <a href='#snippet-sample_injecting_tenant_id' title='Start of snippet'>anchor</a></sup>
<!-- endSnippet -->

Cascading messages automatically inherit the tenant id from the originating message, so downstream handlers
will receive the same tenant context without any extra work.

## Database-Per-Tenant Persistence

The most common multi-tenancy pattern is **database-per-tenant**, where each tenant's data lives in a separate
database. Wolverine supports this with EF Core, Marten, and Polecat:

### With Entity Framework Core

Wolverine manages the mapping between tenant ids and database connection strings, and automatically configures
each `DbContext` instance with the correct connection for the active tenant:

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

Key points about EF Core multi-tenancy:

- Wolverine creates a **separate transactional inbox and outbox** in each tenant database
- The **transactional middleware** is fully multi-tenant aware
- **Storage actions** and the `[Entity]` attribute respect the active tenant
- **PostgreSQL**, **SQL Server**, and [**MySQL**](/guide/durability/mysql#multi-tenancy) are supported as backends
- You can register **multiple `DbContext` types** with multi-tenancy simultaneously

You can also combine EF Core multi-tenancy with Marten, letting Marten manage the tenant-to-database mapping
while EF Core rides along:

<!-- snippet: sample_use_multi_tenancy_with_both_marten_and_ef_core -->
<a id='snippet-sample_use_multi_tenancy_with_both_marten_and_ef_core'></a>
```cs
opts.Services.AddMarten(m =>
{
    m.MultiTenantedDatabases(x =>
    {
        x.AddSingleTenantDatabase(tenant1ConnectionString, "red");
        x.AddSingleTenantDatabase(tenant2ConnectionString, "blue");
        x.AddSingleTenantDatabase(tenant3ConnectionString, "green");
    });
}).IntegrateWithWolverine(x =>
{
    x.MainDatabaseConnectionString = Servers.PostgresConnectionString;
});

opts.Services.AddDbContextWithWolverineManagedMultiTenancyByDbDataSource<ItemsDbContext>((builder, dataSource, _) =>
{
    builder.UseNpgsql(dataSource, b => b.MigrationsAssembly("MultiTenantedEfCoreWithPostgreSQL"));
}, AutoCreate.CreateOrUpdate);
```
<sup><a href='https://github.com/JasperFx/wolverine/blob/main/src/Persistence/EfCoreTests.MultiTenancy/multi_tenancy_with_marten_managed_multi_tenancy.cs#L24-L43' title='Snippet source file'>snippet source</a> | <a href='#snippet-sample_use_multi_tenancy_with_both_marten_and_ef_core' title='Start of snippet'>anchor</a></sup>
<!-- endSnippet -->

For using EF Core multi-tenancy outside of Wolverine handlers (e.g., in legacy MVC controllers),
use `IDbContextOutboxFactory`:

<!-- snippet: sample_using_idbcontextoutboxfactory -->
<a id='snippet-sample_using_idbcontextoutboxfactory'></a>
```cs
public class MyMessageHandler
{
    private readonly IDbContextOutboxFactory _factory;

    public MyMessageHandler(IDbContextOutboxFactory factory)
    {
        _factory = factory;
    }

    public async Task HandleAsync(CreateItem command, TenantId tenantId, CancellationToken cancellationToken)
    {
        // Get an EF Core DbContext wrapped in a Wolverine IDbContextOutbox<ItemsDbContext>
        // for message sending wrapped in a transaction spanning the DbContext and Wolverine
        var outbox = await _factory.CreateForTenantAsync<ItemsDbContext>(tenantId.Value, cancellationToken);
        var item = new Item { Name = command.Name, Id = SequentialGuid.NextPostgresOrder() };

        outbox.DbContext.Items.Add(item);
        
        // Don't worry, this messages doesn't *actually* get sent until
        // the transaction succeeds
        await outbox.PublishAsync(new ItemCreated { Id = item.Id });

        // Save and commit the unit of work with the outgoing message,
        // then "flush" the outgoing messages through Wolverine
        await outbox.SaveChangesAndFlushMessagesAsync(cancellationToken);
    }
}
```
<sup><a href='https://github.com/JasperFx/wolverine/blob/main/src/Persistence/EfCoreTests.MultiTenancy/MultiTenancyDocumentationSamples.cs#L187-L216' title='Snippet source file'>snippet source</a> | <a href='#snippet-sample_using_idbcontextoutboxfactory' title='Start of snippet'>anchor</a></sup>
<!-- endSnippet -->

Wolverine also supports [conjoined tenancy with EF Core](/guide/durability/efcore/multi-tenancy), where all the tenants share one database and Wolverine
takes care of the tenant id column.

See [Multi-Tenancy with EF Core](/guide/durability/efcore/multi-tenancy) for the full reference.

### With Marten

Marten supports two multi-tenancy strategies:

- **Conjoined tenancy**: all tenants share a single database, with automatic tenant discrimination in queries
- **Database-per-tenant**: each tenant gets its own PostgreSQL database

When using database-per-tenant with Marten, Wolverine automatically manages inbox/outbox tables in each tenant
database alongside a master database for node coordination. This is the Todo service's setup, with a database for each of three tenants:

<!-- snippet: sample_configuring_wolverine_for_marten_multi_tenancy -->
<a id='snippet-sample_configuring_wolverine_for_marten_multi_tenancy'></a>
```cs
// Adding Marten for persistence
builder.Services.AddMarten(m =>
    {
        // Not necessary to do this for the runtime, but does help the codegen
        // and diagnostics
        m.Schema.For<Todo>();

        // With multi-tenancy through a database per tenant
        m.MultiTenantedDatabases(tenancy =>
        {
            foreach (var tenantId in tenantIds)
            {
                tenancy.AddSingleTenantDatabase(builder.Configuration.GetConnectionString(tenantId)!, tenantId);
            }
        });

        // Create any tenant database that isn't there yet
        m.CreateDatabasesForTenants(c =>
        {
            c.MaintenanceDatabase(new NpgsqlConnectionStringBuilder(connectionString) { Database = "postgres" }.ConnectionString);
            foreach (var tenantId in tenantIds)
            {
                c.ForTenant(tenantId).CheckAgainstPgDatabase();
            }
        });

        m.DatabaseSchemaName = "mttodo";
    })
    .IntegrateWithWolverine(x => x.MainDatabaseConnectionString = connectionString)

    // Build the tenant databases' schema at startup
    .ApplyAllDatabaseChangesOnStartup();
```
<sup><a href='https://github.com/JasperFx/wolverine/blob/main/src/Samples/TutorialSamples/MultiTenantedTodoService/Program.cs#L43-L77' title='Snippet source file'>snippet source</a> | <a href='#snippet-sample_configuring_wolverine_for_marten_multi_tenancy' title='Start of snippet'>anchor</a></sup>
<!-- endSnippet -->

See [Multi-Tenancy and Marten](/guide/durability/marten/multi-tenancy) for details.

### With Polecat

Polecat provides similar multi-tenancy support for SQL Server, with both conjoined and database-per-tenant
strategies available.

See [Multi-Tenancy and Polecat](/guide/durability/polecat/multi-tenancy) for details.

### With Fisher

Fisher's database-per-tenant tenancy is a separate SQLite file for each tenant. The Wolverine integration doesn't support that yet.
See [what is not supported yet](/guide/durability/fisher/#what-is-not-supported-yet).

## Message Broker Isolation Per Tenant

For scenarios requiring complete message isolation between tenants, such as IoT systems where each tenant's
devices connect to separate broker infrastructure, Wolverine supports **broker-per-tenant** routing.

### RabbitMQ

Route tenants to separate RabbitMQ virtual hosts (or entirely separate brokers):

<!-- snippet: sample_configuring_rabbit_mq_for_tenancy -->
<a id='snippet-sample_configuring_rabbit_mq_for_tenancy'></a>
```cs
var builder = Host.CreateApplicationBuilder();

builder.UseWolverine(opts =>
{
    // At this point, you still have to have a *default* broker connection to be used for 
    // messaging. 
    opts.UseRabbitMq(new Uri(builder.Configuration.GetConnectionString("main")!))
        
        // This will be respected across *all* the tenant specific
        // virtual hosts and separate broker connections
        .AutoProvision()

        // This was the 6.x default: an outgoing message with no tenant id, or an
        // unrecognized one, uses the default broker. Since 7.0 the default is
        // DeadLetterUnknownTenants, which dead letters an unrecognized tenant id
        .TenantIdBehavior(TenantedIdBehavior.FallbackToDefault)

        // Or tell Wolverine instead to just quietly ignore messages sent
        // to unrecognized tenant ids
        .TenantIdBehavior(TenantedIdBehavior.IgnoreUnknownTenants)

        // Or be draconian and make Wolverine assert and throw an exception
        // if an outgoing message does not have a tenant id
        .TenantIdBehavior(TenantedIdBehavior.TenantIdRequired)

        // Add specific tenants for separate virtual host names
        // on the same broker as the default connection
        .AddTenant("one", "vh1")
        .AddTenant("two", "vh2")
        .AddTenant("three", "vh3")

        // Or, you can add a broker connection to something completel
        // different for a tenant
        .AddTenant("four", new Uri(builder.Configuration.GetConnectionString("rabbit_four")!));

    // This Wolverine application would be listening to a queue
    // named "incoming" on all virtual hosts and/or tenant specific message
    // brokers
    opts.ListenToRabbitQueue("incoming");

    opts.ListenToRabbitQueue("incoming_global")
        
        // This opts this queue out from being per-tenant, such that
        // there will only be the single "incoming_global" queue for the default
        // broker connection
        .GlobalListener();

    // This sender is tenant aware, so a message sent with a tenant id
    // goes to the "outgoing" queue on that tenant's virtual host
    opts.PublishMessage<Message1>()
        .ToRabbitQueue("outgoing");
});
```
<sup><a href='https://github.com/JasperFx/wolverine/blob/main/src/Transports/RabbitMQ/Wolverine.RabbitMQ.Tests/multi_tenancy_through_virtual_hosts.cs#L489-L543' title='Snippet source file'>snippet source</a> | <a href='#snippet-sample_configuring_rabbit_mq_for_tenancy' title='Start of snippet'>anchor</a></sup>
<!-- endSnippet -->

See [RabbitMQ Multi-Tenancy](/guide/messaging/transports/rabbitmq/multi-tenancy) for details.

### Azure Service Bus

Route tenants to separate Azure Service Bus namespaces:

<!-- snippet: sample_configuring_azure_service_bus_for_multi_tenancy -->
<a id='snippet-sample_configuring_azure_service_bus_for_multi_tenancy'></a>
```cs
var builder = Host.CreateApplicationBuilder();

builder.UseWolverine(opts =>
{
    // One way or another, you're probably pulling the fully qualified
    // Azure Service Bus namespace out of configuration
    var fullyQualifiedNamespace = builder.Configuration.GetValue<string>("asb_ns")!;

    // Connect with a credential rather than a connection string. The tenants
    // registered by namespace below connect with this same credential
    opts.UseAzureServiceBus(fullyQualifiedNamespace, new DefaultAzureCredential())

        // This was the 6.x default: an outgoing message with no tenant id, or an
        // unrecognized one, uses the default broker. Since 7.0 the default is
        // DeadLetterUnknownTenants, which dead letters an unrecognized tenant id
        .TenantIdBehavior(TenantedIdBehavior.FallbackToDefault)

        // Or tell Wolverine instead to just quietly ignore messages sent
        // to unrecognized tenant ids
        .TenantIdBehavior(TenantedIdBehavior.IgnoreUnknownTenants)

        // Or be draconian and make Wolverine assert and throw an exception
        // if an outgoing message does not have a tenant id
        .TenantIdBehavior(TenantedIdBehavior.TenantIdRequired)

        // Add new tenants by registering the tenant id and a separate fully qualified namespace
        // to a different Azure Service Bus connection
        .AddTenantByNamespace("one", builder.Configuration.GetValue<string>("asb_ns_one")!)
        .AddTenantByNamespace("two", builder.Configuration.GetValue<string>("asb_ns_two")!)
        .AddTenantByNamespace("three", builder.Configuration.GetValue<string>("asb_ns_three")!)

        // OR, instead, add tenants by registering the tenant id and a separate connection string
        // to a different Azure Service Bus connection
        .AddTenantByConnectionString("four", builder.Configuration.GetConnectionString("asb_four")!)
        .AddTenantByConnectionString("five", builder.Configuration.GetConnectionString("asb_five")!)
        .AddTenantByConnectionString("six", builder.Configuration.GetConnectionString("asb_six")!);
    
    // This Wolverine application would be listening to a queue
    // named "incoming" on all Azure Service Bus connections, including the default
    opts.ListenToAzureServiceBusQueue("incoming");

    // This Wolverine application would listen to a single queue
    // at the default connection regardless of tenant
    opts.ListenToAzureServiceBusQueue("incoming_global")
        .GlobalListener();
    
    // Likewise, you can override the queue, subscription, and topic behavior
    // to be "global" for all tenants with this syntax:
    opts.PublishMessage<Message1>()
        .ToAzureServiceBusQueue("message1")
        .GlobalSender();

    opts.PublishMessage<Message2>()
        .ToAzureServiceBusTopic("message2")
        .GlobalSender();
});
```
<sup><a href='https://github.com/JasperFx/wolverine/blob/main/src/Transports/Azure/Wolverine.AzureServiceBus.Tests/Samples.cs#L131-L189' title='Snippet source file'>snippet source</a> | <a href='#snippet-sample_configuring_azure_service_bus_for_multi_tenancy' title='Start of snippet'>anchor</a></sup>
<!-- endSnippet -->

See [Azure Service Bus Multi-Tenancy](/guide/messaging/transports/azureservicebus/multi-tenancy) for details.

### Other Transports

RabbitMQ and Azure Service Bus aren't the only options. These transports support a broker per tenant too, each
with its own flavor of `AddTenant()`:

* [Kafka](/guide/messaging/transports/kafka#multi-tenancy-with-a-broker-per-tenant)
* [Amazon SQS](/guide/messaging/transports/sqs/#multi-tenancy-with-a-broker-per-tenant)
* [Amazon SNS](/guide/messaging/transports/sns#multi-tenancy-with-a-broker-per-tenant)
* [GCP Pub/Sub](/guide/messaging/transports/gcp-pubsub/#multi-tenancy-with-a-broker-per-tenant)
* [MQTT](/guide/messaging/transports/mqtt#broker-per-tenant)
* [NATS](/guide/messaging/transports/nats#per-tenant-connections), with a connection per tenant to its own server or account
* [Pulsar](/guide/messaging/transports/pulsar#multi-tenancy-broker-per-tenant)
* [Redis](/guide/messaging/transports/redis#multi-tenancy)

### Tenant ID Behavior Policies

RabbitMQ, Azure Service Bus, and the other transports with broker-per-tenant support (Kafka, Amazon SQS and SNS,
GCP Pub/Sub, MQTT, NATS, Pulsar, and Redis) support four policies for handling messages with unrecognized tenant ids. A
message with no tenant id goes to the default broker under all but `TenantIdRequired`:

| Policy | Behavior |
|--------|----------|
| `TenantedIdBehavior.DeadLetterUnknownTenants` | The default since 7.0. Moves the message to dead letter storage in the main message store and sends it nowhere; with no message store, the send throws |
| `TenantedIdBehavior.FallbackToDefault` | Falls back to the default broker (the 6.x default, restored by `RestoreV6Defaults()`) |
| `TenantedIdBehavior.IgnoreUnknownTenants` | Silently ignores the message |
| `TenantedIdBehavior.TenantIdRequired` | Throws an exception |

Use `.GlobalListener()` and `.GlobalSender()` to designate endpoints that should operate independently
of tenant routing.

::: tip
For more on this feature, see the blog post
[Message Broker per Tenant with Wolverine](https://jeremydmiller.com/2024/12/02/message-broker-per-tenant-with-wolverine/).
:::

## Sagas, Actors and Partitioning

The tenant id reaches the stateful parts of Wolverine too:

* A [saga](/guide/durability/sagas) for a tenant is kept where that tenant's data is kept, through the tenant's session or `DbContext`
* The tenant is part of an actor's identity. See [Actors and Tenants](/tutorials/actors#actors-and-tenants)
* [Partitioned messaging](/guide/messaging/partitioning) can use the tenant id as the message group with `ByTenantId()`, so one tenant's work stays in order without holding up the others

## Combining Multiple Tenancy Layers

In a real-world system, you'll typically combine several of these features together. For example:

1. **HTTP tenant detection** identifies the tenant from a request header
2. **EF Core or Marten** routes to the correct tenant database
3. **Outgoing messages** automatically carry the tenant id
4. **Message broker routing** sends messages through tenant-specific infrastructure
5. **Downstream handlers** receive the tenant id and connect to the correct database

Wolverine handles all of this plumbing automatically once configured. The key insight is that
**tenant id flows as message metadata**. Once established, it propagates through the entire
processing pipeline without manual intervention.

## Testing

The most valuable test is to do the same thing for two tenants, then check that each one only sees its own data. Here's that test for
the Todo service, with [Alba](https://jasperfx.github.io/alba) against a real database for each tenant:

<!-- snippet: sample_testing_two_tenants -->
<a id='snippet-sample_testing_two_tenants'></a>
```cs
[Fact]
public async Task each_tenant_only_sees_its_own_data()
{
    // The same request for two tenants
    await Host.Scenario(x =>
    {
        x.Post.Json(new CreateTodo("Mow the lawn")).ToUrl("/todoitems/tenant1");
        x.StatusCodeShouldBe(201);
    });

    await Host.Scenario(x =>
    {
        x.Post.Json(new CreateTodo("Wash the car")).ToUrl("/todoitems/tenant2");
        x.StatusCodeShouldBe(201);
    });

    // Each one reads back only its own Todo
    var first = await Host.GetAsJson<Todo[]>("/todoitems/tenant1");
    first!.Single().Name.ShouldBe("Mow the lawn");

    var second = await Host.GetAsJson<Todo[]>("/todoitems/tenant2");
    second!.Single().Name.ShouldBe("Wash the car");

    // And a tenant that did nothing has nothing
    (await Host.GetAsJson<Todo[]>("/todoitems/tenant3"))!.ShouldBeEmpty();
}
```
<sup><a href='https://github.com/JasperFx/wolverine/blob/main/src/Samples/TutorialSamples/MultiTenantedTodoService/Tests/tenants_over_http.cs#L11-L38' title='Snippet source file'>snippet source</a> | <a href='#snippet-sample_testing_two_tenants' title='Start of snippet'>anchor</a></sup>
<!-- endSnippet -->

For a message, pass `new DeliveryOptions { TenantId = "tenant2" }` to `SendMessageAndWaitAsync()` in a
[tracked session](/guide/testing#integration-testing-with-tracked-sessions):

<!-- snippet: sample_testing_a_message_for_a_tenant -->
<a id='snippet-sample_testing_a_message_for_a_tenant'></a>
```cs
[Fact]
public async Task a_message_for_a_tenant()
{
    var tracked = await Host.SendMessageAndWaitAsync(
        new CreateTodo("Paint the fence"),
        new DeliveryOptions { TenantId = "tenant2" });

    (await TodosFor("tenant2")).Single().Name.ShouldBe("Paint the fence");
    (await TodosFor("tenant1")).ShouldBeEmpty();

    // The cascaded TodoCreated message is for the same tenant
    tracked.Executed.SingleEnvelope<TodoCreated>().TenantId.ShouldBe("tenant2");
}
```
<sup><a href='https://github.com/JasperFx/wolverine/blob/main/src/Samples/TutorialSamples/MultiTenantedTodoService/Tests/tenants_over_http.cs#L40-L54' title='Snippet source file'>snippet source</a> | <a href='#snippet-sample_testing_a_message_for_a_tenant' title='Start of snippet'>anchor</a></sup>
<!-- endSnippet -->

See [Testing a Critter Stack Application](https://jasperfx.net/tutorials/testing/) for much more about this style of testing.

## Further Reading

| Topic | Documentation | Blog Post |
|-------|--------------|-----------|
| Handler multi-tenancy | [Multi-Tenancy in Handlers](/guide/handlers/multi-tenancy) | |
| HTTP tenant detection | [Multi-Tenancy and ASP.Net Core](/guide/http/multi-tenancy) | |
| EF Core multi-tenancy | [Multi-Tenancy with EF Core](/guide/durability/efcore/multi-tenancy) | [Wolverine 4 is Bringing Multi-Tenancy to EF Core](https://jeremydmiller.com/2025/05/15/wolverine-4-is-bringing-multi-tenancy-to-ef-core/) |
| Marten multi-tenancy | [Multi-Tenancy and Marten](/guide/durability/marten/multi-tenancy) | |
| Polecat multi-tenancy | [Multi-Tenancy and Polecat](/guide/durability/polecat/multi-tenancy) | |
| RabbitMQ broker isolation | [RabbitMQ Multi-Tenancy](/guide/messaging/transports/rabbitmq/multi-tenancy) | [Message Broker per Tenant](https://jeremydmiller.com/2024/12/02/message-broker-per-tenant-with-wolverine/) |
| Azure Service Bus isolation | [ASB Multi-Tenancy](/guide/messaging/transports/azureservicebus/multi-tenancy) | [Message Broker per Tenant](https://jeremydmiller.com/2024/12/02/message-broker-per-tenant-with-wolverine/) |
| Modular monolith multi-database | [Modular Monoliths](/tutorials/modular-monolith) | [Wolverine 5 and Modular Monoliths](https://jeremydmiller.com/2025/10/27/wolverine-5-and-modular-monoliths/) |
| Comprehensive overview | | [Multi-Tenancy in the Critter Stack](https://jeremydmiller.com/2026/04/01/multi-tenancy-in-the-critter-stack/) |
