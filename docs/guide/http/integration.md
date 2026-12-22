# ASP.Net Core Integration

::: tip
WolverineFx.HTTP is an alternative to Minimal API or MVC Core for crafting HTTP service endpoints, but absolutely tries to be a good citizen within the greater
ASP.Net Core ecosystem and heavily utilizes much of the ASP.Net Core technical foundation. It is also perfectly possible to use
any mix of WolverineFx.HTTP, Minimal API, and MVC Core controllers within the same code base as you see fit.
:::

The `WolverineFx.HTTP` library extends Wolverine's runtime model to writing HTTP services with ASP.Net Core. As a quick sample, start
a new project with:

```bash
dotnet new webapi
```

Then add the `WolverineFx.HTTP` dependency with:

```bash
dotnet add package WolverineFx.HTTP
```

::: tip
The [sample project for this page is on GitHub](https://github.com/JasperFx/CritterStackSamples/tree/main/TodoWebService/TodoWebService).
:::

From there, let's jump into the application bootstrapping. Stealing the [sample "Todo" project idea from the Minimal API documentation](https://learn.microsoft.com/en-us/aspnet/core/tutorials/min-web-api?tabs=visual-studio) (and
shifting to [Marten](https://martendb.io) for persistence just out of personal preference), this is the application bootstrapping:

<!-- snippet: sample_bootstrapping_wolverine_http -->
<a id='snippet-sample_bootstrapping_wolverine_http'></a>
```cs
var builder = WebApplication.CreateBuilder(args);

var connectionString = builder.Configuration.GetConnectionString("postgres")
                       ?? throw new InvalidOperationException("No ConnectionStrings:postgres configured");

// Adding Marten for persistence
builder.Services.AddMarten(opts =>
    {
        opts.Connection(connectionString);
        opts.DatabaseSchemaName = "todo";

        // Create the todo_web_service database itself if it isn't there yet
        opts.CreateDatabasesForTenants(c =>
            c.MaintenanceDatabase(new NpgsqlConnectionStringBuilder(connectionString) { Database = "postgres" }.ConnectionString)
                .ForTenant()
                .CheckAgainstPgDatabase());
    })
    // Marten is Wolverine's transactional inbox and outbox
    .IntegrateWithWolverine()
    // Build the schema (Marten's and Wolverine's tables) when the application starts
    .ApplyAllDatabaseChangesOnStartup();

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

builder.Services.AddOpenApi();

builder.Services.AddWolverineHttp();

var app = builder.Build();

if (app.Environment.IsDevelopment())
{
    app.MapOpenApi();
}

// Let's add in Wolverine HTTP endpoints to the routing tree
app.MapWolverineEndpoints();

return await app.RunJasperFxCommands(args);
```
<sup><a href='https://github.com/JasperFx/wolverine/blob/main/src/Samples/DocumentationSamples/TodoWebService/Program.cs#L22-L73' title='Snippet source file'>snippet source</a> | <a href='#snippet-sample_bootstrapping_wolverine_http' title='Start of snippet'>anchor</a></sup>
<!-- endSnippet -->

Do note that the only things in that sample that pertain to `WolverineFx.Http` itself are the calls to `AddWolverineHttp()` and `IEndpointRouteBuilder.MapWolverineEndpoints()`.

Let's move on to "Hello, World" with a new Wolverine http endpoint from this class we'll add to the sample project:

<!-- snippet: sample_hello_world_with_wolverine_http -->
<a id='snippet-sample_hello_world_with_wolverine_http'></a>
```cs
public class HelloEndpoint
{
    [WolverineGet("/")]
    public string Get() => "Hello.";
}
```
<sup><a href='https://github.com/JasperFx/wolverine/blob/main/src/Samples/DocumentationSamples/TodoWebService/HelloEndpoint.cs#L12-L19' title='Snippet source file'>snippet source</a> | <a href='#snippet-sample_hello_world_with_wolverine_http' title='Start of snippet'>anchor</a></sup>
<!-- endSnippet -->

At application startup, WolverineFx.Http will find the `HelloEndpoint.Get()` method and treat it as a Wolverine http endpoint with
the route pattern `GET: /` specified in the `[WolverineGet]` attribute.

As you'd expect, that route will write the return value back to the HTTP response and behave as specified
by this [Alba](https://jasperfx.github.io/alba) specification:

<!-- snippet: sample_testing_hello_world_for_http -->
<a id='snippet-sample_testing_hello_world_for_http'></a>
```cs
[Fact]
public async Task hello_world()
{
    var result = await Host.Scenario(x =>
    {
        x.Get.Url("/");
        x.Header("content-type").SingleValueShouldEqual("text/plain");
    });

    var text = await result.ReadAsTextAsync();
    text.ShouldBe("Hello.");
}
```
<sup><a href='https://github.com/JasperFx/wolverine/blob/main/src/Samples/DocumentationSamples/TodoWebService/Tests/end_to_end.cs#L13-L27' title='Snippet source file'>snippet source</a> | <a href='#snippet-sample_testing_hello_world_for_http' title='Start of snippet'>anchor</a></sup>
<!-- endSnippet -->

Moving on to the actual `Todo` problem domain, let's assume we've got a class like this:

<!-- snippet: sample_todo -->
<a id='snippet-sample_todo'></a>
```cs
public class Todo
{
    public Guid Id { get; set; }
    public string? Name { get; set; }
    public bool IsComplete { get; set; }
}
```
<sup><a href='https://github.com/JasperFx/wolverine/blob/main/src/Samples/DocumentationSamples/TodoWebService/Todo.cs#L10-L18' title='Snippet source file'>snippet source</a> | <a href='#snippet-sample_todo' title='Start of snippet'>anchor</a></sup>
<!-- endSnippet -->

In a sample class called [TodoEndpoints](https://github.com/JasperFx/CritterStackSamples/blob/main/TodoWebService/TodoWebService/Todos/TodoEndpoints.cs)
let's add an HTTP service endpoint for listing all the known `Todo` documents:

<!-- snippet: sample_get_to_json -->
<a id='snippet-sample_get_to_json'></a>
```cs
[WolverineGet("/todoitems")]
public static Task<IReadOnlyList<Todo>> Get(IQuerySession session)
    => session.Query<Todo>().ToListAsync();
```
<sup><a href='https://github.com/JasperFx/wolverine/blob/main/src/Samples/DocumentationSamples/TodoWebService/TodoEndpoints.cs#L17-L22' title='Snippet source file'>snippet source</a> | <a href='#snippet-sample_get_to_json' title='Start of snippet'>anchor</a></sup>
<!-- endSnippet -->

As you'd guess, this method will serialize all the known `Todo` documents from the database into the HTTP response
and return a 200 status code. In this particular case the code is a little bit noisier than the Minimal API equivalent,
but that's okay, because you can happily use Minimal API and WolverineFx.Http together in the same project. WolverineFx.Http, however,
will shine in more complicated endpoints.

Consider this endpoint just to return the data for a single `Todo` document:

<!-- snippet: sample_gettodo -->
<a id='snippet-sample_gettodo'></a>
```cs
// [Entity] loads the Todo by the "id" route argument, and Wolverine
// writes a 404 when there isn't one, so there's no code noise for that
// case and OpenAPI still knows about both the 200 and the 404
[WolverineGet("/todoitems/{id}")]
public static Todo GetTodo([Entity] Todo todo) => todo;
```
<sup><a href='https://github.com/JasperFx/wolverine/blob/main/src/Samples/DocumentationSamples/TodoWebService/TodoEndpoints.cs#L28-L35' title='Snippet source file'>snippet source</a> | <a href='#snippet-sample_gettodo' title='Start of snippet'>anchor</a></sup>
<!-- endSnippet -->

At this point it's effectively de rigueur for any web service to support [OpenAPI](https://www.openapis.org/) documentation directly
in the service. Fortunately, WolverineFx.Http is able to glean most of the necessary metadata to support OpenAPI documentation
with [Swashbuckle](https://github.com/domaindrivendev/Swashbuckle.AspNetCore) from the method signature up above. The method up above will also cleanly set a status code of 404 if the requested
`Todo` document does not exist.

Now, the bread and butter for WolverineFx.Http is using it in conjunction with Wolverine itself. In this sample, let's create a new
`Todo` based on submitted data, but also publish a new event message with Wolverine to do some background processing after the HTTP
call succeeds. And, oh, yeah, let's make sure this endpoint is actively using Wolverine's [transactional outbox](/guide/durability/) support for consistency:

<!-- snippet: sample_posting_new_todo_with_middleware -->
<a id='snippet-sample_posting_new_todo_with_middleware'></a>
```cs
[WolverinePost("/todoitems")]
public static (CreationResponse<Guid>, TodoCreated, IStorageAction<Todo>) Create(CreateTodo command)
{
    var todo = new Todo { Id = Guid.CreateVersion7(), Name = command.Name };

    return (
        // The 201 response, with a Location header
        new CreationResponse<Guid>($"/todoitems/{todo.Id}", todo.Id),

        // An event to be processed later in the background. A "cascaded" message
        // goes through Wolverine's transactional outbox, so it's only sent
        // once the new Todo has been committed
        new TodoCreated(todo.Id),

        // Store the new Todo. Wolverine's Marten transactional middleware
        // commits it, so there's no SaveChangesAsync() call here
        Storage.Insert(todo));
}
```
<sup><a href='https://github.com/JasperFx/wolverine/blob/main/src/Samples/DocumentationSamples/TodoWebService/TodoEndpoints.cs#L37-L57' title='Snippet source file'>snippet source</a> | <a href='#snippet-sample_posting_new_todo_with_middleware' title='Start of snippet'>anchor</a></sup>
<!-- endSnippet -->

The endpoint code above is automatically enrolled in the Marten transactional middleware by simple virtue of returning a
storage action (`Storage.Insert()`) that Wolverine applies with Marten's `IDocumentSession`. Because the `TodoCreated` message
is returned as a [cascading message](/guide/handlers/cascading), WolverineFx.Http is wrapping the transactional outbox behavior
around the method so that the `TodoCreated` message is only sent after the database transaction succeeds.

::: tip
WolverineFx.Http allows you to place any number of endpoint methods on any public class that follows the naming conventions,
but we strongly recommend isolating any kind of complicated endpoint method to its own endpoint class.
:::

Lastly for this page, consider the need to update a `Todo` from a `PUT` call. Your HTTP endpoint may vary its
handling and response by whether or not the document actually exists. Just to show off Wolverine's "composite handler" functionality
and also how WolverineFx.Http supports middleware, consider this more complex endpoint:

<!-- snippet: sample_updatetodoendpoint -->
<a id='snippet-sample_updatetodoendpoint'></a>
```cs
public static class UpdateTodoEndpoint
{
    // Wolverine calls this before the endpoint method. Anything other than
    // WolverineContinue.NoProblems stops the request with a 400 and these ProblemDetails
    public static ProblemDetails Validate(UpdateTodo command)
        => string.IsNullOrWhiteSpace(command.Name)
            ? new ProblemDetails { Detail = "A Todo needs a name", Status = 400 }
            : WolverineContinue.NoProblems;

    // [Entity] loads the Todo, or stops the request with a 404 if it doesn't exist
    [WolverinePut("/todoitems/{id}")]
    public static IStorageAction<Todo> Put(UpdateTodo command, [Entity] Todo todo)
    {
        todo.Name = command.Name;
        todo.IsComplete = command.IsComplete;
        return Storage.Update(todo);
    }
}
```
<sup><a href='https://github.com/JasperFx/wolverine/blob/main/src/Samples/DocumentationSamples/TodoWebService/TodoEndpoints.cs#L63-L83' title='Snippet source file'>snippet source</a> | <a href='#snippet-sample_updatetodoendpoint' title='Start of snippet'>anchor</a></sup>
<!-- endSnippet -->

## Plain SQL in One Transaction <Badge type="tip" text="7.4" />

An endpoint that writes with plain ADO.NET can take a `DbConnection` and `DbTransaction`, or the provider's own types,
from Wolverine. With `opts.Policies.AutoApplySqlTransactions()` or `[SqlTransaction]`, Wolverine commits that work and
the messages the endpoint publishes in one transaction before it writes the response. See
[Plain SQL Handlers in One Transaction](/guide/durability/postgresql#sql-transactions).

## How it Works

WolverineFx.Http takes advantage of the ASP.Net Core endpoint routing to add additional routes to the ASP.Net Core's routing tree. In Wolverine's
case though, the underlying `RequestDelegate` is compiled at runtime (or ahead of time for faster cold starts!) with the same
code weaving strategy as Wolverine's message handling. Wolverine is able to utilize the same [middleware model as the message handlers](/guide/handlers/middleware),
with some extensions for recognizing the ASP.Net Core IResult model.

## Discovery

::: tip
The HTTP endpoint method discovery is very similar to the [handler discovery](/guide/handlers/discovery) and will scan
the same assemblies as with the handlers.
:::

WolverineFx.Http discovers endpoint methods automatically by doing type scanning within your application.

The assemblies scanned are:

1. The entry assembly for your application
2. Any assembly marked with the `[assembly: WolverineModule]` attribute
3. Any assembly that is explicitly added in the `UseWolverine()` configuration as a handler assembly as shown in the following sample code:

<!-- snippet: sample_programmatically_scan_assemblies -->
<a id='snippet-sample_programmatically_scan_assemblies'></a>
```cs
using var host = await Host.CreateDefaultBuilder()
    .UseWolverine(opts =>
    {
        // This gives you the option to programmatically
        // add other assemblies to the discovery of HTTP endpoints
        // or message handlers
        var assembly = Assembly.Load("my other assembly name that holds HTTP endpoints or handlers");
        opts.Discovery.IncludeAssembly(assembly);
    }).StartAsync();
```
<sup><a href='https://github.com/JasperFx/wolverine/blob/main/src/Http/Wolverine.Http.Tests/DocumentationSamples.cs#L11-L22' title='Snippet source file'>snippet source</a> | <a href='#snippet-sample_programmatically_scan_assemblies' title='Start of snippet'>anchor</a></sup>
<!-- endSnippet -->

::: info
Wolverine 1.6.0 added the looser discovery rules to just go look for any method on public, concrete types that is
decorated with a Wolverine route attribute.
:::

In the aforementioned assemblies, Wolverine will look for **public, concrete, closed** types whose names are
suffixed by `Endpoint` or `Endpoints` **and also any public, concrete class with methods that are decorated by any `[WolverineVerb]` attribute**. Within these types, Wolverine is looking for **public** methods that
are decorated with one of Wolverine's HTTP method attributes:

- `[WolverineGet]`
- `[WolverinePut]`
- `[WolverinePost]`
- `[WolverineDelete]`
- `[WolverinePatch]`
- `[WolverineOptions]`
- `[WolverineHead]`
- `[WolverineQuery]`

The usage is suspiciously similar to the older `[HttpGet]` type attributes in MVC Core.

### Leaving Endpoints Out

`[WolverineIgnore]` on an endpoint type keeps it out of discovery. To leave out a whole group of endpoint types, for <!-- Jeremy to review -->
example to split one codebase's endpoints across several hosts, call `CustomizeHttpEndpointDiscovery()` when you map
the endpoints, such as `opts.CustomizeHttpEndpointDiscovery(q => q.Excludes.InNamespace("MyApp.AdminEndpoints"))`.
Rules added through `q.Includes` broaden discovery beyond the conventions above, but an included type still only
contributes methods with a Wolverine HTTP method attribute.

From Wolverine 7.0 the excludes also apply to pre-generated code <Badge type="tip" text="7.0" />. In the <!-- Jeremy to review -->
`TypeLoadMode.Static` mode, Wolverine reads the endpoint types from the code generated by `codegen write` rather than
scanning the assemblies, and an endpoint left out at runtime, by environment or by configuration, is now left out
there too ([GH-5751](https://github.com/JasperFx/wolverine/issues/5751)). An include can't add a type that isn't in
the generated code, though, so generate the code with every endpoint you may want.

## OpenAPI Metadata

Wolverine is trying to replicate the necessary OpenAPI to fully support Swashbuckle usage with Wolverine endpoints. This is
a work in process though. At this point it can at least expose:

- HTTP status codes
- HTTP methods
- Input and output types when an http method either takes in JSON bodies or writes JSON responses
- Authorization rules -- or really any ASP.Net Core attribute like `[Authorize]`
