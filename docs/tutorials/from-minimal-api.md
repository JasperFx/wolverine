# Migrating from Minimal APIs to Wolverine.HTTP

This tutorial provides side-by-side conversions between ASP.NET Core Minimal API endpoints and
their Wolverine.HTTP equivalents. If you're already comfortable with Minimal APIs, this will
get you productive with Wolverine.HTTP quickly.

::: tip
Have a lot of endpoints to convert? The [JasperFx AI Skills](https://ai-skills.jasperfx.net) include one for exactly this, `wolverine-converting-from-minimal-api`, so
that your AI assistant does the conversion the way this guide describes.

For filter and middleware migration specifically, see
[Migrating from MVC Filters and Minimal API Endpoint Filters](/tutorials/middleware-migration).
:::

## Basic GET Endpoint

### Minimal API

```csharp
app.MapGet("/api/orders/{id}", async (int id, IOrderRepository repo) =>
{
    var order = await repo.GetByIdAsync(id);
    return order is not null ? Results.Ok(order) : Results.NotFound();
});
```

### Wolverine

<!-- snippet: sample_minimal_api_get_with_repository -->
<a id='snippet-sample_minimal_api_get_with_repository'></a>
```cs
public static class GetOrderEndpoint
{
    [WolverineGet("/api/orders/{id}")]
    public static async Task<IResult> Get(Guid id, IOrderRepository repo)
    {
        var order = await repo.GetByIdAsync(id);
        return order is not null ? Results.Ok(order) : Results.NotFound();
    }
}
```
<sup><a href='https://github.com/JasperFx/wolverine/blob/main/src/Samples/TutorialSamples/MinimalApi/Endpoints.cs#L18-L28' title='Snippet source file'>snippet source</a> | <a href='#snippet-sample_minimal_api_get_with_repository' title='Start of snippet'>anchor</a></sup>
<!-- endSnippet -->

Or more idiomatically with Wolverine's `[Entity]` attribute, which loads the entity and returns 404 automatically:

<!-- snippet: sample_minimal_api_get_with_entity -->
<a id='snippet-sample_minimal_api_get_with_entity'></a>
```cs
public static class GetOrderEndpoint
{
    [WolverineGet("/api/orders/{id}")]
    public static Order Get([Entity] Order order) => order;
}
```
<sup><a href='https://github.com/JasperFx/wolverine/blob/main/src/Samples/TutorialSamples/MinimalApi/Endpoints.cs#L48-L54' title='Snippet source file'>snippet source</a> | <a href='#snippet-sample_minimal_api_get_with_entity' title='Start of snippet'>anchor</a></sup>
<!-- endSnippet -->

**Key differences:**
- Wolverine endpoints are methods on public classes, decorated with `[WolverineGet]` etc.
- Route parameters, query strings, and services are bound the same way, by parameter name and type
- `IResult` return type works identically
- Wolverine adds `[Entity]` for automatic persistence loading with 404 handling

## Basic POST Endpoint

### Minimal API

```csharp
app.MapPost("/api/orders", async (CreateOrder command, IOrderRepository repo) =>
{
    var order = new Order { Id = Guid.NewGuid(), ProductName = command.ProductName };
    await repo.SaveAsync(order);
    return Results.Created($"/api/orders/{order.Id}", order);
});
```

### Wolverine

<!-- snippet: sample_minimal_api_post_with_repository -->
<a id='snippet-sample_minimal_api_post_with_repository'></a>
```cs
public static class CreateOrderEndpoint
{
    [WolverinePost("/api/orders")]
    public static async Task<CreationResponse<Guid>> Post(CreateOrder command, IOrderRepository repo)
    {
        var order = new Order { Id = Guid.CreateVersion7(), ProductName = command.ProductName };
        await repo.SaveAsync(order);

        // A 201 with the Location header. The new id is in the response body
        return new CreationResponse<Guid>($"/api/orders/{order.Id}", order.Id);
    }
}
```
<sup><a href='https://github.com/JasperFx/wolverine/blob/main/src/Samples/TutorialSamples/MinimalApi/Endpoints.cs#L30-L43' title='Snippet source file'>snippet source</a> | <a href='#snippet-sample_minimal_api_post_with_repository' title='Start of snippet'>anchor</a></sup>
<!-- endSnippet -->

**Key differences:**
- The first complex type parameter is automatically deserialized from the JSON body (same as Minimal API)
- `CreationResponse<T>` is a built-in Wolverine type that sets the 201 status code and `Location` header
- The response body is different. `Results.Created()` above writes the whole order, while `CreationResponse<Guid>` writes the `url` and the new id as the `value`. If your clients
  need the whole order, return `CreationResponse<Order>`, and they'll find it in `value`. For exactly the same body as before, keep returning `Results.Created()`
- `AcceptResponse` works similarly for 202 Accepted:

<!-- snippet: sample_minimal_api_accept_response -->
<a id='snippet-sample_minimal_api_accept_response'></a>
```cs
public static class ShipOrderEndpoint
{
    // A 202 with the Location header
    [WolverinePost("/api/orders/{id}/ship")]
    public static AcceptResponse Post(Guid id) => new($"/api/orders/{id}/shipment");
}
```
<sup><a href='https://github.com/JasperFx/wolverine/blob/main/src/Samples/TutorialSamples/MinimalApi/Endpoints.cs#L117-L124' title='Snippet source file'>snippet source</a> | <a href='#snippet-sample_minimal_api_accept_response' title='Start of snippet'>anchor</a></sup>
<!-- endSnippet -->

## Parameter Binding

Parameter binding works very similarly between the two frameworks. Here's a comprehensive comparison:

### Minimal API

```csharp
app.MapGet("/api/orders", (
    [FromQuery] int page,
    [FromQuery] int pageSize,
    [FromHeader(Name = "X-Tenant")] string tenant,
    [FromServices] IOrderRepository repo,
    ClaimsPrincipal user,
    CancellationToken ct) =>
{
    // ...
});
```

### Wolverine

<!-- snippet: sample_minimal_api_parameter_binding -->
<a id='snippet-sample_minimal_api_parameter_binding'></a>
```cs
[WolverineGet("/api/orders")]
public static Task<IReadOnlyList<Order>> Get(
    int page,                                       // query string (inferred for simple types)
    int pageSize,                                   // query string (inferred)
    [FromHeader(Name = "X-Tenant")] string? tenant, // header, with the same attribute
    IOrderRepository repo,                          // IoC service (inferred, no attribute needed)
    ClaimsPrincipal user,                           // injected automatically
    CancellationToken ct)                           // injected automatically
{
    return repo.GetPageAsync(page, pageSize, ct);
}
```
<sup><a href='https://github.com/JasperFx/wolverine/blob/main/src/Samples/TutorialSamples/MinimalApi/Endpoints.cs#L58-L70' title='Snippet source file'>snippet source</a> | <a href='#snippet-sample_minimal_api_parameter_binding' title='Start of snippet'>anchor</a></sup>
<!-- endSnippet -->

**Key differences:**
- Wolverine infers query string binding for simple types without `[FromQuery]`
- Wolverine infers service injection without `[FromServices]` (though the attribute still works)
- A query string value that can't be parsed, like `?page=abc`, is a 400 in both
- `HttpContext`, `HttpRequest`, `HttpResponse`, `ClaimsPrincipal`, and `CancellationToken` are all injected automatically in both frameworks

### Complex Query Objects

**Minimal API (.NET 7+):**

```csharp
app.MapGet("/api/orders", ([AsParameters] OrderQuery query, IOrderRepository repo) => { ... });
```

**Wolverine:**

Wolverine.HTTP supports the same `[AsParameters]` attribute, with one difference to watch for as you move an endpoint over. Minimal API infers where
each property comes from, but Wolverine only binds the properties that are marked with `[FromQuery]`, `[FromHeader]`, `[FromRoute]` and so on. A
property without one of those attributes is left alone:

<!-- snippet: sample_minimal_api_as_parameters -->
<a id='snippet-sample_minimal_api_as_parameters'></a>
```cs
public class PagedOrderQuery
{
    // Wolverine only binds the properties that say where their value comes from
    [FromQuery]
    public int Page { get; set; } = 1;

    [FromQuery]
    public int PageSize { get; set; } = 20;

    [FromHeader(Name = "X-Tenant")]
    public string? Tenant { get; set; }
}

public static class PagedOrdersEndpoint
{
    [WolverineGet("/api/orders/paged")]
    public static Task<IReadOnlyList<Order>> Get(
        [AsParameters] PagedOrderQuery query, IOrderRepository repo, CancellationToken ct)
    {
        return repo.GetPageAsync(query.Page, query.PageSize, ct);
    }
}
```
<sup><a href='https://github.com/JasperFx/wolverine/blob/main/src/Samples/TutorialSamples/MinimalApi/Endpoints.cs#L92-L115' title='Snippet source file'>snippet source</a> | <a href='#snippet-sample_minimal_api_as_parameters' title='Start of snippet'>anchor</a></sup>
<!-- endSnippet -->

See [Using AsParameters](/guide/http/as-parameters) for everything it can bind. If the object only binds from the
query string, Wolverine's `[FromQuery]` on a complex type needs no attributes on the properties at all:

<!-- snippet: sample_minimal_api_query_object -->
<a id='snippet-sample_minimal_api_query_object'></a>
```cs
public class OrderQuery
{
    public int Page { get; set; } = 1;
    public int PageSize { get; set; } = 20;
}

public static class SearchOrdersEndpoint
{
    [WolverineGet("/api/orders/search")]
    public static Task<IReadOnlyList<Order>> Get(
        [FromQuery] OrderQuery query, IOrderRepository repo, CancellationToken ct)
    {
        // Page and PageSize are bound from the query string
        return repo.GetPageAsync(query.Page, query.PageSize, ct);
    }
}
```
<sup><a href='https://github.com/JasperFx/wolverine/blob/main/src/Samples/TutorialSamples/MinimalApi/Endpoints.cs#L73-L90' title='Snippet source file'>snippet source</a> | <a href='#snippet-sample_minimal_api_query_object' title='Start of snippet'>anchor</a></sup>
<!-- endSnippet -->

## Form Data and File Uploads

### Minimal API

```csharp
app.MapPost("/api/upload", async ([FromForm] string description, IFormFile file) =>
{
    using var stream = file.OpenReadStream();
    // process file...
    return Results.Ok(new { file.FileName, description });
});
```

### Wolverine

<!-- snippet: sample_minimal_api_upload -->
<a id='snippet-sample_minimal_api_upload'></a>
```cs
[WolverinePost("/api/upload")]
public static async Task<UploadResult> Post([FromForm] string description, IFormFile file)
{
    using var reader = new StreamReader(file.OpenReadStream());
    var text = await reader.ReadToEndAsync();

    return new UploadResult(file.FileName, description, text.Length);
}
```
<sup><a href='https://github.com/JasperFx/wolverine/blob/main/src/Samples/TutorialSamples/MinimalApi/Endpoints.cs#L163-L172' title='Snippet source file'>snippet source</a> | <a href='#snippet-sample_minimal_api_upload' title='Start of snippet'>anchor</a></sup>
<!-- endSnippet -->

File upload binding is identical. `IFormFile` and `IFormFileCollection` work the same way.

::: warning
Forms need to be protected against cross-site request forgery. On .NET 11, Wolverine checks form and upload endpoints by default, just like Minimal API does. On .NET 10 you
have to opt in. See [Antiforgery](/guide/http/antiforgery).
:::

## Authentication and Authorization

### Minimal API

```csharp
app.MapGet("/api/admin/users", () => { ... })
   .RequireAuthorization("AdminPolicy");

app.MapGet("/api/public/health", () => "ok")
   .AllowAnonymous();
```

### Wolverine

<!-- snippet: sample_minimal_api_authorization -->
<a id='snippet-sample_minimal_api_authorization'></a>
```cs
public static class AdminEndpoint
{
    [Authorize(Policy = "AdminPolicy")]
    [WolverineGet("/api/admin/users")]
    public static string[] Get() => ["jane", "sam"];
}

public static class HealthEndpoint
{
    [AllowAnonymous]
    [WolverineGet("/api/public/health")]
    public static string Get() => "ok";
}
```
<sup><a href='https://github.com/JasperFx/wolverine/blob/main/src/Samples/TutorialSamples/MinimalApi/Endpoints.cs#L175-L189' title='Snippet source file'>snippet source</a> | <a href='#snippet-sample_minimal_api_authorization' title='Start of snippet'>anchor</a></sup>
<!-- endSnippet -->

To require authorization on all Wolverine endpoints globally:

<!-- snippet: sample_minimal_api_require_authorization -->
<a id='snippet-sample_minimal_api_require_authorization'></a>
```cs
app.MapWolverineEndpoints(opts =>
{
    opts.RequireAuthorizeOnAll();
});
```
<sup><a href='https://github.com/JasperFx/wolverine/blob/main/src/Samples/TutorialSamples/MinimalApi/Endpoints.cs#L289-L294' title='Snippet source file'>snippet source</a> | <a href='#snippet-sample_minimal_api_require_authorization' title='Start of snippet'>anchor</a></sup>
<!-- endSnippet -->

## Route Groups → Route Prefixes and Policies

### Minimal API

```csharp
var api = app.MapGroup("/api")
    .RequireAuthorization()
    .AddEndpointFilter<LoggingFilter>();

var orders = api.MapGroup("/orders");
orders.MapGet("/", GetOrders.Handle);
orders.MapPost("/", CreateOrder.Handle);
```

### Wolverine

A route group does two things. For the shared prefix, put the `[RoutePrefix]` attribute on a class:

<!-- snippet: sample_minimal_api_route_prefix_attribute -->
<a id='snippet-sample_minimal_api_route_prefix_attribute'></a>
```cs
[RoutePrefix("api/carriers")]
public static class CarrierEndpoints
{
    // GET /api/carriers
    [WolverineGet("/")]
    public static string[] Get() => ["UPS", "FedEx"];

    // GET /api/carriers/{name}
    [WolverineGet("/{name}")]
    public static string GetOne(string name) => name;
}
```
<sup><a href='https://github.com/JasperFx/wolverine/blob/main/src/Samples/TutorialSamples/MinimalApi/Endpoints.cs#L145-L157' title='Snippet source file'>snippet source</a> | <a href='#snippet-sample_minimal_api_route_prefix_attribute' title='Start of snippet'>anchor</a></sup>
<!-- endSnippet -->

Or give every endpoint in a namespace the same prefix, inside of `app.MapWolverineEndpoints(opts => { ... })`:

<!-- snippet: sample_minimal_api_route_prefix_namespace -->
<a id='snippet-sample_minimal_api_route_prefix_namespace'></a>
```cs
// Every endpoint in this namespace, and its child namespaces
opts.RoutePrefix("api/shipping", forEndpointsInNamespace: "TutorialSamples.MinimalApi.Shipping");
```
<sup><a href='https://github.com/JasperFx/wolverine/blob/main/src/Samples/TutorialSamples/MinimalApi/Endpoints.cs#L281-L284' title='Snippet source file'>snippet source</a> | <a href='#snippet-sample_minimal_api_route_prefix_namespace' title='Start of snippet'>anchor</a></sup>
<!-- endSnippet -->

See [Route Prefixes](/guide/http/routing#route-prefixes) for more.

For everything else, apply middleware or an `IHttpPolicy` to the endpoints in a namespace, or that match any other criteria you can come up with. This goes inside of
`app.MapWolverineEndpoints(opts => { ... })`:

<!-- snippet: sample_minimal_api_middleware_by_namespace -->
<a id='snippet-sample_minimal_api_middleware_by_namespace'></a>
```cs
opts.AddMiddleware(typeof(LoggingMiddleware),
    chain => chain.Method.HandlerType.IsInNamespace("TutorialSamples.MinimalApi"));
```
<sup><a href='https://github.com/JasperFx/wolverine/blob/main/src/Samples/TutorialSamples/MinimalApi/Endpoints.cs#L273-L276' title='Snippet source file'>snippet source</a> | <a href='#snippet-sample_minimal_api_middleware_by_namespace' title='Start of snippet'>anchor</a></sup>
<!-- endSnippet -->

## Endpoint Filters → Before/After Methods

### Minimal API

```csharp
app.MapPost("/api/orders", CreateOrder.Handle)
   .AddEndpointFilter(async (context, next) =>
   {
       var command = context.GetArgument<CreateOrderCommand>(0);
       if (string.IsNullOrWhiteSpace(command.ProductName))
           return Results.BadRequest("Product name is required");

       return await next(context);
   });
```

### Wolverine

<!-- snippet: sample_minimal_api_validate -->
<a id='snippet-sample_minimal_api_validate'></a>
```cs
public record PlaceOrder(string ProductName);

public static class PlaceOrderEndpoint
{
    // "Validate" is a recognized name, so this runs before Post()
    public static ProblemDetails Validate(PlaceOrder command)
    {
        return string.IsNullOrWhiteSpace(command.ProductName)
            ? new ProblemDetails { Detail = "Product name is required", Status = 400 }
            : WolverineContinue.NoProblems;
    }

    [WolverinePost("/api/orders/place")]
    public static OrderConfirmation Post(PlaceOrder command) => new(command.ProductName);
}
```
<sup><a href='https://github.com/JasperFx/wolverine/blob/main/src/Samples/TutorialSamples/MinimalApi/Endpoints.cs#L191-L207' title='Snippet source file'>snippet source</a> | <a href='#snippet-sample_minimal_api_validate' title='Start of snippet'>anchor</a></sup>
<!-- endSnippet -->

If all you want is an error message, `Validate` can also return `IEnumerable<string>`. Any message at all is a 400 with the messages in a `ProblemDetails` body:

<!-- snippet: sample_minimal_api_validate_messages -->
<a id='snippet-sample_minimal_api_validate_messages'></a>
```cs
public record CancelOrder(Guid OrderId, string Reason);

public static class CancelOrderEndpoint
{
    // Any message at all stops the request with a 400
    public static IEnumerable<string> Validate(CancelOrder command)
    {
        if (string.IsNullOrWhiteSpace(command.Reason))
        {
            yield return "A reason is required";
        }
    }

    [WolverinePost("/api/orders/cancel")]
    public static string Post(CancelOrder command) => "cancelled";
}
```
<sup><a href='https://github.com/JasperFx/wolverine/blob/main/src/Samples/TutorialSamples/MinimalApi/Endpoints.cs#L126-L143' title='Snippet source file'>snippet source</a> | <a href='#snippet-sample_minimal_api_validate_messages' title='Start of snippet'>anchor</a></sup>
<!-- endSnippet -->

And for rules on the request itself, there's middleware for
[Fluent Validation](/guide/http/fluentvalidation) and [Data Annotations](/guide/http/validation).

For a comprehensive filter migration guide, see
[Migrating from MVC Filters and Minimal API Endpoint Filters](/tutorials/middleware-migration).

## Publishing Messages (The Wolverine Superpower)

This is where Wolverine fundamentally differs from Minimal APIs. Endpoints can trigger
asynchronous messaging with transactional guarantees.

### Minimal API (Manual)

```csharp
app.MapPost("/api/orders", async (
    CreateOrder command,
    IOrderRepository repo,
    IMessageBroker broker) =>
{
    var order = new Order { ... };
    await repo.SaveAsync(order);
    // Manual, non-transactional — if this fails, order is saved but event is lost
    await broker.PublishAsync(new OrderCreated(order.Id));
    return Results.Created($"/api/orders/{order.Id}", order);
});
```

### Wolverine (Cascading Messages)

<!-- snippet: sample_minimal_api_cascading_message -->
<a id='snippet-sample_minimal_api_cascading_message'></a>
```cs
public static class CreateOrderEndpoint
{
    [WolverinePost("/api/orders")]
    public static (CreationResponse<Guid>, OrderCreated) Post(CreateOrder command, IDocumentSession session)
    {
        var order = new Order { Id = Guid.CreateVersion7(), ProductName = command.ProductName };
        session.Store(order);

        return (
            // The first item is the HTTP response (201 Created)
            new CreationResponse<Guid>($"/api/orders/{order.Id}", order.Id),

            // The second is a message, sent when the Marten transaction commits
            new OrderCreated(order.Id)
        );
    }
}
```
<sup><a href='https://github.com/JasperFx/wolverine/blob/main/src/Samples/TutorialSamples/MinimalApi/Endpoints.cs#L209-L227' title='Snippet source file'>snippet source</a> | <a href='#snippet-sample_minimal_api_cascading_message' title='Start of snippet'>anchor</a></sup>
<!-- endSnippet -->

**Key differences:**
- Tuple return values cascade messages through Wolverine's messaging pipeline
- With transactional middleware, the message is stored in the same transaction as the order, and goes out after the commit. The order and the message either both happen or both don't
- No explicit `IMessageBus` injection needed for cascading
- Multiple cascading messages via additional tuple items or `OutgoingMessages`

### Multiple Cascading Messages

<!-- snippet: sample_minimal_api_several_messages -->
<a id='snippet-sample_minimal_api_several_messages'></a>
```cs
public static class CreateRushOrderEndpoint
{
    [WolverinePost("/api/orders/rush")]
    public static (CreationResponse<Guid>, OutgoingMessages) Post(CreateOrder command, IDocumentSession session)
    {
        var order = new Order { Id = Guid.CreateVersion7(), ProductName = command.ProductName };
        session.Store(order);

        OutgoingMessages messages =
        [
            new OrderCreated(order.Id),
            new NotifyWarehouse(order.Id),
            new SendConfirmationEmail(command.CustomerEmail)
        ];

        return (new CreationResponse<Guid>($"/api/orders/{order.Id}", order.Id), messages);
    }
}
```
<sup><a href='https://github.com/JasperFx/wolverine/blob/main/src/Samples/TutorialSamples/MinimalApi/Endpoints.cs#L229-L248' title='Snippet source file'>snippet source</a> | <a href='#snippet-sample_minimal_api_several_messages' title='Start of snippet'>anchor</a></sup>
<!-- endSnippet -->

::: tip
Does the same command also come in from a message queue? You don't need a second implementation. See [One Handler for HTTP and Messaging](/tutorials/http-and-messaging).
:::

## Delegate-to-Wolverine Shortcut

If you want the absolute minimum conversion from Minimal API, Wolverine provides shortcut
methods that wire a Minimal API route directly to a Wolverine message handler:

<!-- snippet: sample_minimal_api_map_to_wolverine -->
<a id='snippet-sample_minimal_api_map_to_wolverine'></a>
```cs
// The same as app.MapPost("/orders", (CreateOrder cmd, IMessageBus bus) => bus.InvokeAsync(cmd));
app.MapPostToWolverine<CreateOrder>("/orders");

// With a response type
app.MapPostToWolverine<CreateOrder, OrderConfirmation>("/orders/confirmed");

// For PUT and DELETE too. The message always comes from the request body
app.MapPutToWolverine<UpdateOrder>("/orders");
app.MapDeleteToWolverine<DeleteOrder>("/orders");
```
<sup><a href='https://github.com/JasperFx/wolverine/blob/main/src/Samples/TutorialSamples/MinimalApi/Endpoints.cs#L299-L309' title='Snippet source file'>snippet source</a> | <a href='#snippet-sample_minimal_api_map_to_wolverine' title='Start of snippet'>anchor</a></sup>
<!-- endSnippet -->

These are optimized Minimal API endpoints that delegate to Wolverine's handler pipeline,
a quick way to integrate Wolverine into an existing Minimal API application without rewriting
endpoints. The message is always read from the request body, so a route like `/orders/{id}` won't fill in an `Id` for you. Use a Wolverine.HTTP endpoint for that.

See [Wolverine as a Mediator](/tutorials/mediator) for more about this style.

## OpenAPI Metadata

### Minimal API

```csharp
app.MapGet("/api/orders/{id}", GetOrder.Handle)
   .WithTags("Orders")
   .WithDescription("Get an order by ID")
   .Produces<Order>(200)
   .Produces(404)
   .WithOpenApi();
```

### Wolverine

<!-- snippet: sample_minimal_api_openapi -->
<a id='snippet-sample_minimal_api_openapi'></a>
```cs
[Tags("Orders")]
[EndpointDescription("Get an order by ID")]
[WolverineGet("/api/orders/{id}/details", OperationId = "GetOrderDetails")]
public static Order Get([Entity] Order order) => order;
```
<sup><a href='https://github.com/JasperFx/wolverine/blob/main/src/Samples/TutorialSamples/MinimalApi/Endpoints.cs#L252-L257' title='Snippet source file'>snippet source</a> | <a href='#snippet-sample_minimal_api_openapi' title='Start of snippet'>anchor</a></sup>
<!-- endSnippet -->

There's no `Produces()` because Wolverine gets that from the method signature. The response type, the 404 from `[Entity]`, the content types,
and the parameters are all in the OpenAPI document already. See [Metadata](/guide/http/metadata).

## Registration

### Minimal API

```csharp
var builder = WebApplication.CreateBuilder(args);
var app = builder.Build();

app.MapGet("/orders", GetOrders.Handle);
app.MapPost("/orders", CreateOrder.Handle);
// ... register each endpoint manually
```

### Wolverine

<!-- snippet: sample_minimal_api_registration -->
<a id='snippet-sample_minimal_api_registration'></a>
```cs
var builder = WebApplication.CreateBuilder(args);
builder.Host.UseWolverine();

// Required for Wolverine.HTTP
builder.Services.AddWolverineHttp();

var app = builder.Build();

// A Minimal API route that hasn't been converted yet
app.MapGet("/legacy/ping", () => "pong");

// All endpoints discovered automatically from [WolverineGet], [WolverinePost], etc.
app.MapWolverineEndpoints();

return await app.RunJasperFxCommands(args);
```
<sup><a href='https://github.com/JasperFx/wolverine/blob/main/src/Samples/TutorialSamples/MinimalApi/Endpoints.cs#L330-L346' title='Snippet source file'>snippet source</a> | <a href='#snippet-sample_minimal_api_registration' title='Start of snippet'>anchor</a></sup>
<!-- endSnippet -->

Wolverine discovers endpoints by scanning assemblies for methods decorated with Wolverine
route attributes. No manual registration needed. As the sample shows, your existing Minimal API routes keep working next to them, so you can convert one at a time.

::: warning
In the `Production` environment, Wolverine expects [pre-generated code](/guide/codegen). That's why the sample ends with `return await app.RunJasperFxCommands(args);` instead of `app.Run()`. Run
`dotnet run -- codegen write` as part of your build. Otherwise the application stops at startup with a `MissingPreBuiltTypesException`.
:::

## Summary

| Concept | Minimal API | Wolverine.HTTP |
|---------|------------|----------------|
| **Declaration** | `app.MapGet("/path", handler)` | `[WolverineGet("/path")]` on a method |
| **Body binding** | First complex param (inferred) | First complex param (inferred) |
| **Query binding** | `[FromQuery]` or inferred | Inferred for simple types |
| **Service injection** | `[FromServices]` or inferred | Inferred (attribute optional) |
| **Header binding** | `[FromHeader]` | `[FromHeader]` |
| **Authorization** | `.RequireAuthorization()` | `[Authorize]` |
| **Validation** | `IEndpointFilter` or `AddValidation()` | `Validate` method, Fluent Validation or Data Annotations |
| **Route groups** | `app.MapGroup()` | `[RoutePrefix]`, and middleware or `IHttpPolicy` by namespace |
| **201 Created** | `Results.Created(url, body)` | Return `CreationResponse<T>` |
| **Cascading messages** | Manual via message broker | Tuple returns or `OutgoingMessages` |
| **Registration** | Manual per-endpoint | Automatic assembly scanning |

## Further Reading

- [Wolverine.HTTP Endpoints](/guide/http/endpoints): full endpoint reference
- [Publishing Messages from HTTP](/guide/http/messaging): cascading messages guide
- [Migrating from MVC Filters and Minimal API Endpoint Filters](/tutorials/middleware-migration): filter migration
- [Railway Programming](/tutorials/railway-programming): validation and loading patterns
- [Exception Handling](/guide/http/exception-handling): `OnException` methods, retries, and 409 responses
