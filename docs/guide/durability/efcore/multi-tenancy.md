# Multi-Tenancy with EF Core <Badge type="tip" text="4.0" />

::: tip
For a holistic overview of multi-tenancy across all of Wolverine, see the [Multi-Tenancy Tutorial](/tutorials/multi-tenancy).
For additional context on the EF Core multi-tenancy story, see the blog post
[Wolverine 4 is Bringing Multi-Tenancy to EF Core](https://jeremydmiller.com/2025/05/15/wolverine-4-is-bringing-multi-tenancy-to-ef-core/).
:::

Wolverine has first class support for using a single EF Core `DbContext` type that potentially uses different databases
for different clients within your system, and this includes every single bit of EF Core capabilities with Wolverine:

* Wolverine will manage a separate transactional inbox & outbox for each tenant database and any main database
* The transactional middleware is multi-tenant aware for EF Core
* Wolverine's [Tenant id detection for HTTP](/guide/http/multi-tenancy.html#tenant-id-detection) is supported by the EF Core integration
* The [storage actions](/guide/durability/efcore/operations) and `[Entity]` attribute support for EF Core will respect the multi-tenancy

Alright, let's get into a first concrete sample. In this simplest usage, I'm assuming that there are only three separate
tenant databases, and each database will only hold data for a single tenant. 

To use EF Core with [multi-tenanted PostgreSQL](/guide/durability/postgresql.html#multi-tenancy) storage, we can use this:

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

And instead with [multi-tenanted SQL Server](/guide/durability/sqlserver.html#multi-tenancy-1) storage:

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

Note in both samples how I'm registering the `DbContext` types. There's a fluent interface first to register the multi-tenanted
database storage, then a call to register a `DbContext` with multi-tenancy. You'll have to supply Wolverine with a lambda
to configure the `DbContextOptionsBuilder` for the individual `DbContext` object. At runtime, Wolverine will be passing in the right
connection string for the active tenant id. There is also other overloads to configure based on a `DbDataSource` if using
PostgreSQL or to also take in a `TenantId` value type that will give you the active tenant id if you need to use that
for setting EF Core query filters like [this example from the Microsoft documentation](https://learn.microsoft.com/en-us/ef/core/miscellaneous/multitenancy#an-example-solution-single-database).

[Multi-Tenancy with EF Core is a Whole Lot Easier with Wolverine](https://jasperfx.net/news/ef-core-multi-tenancy-with-wolverine) is an overview of the options.

## Combine with Marten

It's perfectly possible to use [Marten](https://martendb.io) and its multi-tenancy support for targeting a separate database
with EF Core using the same databases. Maybe you're using Marten for event sourcing, then using EF Core for flat table projections.
Regardless, you simply allow Marten to manage the multi-tenancy and the relationship between tenant ids and the various databases,
and the Wolverine EF Core integration can more or less ride on Marten's coat tails:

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

## Outside of Handlers or Endpoints

It's a complex world full of legacy systems and existing codebases, and it's quite possible you're going to want to publish messages to Wolverine
from outside of Wolverine HTTP endpoints or Wolverine message handlers where there is no clean transactional middleware approach to just do
the outbox and multi-tenancy mechanics for you. Not to worry, you can still leverage Wolverine's EF Core integration with both multi-tenancy and
the Wolverine outbox sending with the `IDbContextOutboxFactory` service.

Let's say that you have a relatively simple multi-tenancy setup with SQL Server and EF Core `DbContext` services like this:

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

Then you can _still_ use those EF Core `DbContext` services with Wolverine messaging including the Wolverine outbox like 
this sample code:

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

The important thing to note above is just that this pattern and service will work with any .NET code and not just within Wolverine
handlers or HTTP endpoints. This is your primary mechanism most likely to start transforming an existing AspNetCore system that isn't
using Wolverine.HTTP. 

## Conjoined Multi-Tenancy <Badge type="tip" text="6.21" />

::: tip
Conjoined tenancy is the same model Marten calls ["conjoined" multi-tenancy](https://martendb.io/documents/multi-tenancy.html) -- 
one shared database and schema, with each row tagged and filtered by a `tenant_id` column. The `ITenanted` marker interface is
shared across the whole Critter Stack from `JasperFx.MultiTenancy`, so the exact same marker drives conjoined behavior in
Marten, Polecat, and Wolverine's EF Core integration.
:::

::: warning
Conjoined tenancy builds the per-tenant `DbContext` through Wolverine's runtime code generation, so your application
**must** reference the `WolverineFx.RuntimeCompilation` package ([GH-2876](https://github.com/JasperFx/wolverine/issues/2876)).
Without it the host fails fast at startup. Add it up front:

```bash
dotnet add package WolverineFx.RuntimeCompilation
```
:::

The database-per-tenant model above isn't the right fit for every system. If you want all tenants in a **single, shared
database** -- one connection string, one set of tables, a `tenant_id` discriminator column -- use Wolverine's *conjoined*
multi-tenancy for EF Core. Marking an entity with `JasperFx.MultiTenancy.ITenanted` is all it takes:

<!-- snippet: sample_conjoined_tenanted_entity -->
<a id='snippet-sample_conjoined_tenanted_entity'></a>
```cs
// Implementing the JasperFx.MultiTenancy.ITenanted interface --
// the same marker interface Marten uses for conjoined tenancy --
// opts this entity into Wolverine's conjoined multi-tenancy
public class TenantedItem : ITenanted
{
    public Guid Id { get; set; }
    public string Name { get; set; } = null!;

    // Wolverine maps, stamps, and hydrates this for you. Treat the
    // value as framework-managed
    public string? TenantId { get; set; }
}
```
<sup><a href='https://github.com/JasperFx/wolverine/blob/main/src/Persistence/EfCoreTests.MultiTenancy/MultiTenancyDocumentationSamples.cs#L395-L410' title='Snippet source file'>snippet source</a> | <a href='#snippet-sample_conjoined_tenanted_entity' title='Start of snippet'>anchor</a></sup>
<!-- endSnippet -->

and registering the `DbContext` with conjoined tenancy:

<!-- snippet: sample_conjoined_tenancy_with_postgresql -->
<a id='snippet-sample_conjoined_tenancy_with_postgresql'></a>
```cs
var builder = Host.CreateApplicationBuilder();

var configuration = builder.Configuration;

builder.UseWolverine(opts =>
{
    // One single database for messaging persistence *and*
    // all tenanted application data
    opts.PersistMessagesWithPostgresql(configuration.GetConnectionString("main")!);

    // Conjoined multi-tenancy: every entity implementing
    // JasperFx.MultiTenancy.ITenanted is mapped with a tenant_id column,
    // filtered by the current tenant on every query, stamped with the
    // ambient tenant id on inserts, and guarded against cross-tenant
    // updates and deletes
    opts.Services.AddDbContextWithWolverineManagedConjoinedTenancy<ConjoinedTenancy.ConjoinedItemsDbContext>(
        (builder, connectionString) =>
        {
            builder.UseNpgsql(connectionString.Value);
        }, AutoCreate.CreateOrUpdate);
});
```
<sup><a href='https://github.com/JasperFx/wolverine/blob/main/src/Persistence/EfCoreTests.MultiTenancy/MultiTenancyDocumentationSamples.cs#L224-L247' title='Snippet source file'>snippet source</a> | <a href='#snippet-sample_conjoined_tenancy_with_postgresql' title='Start of snippet'>anchor</a></sup>
<!-- endSnippet -->

With that registration, Wolverine takes over all the mechanical multi-tenancy chores you would otherwise hand-roll
with EF Core query filters:

* Every `ITenanted` entity is mapped with a `tenant_id` column (defaulted to Wolverine's `*DEFAULT*` tenant sentinel) and an index on that column
* A global query filter binds every query to the tenant of the current message or HTTP request -- there are no named filters for your team to remember, and no "one forgotten `IgnoreQueryFilters()`" data leakage from ad hoc LINQ
* On `SaveChanges`, inserted entities are stamped with the ambient tenant id (after any [`TenantIdStyle`](https://shared-libs.jasperfx.net/configuration/tenant-id-case) correction)
* Updates or deletes against an entity belonging to a *different* tenant throw `CrossTenantWriteException` instead of quietly crossing tenant boundaries
* The `tenant_id` column is also mapped as an EF Core concurrency token, so `tenant_id = @currentTenant` joins the `where` clause of every update and delete. That covers the case the `CrossTenantWriteException` check cannot see: a *detached* entity (`Update(new Invoice { Id = someId })`, or anything built from a message or a request body) has no `TenantId` of its own to compare, so the guarantee has to come from the SQL. A detached write aimed at another tenant's row matches nothing, and EF Core reports that the way it reports any zero-row write, with `DbUpdateConcurrencyException`
* Sagas implementing `ITenanted` get tenant-scoped loads -- the same saga id in two different tenants are two different sagas as far as loading is concerned
* All of Wolverine's existing tenant id detection (message `TenantId`, [HTTP tenant detection](/guide/http/multi-tenancy.html#tenant-id-detection), `InvokeForTenantAsync()`) flows through unchanged

Because conjoined tenancy is a single database, the messaging storage is just the plain, non-tenanted message store -- 
there's no per-tenant inbox/outbox to manage, and the transactional middleware and outbox work exactly as they do in
a single-tenant application.

::: tip
All of this works in either `TransactionMiddlewareMode`. In `Lightweight` mode Wolverine still builds the `DbContext`
through the tenant builder and still enrolls it in the outbox -- it just skips the explicit `BeginTransactionAsync()`
and lets `SaveChangesAsync()` supply its own transaction, exactly as it does for a non-tenanted `DbContext`. Before
6.41 the `Lightweight` path missed both, so writes landed under the `*DEFAULT*` sentinel and HTTP cascades were sent
before the save committed.
:::

Note that a `DbContext` type registered with conjoined tenancy is pinned to the tenant id of the message being handled
at the time it's created. If you need to query across tenants for administrative functions, use `IgnoreQueryFilters()`
in your LINQ queries -- but remember that the write-side guards will still stop you from modifying another tenant's data
through a tenant-pinned `DbContext`.

### Managing Tenants <Badge type="tip" text="6.22" />

The list of known tenants lives in the `wolverine_tenants` registry table. You can batch-register or remove tenants for
a conjoined `DbContext` with the `IHost` convenience API, which mirrors Marten's `AddMartenManagedTenantsAsync` family:

```csharp
// Register two tenants (creates their partitions when partitioning is enabled).
// Returns the ids as stored, normalized to the configured TenantIdStyle.
var added = await host.AddWolverineManagedTenantsAsync<InvoicingDbContext>("acme", "hooli");

// Remove them again (drops the partition + its data when partitioning is enabled)
await host.RemoveWolverineManagedTenantsAsync<InvoicingDbContext>("acme", "hooli");
```

For finer-grained control -- enabling/disabling a tenant, or per-tenant work from inside a handler or endpoint -- resolve
`IDynamicTenantSource<string>` from the container and call `AddTenantAsync` / `DisableTenantAsync` / `EnableTenantAsync` /
`RemoveTenantAsync` directly.

### A Worked Example <Badge type="tip" text="6.21" />

::: tip
The complete, runnable version of everything below -- HTTP tenant detection, seeded tenants, a guided `curl` tour, and the
optional partitioning switch -- is the [`ConjoinedMultiTenantedEfCore` sample application](https://github.com/JasperFx/CritterStackSamples/tree/main/ConjoinedMultiTenantedEfCore).
:::

The whole point of conjoined tenancy is that your *application* code stops carrying tenancy plumbing. Start with an
ordinary entity -- the only tenancy-related thing about it is the `ITenanted` marker -- alongside an entity that is
deliberately left non-tenanted so it stays shared across every tenant:

<!-- snippet: sample_conjoined_invoice_entity -->
<a id='snippet-sample_conjoined_invoice_entity'></a>
```cs
public class Invoice : ITenanted
{
    public Guid Id { get; set; }
    public string Description { get; set; } = null!;
    public decimal Amount { get; set; }
    public InvoiceStatus Status { get; set; } = InvoiceStatus.Pending;
    public DateTime CreatedAt { get; set; } = DateTime.UtcNow;

    // Wolverine maps, stamps, and hydrates this for you. Treat the
    // value as framework-managed
    public string? TenantId { get; set; }
}

// Deliberately NOT ITenanted. Entities that don't implement the marker are left
// completely alone -- no tenant_id column, no query filter, no guard. Perfect
// for reference data shared by every tenant (think a common product catalog)
public class Product
{
    public Guid Id { get; set; }
    public string Name { get; set; } = null!;
    public decimal ListPrice { get; set; }
}
```
<sup><a href='https://github.com/JasperFx/wolverine/blob/main/src/Samples/DocumentationSamples/ConjoinedMultiTenantedEfCore/Invoice.cs#L34-L57' title='Snippet source file'>snippet source</a> | <a href='#snippet-sample_conjoined_invoice_entity' title='Start of snippet'>anchor</a></sup>
<!-- endSnippet -->

The `DbContext` is completely vanilla. There is no `tenant_id` mapping, no `HasQueryFilter()` to remember for each new
entity, no `SaveChanges` override, and no interceptor -- Wolverine's model customizer applies all of that for you:

<!-- snippet: sample_conjoined_vanilla_dbcontext -->
<a id='snippet-sample_conjoined_vanilla_dbcontext'></a>
```cs
public class InvoicingDbContext : DbContext
{
    public InvoicingDbContext(DbContextOptions<InvoicingDbContext> options) : base(options)
    {
    }

    public DbSet<Invoice> Invoices { get; set; } = null!;
    public DbSet<Product> Products { get; set; } = null!;

    protected override void OnModelCreating(ModelBuilder modelBuilder)
    {
        modelBuilder.Entity<Invoice>(map =>
        {
            map.ToTable("invoices", "invoicing");
            map.HasKey(x => x.Id);
        });

        modelBuilder.Entity<Product>(map =>
        {
            map.ToTable("products", "invoicing");
            map.HasKey(x => x.Id);
        });
    }
}
```
<sup><a href='https://github.com/JasperFx/wolverine/blob/main/src/Samples/DocumentationSamples/ConjoinedMultiTenantedEfCore/InvoicingDbContext.cs#L22-L47' title='Snippet source file'>snippet source</a> | <a href='#snippet-sample_conjoined_vanilla_dbcontext' title='Start of snippet'>anchor</a></sup>
<!-- endSnippet -->

Detect the tenant once, where you configure Wolverine's HTTP endpoints. From here on nothing in your endpoints or
handlers ever looks at a header, a query string, or `TenantId`:

<!-- snippet: sample_conjoined_http_tenant_detection -->
<a id='snippet-sample_conjoined_http_tenant_detection'></a>
```cs
app.MapWolverineEndpoints(opts =>
{
    // Try headers first...
    opts.TenantId.IsRequestHeaderValue("tenant-id");

    // ...then fall back to a query string value, e.g. GET /invoices?tenant=acme
    opts.TenantId.IsQueryStringValue("tenant");

    // Any tenanted endpoint called without a detectable tenant id gets a 400
    // with ProblemDetails instead of quietly running against the default
    // tenant. The /tenants administrative endpoints opt out with [NotTenanted]
    opts.TenantId.AssertExists();
});
```
<sup><a href='https://github.com/JasperFx/wolverine/blob/main/src/Samples/DocumentationSamples/ConjoinedMultiTenantedEfCore/Program.cs#L125-L139' title='Snippet source file'>snippet source</a> | <a href='#snippet-sample_conjoined_http_tenant_detection' title='Start of snippet'>anchor</a></sup>
<!-- endSnippet -->

A write endpoint just adds the entity. It never reads a header, never sets `TenantId`, and never calls
`SaveChangesAsync()` -- the tenant stamping interceptor supplies the tenant id and the [EF Core transactional
middleware](/guide/durability/efcore/transactional-middleware) commits both the row and the cascaded message through the durable outbox:

<!-- snippet: sample_conjoined_stamp_on_insert_endpoint -->
<a id='snippet-sample_conjoined_stamp_on_insert_endpoint'></a>
```cs
[WolverinePost("/invoices")]
public static (CreationResponse<InvoiceCreated>, InvoiceCreated) Create(
    CreateInvoice command,
    InvoicingDbContext db)
{
    var invoice = new Invoice
    {
        Id = Guid.NewGuid(),
        Description = command.Description,
        Amount = command.Amount
    };

    db.Invoices.Add(invoice);

    var created = new InvoiceCreated(invoice.Id, invoice.Amount);
    return (CreationResponse.For(created, $"/invoices/{invoice.Id}"), created);
}
```
<sup><a href='https://github.com/JasperFx/wolverine/blob/main/src/Samples/DocumentationSamples/ConjoinedMultiTenantedEfCore/InvoiceEndpoints.cs#L36-L54' title='Snippet source file'>snippet source</a> | <a href='#snippet-sample_conjoined_stamp_on_insert_endpoint' title='Start of snippet'>anchor</a></sup>
<!-- endSnippet -->

Read endpoints are just as clean. There is no `Where(x => x.TenantId == ...)` anywhere -- the global query filter binds
every query (and `FindAsync()`) to the detected tenant, so calling as `acme` can only ever see `acme`'s rows:

<!-- snippet: sample_conjoined_tenant_scoped_query -->
<a id='snippet-sample_conjoined_tenant_scoped_query'></a>
```cs
[WolverineGet("/invoices")]
public static Task<Invoice[]> GetAll(InvoicingDbContext db)
{
    return db.Invoices.OrderBy(x => x.CreatedAt).ToArrayAsync();
}

// FindAsync respects the tenant filter as well -- asking for another
// tenant's invoice id returns null, which Wolverine.Http turns into a 404
[WolverineGet("/invoices/{id}")]
public static Task<Invoice?> GetById(Guid id, InvoicingDbContext db)
{
    return db.Invoices.FindAsync(id).AsTask();
}
```
<sup><a href='https://github.com/JasperFx/wolverine/blob/main/src/Samples/DocumentationSamples/ConjoinedMultiTenantedEfCore/InvoiceEndpoints.cs#L62-L76' title='Snippet source file'>snippet source</a> | <a href='#snippet-sample_conjoined_tenant_scoped_query' title='Start of snippet'>anchor</a></sup>
<!-- endSnippet -->

The `InvoiceCreated` message cascaded from that write endpoint carries the tenant id on its envelope, so a message
handler running later on a durable local queue -- completely outside the original HTTP request -- is tenant-scoped in
exactly the same way, with the same zero plumbing:

<!-- snippet: sample_conjoined_tenant_scoped_handler -->
<a id='snippet-sample_conjoined_tenant_scoped_handler'></a>
```cs
public static class InvoiceCreatedHandler
{
    // Toy business rule: small invoices are approved automatically
    public const decimal AutoApprovalLimit = 500;

    public static IStorageAction<Invoice> Handle(InvoiceCreated message, [Entity] Invoice invoice, ILogger logger)
    {
        if (invoice.Amount > AutoApprovalLimit)
        {
            logger.LogInformation("Invoice {InvoiceId} for tenant {TenantId} needs manual approval",
                invoice.Id, invoice.TenantId);
            return Storage.Nothing<Invoice>();
        }

        invoice.Status = InvoiceStatus.Approved;
        logger.LogInformation("Auto-approved invoice {InvoiceId} for tenant {TenantId}",
            invoice.Id, invoice.TenantId);

        return Storage.Update(invoice);
    }
}
```
<sup><a href='https://github.com/JasperFx/wolverine/blob/main/src/Samples/DocumentationSamples/ConjoinedMultiTenantedEfCore/InvoiceCreatedHandler.cs#L24-L46' title='Snippet source file'>snippet source</a> | <a href='#snippet-sample_conjoined_tenant_scoped_handler' title='Start of snippet'>anchor</a></sup>
<!-- endSnippet -->

Finally, the write-side guard. Even if application code deliberately smuggles another tenant's row out with
`IgnoreQueryFilters()`, modifying it is rejected at `SaveChanges` time with `CrossTenantWriteException` before anything
reaches the database:

<!-- snippet: sample_conjoined_cross_tenant_write_rejection -->
<a id='snippet-sample_conjoined_cross_tenant_write_rejection'></a>
```cs
public static class CrossTenantWriteDemo
{
    [WolverinePost("/demos/cross-tenant-write")]
    public static async Task<CrossTenantWriteAttempted> Attempt(HijackInvoice command, InvoicingDbContext db)
    {
        // IgnoreQueryFilters() is the "one forgotten filter" from the motivating
        // blog post, weaponized: it lets us see (and track) rows from every tenant
        var smuggled = await db.Invoices.IgnoreQueryFilters()
            .SingleOrDefaultAsync(x => x.Id == command.InvoiceId);
        if (smuggled == null)
        {
            return new CrossTenantWriteAttempted(false,
                $"No invoice with id {command.InvoiceId} exists for any tenant");
        }

        smuggled.Description = command.NewDescription;

        try
        {
            await db.SaveChangesAsync();

            // Only reachable when the invoice already belongs to the calling tenant
            return new CrossTenantWriteAttempted(false,
                "The write succeeded because the invoice belongs to the calling tenant. " +
                "Call this endpoint again with a different tenant-id header to see the rejection.");
        }
        catch (CrossTenantWriteException e)
        {
            // Nothing was written. Clear the poisoned change tracker so the
            // transactional middleware's own SaveChangesAsync stays a no-op
            db.ChangeTracker.Clear();

            return new CrossTenantWriteAttempted(true, e.Message, e.EntityTenantId, e.ContextTenantId);
        }
    }
}
```
<sup><a href='https://github.com/JasperFx/wolverine/blob/main/src/Samples/DocumentationSamples/ConjoinedMultiTenantedEfCore/CrossTenantWriteDemo.cs#L35-L72' title='Snippet source file'>snippet source</a> | <a href='#snippet-sample_conjoined_cross_tenant_write_rejection' title='Start of snippet'>anchor</a></sup>
<!-- endSnippet -->

### With Marten Owning the Message Store <Badge type="tip" text="6.30" />

If Marten owns the message storage through `IntegrateWithWolverine()`, Wolverine's message store is built from
Marten's `NpgsqlDataSource` and never sees a connection string. `NpgsqlDataSource.ConnectionString` deliberately
omits the password, so there is no string the conjoined `DbContext` could be configured with that the database
would actually accept. Use the overload that hands you the `DbDataSource` itself instead:

<!-- snippet: sample_conjoined_tenancy_with_marten_owned_store -->
<a id='snippet-sample_conjoined_tenancy_with_marten_owned_store'></a>
```cs
var builder = Host.CreateApplicationBuilder();

var configuration = builder.Configuration;

builder.UseWolverine(opts =>
{
    // Marten owns the message storage here, so Wolverine's message store is built
    // from Marten's NpgsqlDataSource rather than from a connection string
    opts.Services.AddMarten(m =>
    {
        m.Connection(configuration.GetConnectionString("main")!);
    }).IntegrateWithWolverine();

    // ...which means the conjoined DbContext has to be configured from that same
    // DbDataSource. NpgsqlDataSource.ConnectionString deliberately omits the password,
    // so the connection string overload cannot authenticate in this setup
    opts.Services.AddDbContextWithWolverineManagedConjoinedTenancy<ConjoinedTenancy.ConjoinedItemsDbContext>(
        (builder, dataSource) =>
        {
            builder.UseNpgsql((NpgsqlDataSource)dataSource);
        }, AutoCreate.CreateOrUpdate);
});
```
<sup><a href='https://github.com/JasperFx/wolverine/blob/main/src/Persistence/EfCoreTests.MultiTenancy/MultiTenancyDocumentationSamples.cs#L252-L277' title='Snippet source file'>snippet source</a> | <a href='#snippet-sample_conjoined_tenancy_with_marten_owned_store' title='Start of snippet'>anchor</a></sup>
<!-- endSnippet -->

Registering the connection string overload in this setup fails fast at startup with an error naming this
overload, rather than surfacing later as an authentication failure.

### Tenant Partitioning <Badge type="tip" text="6.21" />

Opt into Weasel-managed **partition-per-tenant** physical partitioning with `PartitionPerTenant()`:

<!-- snippet: sample_conjoined_tenancy_with_partitioning -->
<a id='snippet-sample_conjoined_tenancy_with_partitioning'></a>
```cs
opts.Services.AddDbContextWithWolverineManagedConjoinedTenancy<ConjoinedTenancy.ConjoinedItemsDbContext>(
    (builder, connectionString) => builder.UseNpgsql(connectionString.Value),
    AutoCreate.CreateOrUpdate,

    // Weasel-managed physical partitioning: one partition (or shared
    // bucket) per tenant on every non-saga ITenanted entity table
    tenancy => tenancy.PartitionPerTenant(partitioning =>
    {
        // Opt in before registering two tenants against one suffix.
        // Without this a shared suffix is rejected outright
        partitioning.AllowPartitionSharing = true;
    }));
```
<sup><a href='https://github.com/JasperFx/wolverine/blob/main/src/Persistence/EfCoreTests.MultiTenancy/MultiTenancyDocumentationSamples.cs#L289-L302' title='Snippet source file'>snippet source</a> | <a href='#snippet-sample_conjoined_tenancy_with_partitioning' title='Start of snippet'>anchor</a></sup>
<!-- endSnippet -->

With partitioning enabled:

* On PostgreSQL, every `ITenanted` entity table -- sagas included -- becomes `PARTITION BY LIST (tenant_id)` with one partition per tenant, managed through a `wolverine_tenant_partitions` control table in the durability schema
* On SQL Server (which can only range-partition over a compact value), entities gain an `int tenant_ordinal` column stamped automatically by Wolverine, and tables are `RANGE RIGHT` partitioned over the ordinal with a registry table mapping tenant ids to ordinals
* For ordinary entities the composite `(tenant, id)` primary key exists **only in the database** -- your EF model keeps its own single key, so `FindAsync()` and `Attach()` keep exactly the same call shapes. Sagas are the exception; see [Partitioned Sagas](#partitioned-sagas) below
* Multiple small tenants can share one physical partition ("bucketing") by registering them with the same partition suffix -- the answer to SQL Server's partition count ceiling and to "small tenants don't deserve their own partition". See [Tenant Bucketing](#tenant-bucketing) below
* Partitioned conjoined contexts require `UseEntityFrameworkCoreWolverineManagedMigrations()` -- EF migrations cannot express the partition DDL

Manage tenants through `IConjoinedTenantPartitions<TDbContext>`:

<!-- snippet: sample_conjoined_partitioning_tenant_management -->
<a id='snippet-sample_conjoined_partitioning_tenant_management'></a>
```cs
var partitions = host.Services
    .GetRequiredService<IConjoinedTenantPartitions<ConjoinedTenancy.ConjoinedItemsDbContext>>();

// Each tenant gets its own physical partition
await partitions.AddTenantAsync("tenant1");

// Or share one partition between small tenants ("bucketing") by registering
// them against the same suffix -- requires AllowPartitionSharing above.
// Members can be added one at a time as tenants onboard; the bucket is
// resolved from storage, so they land in the same physical partition
await partitions.AddTenantAsync("small-tenant-a", "shared_bucket");
await partitions.AddTenantAsync("small-tenant-b", "shared_bucket");

// Dropping a tenant's partition removes its rows
await partitions.DropTenantAsync("tenant1", deleteData: true);
```
<sup><a href='https://github.com/JasperFx/wolverine/blob/main/src/Persistence/EfCoreTests.MultiTenancy/MultiTenancyDocumentationSamples.cs#L308-L324' title='Snippet source file'>snippet source</a> | <a href='#snippet-sample_conjoined_partitioning_tenant_management' title='Start of snippet'>anchor</a></sup>
<!-- endSnippet -->

Note that with partitioning enabled, a tenant's partition must exist before rows can be written for that tenant.

### Partitioned Sagas <Badge type="tip" text="6.49" />

`ITenanted` saga tables are partitioned like any other entity table, with one difference in the EF model. An
ordinary entity's id is store-generated and cannot collide across tenants, so its composite key can live in
the database alone. A saga's id is **assigned by your application** -- a natural key, an imported id, a
per-tenant sequence -- so two tenants choosing the same saga id is an ordinary occurrence rather than an abuse.
A composite key that existed only in the database would let those two sagas collide silently, so a partitioned
saga gets a real composite key in the EF model: whatever key you declared, with `TenantId` appended.

What that means in practice:

* Two tenants can use the same saga id and get two independent sagas. Each tenant's messages only ever reach
  its own saga, and a saga is never visible to another tenant.
* Your handlers do not change. The saga id a message carries is still the saga id; Wolverine supplies the
  tenant from the message's tenant id when it loads the saga, and stamps it when the saga is first stored.
* If you load a saga yourself through the `DbContext`, `FindAsync()` now takes two key values, in the order
  `(id, tenantId)`.

### Enabling Partitioning on an Existing Table <Badge type="tip" text="6.49" />

Neither PostgreSQL nor SQL Server can convert a plain table into a partitioned one in place, so switching
`PartitionPerTenant()` on for a `DbContext` that already has tables is a migration, not a flag. Wolverine
handles the two cases differently:

* A plain table with **no rows** is dropped and recreated partitioned by the Wolverine-managed migration at
  startup, with a log entry saying so.
* A plain table **with rows** makes the startup migration -- and `AddTenantAsync()` /
  `MigrateTenantPartitionsAsync()` -- fail with `UnpartitionedTenantTableException`, naming each table, its row
  count and the tenants its rows belong to. Wolverine will not rebuild a table holding data as a side effect of
  starting up or of registering a tenant.

To migrate a table with data, start the application without the startup migration (or run the following from a
console or a one-off command) and ask `IConjoinedTenantPartitions<TDbContext>` to rebuild it:

<!-- snippet: sample_conjoined_partitioning_rebuild_existing_tables -->
<a id='snippet-sample_conjoined_partitioning_rebuild_existing_tables'></a>
```cs
var partitions = host.Services
    .GetRequiredService<IConjoinedTenantPartitions<ConjoinedTenancy.ConjoinedItemsDbContext>>();

// Which managed tables exist as plain, unpartitioned tables, with their row
// counts and the tenant ids found in their rows
var plain = await partitions.FindUnpartitionedTablesAsync();

// Rebuild each of them as a partitioned table, keeping every row: register
// the tenants found in the rows, then -- in one transaction per table -- copy
// the rows aside, drop the table, recreate it partitioned, reload the rows,
// and drop the copy. Run this while nothing is writing to those tables
var rebuilt = await partitions.RebuildUnpartitionedTablesAsync();

// Or take the DDL that would run, review it, and apply it yourself
var script = await partitions.WriteRebuildScriptAsync();
```
<sup><a href='https://github.com/JasperFx/wolverine/blob/main/src/Persistence/EfCoreTests.MultiTenancy/MultiTenancyDocumentationSamples.cs#L374-L392' title='Snippet source file'>snippet source</a> | <a href='#snippet-sample_conjoined_partitioning_rebuild_existing_tables' title='Start of snippet'>anchor</a></sup>
<!-- endSnippet -->

Every tenant id found in the rows is registered first, through the same path as `AddTenantAsync()`, so the
rebuilt table has a partition for every row to land in. The rebuild itself runs as one transaction per table,
and refuses to drop the copy if the reloaded row count does not match. On SQL Server the rebuilt table gains the
`tenant_ordinal` column, filled from the ordinal registry on the way back in. Foreign keys from *other* tables
to the table being rebuilt are not carried across; drop and recreate those yourself around the rebuild.

### Tenant Bucketing <Badge type="tip" text="6.24" />

Giving every tenant its own physical partition stops scaling somewhere -- SQL Server caps a table at 15,000
partitions, and long before that a few thousand nearly-empty partitions cost more in planning time than they
save in scans. *Bucketing* is the escape hatch: register several small tenants against the same partition
suffix and they share one physical partition, while large tenants keep theirs to themselves.

Bucketing is opt-in. Set `AllowPartitionSharing` on the partitioning options, then pass the same suffix for
every member of a bucket:

```cs
tenancy => tenancy.PartitionPerTenant(p => p.AllowPartitionSharing = true);

// ...

// big tenants keep a partition each
await partitions.AddTenantAsync("enterprise-customer");

// small ones share -- registered together, or one at a time as they sign up
await partitions.AddTenantAsync("small-tenant-a", "shared_bucket");
await partitions.AddTenantAsync("small-tenant-b", "shared_bucket");
```

Members can be registered together or in completely separate calls; the bucket is resolved from storage, so
a tenant onboarding a release later still lands in the partition its bucket already owns.

Dropping one member of a bucket removes only that tenant's rows -- the remaining members keep the partition and
their data. The partition itself is released only when its last member is dropped.

::: warning
`AllowPartitionSharing` is off by default, and passing a shared suffix without it fails fast rather than
quietly giving each tenant its own partition. Leave it off unless you actually want tenants sharing storage:
a shared partition means partition pruning no longer isolates those tenants from each other, and a
partition-level operation touches every member.
:::

::: tip
Bucketing required Weasel 9.20.0 (`JasperFx/weasel#391`). On earlier versions a shared suffix did not
actually produce a shared partition on either engine -- see [GH-3683](https://github.com/JasperFx/wolverine/issues/3683).
:::

### Partition Status Reporting <Badge type="tip" text="6.24" />

Partition DDL is applied one table at a time with failures isolated, so a batch registration can partially
succeed -- one table's DDL failing does not roll back the tables that already reconciled. Every add returns a
`TenantPartitionResult` reporting the outcome per table, so callers can surface partial failures instead of
inferring success from the absence of an exception:

<!-- snippet: sample_conjoined_partitioning_status_reporting -->
<a id='snippet-sample_conjoined_partitioning_status_reporting'></a>
```cs
// Partition DDL is applied per table with failures isolated, so a batch
// can partially succeed -- check the result rather than relying on the
// absence of an exception
var result = await partitions.AddTenantsAsync(new Dictionary<string, string?>
{
    ["tenant2"] = null,
    ["tenant3"] = null
});

if (!result.Succeeded)
{
    foreach (var table in result.Failures)
    {
        Console.WriteLine($"{table.TableName} => {table.Status}");
    }
}
```
<sup><a href='https://github.com/JasperFx/wolverine/blob/main/src/Persistence/EfCoreTests.MultiTenancy/MultiTenancyDocumentationSamples.cs#L326-L343' title='Snippet source file'>snippet source</a> | <a href='#snippet-sample_conjoined_partitioning_status_reporting' title='Start of snippet'>anchor</a></sup>
<!-- endSnippet -->

On SQL Server the result also carries the `tenant_id -> ordinal` map that was assigned. On PostgreSQL, which
partitions by list on the tenant id itself, `Ordinals` is empty.

Tenant onboarding through `IDynamicTenantSource<string>` has nowhere to hand back per-table statuses, so a
partial failure there throws `TenantPartitionException` -- carrying the same `Failures` collection -- rather than
registering a tenant whose partitions were never created and letting it fail at its first write.

### Back-filling a Table That Joins Late <Badge type="tip" text="6.24" />

Routine migration deltas deliberately leave Weasel-managed partitions alone, so a table that joins an existing
managed set -- a newly deployed service, or a newly mapped `ITenanted` entity -- has **no partition for any tenant
registered before that table existed**. `MigrateTenantPartitionsAsync()` reconciles every partitioned table
against the full registered tenant set:

<!-- snippet: sample_conjoined_partitioning_back_fill -->
<a id='snippet-sample_conjoined_partitioning_back_fill'></a>
```cs
// Back-fill: reconcile every partitioned table against the full registered
// tenant set. Needed when a table joins an existing managed set -- a newly
// deployed service, or a newly mapped ITenanted entity -- because routine
// migrations deliberately leave managed partitions alone, so the new table
// would have no partition for any tenant registered before it existed
var backFill = await partitions.MigrateTenantPartitionsAsync();
Console.WriteLine($"Back-fill reconciled {backFill.Tables.Count} table(s)");
```
<sup><a href='https://github.com/JasperFx/wolverine/blob/main/src/Persistence/EfCoreTests.MultiTenancy/MultiTenancyDocumentationSamples.cs#L345-L353' title='Snippet source file'>snippet source</a> | <a href='#snippet-sample_conjoined_partitioning_back_fill' title='Start of snippet'>anchor</a></sup>
<!-- endSnippet -->

The back-fill is a reconcile rather than a one-shot, so it is safe to run on every deploy. It also repairs a
partitioned table that is missing a partition for an already-registered tenant.

### The Tenant Registry <Badge type="tip" text="6.21" />

Conjoined registrations keep an authoritative tenant list in the `wolverine_tenants` table in the durability schema -- 
the same table Wolverine's master-table tenancy uses, with an empty connection string marking a shared-database tenant.
The registry is exposed through JasperFx's `IDynamicTenantSource<string>`, which is also what lights up tenant
management from [CritterWatch](https://critterwatch.io):

<!-- snippet: sample_conjoined_tenant_registry -->
<a id='snippet-sample_conjoined_tenant_registry'></a>
```cs
var tenants = host.Services.GetRequiredService<IDynamicTenantSource<string>>();

// Registers the tenant in wolverine_tenants (and creates its
// partitions when partitioning is enabled)
await tenants.AddTenantAsync("tenant1", CancellationToken.None);

// Soft delete: the tenant's data stays, but writes are rejected
await tenants.DisableTenantAsync("tenant1");
await tenants.EnableTenantAsync("tenant1");

// Hard delete: registry record removed; with partitioning enabled the
// tenant's partition is dropped along with its rows
await tenants.RemoveTenantAsync("tenant1");
```
<sup><a href='https://github.com/JasperFx/wolverine/blob/main/src/Persistence/EfCoreTests.MultiTenancy/MultiTenancyDocumentationSamples.cs#L355-L369' title='Snippet source file'>snippet source</a> | <a href='#snippet-sample_conjoined_tenant_registry' title='Start of snippet'>anchor</a></sup>
<!-- endSnippet -->

Disabled tenants are rejected at `SaveChanges` time with `UnknownTenantIdException`. Removing a tenant deletes its
registry record, and -- when partitioning is enabled -- drops the tenant's partition *including its rows*.
