# Marten as Inbox

On the flip side of using Wolverine's "outbox" support for outgoing messages, you can also choose to use the same message persistence for incoming messages such that
incoming messages are first persisted to the application's underlying Postgresql database before being processed. While
you *could* use this with external message brokers like Rabbit MQ, it's more likely this will be valuable for Wolverine's [local queues](/guide/messaging/transports/local).

Back to the sample Marten + Wolverine integration from this page:

<!-- snippet: sample_integrating_wolverine_with_marten -->
<a id='snippet-sample_integrating_wolverine_with_marten'></a>
```cs
var builder = WebApplication.CreateBuilder(args);
builder.Host.ApplyJasperFxExtensions();

builder.Services.AddMarten(opts =>
    {
        opts.Connection(Servers.PostgresConnectionString);
        opts.DatabaseSchemaName = "chaos2";
    })
    .IntegrateWithWolverine();

builder.Host.UseWolverine(opts =>
{
    opts.Policies.OnAnyException().RetryWithCooldown(50.Milliseconds(), 100.Milliseconds(), 250.Milliseconds());

    opts.Services.AddScoped<IMessageRecordRepository, MartenMessageRecordRepository>();

    opts.Policies.DisableConventionalLocalRouting();
    opts.UseRabbitMq().AutoProvision();

    opts.Policies.UseDurableInboxOnAllListeners();
    opts.Policies.UseDurableOutboxOnAllSendingEndpoints();

    opts.ListenToRabbitQueue("chaos2");
    opts.PublishAllMessages().ToRabbitQueue("chaos2");

    opts.Policies.AutoApplyTransactions();
});
```
<sup><a href='https://github.com/JasperFx/wolverine/blob/main/src/Samples/ChaosSender/Program.cs#L13-L43' title='Snippet source file'>snippet source</a> | <a href='#snippet-sample_integrating_wolverine_with_marten' title='Start of snippet'>anchor</a></sup>
<a id='snippet-sample_integrating_wolverine_with_marten-1'></a>
```cs
var builder = WebApplication.CreateBuilder(args);

var connectionString = builder.Configuration.GetConnectionString("postgres")
                       ?? throw new InvalidOperationException("No ConnectionStrings:postgres configured");

builder.Services.AddMarten(opts =>
    {
        opts.Connection(connectionString);
        opts.DatabaseSchemaName = "orders";

        // Create the web_api_with_marten database itself if it isn't there yet
        opts.CreateDatabasesForTenants(c =>
            c.MaintenanceDatabase(new NpgsqlConnectionStringBuilder(connectionString) { Database = "postgres" }.ConnectionString)
                .ForTenant()
                .CheckAgainstPgDatabase());
    })
    // Optionally add Marten/Postgresql integration
    // with Wolverine's outbox
    .IntegrateWithWolverine()

    // You can also place the Wolverine database objects
    // into a different database schema, in this case
    // named "wolverine_messages"
    //.IntegrateWithWolverine(x => x.MessageStorageSchemaName = "wolverine_messages")

    // Build the schema (Marten's and Wolverine's tables) when the application starts
    .ApplyAllDatabaseChangesOnStartup();

builder.Host.UseWolverine(opts =>
{
    // I've added persistent inbox
    // behavior to the "important"
    // local queue
    opts.LocalQueue("important")
        .UseDurableInbox();

    // ...and OrderCreated is important
    opts.PublishMessage<OrderCreated>()
        .ToLocalQueue("important");
});
```
<sup><a href='https://github.com/JasperFx/wolverine/blob/main/src/Samples/DocumentationSamples/WebApiWithMarten/Program.cs#L23-L65' title='Snippet source file'>snippet source</a> | <a href='#snippet-sample_integrating_wolverine_with_marten-1' title='Start of snippet'>anchor</a></sup>
<!-- endSnippet -->

The full sample is [WebApiWithMarten](https://github.com/JasperFx/CritterStackSamples/tree/main/WebApiWithMarten) in the CritterStackSamples repository.

But this time, focus on the Wolverine configuration of the local queue named "important." By marking this local queue as persistent, any messages sent to this queue
in memory are first persisted to the underlying Postgresql database, and deleted when the message is successfully processed. This allows Wolverine to grant a stronger
delivery guarantee to local messages and even allow messages to be processed if the current application node fails before the message is processed.

::: tip
For a more efficient integration with ASP.Net Core, [Wolverine.HTTP](/guide/http/) lets you write HTTP endpoints that use
Marten and Wolverine's outbox directly, and `MapPostToWolverine<T>()` maps a Minimal API route straight to a Wolverine
message handler. See [Optimized Minimal API Integration](/guide/http/mediator#optimized-minimal-api-integration) and
[Integration with Marten](/guide/http/marten).
:::

Or finally, it's less code to opt into Wolverine's outbox by delegating to the [command bus](/tutorials/mediator) functionality as in this sample [Minimal API](https://docs.microsoft.com/en-us/aspnet/core/fundamentals/minimal-apis) usage:

<!-- snippet: sample_delegate_to_command_bus_from_minimal_api -->
<a id='snippet-sample_delegate_to_command_bus_from_minimal_api'></a>
```cs
// Delegate directly to Wolverine commands. app.MapPostToWolverine<CreateOrder>("/orders/create")
// from Wolverine.Http does the same with a little less overhead
app.MapPost("/orders/create", (CreateOrder command, IMessageBus bus)
    => bus.InvokeAsync(command));
```
<sup><a href='https://github.com/JasperFx/wolverine/blob/main/src/Samples/DocumentationSamples/WebApiWithMarten/Program.cs#L77-L83' title='Snippet source file'>snippet source</a> | <a href='#snippet-sample_delegate_to_command_bus_from_minimal_api' title='Start of snippet'>anchor</a></sup>
<!-- endSnippet -->
