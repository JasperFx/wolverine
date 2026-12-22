# Wolverine as Mediator

::: tip
The Items application built on this page, with EF Core and SQL Server, is also available as a complete project with tests that
you can clone and run: the [InMemoryMediator sample](https://github.com/JasperFx/CritterStackSamples/tree/main/InMemoryMediator).
:::

The [Mediator pattern](https://en.wikipedia.org/wiki/Mediator_pattern) keeps the mechanics of HTTP request handling away from
your application's business logic. In .NET that usually means an MVC controller or Minimal API route that hands a message to
a mediator tool, and a separate handler that does the work. It wasn't the original motivation of the project, but Wolverine
can be used as a full-featured mediator tool.

:::tip
For ASP.Net Core work, we highly recommend using Wolverine.HTTP to be able to write simpler code than consuming Wolverine
as a "mediator" if you can, but we fully realize that it might be much easier to use "Wolverine as MediatR" as an intermediate
step or within other outward facing frameworks like Hot Chocolate (GraphQL) where the Wolverine execution pipeline would be valuable.
:::

## Should You Use a Mediator at All?

For a new web service, we recommend [Wolverine.HTTP](/guide/http/) instead. The endpoint method *is* the handler, so there's no
mediator in the middle and less code to write. You'll see [both side by side](#the-same-work-three-ways) below.

A mediator is still a good fit when:

* **You're converting a legacy system** with deep usage of MVC Core or Minimal API. You can move the business logic into
  Wolverine handlers one route at a time, and leave the routes, filters and model binding alone until you're ready.
* **The same message arrives in more than one way**, for example from an HTTP request and from a message broker. With
  Wolverine.HTTP, you can also skip the mediator here and use
  [one method as both the HTTP endpoint and the message handler](/tutorials/http-and-messaging).
* **Your team just prefers** to keep handlers underneath Minimal API or MVC Core. Wolverine.HTTP has
  [optimized Minimal API helpers](/guide/http/mediator#optimized-minimal-api-integration) for exactly that.
* **Within GraphQL mutations**

::: tip Converting an existing application
The [JasperFx AI Skills](https://ai-skills.jasperfx.net) are a commercial product that teaches your AI coding agent how to do
these conversions. There are skills for moving from
[MVC Core](https://ai-skills.jasperfx.net/skills/wolverine-converting-from-mvc-core),
[Minimal API](https://ai-skills.jasperfx.net/skills/wolverine-converting-from-minimal-api) and
[MediatR](https://ai-skills.jasperfx.net/skills/wolverine-converting-from-mediatr).

To do it by hand, see [Migrating from MVC Controllers](/tutorials/from-mvc),
[Migrating from Minimal APIs](/tutorials/from-minimal-api) and [Wolverine for MediatR Users](/introduction/from-mediatr).
:::

## A Plain Mediator

Let's start with no database and no messaging. In a project made with `dotnet new webapi`, add Wolverine:

```bash
dotnet add package WolverineFx
dotnet add package WolverineFx.RuntimeCompilation
```

Next, write a message, a response, and a handler:

<!-- snippet: sample_plain_mediator_handler -->
<a id='snippet-sample_plain_mediator_handler'></a>
```cs
public record GetShippingQuote(string PostalCode, decimal WeightInKilograms);

public record ShippingQuote(string PostalCode, decimal Price);

public static class GetShippingQuoteHandler
{
    public static ShippingQuote Handle(GetShippingQuote query)
    {
        var price = 5m + query.WeightInKilograms * 1.25m;
        return new ShippingQuote(query.PostalCode, price);
    }
}
```
<sup><a href='https://github.com/JasperFx/wolverine/blob/main/src/Samples/TutorialSamples/InMemoryMediator/PlainMediator.cs#L9-L22' title='Snippet source file'>snippet source</a> | <a href='#snippet-sample_plain_mediator_handler' title='Start of snippet'>anchor</a></sup>
<!-- endSnippet -->

As long as the handler class is public and in the main application assembly, Wolverine
finds it by its naming conventions. There's no interface to implement and no IoC registration to add.

::: tip Handlers in other assemblies
Your handlers don't all have to live in the main application assembly. Wolverine can discover handlers in **any other assembly** too.
Either call `opts.Discovery.IncludeAssembly()` inside of `UseWolverine()`, or mark the other assembly with the
`[assembly: WolverineModule]` attribute. See [Message Handler Discovery](/guide/handlers/discovery#assembly-discovery) for
the details, the naming conventions, and how to troubleshoot a handler that isn't found.
:::

Now for the application itself:

<!-- snippet: sample_plain_mediator_program -->
<a id='snippet-sample_plain_mediator_program'></a>
```cs
var builder = WebApplication.CreateBuilder(args);

builder.Host.UseWolverine(opts =>
{
    // This application only calls InvokeAsync(), so turn off
    // everything that's only there for asynchronous messaging
    opts.Durability.Mode = DurabilityMode.MediatorOnly;
});

var app = builder.Build();

app.MapPost("/shipping/quote", (GetShippingQuote query, IMessageBus bus)
    => bus.InvokeAsync<ShippingQuote>(query));

// Adds Wolverine's command line tools, including "codegen write"
return await app.RunJasperFxCommands(args);
```
<sup><a href='https://github.com/JasperFx/wolverine/blob/main/src/Samples/TutorialSamples/InMemoryMediator/PlainMediator.cs#L28-L45' title='Snippet source file'>snippet source</a> | <a href='#snippet-sample_plain_mediator_program' title='Start of snippet'>anchor</a></sup>
<!-- endSnippet -->

`InvokeAsync<ShippingQuote>(query)` finds the handler for `GetShippingQuote`, runs it right there inside the HTTP request along
with any [Wolverine middleware](/guide/handlers/middleware), and returns the handler's `ShippingQuote`.

::: warning
Ask for the type that the handler really returns. If the handler never returns the `T` in `InvokeAsync<T>()`, it still runs, but
you get back `null` (or the default value) instead of an exception.
:::

::: warning Deploying to production
Since Wolverine 7.0, an application running outside the `Development` environment expects its handler code to be generated ahead of
time, and fails at startup with a [`MissingPreBuiltTypesException`](/errors/missing-pre-built-types-exception) if it wasn't.
Run `dotnet run -- codegen write` as part of your build. See [Working with Code Generation](/guide/codegen) for the details and
the other options.
:::

### What MediatorOnly Turns Off

Out of the box, Wolverine is ready for asynchronous messaging, and that needs stateful background processing.
`DurabilityMode.MediatorOnly` turns all of that off. It also means that **your application can't publish messages**, not even
to a local queue:

* `PublishAsync()` and `SendAsync()` throw an `InvalidOperationException`
* So does `InvokeAsync()`, if the handler returns a [cascading message](/guide/handlers/cascading) that isn't the response you
  asked for

Use this mode when every handler just does its work and returns a response. As soon as you want to publish an event, remove that line.

## Adding a Database and Events

Let's say that your system creates and tracks *Items* of some sort. We need an HTTP endpoint that creates and persists a new `Item`,
and also publishes an `ItemCreated` event to anyone who's interested. We'll use:

* Minimal API for the HTTP routes
* Wolverine as the mediator
* [EF Core](/guide/durability/efcore/) for persistence
* SQL Server as the database, including [Wolverine's message storage](/guide/durability/sqlserver)

That takes two more packages:

```bash
dotnet add package WolverineFx.EntityFrameworkCore
dotnet add package WolverineFx.SqlServer
```

This application publishes events, so there's no `MediatorOnly` in its configuration:

<!-- snippet: sample_inmediatorprogram -->
<a id='snippet-sample_inmediatorprogram'></a>
```cs
var builder = WebApplication.CreateBuilder(args);

var connectionString = builder.Configuration.GetConnectionString("sqlserver")
                       ?? throw new InvalidOperationException("No ConnectionStrings:sqlserver configured");

builder.Host.UseWolverine(opts =>
{
    // Stores Wolverine's outbox in the same database as the items
    opts.PersistMessagesWithSqlServer(connectionString);

    // Lets Wolverine use a DbContext inside its transactional middleware
    opts.UseEntityFrameworkCoreTransactions();

    // Wolverine builds the tables for the DbContexts' models at startup too
    opts.UseEntityFrameworkCoreWolverineManagedMigrations();

    // Every handler that uses a DbContext (or returns an EF Core storage action)
    // runs in a transaction with Wolverine's outbox. No [Transactional] needed
    opts.Policies.AutoApplyTransactions();
});

// Register the EF Core DbContext
builder.Services.AddDbContext<ItemsDbContext>(
    x => x.UseSqlServer(connectionString),

    // This is weirdly important! Using Singleton scoping
    // of the options allows Wolverine to significantly
    // optimize the runtime pipeline of the handlers that
    // use this DbContext type
    optionsLifetime: ServiceLifetime.Singleton);
```
<sup><a href='https://github.com/JasperFx/wolverine/blob/main/src/Samples/TutorialSamples/InMemoryMediator/Program.cs#L39-L70' title='Snippet source file'>snippet source</a> | <a href='#snippet-sample_inmediatorprogram' title='Start of snippet'>anchor</a></sup>
<!-- endSnippet -->

The handler for `CreateItemCommand` looks like this:

<!-- snippet: sample_inmemorymediator_items -->
<a id='snippet-sample_inmemorymediator_items'></a>
```cs
public static class ItemHandler
{
    // A pure function: it takes the message and says what should happen.
    // Wolverine's EF Core middleware (AutoApplyTransactions() in Program.cs)
    // saves the new Item, and sends the ItemCreated event through the outbox
    // when the transaction commits
    public static (ItemCreated, Insert<Item>) Handle(CreateItemCommand command)
    {
        // Create a new Item entity
        var item = new Item
        {
            Id = Guid.CreateVersion7(),
            Name = command.Name
        };

        // The ItemCreated event being returned is automatically
        // sent out as a "cascading" message, and the Insert<Item>
        // adds the item to the ItemsDbContext unit of work
        return (new ItemCreated(item.Id), Storage.Insert(item));
    }
}
```
<sup><a href='https://github.com/JasperFx/wolverine/blob/main/src/Samples/TutorialSamples/InMemoryMediator/CreateItem.cs#L16-L38' title='Snippet source file'>snippet source</a> | <a href='#snippet-sample_inmemorymediator_items' title='Start of snippet'>anchor</a></sup>
<!-- endSnippet -->

And here's something that listens for the event:

<!-- snippet: sample_inmemorymediator_itemcreated_handler -->
<a id='snippet-sample_inmemorymediator_itemcreated_handler'></a>
```cs
// Anybody who cares that a new Item was created
public static class ItemCreatedHandler
{
    public static void Handle(ItemCreated @event, ILogger logger)
        => logger.LogInformation("You created a new item with id {Id}", @event.Id);
}
```
<sup><a href='https://github.com/JasperFx/wolverine/blob/main/src/Samples/TutorialSamples/InMemoryMediator/CreateItem.cs#L40-L47' title='Snippet source file'>snippet source</a> | <a href='#snippet-sample_inmemorymediator_itemcreated_handler' title='Start of snippet'>anchor</a></sup>
<!-- endSnippet -->

Lastly, the Minimal API route only has to pass the command along:

<!-- snippet: sample_inmemorymediator_usewolverineasmediatorcontroller -->
<a id='snippet-sample_inmemorymediator_usewolverineasmediatorcontroller'></a>
```cs
app.MapPost("/items/create", (CreateItemCommand cmd, IMessageBus bus) => bus.InvokeAsync(cmd));
```
<sup><a href='https://github.com/JasperFx/wolverine/blob/main/src/Samples/TutorialSamples/InMemoryMediator/Program.cs#L120-L122' title='Snippet source file'>snippet source</a> | <a href='#snippet-sample_inmemorymediator_usewolverineasmediatorcontroller' title='Start of snippet'>anchor</a></sup>
<!-- endSnippet -->

The new `Item` is saved before `InvokeAsync()` returns. The `ItemCreated` event is only released after that transaction commits,
and `ItemCreatedHandler` runs in the background on a [local queue](/guide/messaging/transports/local).

### Do the Events Have to Survive a Crash?

By default, local queues only live in memory. If the process stops after the `Item` is saved but before `ItemCreatedHandler` has
run, that event is lost. That may be perfectly fine for a log message, and probably isn't for a customer's invoice.

If you can't lose the events, make the local queues durable:

<!-- snippet: sample_inmemorymediator_durable_local_queues -->
<a id='snippet-sample_inmemorymediator_durable_local_queues'></a>
```cs
opts.Policies.UseDurableLocalQueues();
```
<sup><a href='https://github.com/JasperFx/wolverine/blob/main/src/Samples/TutorialSamples/InMemoryMediator/Program.cs#L88-L90' title='Snippet source file'>snippet source</a> | <a href='#snippet-sample_inmemorymediator_durable_local_queues' title='Start of snippet'>anchor</a></sup>
<!-- endSnippet -->

Now `ItemCreated` is stored in SQL Server in the same transaction as the `Item`, and Wolverine recovers it after a crash. The cost
is extra database work for every message, so decide based on what your events are for. See
[Durable Messaging](/guide/durability/) for more.

## Getting a Response

The route above returns an empty `200 OK`. To send the `ItemCreated` back to the client, ask for it:

<!-- snippet: sample_inmemorymediator_withresponsecontroller -->
<a id='snippet-sample_inmemorymediator_withresponsecontroller'></a>
```cs
app.MapPost("/items/create-with-response", (CreateItemCommand cmd, IMessageBus bus) => bus.InvokeAsync<ItemCreated>(cmd));
```
<sup><a href='https://github.com/JasperFx/wolverine/blob/main/src/Samples/TutorialSamples/InMemoryMediator/Program.cs#L124-L126' title='Snippet source file'>snippet source</a> | <a href='#snippet-sample_inmemorymediator_withresponsecontroller' title='Start of snippet'>anchor</a></sup>
<!-- endSnippet -->

::: warning
When `ItemCreated` is the response, it is **not** also published, so `ItemCreatedHandler` doesn't run for this route. If you want both,
put the `[AlwaysPublishResponse]` attribute on the handler method. See [Request/Reply](/guide/messaging/message-bus#request-reply).
:::

## The Same Work, Three Ways

You've seen the mediator version. Here's the same work written out by hand in an MVC controller:

<!-- snippet: sample_inmemorymediator_doitallmyselfitemcontroller -->
<a id='snippet-sample_inmemorymediator_doitallmyselfitemcontroller'></a>
```cs
// This controller does all the transactional work and business
// logic all by itself
public class DoItAllMyselfItemController : ControllerBase
{
    [HttpPost("/items/by-hand")]
    public async Task Create(
        [FromBody] CreateItemCommand command,
        [FromServices] IDbContextOutbox<ItemsDbContext> outbox)
    {
        // Create a new Item entity
        var item = new Item
        {
            Id = Guid.CreateVersion7(),
            Name = command.Name
        };

        // Add the item to the current
        // DbContext unit of work
        outbox.DbContext.Items.Add(item);

        // Publish an event to anyone
        // who cares that a new Item has
        // been created
        var @event = new ItemCreated(item.Id);

        // Because the message context is enlisted in an
        // "outbox" transaction, these outgoing messages are
        // held until the ongoing transaction completes
        await outbox.SendAsync(@event);

        // Commit the unit of work, then release the
        // outgoing ItemCreated message
        await outbox.SaveChangesAndFlushMessagesAsync();
    }
}
```
<sup><a href='https://github.com/JasperFx/wolverine/blob/main/src/Samples/TutorialSamples/InMemoryMediator/DoItAllMyselfItemController.cs#L13-L49' title='Snippet source file'>snippet source</a> | <a href='#snippet-sample_inmemorymediator_doitallmyselfitemcontroller' title='Start of snippet'>anchor</a></sup>
<!-- endSnippet -->

The transaction, the outbox and the event are all your problem now, and they're mixed up with MVC Core attributes and routing.
Testing this method takes a database, or a lot of mock objects.

And here's the [Wolverine.HTTP](/guide/http/) version, which needs the `WolverineFx.Http` package, `AddWolverineHttp()` and
`MapWolverineEndpoints()`:

<!-- snippet: sample_inmemorymediator_http_endpoint -->
<a id='snippet-sample_inmemorymediator_http_endpoint'></a>
```cs
public static class ItemEndpoints
{
    // The first value in the tuple is the HTTP response, a 201 with a Location header.
    // ItemCreated is published and the Insert<Item> is saved, the same as in ItemHandler
    [WolverinePost("/items")]
    public static (CreationResponse<Guid>, ItemCreated, Insert<Item>) Post(CreateItemCommand command)
    {
        var item = new Item
        {
            Id = Guid.CreateVersion7(),
            Name = command.Name
        };

        return (
            new CreationResponse<Guid>($"/items/{item.Id}", item.Id),
            new ItemCreated(item.Id),
            Storage.Insert(item));
    }
}
```
<sup><a href='https://github.com/JasperFx/wolverine/blob/main/src/Samples/TutorialSamples/InMemoryMediator/ItemEndpoints.cs#L6-L26' title='Snippet source file'>snippet source</a> | <a href='#snippet-sample_inmemorymediator_http_endpoint' title='Start of snippet'>anchor</a></sup>
<!-- endSnippet -->

| | Controller | Mediator | Wolverine.HTTP |
|---|---|---|---|
| Transaction and outbox | By hand | Wolverine | Wolverine |
| Business logic is a pure function | No | Yes | Yes |
| [Error handling policies](#retries) | No | Yes | Yes, since 7.2 |
| [Tenant id detection](#multi-tenancy) | By hand | By hand | Wolverine |

## Testing the Handler

`ItemHandler` is a pure function, so a unit test doesn't need a database, a host or any mock objects:

<!-- snippet: sample_inmemorymediator_unit_test -->
<a id='snippet-sample_inmemorymediator_unit_test'></a>
```cs
[Fact]
public void creates_the_item_and_announces_it()
{
    var (created, insert) = ItemHandler.Handle(new CreateItemCommand("Shoes"));

    insert.Entity.Name.ShouldBe("Shoes");
    created.Id.ShouldBe(insert.Entity.Id);
}
```
<sup><a href='https://github.com/JasperFx/wolverine/blob/main/src/Samples/TutorialSamples/InMemoryMediator/ItemHandlerTests.cs#L9-L18' title='Snippet source file'>snippet source</a> | <a href='#snippet-sample_inmemorymediator_unit_test' title='Start of snippet'>anchor</a></sup>
<!-- endSnippet -->

To test the whole request, including the database and the published event, see the
[Testing a Critter Stack Application](https://jasperfx.net/tutorials/testing/) tutorial. It covers Alba for the HTTP request and Wolverine's
tracked sessions for the messages that the request publishes.

## Retries

`InvokeAsync()` applies the retry rules from Wolverine's [error handling policies](/guide/handlers/error-handling) while the caller
waits:

<!-- snippet: sample_inmemorymediator_retries -->
<a id='snippet-sample_inmemorymediator_retries'></a>
```cs
// Retry on transient database connectivity errors
opts.Policies.OnException<SqlException>()
    .RetryWithCooldown(50.Milliseconds(), 100.Milliseconds(), 250.Milliseconds());
```
<sup><a href='https://github.com/JasperFx/wolverine/blob/main/src/Samples/TutorialSamples/InMemoryMediator/Program.cs#L94-L98' title='Snippet source file'>snippet source</a> | <a href='#snippet-sample_inmemorymediator_retries' title='Start of snippet'>anchor</a></sup>
<!-- endSnippet -->

Only the "Retry" and "Retry with Cooldown" actions are applied automatically. If the retries run out, the exception is thrown to
whoever called `InvokeAsync()`. Keep the cooldowns short, because an HTTP client is waiting on them.

::: tip
You don't need a mediator to get retries anymore. Since Wolverine 7.2, these same rules apply to Wolverine.HTTP endpoints, where a
retry runs the whole request again with a new transaction. You can also set rules for just your HTTP endpoints, limit the total time
spent on retries, and choose the HTTP response for when they run out. See
[Error Policies on HTTP Endpoints](/guide/http/exception-handling#error-policies-on-http-endpoints).
:::

## Multi-Tenancy

If your system is multi-tenanted, you have to find the tenant id yourself in MVC Core or Minimal API, then pass it along with
`InvokeForTenantAsync()`:

<!-- snippet: sample_inmemorymediator_invoke_for_tenant -->
<a id='snippet-sample_inmemorymediator_invoke_for_tenant'></a>
```cs
app.MapPost("/{tenant}/items/create", (string tenant, CreateItemCommand cmd, IMessageBus bus)
    => bus.InvokeForTenantAsync(tenant, cmd));
```
<sup><a href='https://github.com/JasperFx/wolverine/blob/main/src/Samples/TutorialSamples/InMemoryMediator/TenantRoutes.cs#L14-L17' title='Snippet source file'>snippet source</a> | <a href='#snippet-sample_inmemorymediator_invoke_for_tenant' title='Start of snippet'>anchor</a></sup>
<!-- endSnippet -->

The handler doesn't change. Wolverine uses that tenant id for the handler's persistence and for any messages it publishes. There's also an
`InvokeForTenantAsync<T>()` for when you want a response.

Wolverine.HTTP can do that first part for you. Tell it once where to look, and it
[detects the tenant id](/guide/http/multi-tenancy#tenant-id-detection) on every request:

<!-- snippet: sample_inmemorymediator_http_tenant_detection -->
<a id='snippet-sample_inmemorymediator_http_tenant_detection'></a>
```cs
app.MapWolverineEndpoints(opts =>
{
    // Applies to every Wolverine.HTTP endpoint with a {tenant} route argument
    opts.TenantId.IsRouteArgumentNamed("tenant");
});
```
<sup><a href='https://github.com/JasperFx/wolverine/blob/main/src/Samples/TutorialSamples/InMemoryMediator/TenantRoutes.cs#L22-L28' title='Snippet source file'>snippet source</a> | <a href='#snippet-sample_inmemorymediator_http_tenant_detection' title='Start of snippet'>anchor</a></sup>
<!-- endSnippet -->

It can also use a claim, a header, a query string value, the sub domain name, or your own strategy. See the
[Multi-Tenancy tutorial](/tutorials/multi-tenancy) for the whole picture.

## Full Tracing for InvokeAsync

By default, `InvokeAsync()` doesn't write the detailed log messages that you get for messages from a queue or a broker.
To get the same structured logging for both:

<!-- snippet: sample_inmemorymediator_full_tracing -->
<a id='snippet-sample_inmemorymediator_full_tracing'></a>
```cs
// Write the same structured log messages for InvokeAsync()
// as for a message from a queue or a broker
opts.InvokeTracing = InvokeTracingMode.Full;
```
<sup><a href='https://github.com/JasperFx/wolverine/blob/main/src/Samples/TutorialSamples/InMemoryMediator/Program.cs#L100-L104' title='Snippet source file'>snippet source</a> | <a href='#snippet-sample_inmemorymediator_full_tracing' title='Start of snippet'>anchor</a></sup>
<!-- endSnippet -->

See [Instrumentation and Metrics](/guide/logging#full-tracing-for-invokeasync) for exactly what gets logged.

## Where to Go Next

* **Validate commands** before the handler runs with [Fluent Validation](/guide/handlers/fluent-validation) or
  [Data Annotations](/guide/handlers/dataannotations-validation).
* **Load data and stop early** with [Railway Programming](/tutorials/railway-programming).
* **Return a stream of results** with [`StreamAsync<T>()`](/guide/messaging/message-bus#streaming-responses).
* **Do the work in the background** with [`PublishAsync()`](/guide/messaging/message-bus#sending-or-publishing-messages), so the
  client doesn't have to wait for it.
