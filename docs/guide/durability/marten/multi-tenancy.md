# Multi-Tenancy and Marten

::: tip
For a holistic overview of multi-tenancy across all of Wolverine, see the [Multi-Tenancy Tutorial](/tutorials/multi-tenancy).
:::

Wolverine.Marten fully supports Marten multi-tenancy features. Both ["conjoined" multi-tenanted documents](https://martendb.io/documents/multi-tenancy.html) and full blown
[multi-tenancy through separate databases](https://martendb.io/configuration/multitenancy.html).

Some important facts to know:

* Wolverine.Marten's transactional middleware is able to respect the [tenant id from Wolverine](/guide/handlers/multi-tenancy) in resolving an `IDocumentSession`
* If using a database per tenant(s) strategy with Marten, Wolverine.Marten is able to create separate message storage tables in each tenant Postgresql database
* With the strategy above though, you'll need a "master" PostgreSQL database for tenant neutral operations as well
* The durability agent is happily able to work against both the master and all of the tenant databases for reliable messaging

## Database per Tenant

::: info
All of these samples are taken from the [MultiTenantedTodoService sample project](https://github.com/JasperFx/CritterStackSamples/tree/main/MultiTenantedTodoService) in the CritterStackSamples repository.
:::

To get started using Wolverine with Marten's database per tenant strategy, configure Marten multi-tenancy as you normally
would, but you also need to specify a "master" database connection string for Wolverine as well as shown below:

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
<sup><a href='https://github.com/JasperFx/wolverine/blob/main/src/Samples/DocumentationSamples/MultiTenantedTodoService/Program.cs#L33-L67' title='Snippet source file'>snippet source</a> | <a href='#snippet-sample_configuring_wolverine_for_marten_multi_tenancy' title='Start of snippet'>anchor</a></sup>
<!-- endSnippet -->

And you'll probably want this as well to make sure the message storage is in all the databases upfront:

<!-- snippet: sample_add_resource_setup_on_startup -->
<a id='snippet-sample_add_resource_setup_on_startup'></a>
```cs
builder.Services.AddResourceSetupOnStartup();
```
<sup><a href='https://github.com/JasperFx/wolverine/blob/main/src/Samples/DocumentationSamples/MultiTenantedTodoService/Program.cs#L69-L72' title='Snippet source file'>snippet source</a> | <a href='#snippet-sample_add_resource_setup_on_startup' title='Start of snippet'>anchor</a></sup>
<!-- endSnippet -->

Lastly, this is the Wolverine set up:

<!-- snippet: sample_wolverine_setup_for_marten_multitenancy -->
<a id='snippet-sample_wolverine_setup_for_marten_multitenancy'></a>
```cs
// Wolverine usage is required for WolverineFx.Http
builder.Host.UseWolverine(opts =>
{
    // This middleware will apply to the HTTP
    // endpoints as well
    opts.Policies.AutoApplyTransactions();

    // Setting up the outbox on all locally handled
    // background tasks
    opts.Policies.UseDurableLocalQueues();
});
```
<sup><a href='https://github.com/JasperFx/wolverine/blob/main/src/Samples/DocumentationSamples/MultiTenantedTodoService/Program.cs#L80-L93' title='Snippet source file'>snippet source</a> | <a href='#snippet-sample_wolverine_setup_for_marten_multitenancy' title='Start of snippet'>anchor</a></sup>
<!-- endSnippet -->

From there, you should be completely ready to use Marten + Wolverine with usages like this:

<!-- snippet: sample_invoke_for_tenant -->
<a id='snippet-sample_invoke_for_tenant'></a>
```cs
// While this is still valid....
[WolverineDelete("/todoitems/{tenant}/{id}/longhand")]
public static async Task Delete(
    string tenant,
    Guid id,
    IMessageBus bus)
{
    // Invoke inline for the specified tenant
    await bus.InvokeForTenantAsync(tenant, new DeleteTodo(id));
}

// Wolverine.HTTP detects the tenant id itself, so
// this short hand works without the extra jump through
// "Wolverine as Mediator"
[WolverineDelete("/todoitems/{tenant}/{id}")]
public static IStorageAction<Todo> Delete([Entity] Todo todo)
{
    // Just say this document is to be deleted,
    // and Wolverine middleware takes care of the rest
    // including the multi-tenancy detection
    return Storage.Delete(todo);
}
```
<sup><a href='https://github.com/JasperFx/wolverine/blob/main/src/Samples/DocumentationSamples/MultiTenantedTodoService/TodoEndpoints.cs#L60-L84' title='Snippet source file'>snippet source</a> | <a href='#snippet-sample_invoke_for_tenant' title='Start of snippet'>anchor</a></sup>
<!-- endSnippet -->


### Rotating Credentials on the Master Database <Badge type="tip" text="7.1" /> {#rotating-credentials-on-the-master-database}

When Wolverine builds the master message database's data source from `MainDatabaseConnectionString`, `ConfigureDataSource`
runs on its `NpgsqlDataSourceBuilder` first. Use it for credentials that rotate, such as Entra ID or AWS IAM tokens.
The tenant databases' data sources belong to Marten's tenancy, so configure those in Marten. A `MasterDataSource` you
supply yourself is used as it is.

<!-- snippet: sample_marten_master_database_credential_callback -->
<a id='snippet-sample_marten_master_database_credential_callback'></a>
```cs
m.ConfigureDataSource = builder =>
{
    Interlocked.Increment(ref configured);
    builder.UsePeriodicPasswordProvider((_, _) =>
    {
        Interlocked.Increment(ref passwordRequests);
        return ValueTask.FromResult(password);
    }, 5.Minutes(), 1.Seconds());
};
```
<sup><a href='https://github.com/JasperFx/wolverine/blob/main/src/Persistence/MartenTests/MultiTenancy/master_database_credential_callback_6397.cs#L61-L71' title='Snippet source file'>snippet source</a> | <a href='#snippet-sample_marten_master_database_credential_callback' title='Start of snippet'>anchor</a></sup>
<!-- endSnippet -->

`AncillaryMartenIntegration` has the same `ConfigureDataSource` for an ancillary store's `MainConnectionString`. See
[rotating credentials](/guide/durability/postgresql#rotating-credentials-on-connections) for the PostgreSQL message store.

## Conjoined Multi-Tenancy

First, let's try just "conjoined" multi-tenancy where there's still just one database for Marten. From the tests, here's
a simple Marten persisted document that requires the "conjoined" tenancy model, and a command/handler combination for 
inserting new documents with Marten:

<!-- snippet: sample_conjoined_multi_tenancy_sample_code -->
<a id='snippet-sample_conjoined_multi_tenancy_sample_code'></a>
```cs
// Implementing Marten's ITenanted interface
// also makes Marten treat this document type as
// having "conjoined" multi-tenancy
public class TenantedDocument : ITenanted
{
    public Guid Id { get; init; }

    public string? TenantId { get; set; }
    public string Location { get; set; } = null!;
}

// A command to create a new document that's multi-tenanted
public record CreateTenantDocument(Guid Id, string Location);

// A message handler to create a new document. Notice there's
// absolutely NO code related to a tenant id, but yet it's
// fully respecting multi-tenancy here in a second
public static class CreateTenantDocumentHandler
{
    public static IMartenOp Handle(CreateTenantDocument command)
    {
        return MartenOps.Insert(new TenantedDocument{Id = command.Id, Location = command.Location});
    }
}
```
<sup><a href='https://github.com/JasperFx/wolverine/blob/main/src/Persistence/MartenTests/MultiTenancy/conjoined_tenancy.cs#L87-L113' title='Snippet source file'>snippet source</a> | <a href='#snippet-sample_conjoined_multi_tenancy_sample_code' title='Start of snippet'>anchor</a></sup>
<!-- endSnippet -->

For completeness, here's the Wolverine and Marten bootstrapping:

<!-- snippet: sample_setup_with_conjoined_tenancy -->
<a id='snippet-sample_setup_with_conjoined_tenancy'></a>
```cs
_host = await Host.CreateDefaultBuilder()
    .UseWolverine(opts =>
    {
        opts.Discovery.DisableConventionalDiscovery().IncludeType(typeof(CreateTenantDocumentHandler));
        opts.Durability.Mode = DurabilityMode.Solo;
        opts.Services.AddMarten(Servers.PostgresConnectionString)
            .IntegrateWithWolverine()
            .UseLightweightSessions();

        opts.Policies.AutoApplyTransactions();

    }).StartAsync();
```
<sup><a href='https://github.com/JasperFx/wolverine/blob/main/src/Persistence/MartenTests/MultiTenancy/conjoined_tenancy.cs#L19-L33' title='Snippet source file'>snippet source</a> | <a href='#snippet-sample_setup_with_conjoined_tenancy' title='Start of snippet'>anchor</a></sup>
<!-- endSnippet -->

and after that, the calls to `InvokeForTenantAsync()` "just work" as you can see if you squint hard enough reading this test:

<!-- snippet: sample_using_conjoined_tenancy -->
<a id='snippet-sample_using_conjoined_tenancy'></a>
```cs
[Fact]
public async Task execute_with_tenancy()
{
    var id = Guid.NewGuid();

    await _host.ExecuteAndWaitAsync(c =>
        c.InvokeForTenantAsync("one", new CreateTenantDocument(id, "Andor")));

    await _host.ExecuteAndWaitAsync(c =>
        c.InvokeForTenantAsync("two", new CreateTenantDocument(id, "Tear")));

    await _host.ExecuteAndWaitAsync(c =>
        c.InvokeForTenantAsync("three", new CreateTenantDocument(id, "Illian")));

    var store = _host.Services.GetRequiredService<IDocumentStore>();

    // Check the first tenant
    using (var session = store.LightweightSession("one"))
    {
        var document = await session.LoadAsync<TenantedDocument>(id, TestContext.Current.CancellationToken);
        document!.Location.ShouldBe("Andor");
    }

    // Check the second tenant
    using (var session = store.LightweightSession("two"))
    {
        var document = await session.LoadAsync<TenantedDocument>(id, TestContext.Current.CancellationToken);
        document!.Location.ShouldBe("Tear");
    }

    // Check the third tenant
    using (var session = store.LightweightSession("three"))
    {
        var document = await session.LoadAsync<TenantedDocument>(id, TestContext.Current.CancellationToken);
        document!.Location.ShouldBe("Illian");
    }
}
```
<sup><a href='https://github.com/JasperFx/wolverine/blob/main/src/Persistence/MartenTests/MultiTenancy/conjoined_tenancy.cs#L45-L84' title='Snippet source file'>snippet source</a> | <a href='#snippet-sample_using_conjoined_tenancy' title='Start of snippet'>anchor</a></sup>
<!-- endSnippet -->





