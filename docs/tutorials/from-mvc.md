# Migrating from MVC Controllers to Wolverine.HTTP

This tutorial provides side-by-side conversions between ASP.NET Core MVC/Web API controllers and
their Wolverine.HTTP equivalents. If you've been building APIs with `ControllerBase` and
`[ApiController]`, this will show you how each pattern maps to Wolverine.

::: tip
Have a lot of endpoints to convert? The [JasperFx AI Skills](https://ai-skills.jasperfx.net) include one for exactly this, `wolverine-converting-from-mvc-core`, so
that your AI assistant does the conversion the way this guide describes.
:::

::: tip
For filter and middleware migration specifically, see
[Migrating from MVC/Minimal API Filters](/tutorials/middleware-migration).
:::

## Basic CRUD Controller

### MVC Controller

```csharp
[ApiController]
[Route("api/[controller]")]
public class OrdersController : ControllerBase
{
    private readonly IOrderRepository _repo;

    public OrdersController(IOrderRepository repo) => _repo = repo;

    [HttpGet("{id}")]
    public async Task<ActionResult<Order>> GetById(int id)
    {
        var order = await _repo.GetByIdAsync(id);
        if (order == null) return NotFound();
        return Ok(order);
    }

    [HttpPost]
    public async Task<ActionResult<Order>> Create(CreateOrderRequest request)
    {
        var order = new Order { ProductName = request.ProductName };
        await _repo.SaveAsync(order);
        return CreatedAtAction(nameof(GetById), new { id = order.Id }, order);
    }

    [HttpPut("{id}")]
    public async Task<IActionResult> Update(int id, UpdateOrderRequest request)
    {
        var order = await _repo.GetByIdAsync(id);
        if (order == null) return NotFound();
        order.ProductName = request.ProductName;
        await _repo.SaveAsync(order);
        return NoContent();
    }

    [HttpDelete("{id}")]
    public async Task<IActionResult> Delete(int id)
    {
        var order = await _repo.GetByIdAsync(id);
        if (order == null) return NotFound();
        await _repo.DeleteAsync(id);
        return NoContent();
    }
}
```

### Wolverine Endpoints

In Wolverine, there is no controller base class. Each endpoint is a plain method on a plain class.
You can organize endpoints however you like -- one class per endpoint, or group related endpoints
in a single class:

<!-- snippet: sample_mvc_order_endpoints -->
<a id='snippet-sample_mvc_order_endpoints'></a>
```cs
public static class OrderEndpoints
{
    [WolverineGet("/api/orders/{id}")]
    public static Order GetById([Entity] Order order) => order;

    [WolverinePost("/api/orders")]
    public static async Task<CreationResponse<Guid>> Create(CreateOrderRequest request, IOrderRepository repo)
    {
        var order = new Order { Id = Guid.CreateVersion7(), ProductName = request.ProductName };
        await repo.SaveAsync(order);
        return new CreationResponse<Guid>($"/api/orders/{order.Id}", order.Id);
    }

    // No response body, so this is a 204
    [WolverineDelete("/api/orders/{id}")]
    public static Task Delete([Entity] Order order, IOrderRepository repo)
        => repo.DeleteAsync(order.Id);
}

public static class UpdateOrderEndpoint
{
    // Runs first. Its return value is handed to Put()
    public static Task<Order?> LoadAsync(Guid id, IOrderRepository repo)
        => repo.GetByIdAsync(id);

    [WolverinePut("/api/orders/{id}")]
    public static Task Put(
        UpdateOrderRequest request,

        // A 404 when LoadAsync() found nothing
        [Required] Order? order,
        IOrderRepository repo)
    {
        order!.ProductName = request.ProductName;
        return repo.SaveAsync(order);
    }
}
```
<sup><a href='https://github.com/JasperFx/wolverine/blob/main/src/Samples/TutorialSamples/Mvc/Orders.cs#L49-L87' title='Snippet source file'>snippet source</a> | <a href='#snippet-sample_mvc_order_endpoints' title='Start of snippet'>anchor</a></sup>
<!-- endSnippet -->

If you can do without the custom repository wrappers too, an update is even shorter. Wolverine loads the order with `[Entity]`, and saves it because of the
[`Update<Order>` side effect](/guide/handlers/side-effects#storage-side-effects):

<!-- snippet: sample_mvc_order_endpoints_without_repository -->
<a id='snippet-sample_mvc_order_endpoints_without_repository'></a>
```cs
public static class RenameOrderEndpoint
{
    [WolverinePut("/api/orders/{id}/name")]
    public static Update<Order> Put(UpdateOrderRequest request, [Entity] Order order)
    {
        order.ProductName = request.ProductName;
        return Storage.Update(order);
    }
}
```
<sup><a href='https://github.com/JasperFx/wolverine/blob/main/src/Samples/TutorialSamples/Mvc/Orders.cs#L89-L99' title='Snippet source file'>snippet source</a> | <a href='#snippet-sample_mvc_order_endpoints_without_repository' title='Start of snippet'>anchor</a></sup>
<!-- endSnippet -->

**Key differences:**
- No `ControllerBase` inheritance, no constructor injection -- services are method parameters
- `[Entity]` handles loading + 404 in one shot (replaces the manual load-and-check pattern)
- `Load`/`LoadAsync` methods on the class replace the "fetch then check null" boilerplate
- `[Required]` on a nullable parameter returns 404 automatically if the loaded value is null
- `CreationResponse<T>` replaces `CreatedAtAction()` -- sets 201 + Location header. The body is the `url` and a `value`, the new id in this case, instead of the whole order
- An endpoint with nothing to return is a 204

## Dependency Injection

### MVC (Constructor Injection)

```csharp
[ApiController]
[Route("api/[controller]")]
public class ProductsController : ControllerBase
{
    private readonly IProductService _products;
    private readonly ILogger<ProductsController> _logger;
    private readonly IValidator<CreateProduct> _validator;

    public ProductsController(
        IProductService products,
        ILogger<ProductsController> logger,
        IValidator<CreateProduct> validator)
    {
        _products = products;
        _logger = logger;
        _validator = validator;
    }

    [HttpPost]
    public async Task<ActionResult<Product>> Create(CreateProduct command)
    {
        var result = await _validator.ValidateAsync(command);
        if (!result.IsValid) return BadRequest(result.Errors);

        var product = await _products.CreateAsync(command);
        _logger.LogInformation("Created product {Id}", product.Id);
        return CreatedAtAction(nameof(Get), new { id = product.Id }, product);
    }
}
```

### Wolverine (Method Parameter Injection)

<!-- snippet: sample_mvc_method_injection -->
<a id='snippet-sample_mvc_method_injection'></a>
```cs
public static class CreateProductEndpoint
{
    [WolverinePost("/api/products")]
    public static async Task<CreationResponse<Guid>> Post(
        CreateProduct command,       // deserialized from the request body
        IProductService products,    // injected from the IoC container
        ILogger logger)              // injected, with no <T> needed
    {
        var product = await products.CreateAsync(command);
        logger.LogInformation("Created product {Id}", product.Id);
        return new CreationResponse<Guid>($"/api/products/{product.Id}", product.Id);
    }
}
```
<sup><a href='https://github.com/JasperFx/wolverine/blob/main/src/Samples/TutorialSamples/Mvc/Orders.cs#L101-L115' title='Snippet source file'>snippet source</a> | <a href='#snippet-sample_mvc_method_injection' title='Start of snippet'>anchor</a></sup>
<!-- endSnippet -->

**Key differences:**
- No constructor -- each method declares exactly the dependencies it needs
- No field assignments, no `_` prefix convention
- Validation is handled via FluentValidation middleware or `Validate` methods, not manually
- Services are resolved per-method, not per-controller-instance

## Model Binding

### MVC

```csharp
[HttpGet]
public IActionResult Search(
    [FromQuery] string? name,
    [FromQuery] int page = 1,
    [FromQuery] int pageSize = 20,
    [FromHeader(Name = "X-Correlation-Id")] string? correlationId,
    [FromRoute] string category)
{
    // ...
}
```

### Wolverine

<!-- snippet: sample_mvc_model_binding -->
<a id='snippet-sample_mvc_model_binding'></a>
```cs
[WolverineGet("/api/products/{category}")]
public static ProductSearch Search(
    string category,                 // route parameter (matched by name)
    string? name,                    // query string (inferred for simple types)
    [FromHeader(Name = "X-Correlation-Id")] string? correlationId,
    int page = 1,                    // query string, with the default used when it's missing
    int pageSize = 20)
{
    return new ProductSearch(category, name, correlationId, page, pageSize);
}
```
<sup><a href='https://github.com/JasperFx/wolverine/blob/main/src/Samples/TutorialSamples/Mvc/Orders.cs#L135-L146' title='Snippet source file'>snippet source</a> | <a href='#snippet-sample_mvc_model_binding' title='Start of snippet'>anchor</a></sup>
<!-- endSnippet -->

**Binding rules comparison:**

| Source | MVC | Wolverine |
|--------|-----|-----------|
| Route | `[FromRoute]` or inferred | Inferred by parameter name matching route template |
| Query string | `[FromQuery]` or inferred for simple types | Inferred for simple types |
| Body | `[FromBody]` (or inferred with `[ApiController]`) | First complex type parameter (inferred) |
| Header | `[FromHeader]` | `[FromHeader]` |
| Service | `[FromServices]` | Inferred (no attribute needed) |
| Form | `[FromForm]` | `[FromForm]` |

## Request Body and [ApiController]

### MVC with [ApiController]

```csharp
[ApiController]  // enables automatic model validation and body binding
[Route("api/[controller]")]
public class OrdersController : ControllerBase
{
    [HttpPost]
    public ActionResult<Order> Create(CreateOrder command)
    {
        // [ApiController] automatically:
        // 1. Binds 'command' from request body
        // 2. Validates with DataAnnotations
        // 3. Returns 400 if ModelState is invalid
    }
}
```

### Wolverine

```csharp
public static class CreateOrderEndpoint
{
    [WolverinePost("/api/orders")]
    public static Order Post(CreateOrder command)
    {
        // Wolverine automatically deserializes 'command' from JSON body
        // (first complex type parameter is always the body)
    }
}
```

Wolverine does not validate the command unless you ask for it. If your models already have Data Annotations, turn on that middleware once, and
all of your endpoints answer an invalid request with a 400:

```csharp
app.MapWolverineEndpoints(opts =>
{
    opts.UseDataAnnotationsValidationProblemDetailMiddleware();
});
```

<!-- snippet: sample_mvc_data_annotations -->
<a id='snippet-sample_mvc_data_annotations'></a>
```cs
public record CreateShipment([property: Required] string? Address, [property: Range(1, 100)] int Boxes);

public static class CreateShipmentEndpoint
{
    [WolverinePost("/api/shipments")]
    public static CreateShipment Post(CreateShipment command) => command;
}
```
<sup><a href='https://github.com/JasperFx/wolverine/blob/main/src/Samples/TutorialSamples/Mvc/Orders.cs#L206-L214' title='Snippet source file'>snippet source</a> | <a href='#snippet-sample_mvc_data_annotations' title='Start of snippet'>anchor</a></sup>
<!-- endSnippet -->

## `ActionResult<T>` → Return Types

MVC uses `ActionResult<T>` extensively. Wolverine uses simpler return types:

### MVC

```csharp
[HttpGet("{id}")]
public async Task<ActionResult<Order>> Get(int id)
{
    var order = await _repo.FindAsync(id);
    if (order == null) return NotFound();
    return Ok(order);
}

[HttpPost]
public async Task<ActionResult<Order>> Create(CreateOrder command)
{
    var order = await _service.CreateAsync(command);
    return CreatedAtAction(nameof(Get), new { id = order.Id }, order);
}

[HttpDelete("{id}")]
public async Task<IActionResult> Delete(int id)
{
    await _repo.DeleteAsync(id);
    return NoContent();
}
```

### Wolverine

<!-- snippet: sample_mvc_return_types -->
<a id='snippet-sample_mvc_return_types'></a>
```cs
public static class ReturnTypeEndpoints
{
    // Return the object itself for a 200 with a JSON body
    [WolverineGet("/api/returns/{id}")]
    public static Order Get([Entity] Order order) => order;

    // A 201 with a Location header
    [WolverinePost("/api/returns")]
    public static CreationResponse<Guid> Create(CreateOrderRequest command)
    {
        var id = Guid.CreateVersion7();
        return new CreationResponse<Guid>($"/api/returns/{id}", id);
    }

    // No return value is a 204
    [WolverineDelete("/api/returns/{id}")]
    public static void Delete(Guid id)
    {
        // delete it
    }

    // An int is the status code
    [WolverinePost("/api/returns/{id}/archive")]
    public static int Archive(Guid id) => 202;

    // Need full control? IResult works too
    [WolverineGet("/api/returns/{id}/details")]
    public static async Task<IResult> GetDetails(Guid id, IOrderRepository repo)
    {
        var order = await repo.GetByIdAsync(id);
        return order is not null ? Results.Ok(order) : Results.NotFound();
    }
}
```
<sup><a href='https://github.com/JasperFx/wolverine/blob/main/src/Samples/TutorialSamples/Mvc/Orders.cs#L149-L183' title='Snippet source file'>snippet source</a> | <a href='#snippet-sample_mvc_return_types' title='Start of snippet'>anchor</a></sup>
<!-- endSnippet -->

**Return type mapping:**

| MVC | Wolverine |
|-----|-----------|
| `Ok(value)` | Return the value directly |
| `NotFound()` | Use `[Entity]` (auto 404) or return `Results.NotFound()` |
| `CreatedAtAction(...)` | Return `CreationResponse<T>(url, value)` |
| `Accepted(...)` | Return `AcceptResponse(url)` |
| `NoContent()` | Return nothing (`void` or `Task`) |
| `BadRequest(...)` | Return `ProblemDetails` from a `Validate` method |
| `StatusCode(n)` | Return `n` (int) |
| Any `IActionResult` | Return `IResult` (Minimal API result type) |

## ModelState Validation → Validate Methods

### MVC

```csharp
[HttpPost]
public ActionResult<Order> Create(CreateOrder command)
{
    if (!ModelState.IsValid)
        return BadRequest(ModelState);

    // Or with [ApiController], this check happens automatically
}
```

### Wolverine

```csharp
public static class CreateOrderEndpoint
{
    public static ProblemDetails Validate(CreateOrder command)
    {
        if (string.IsNullOrWhiteSpace(command.ProductName))
            return new ProblemDetails
            {
                Detail = "Product name is required",
                Status = 400
            };

        return WolverineContinue.NoProblems;
    }

    [WolverinePost("/api/orders")]
    public static Order Post(CreateOrder command) { ... }
}
```

Or use [Fluent Validation](/guide/http/fluentvalidation) with the `WolverineFx.Http.FluentValidation` package:

```csharp
// Register once at startup
app.MapWolverineEndpoints(opts =>
{
    opts.UseFluentValidationProblemDetailMiddleware();
});
```

<!-- snippet: sample_mvc_fluent_validation -->
<a id='snippet-sample_mvc_fluent_validation'></a>
```cs
// Discovered and applied automatically
public class CreateInvoiceValidator : AbstractValidator<CreateInvoice>
{
    public CreateInvoiceValidator()
    {
        RuleFor(x => x.ProductName).NotEmpty();
        RuleFor(x => x.Quantity).GreaterThan(0);
    }
}

public record CreateInvoice(string ProductName, int Quantity);

public static class CreateInvoiceEndpoint
{
    // No validation code needed here. A bad request never gets this far
    [WolverinePost("/api/invoices")]
    public static CreateInvoice Post(CreateInvoice command) => command;
}
```
<sup><a href='https://github.com/JasperFx/wolverine/blob/main/src/Samples/TutorialSamples/Mvc/Orders.cs#L185-L204' title='Snippet source file'>snippet source</a> | <a href='#snippet-sample_mvc_fluent_validation' title='Start of snippet'>anchor</a></sup>
<!-- endSnippet -->

## Controller Filters → Wolverine Middleware

### MVC (Attribute Filters on Controller)

```csharp
[Authorize]
[ServiceFilter(typeof(AuditFilter))]
[ApiController]
[Route("api/[controller]")]
public class AdminController : ControllerBase
{
    [HttpPost("reset")]
    public IActionResult Reset() { ... }

    [HttpPost("purge")]
    public IActionResult Purge() { ... }
}
```

### Wolverine (Middleware on Class)

<!-- snippet: sample_mvc_class_middleware -->
<a id='snippet-sample_mvc_class_middleware'></a>
```cs
[Middleware(typeof(AuditMiddleware))]
public static class AdminEndpoints
{
    [WolverinePost("/api/admin/reset")]
    public static void Reset() { }

    [WolverinePost("/api/admin/purge")]
    public static void Purge() { }
}
```
<sup><a href='https://github.com/JasperFx/wolverine/blob/main/src/Samples/TutorialSamples/Mvc/Orders.cs#L221-L231' title='Snippet source file'>snippet source</a> | <a href='#snippet-sample_mvc_class_middleware' title='Start of snippet'>anchor</a></sup>
<!-- endSnippet -->

`[Authorize]` works on these classes and methods just like it does on a controller.

For comprehensive filter migration examples, see
[Migrating from MVC/Minimal API Filters](/tutorials/middleware-migration).

## Cascading Messages (No MVC Equivalent)

This is a capability MVC controllers simply don't have. A Wolverine endpoint can publish messages just by returning them along with the HTTP response:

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
<sup><a href='https://github.com/JasperFx/wolverine/blob/main/src/Samples/TutorialSamples/MinimalApi/Endpoints.cs#L139-L157' title='Snippet source file'>snippet source</a> | <a href='#snippet-sample_minimal_api_cascading_message' title='Start of snippet'>anchor</a></sup>
<!-- endSnippet -->

With [transactional middleware](/guide/durability/) the message is stored in the same database transaction as the order, and goes out after the commit. It isn't lost if
the process crashes, and it isn't sent if the transaction fails.

::: tip
Not ready to convert a controller yet? It can still use Wolverine [as a mediator](/tutorials/mediator), or publish messages through
[the transactional outbox](/guide/durability/) in the meantime.
:::

## Registration

### MVC

```csharp
var builder = WebApplication.CreateBuilder(args);
builder.Services.AddControllers();

var app = builder.Build();
app.MapControllers();  // discovers controllers by convention
```

### Wolverine

```csharp
var builder = WebApplication.CreateBuilder(args);
builder.Host.UseWolverine();

// Required for Wolverine.HTTP
builder.Services.AddWolverineHttp();

var app = builder.Build();
app.MapWolverineEndpoints();  // discovers endpoints by attribute scanning
```

Both frameworks use automatic discovery. MVC finds classes inheriting `ControllerBase`;
Wolverine finds methods decorated with `[WolverineGet]`, `[WolverinePost]`, etc. You can use both in one application, so convert one controller at a time.

::: warning
In the `Production` environment, Wolverine expects [pre-generated code](/guide/codegen). Replace `app.Run()` with `return await app.RunJasperFxCommands(args);`, and run
`dotnet run -- codegen write` as part of your build. Otherwise the application stops at startup with a `MissingPreBuiltTypesException`.
:::

## Summary

| Concept | MVC Controller | Wolverine.HTTP |
|---------|---------------|----------------|
| **Base class** | `ControllerBase` required | No base class -- plain static classes |
| **DI pattern** | Constructor injection | Method parameter injection |
| **Route prefix** | `[Route("api/[controller]")]` | Full route in attribute, or `[RoutePrefix]` / `opts.RoutePrefix()` |
| **Body binding** | `[FromBody]` or `[ApiController]` inferred | First complex param (always inferred) |
| **Validation** | ModelState + `[ApiController]` | `Validate` methods, or Data Annotations and Fluent Validation middleware |
| **Responses** | `ActionResult<T>`, `IActionResult` | Direct return, `IResult`, `CreationResponse<T>`, or `int` |
| **Filters** | `IActionFilter`, `IExceptionFilter`, etc. | `Before`/`After`/`Finally` methods |
| **Entity loading** | Manual in action or filter | `[Entity]` attribute or `Load`/`LoadAsync` method |
| **Async messaging** | Not built-in | Tuple returns, `OutgoingMessages` |
| **Registration** | `AddControllers()` + `MapControllers()` | `UseWolverine()` + `AddWolverineHttp()` + `MapWolverineEndpoints()` |

## Further Reading

- [Wolverine.HTTP Endpoints](/guide/http/endpoints) -- full endpoint reference
- [Wolverine for MediatR Users](/introduction/from-mediatr) -- if you're using MediatR with MVC
- [Migrating from MVC/Minimal API Filters](/tutorials/middleware-migration) -- filter migration
- [Railway Programming](/tutorials/railway-programming) -- validation and loading patterns
- [Publishing Messages from HTTP](/guide/http/messaging) -- cascading messages guide

- [One Handler for HTTP and Messages](/tutorials/http-and-messaging) -- one implementation for both
- [Exception Handling](/guide/http/exception-handling) -- what replaces your exception filters
