# Migrating from MVC Filters and Minimal API Endpoint Filters

::: tip
See our guide on [HTTP Middleware](/guide/http/middleware) for more information.
:::

::: info
Have a lot of filters and endpoints to convert? The [JasperFx AI Skills](https://ai-skills.jasperfx.net) include skills for exactly this,
`wolverine-converting-from-mvc-core` and `wolverine-converting-from-minimal-api`, so an AI coding agent can do most of the mechanical work for you. For the endpoints
themselves, see [Migrating from MVC Controllers](/tutorials/from-mvc) and [Migrating from Minimal APIs](/tutorials/from-minimal-api).
:::

If you're coming from ASP.NET Core MVC or Minimal APIs, you're used to filters like `IActionFilter`,
`IEndpointFilter`, `IResultFilter`, and friends. Wolverine.HTTP replaces all of these with a single,
convention-based middleware system that is compile-time code generated, requires no interface ceremony,
and gives you the same (and often more) control.

This tutorial maps the filter concepts you already know to their idiomatic Wolverine equivalents.

## The Core Difference

In MVC and Minimal APIs, filters are **runtime pipeline delegates** that wrap your endpoint. You implement
interfaces, register them globally or per-endpoint, and they execute via delegate chains at runtime.

Wolverine takes a fundamentally different approach: middleware is **compiled directly into generated C# code**.
When Wolverine bootstraps, it detects your middleware methods by naming convention and weaves them into the
generated handler source code. The result is:

- **Very little overhead**: no delegate chains or middleware pipeline objects
- **Clean stack traces**: no nested middleware layers obscuring where an error occurred
- **No surprises at runtime**: run `dotnet run -- codegen write` in your build, and a middleware parameter that Wolverine can't resolve fails there, not in production. The
  generated code also [shows you](/guide/codegen) exactly which middleware applies to an endpoint, and in what order

## Quick Reference

| MVC / Minimal API | Wolverine Equivalent |
|-------------------|---------------------|
| `IActionFilter.OnActionExecuting` | `Before` / `BeforeAsync` method |
| `IEndpointFilter` | `Before` / `BeforeAsync` method |
| `IAuthorizationFilter` | `Authorize` or `Before` method returning `IResult` (e.g. `Results.Unauthorized()`), or just `[Authorize]` |
| `IResourceFilter.OnResourceExecuting` | `Before` with early `IResult` return |
| `IActionFilter.OnActionExecuted` | `After` / `AfterAsync` method |
| `IResultFilter` | `After` / `AfterAsync` method |
| `IExceptionFilter` | `OnException` / `OnExceptionAsync` method (and `Finally` for cleanup) |
| `[TypeFilter]` / `[ServiceFilter]` | `[Middleware(typeof(...))]` attribute |
| Global filters (`MvcOptions.Filters`) | `opts.AddMiddleware()` or `IHttpPolicy` |
| `AddEndpointFilter()` on route groups | `opts.AddMiddleware()` with a filter, or `IHttpPolicy` |
| Filter ordering (`Order` property) | Insertion position in `chain.Middleware` list |

## Before Methods: Replacing IActionFilter and IEndpointFilter

### MVC IActionFilter

In MVC, you'd implement `IActionFilter` to run logic before an action:

```csharp
// MVC approach
public class LoggingFilter : IActionFilter
{
    private readonly ILogger<LoggingFilter> _logger;

    public LoggingFilter(ILogger<LoggingFilter> logger) => _logger = logger;

    public void OnActionExecuting(ActionExecutingContext context)
    {
        _logger.LogInformation("Executing {Action}", context.ActionDescriptor.DisplayName);
    }

    public void OnActionExecuted(ActionExecutedContext context) { }
}

// Applied via attribute
[ServiceFilter(typeof(LoggingFilter))]
public IActionResult GetOrder(int id) { ... }
```

### Minimal API IEndpointFilter

In Minimal APIs, you'd use `IEndpointFilter`:

```csharp
// Minimal API approach
public class LoggingFilter : IEndpointFilter
{
    public async ValueTask<object?> InvokeAsync(
        EndpointFilterInvocationContext context,
        EndpointFilterDelegate next)
    {
        var logger = context.HttpContext.RequestServices.GetRequiredService<ILogger<LoggingFilter>>();
        logger.LogInformation("Executing endpoint");

        var result = await next(context);
        return result;
    }
}

// Applied to an endpoint
app.MapGet("/orders/{id}", (int id) => ...)
   .AddEndpointFilter<LoggingFilter>();
```

### Wolverine Equivalent

In Wolverine, middleware is just a class with methods following naming conventions. No interfaces:

<!-- snippet: sample_filters_logging_middleware -->
<a id='snippet-sample_filters_logging_middleware'></a>
```cs
public static class LoggingMiddleware
{
    // Dependencies are method parameters, so there's no constructor
    public static void Before(HttpContext context, ILogger logger)
    {
        logger.LogInformation("Executing {Path}", context.Request.Path);
    }
}
```
<sup><a href='https://github.com/JasperFx/wolverine/blob/main/src/Samples/TutorialSamples/Filters/Filters.cs#L32-L41' title='Snippet source file'>snippet source</a> | <a href='#snippet-sample_filters_logging_middleware' title='Start of snippet'>anchor</a></sup>
<!-- endSnippet -->

Apply it to a specific endpoint with `[Middleware]`:

<!-- snippet: sample_filters_middleware_attribute -->
<a id='snippet-sample_filters_middleware_attribute'></a>
```cs
[Middleware(typeof(LoggingMiddleware))]
[WolverineGet("/orders/{id}")]
public static Order Get([Entity] Order order) => order;
```
<sup><a href='https://github.com/JasperFx/wolverine/blob/main/src/Samples/TutorialSamples/Filters/Filters.cs#L45-L49' title='Snippet source file'>snippet source</a> | <a href='#snippet-sample_filters_middleware_attribute' title='Start of snippet'>anchor</a></sup>
<!-- endSnippet -->

Or put the `Before` method directly on the endpoint class, no separate middleware class needed:

<!-- snippet: sample_filters_before_on_endpoint -->
<a id='snippet-sample_filters_before_on_endpoint'></a>
```cs
public static class GetOrderSummaryEndpoint
{
    // Runs before Get(), found by its name
    public static void Before(HttpContext context, ILogger logger)
    {
        logger.LogInformation("Executing {Path}", context.Request.Path);
    }

    [WolverineGet("/orders/{id}/summary")]
    public static string Get([Entity] Order order) => order.Name;
}
```
<sup><a href='https://github.com/JasperFx/wolverine/blob/main/src/Samples/TutorialSamples/Filters/Filters.cs#L52-L64' title='Snippet source file'>snippet source</a> | <a href='#snippet-sample_filters_before_on_endpoint' title='Start of snippet'>anchor</a></sup>
<!-- endSnippet -->

::: tip
All of the following method names are recognized as "before" middleware:
`Before`, `Load`, `Validate` and `Authorize`, all with or without an `Async` suffix.

See [Compound Handlers](/guide/handlers/#compound-handlers) for more information about
how the conventional method names behave in both HTTP endpoints and Wolverine message handlers.
:::

## Short-Circuiting: Replacing IAuthorizationFilter and IResourceFilter

A major use of filters is short-circuiting, stopping the request before the handler runs.
In MVC, you'd set `context.Result` in `OnActionExecuting`. In Minimal APIs, you'd return early
from `IEndpointFilter` without calling `next()`.

### MVC Authorization Filter

```csharp
// MVC approach
public class ApiKeyFilter : IAuthorizationFilter
{
    public void OnAuthorization(AuthorizationFilterContext context)
    {
        if (!context.HttpContext.Request.Headers.TryGetValue("X-Api-Key", out var key)
            || key != "secret")
        {
            context.Result = new UnauthorizedResult();
        }
    }
}
```

### Wolverine Equivalent

In Wolverine, return an `IResult` from a `Before` method. If the return value is anything
other than `WolverineContinue.Result()`, Wolverine writes that result to the response and
stops processing:

<!-- snippet: sample_filters_api_key -->
<a id='snippet-sample_filters_api_key'></a>
```cs
public static class ApiKeyMiddleware
{
    public static IResult Before(HttpContext context)
    {
        if (!context.Request.Headers.TryGetValue("X-Api-Key", out var key) || key != "secret")
        {
            // Any IResult other than WolverineContinue.Result() stops the request here
            return Results.Unauthorized();
        }

        // This tells Wolverine to keep going to the endpoint
        return WolverineContinue.Result();
    }
}
```
<sup><a href='https://github.com/JasperFx/wolverine/blob/main/src/Samples/TutorialSamples/Filters/Filters.cs#L66-L81' title='Snippet source file'>snippet source</a> | <a href='#snippet-sample_filters_api_key' title='Start of snippet'>anchor</a></sup>
<!-- endSnippet -->

### Using ProblemDetails for Validation

For validation scenarios, you can return `ProblemDetails` instead of `IResult`:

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
<sup><a href='https://github.com/JasperFx/wolverine/blob/main/src/Samples/TutorialSamples/MinimalApi/Endpoints.cs#L121-L137' title='Snippet source file'>snippet source</a> | <a href='#snippet-sample_minimal_api_validate' title='Start of snippet'>anchor</a></sup>
<!-- endSnippet -->

### Using the Authorize Method Name

If the check is about who's allowed in, you can name the method `Authorize` instead. The name just says what the method is for. To Wolverine it's
a "before" method like any other, with all the same rules:

<!-- snippet: sample_filters_inline_before -->
<a id='snippet-sample_filters_inline_before'></a>
```cs
public static class CancelOrderEndpoint
{
    // Only applies to this endpoint. "Authorize" is just another name
    // for a "Before" method that says what this one is for
    public static IResult Authorize(ClaimsPrincipal user)
    {
        return user.IsInRole("OrderAdmin")
            ? WolverineContinue.Result()
            : Results.StatusCode(403);
    }

    [WolverinePost("/orders/cancel")]
    public static void Post(CancelOrder command) { }
}
```
<sup><a href='https://github.com/JasperFx/wolverine/blob/main/src/Samples/TutorialSamples/Filters/Filters.cs#L162-L177' title='Snippet source file'>snippet source</a> | <a href='#snippet-sample_filters_inline_before' title='Start of snippet'>anchor</a></sup>
<!-- endSnippet -->

::: tip
ASP.NET Core's own `[Authorize]` and `[AllowAnonymous]` attributes and its authorization policies work on Wolverine endpoints just as they do anywhere else, so
a lot of authorization filters don't need a replacement at all. See [Authentication and Authorization](/guide/http/security).
:::

### Using a Nullable Result

You can also return a nullable type that implements `IResult`, where `null` means "continue":

<!-- snippet: sample_filters_nullable_result -->
<a id='snippet-sample_filters_nullable_result'></a>
```cs
public static class AuthMiddleware
{
    // Null means "keep going". Anything else is written as the response
    public static UnauthorizedHttpResult? Before(ClaimsPrincipal user)
    {
        return user.Identity?.IsAuthenticated == true
            ? null
            : TypedResults.Unauthorized();
    }
}
```
<sup><a href='https://github.com/JasperFx/wolverine/blob/main/src/Samples/TutorialSamples/Filters/Filters.cs#L83-L94' title='Snippet source file'>snippet source</a> | <a href='#snippet-sample_filters_nullable_result' title='Start of snippet'>anchor</a></sup>
<!-- endSnippet -->

## Data Loading: Replacing IResourceFilter

A common MVC pattern is using `IResourceFilter` to load data before model binding:

```csharp
// MVC approach
public class LoadOrderFilter : IResourceFilter
{
    private readonly IOrderRepository _repo;
    public LoadOrderFilter(IOrderRepository repo) => _repo = repo;

    public void OnResourceExecuting(ResourceExecutingContext context)
    {
        var id = (int)context.RouteData.Values["id"]!;
        var order = _repo.GetById(id);
        if (order == null)
        {
            context.Result = new NotFoundResult();
            return;
        }
        context.HttpContext.Items["order"] = order;
    }

    public void OnResourceExecuted(ResourceExecutedContext context) { }
}
```

### Wolverine Equivalent

Use a `Load` or `LoadAsync` method. The return value is passed as a parameter to the handler:

<!-- snippet: sample_filters_load -->
<a id='snippet-sample_filters_load'></a>
```cs
public static class UpdateOrderEndpoint
{
    // The return value is passed to the endpoint method as a parameter
    public static Task<Order?> LoadAsync(Guid id, IDocumentSession session)
        => session.LoadAsync<Order>(id);

    [WolverinePut("/orders/{id}")]
    public static IMartenOp Put(
        UpdateOrderRequest request,
        [Required] Order? order) // a 404 if it's null
    {
        order!.Name = request.Name;
        return MartenOps.Store(order);
    }
}
```
<sup><a href='https://github.com/JasperFx/wolverine/blob/main/src/Samples/TutorialSamples/Filters/Filters.cs#L96-L112' title='Snippet source file'>snippet source</a> | <a href='#snippet-sample_filters_load' title='Start of snippet'>anchor</a></sup>
<!-- endSnippet -->

The `[Required]` attribute on a nullable parameter tells Wolverine to return a 404 if the loaded
value is `null`, replacing the manual null check in the MVC filter.

To go farther into Wolverine, you can simplify that even more with our [persistence helpers](/guide/handlers/persistence#automatically-loading-entities-to-method-parameters)
and not write the loading code at all:

<!-- snippet: sample_filters_entity -->
<a id='snippet-sample_filters_entity'></a>
```cs
public static class RenameOrderEndpoint
{
    [WolverinePut("/orders/{id}/name")]
    public static Update<Order> Put(UpdateOrderRequest request, [Entity] Order order)
    {
        order.Name = request.Name;
        return Storage.Update(order);
    }
}
```
<sup><a href='https://github.com/JasperFx/wolverine/blob/main/src/Samples/TutorialSamples/Filters/Filters.cs#L114-L124' title='Snippet source file'>snippet source</a> | <a href='#snippet-sample_filters_entity' title='Start of snippet'>anchor</a></sup>
<!-- endSnippet -->

`[Entity]` parameters are required unless you say otherwise, so this is a 404 for an unknown order too.

## After Methods: Replacing IResultFilter

### MVC IResultFilter

```csharp
// MVC approach
public class AddHeaderFilter : IResultFilter
{
    public void OnResultExecuting(ResultExecutingContext context)
    {
        context.HttpContext.Response.Headers["X-Custom"] = "value";
    }
    public void OnResultExecuted(ResultExecutedContext context) { }
}
```

### Wolverine Equivalent

Use an `After` method:

<!-- snippet: sample_filters_after -->
<a id='snippet-sample_filters_after'></a>
```cs
public static class CustomHeaderMiddleware
{
    public static void After(HttpContext context)
    {
        context.Response.Headers["X-Custom"] = "value";
    }
}
```
<sup><a href='https://github.com/JasperFx/wolverine/blob/main/src/Samples/TutorialSamples/Filters/Filters.cs#L126-L134' title='Snippet source file'>snippet source</a> | <a href='#snippet-sample_filters_after' title='Start of snippet'>anchor</a></sup>
<!-- endSnippet -->

Wolverine calls `After` methods before it writes the response body, so you can still set headers.

## Exception Handling: Replacing IExceptionFilter

### MVC IExceptionFilter

```csharp
// MVC approach
public class ErrorHandlingFilter : IExceptionFilter
{
    public void OnException(ExceptionContext context)
    {
        if (context.Exception is NotFoundException)
        {
            context.Result = new NotFoundResult();
            context.ExceptionHandled = true;
        }
    }
}
```

### Wolverine Equivalent

In Wolverine, you write an `OnException` method whose first argument is the exception type you want to catch. No
`if (context.Exception is ...)` checks, and no `ExceptionHandled` flag to remember to set. Wolverine generates a
`catch` block for that exception type, and whatever your method returns becomes the response:

<!-- snippet: sample_filters_not_found_middleware -->
<a id='snippet-sample_filters_not_found_middleware'></a>
```cs
public static class NotFoundMiddleware
{
    public static IResult OnException(NotFoundException ex)
    {
        return Results.NotFound();
    }
}
```
<sup><a href='https://github.com/JasperFx/wolverine/blob/main/src/Samples/TutorialSamples/Filters/Filters.cs#L215-L223' title='Snippet source file'>snippet source</a> | <a href='#snippet-sample_filters_not_found_middleware' title='Start of snippet'>anchor</a></sup>
<!-- endSnippet -->

Just like a global MVC filter, you can apply that to every endpoint, or just a subset of them, inside of `app.MapWolverineEndpoints(opts => { ... })`:

<!-- snippet: sample_filters_not_found_registration -->
<a id='snippet-sample_filters_not_found_registration'></a>
```cs
opts.AddMiddleware(typeof(NotFoundMiddleware));
```
<sup><a href='https://github.com/JasperFx/wolverine/blob/main/src/Samples/TutorialSamples/Filters/Filters.cs#L390-L392' title='Snippet source file'>snippet source</a> | <a href='#snippet-sample_filters_not_found_registration' title='Start of snippet'>anchor</a></sup>
<!-- endSnippet -->

Or put the `OnException` method right on the endpoint class itself if it only matters for that one endpoint. A few
things worth knowing as you move over:

* You can have several `OnException` methods for different exception types, and Wolverine orders the `catch` blocks
  from the most specific exception type to the least, so you don't have to
* `OnException` methods can return `ProblemDetails`, an `IResult`, or nothing at all, the same as `Before` methods.
  They can also take any services they need as extra arguments, and there's an `OnExceptionAsync` flavor too
* An exception that no `OnException` method matches just propagates like it would without the middleware

If what your filter did was trying again, use a retry policy instead. Wolverine's [error policies](/guide/http/exception-handling#error-policies-on-http-endpoints) <Badge type="tip" text="7.2" /> work for HTTP endpoints too.

See [Exception Handling](/guide/http/exception-handling) for the details, including what happens when two middleware
types both catch the same exception type.

### Cleanup with Finally Methods

If what your old filter really did was clean up or record something whether or not the request failed, that's a
`Finally` method instead. It runs in the `finally` block of the generated code, so it always runs, but it doesn't see
the exception:

<!-- snippet: sample_filters_stopwatch -->
<a id='snippet-sample_filters_stopwatch'></a>
```cs
public class StopwatchMiddleware
{
    private readonly Stopwatch _stopwatch = new();

    public void Before()
    {
        _stopwatch.Start();
    }

    public void Finally(ILogger logger, HttpContext context)
    {
        _stopwatch.Stop();
        logger.LogDebug("Request to {Path} took {Duration}ms",
            context.Request.Path, _stopwatch.ElapsedMilliseconds);
    }
}
```
<sup><a href='https://github.com/JasperFx/wolverine/blob/main/src/Samples/TutorialSamples/Filters/Filters.cs#L143-L160' title='Snippet source file'>snippet source</a> | <a href='#snippet-sample_filters_stopwatch' title='Start of snippet'>anchor</a></sup>
<!-- endSnippet -->

When an exception is thrown and an `OnException` method handles it, the order depends on where the methods are:

* On the endpoint class itself, it's the endpoint (throws), then `OnException`, then `Finally`
* In a middleware class, the `Finally` method is a `try/finally` of its own inside of the `try/catch`, so it's the endpoint (throws),
  then `Finally`, then `OnException`

As always, the [generated code](/guide/codegen) shows you exactly what happens.

## Applying Middleware Per-Endpoint

Wolverine provides several ways to apply middleware to specific endpoints, from most targeted to broadest:

### 1. Inline on the Endpoint Class

Put `Before`/`After`/`Finally` methods directly on the endpoint class. They apply only to that endpoint. This is the `Authorize` sample from above again:

<!-- snippet: sample_filters_inline_before -->
<a id='snippet-sample_filters_inline_before'></a>
```cs
public static class CancelOrderEndpoint
{
    // Only applies to this endpoint. "Authorize" is just another name
    // for a "Before" method that says what this one is for
    public static IResult Authorize(ClaimsPrincipal user)
    {
        return user.IsInRole("OrderAdmin")
            ? WolverineContinue.Result()
            : Results.StatusCode(403);
    }

    [WolverinePost("/orders/cancel")]
    public static void Post(CancelOrder command) { }
}
```
<sup><a href='https://github.com/JasperFx/wolverine/blob/main/src/Samples/TutorialSamples/Filters/Filters.cs#L162-L177' title='Snippet source file'>snippet source</a> | <a href='#snippet-sample_filters_inline_before' title='Start of snippet'>anchor</a></sup>
<!-- endSnippet -->

### 2. The `[Middleware]` Attribute

Apply a middleware class to a single endpoint method or an entire endpoint class:

<!-- snippet: sample_filters_attribute_placement -->
<a id='snippet-sample_filters_attribute_placement'></a>
```cs
public static class WarehouseEndpoints
{
    // On a single method
    [Middleware(typeof(ApiKeyMiddleware))]
    [WolverineDelete("/warehouses/{id}")]
    public static void Delete(Guid id) { }

    // This endpoint does NOT have the middleware
    [WolverineGet("/warehouses/{id}")]
    public static string Get(Guid id) => "Austin";
}

// On the class, so on all of its endpoints
[Middleware(typeof(ApiKeyMiddleware))]
public static class AdminEndpoints
{
    [WolverinePost("/admin/reset")]
    public static void Reset() { }

    [WolverinePost("/admin/purge")]
    public static void Purge() { }
}
```
<sup><a href='https://github.com/JasperFx/wolverine/blob/main/src/Samples/TutorialSamples/Filters/Filters.cs#L179-L202' title='Snippet source file'>snippet source</a> | <a href='#snippet-sample_filters_attribute_placement' title='Start of snippet'>anchor</a></sup>
<!-- endSnippet -->

You can also apply several middleware classes at once:

<!-- snippet: sample_filters_several_middleware -->
<a id='snippet-sample_filters_several_middleware'></a>
```cs
[Middleware(typeof(LoggingMiddleware), typeof(AuthMiddleware))]
[WolverinePost("/orders/import")]
public static string Post() => "imported";
```
<sup><a href='https://github.com/JasperFx/wolverine/blob/main/src/Samples/TutorialSamples/Filters/Filters.cs#L206-L210' title='Snippet source file'>snippet source</a> | <a href='#snippet-sample_filters_several_middleware' title='Start of snippet'>anchor</a></sup>
<!-- endSnippet -->

### 3. The `Configure(HttpChain)` Method

For programmatic control over a specific endpoint's middleware pipeline, add a static
`Configure` method to the endpoint class:

<!-- snippet: sample_filters_configure_chain -->
<a id='snippet-sample_filters_configure_chain'></a>
```cs
public class TimedEndpoint
{
    public static void Configure(HttpChain chain)
    {
        // Runs before the endpoint
        chain.AddMiddleware(typeof(AuditMiddleware), nameof(AuditMiddleware.Before));

        // Runs after the endpoint
        chain.AddPostprocessor(typeof(CustomHeaderMiddleware), nameof(CustomHeaderMiddleware.After));

        // For a middleware class that isn't static, point at the method with a lambda
        chain.AddMiddleware<StopwatchMiddleware>(x => x.Before());

        // You can also change the OpenAPI metadata here
        chain.Metadata.Produces(503);
    }

    [WolverineGet("/timed")]
    public static string Get() => "how long did I take?";
}
```
<sup><a href='https://github.com/JasperFx/wolverine/blob/main/src/Samples/TutorialSamples/Filters/Filters.cs#L283-L304' title='Snippet source file'>snippet source</a> | <a href='#snippet-sample_filters_configure_chain' title='Start of snippet'>anchor</a></sup>
<!-- endSnippet -->

A method added with `AddPostprocessor()` does not run when the endpoint throws. If you need a `finally` block, use the whole middleware type with `[Middleware(typeof(StopwatchMiddleware))]`.


For full control over ordering, you can also directly manipulate `chain.Middleware`
and `chain.Postprocessors` as lists, using `Insert()` to place middleware at specific positions.

### 4. `IHttpPolicy` for Groups of Endpoints

If all you need is a filter, `opts.AddMiddleware(typeof(AuditMiddleware), chain => ...)` is enough, as shown [below](#global-middleware-vs-mvc-global-filters).

For more complicated rules, implement `IHttpPolicy`. This one applies middleware to the endpoints that depend on a certain service:

<!-- snippet: sample_filters_http_policy -->
<a id='snippet-sample_filters_http_policy'></a>
```cs
public class AuditReportsPolicy : IHttpPolicy
{
    public void Apply(IReadOnlyList<HttpChain> chains, GenerationRules rules, IServiceContainer container)
    {
        foreach (var chain in chains)
        {
            // Only the endpoints that use IReportService
            if (chain.ServiceDependencies(container, Type.EmptyTypes).Contains(typeof(IReportService)))
            {
                chain.AddMiddleware(typeof(AuditMiddleware), nameof(AuditMiddleware.Before));
            }
        }
    }
}
```
<sup><a href='https://github.com/JasperFx/wolverine/blob/main/src/Samples/TutorialSamples/Filters/Filters.cs#L327-L342' title='Snippet source file'>snippet source</a> | <a href='#snippet-sample_filters_http_policy' title='Start of snippet'>anchor</a></sup>
<!-- endSnippet -->

This is the Wolverine equivalent of applying `AddEndpointFilter()` to a Minimal API route group
or registering global MVC filters with type-based filtering.

## Middleware with Tuple Returns

A powerful Wolverine pattern with no MVC equivalent: middleware can return **tuples** that
both provide data to the handler and control flow:

<!-- snippet: sample_filters_tuple -->
<a id='snippet-sample_filters_tuple'></a>
```cs
public record UserId(Guid Id);

public static class UserMiddleware
{
    // A UserId for the endpoint, and a ProblemDetails that can stop the request
    public static (UserId, ProblemDetails) Load(ClaimsPrincipal principal)
    {
        var claim = principal.FindFirst("sub");
        if (claim != null && Guid.TryParse(claim.Value, out var id))
        {
            return (new UserId(id), WolverineContinue.NoProblems);
        }

        return (new UserId(Guid.Empty), new ProblemDetails
        {
            Detail = "Valid user identity required",
            Status = 401
        });
    }
}

public static class ProfileEndpoint
{
    [Middleware(typeof(UserMiddleware))]
    [WolverineGet("/profile")]
    public static string Get(UserId user) => user.Id.ToString();
}
```
<sup><a href='https://github.com/JasperFx/wolverine/blob/main/src/Samples/TutorialSamples/Filters/Filters.cs#L344-L372' title='Snippet source file'>snippet source</a> | <a href='#snippet-sample_filters_tuple' title='Start of snippet'>anchor</a></sup>
<!-- endSnippet -->

The `UserId` value is injected into the handler method, and the `ProblemDetails` controls whether
processing continues. This combines data loading and validation in a single middleware method.

## Global Middleware vs. MVC Global Filters

### MVC Global Filters

```csharp
// MVC approach
builder.Services.AddControllers(options =>
{
    options.Filters.Add<GlobalLoggingFilter>();
    options.Filters.Add<GlobalExceptionFilter>();
});
```

### Wolverine Equivalent

Inside of `app.MapWolverineEndpoints(opts => { ... })`:

<!-- snippet: sample_filters_global_middleware -->
<a id='snippet-sample_filters_global_middleware'></a>
```cs
// Every Wolverine endpoint
opts.AddMiddleware(typeof(LoggingMiddleware));

// Only the endpoints a filter picks
opts.AddMiddleware(typeof(AuditMiddleware),
    chain => chain.Method.HandlerType == typeof(WarehouseEndpoints));

// Or a policy, for more complicated rules
opts.AddPolicy<AuditReportsPolicy>();
```
<sup><a href='https://github.com/JasperFx/wolverine/blob/main/src/Samples/TutorialSamples/Filters/Filters.cs#L378-L388' title='Snippet source file'>snippet source</a> | <a href='#snippet-sample_filters_global_middleware' title='Start of snippet'>anchor</a></sup>
<!-- endSnippet -->

## Summary: Why Wolverine's Approach is Different

| Concern | MVC / Minimal API | Wolverine |
|---------|-------------------|-----------|
| **Definition** | Implement interfaces (`IActionFilter`, `IEndpointFilter`) | Write methods with conventional names (`Before`, `After`, `Finally`) |
| **DI** | Constructor injection | Method parameter injection, no constructors needed |
| **Registration** | Attributes, global config, or `AddEndpointFilter()` | Inline methods, `[Middleware]`, `Configure(HttpChain)`, or `IHttpPolicy` |
| **Short-circuit** | Set `context.Result` or return early from `next()` | Return `IResult`, `ProblemDetails`, or nullable types |
| **Runtime cost** | Delegate chains assembled at runtime | Compiled directly into generated source code |
| **Data passing** | `HttpContext.Items` dictionary or `context.Arguments` | Method return values automatically injected as handler parameters |
| **Validation** | Runtime errors if filter has wrong dependencies | Build errors from `codegen write` if middleware parameters can't be resolved |

The key insight is that Wolverine middleware is **just methods**. No interfaces, no base classes,
no ceremony. The framework discovers them by naming convention and compiles them directly into the
request handling code.

## Method Names and Scope

If you don't like the conventional method names, put `[WolverineBefore]`, `[WolverineAfter]`, or `[WolverineFinally]` on a method with any other name.

The same middleware conventions apply to message handlers, and a class can even be [both an HTTP endpoint and a message handler](/tutorials/http-and-messaging). In that case, those
attributes also let you say that a method is only for one or the other, with `[WolverineBefore(MiddlewareScoping.HttpEndpoints)]` for example. See
[that tutorial](/tutorials/http-and-messaging) for what does and doesn't work with it.

## Further Reading

- [Wolverine.HTTP Middleware](/guide/http/middleware): full reference documentation
- [Wolverine.HTTP Policies](/guide/http/policies): `IHttpPolicy` reference
- [Handler Middleware](/guide/handlers/middleware): middleware for message handlers (same conventions)
- [Railway Programming with Wolverine](/tutorials/railway-programming): validation and data loading patterns
- [One Handler for HTTP and Messaging](/tutorials/http-and-messaging): middleware that only applies to one of them
- [Migrating from MVC Controllers](/tutorials/from-mvc) and [Migrating from Minimal APIs](/tutorials/from-minimal-api): the endpoints themselves
