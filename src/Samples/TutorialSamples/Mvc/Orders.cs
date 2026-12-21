using JasperFx.Core.Reflection;
using Marten;
using System.ComponentModel.DataAnnotations;
using FluentValidation;
using JasperFx;
using Microsoft.AspNetCore.Authorization;
using Microsoft.AspNetCore.Builder;
using Microsoft.AspNetCore.Http;
using Microsoft.Extensions.DependencyInjection;
using Microsoft.Extensions.Hosting;
using Wolverine.FluentValidation;
using Microsoft.AspNetCore.Mvc;
using Microsoft.Extensions.Logging;
using Wolverine;
using Wolverine.Attributes;
using Wolverine.Http;
using Wolverine.Http.FluentValidation;
using Wolverine.Persistence;

namespace TutorialSamples.Mvc;

public class Order
{
    public Guid Id { get; set; }
    public string ProductName { get; set; } = "";
}

public record CreateOrderRequest(string ProductName, int Quantity = 1);
public record UpdateOrderRequest(string ProductName);

public interface IOrderRepository
{
    Task<Order?> GetByIdAsync(Guid id);
    Task SaveAsync(Order order);
    Task DeleteAsync(Guid id);
}

public class OrderRepository(IDocumentSession session) : IOrderRepository
{
    public Task<Order?> GetByIdAsync(Guid id) => session.LoadAsync<Order>(id);

    public async Task SaveAsync(Order order)
    {
        session.Store(order);
        await session.SaveChangesAsync();
    }

    public async Task DeleteAsync(Guid id)
    {
        session.Delete<Order>(id);
        await session.SaveChangesAsync();
    }
}

#region sample_mvc_order_endpoints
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
#endregion

#region sample_mvc_order_endpoints_without_repository
public static class RenameOrderEndpoint
{
    [WolverinePut("/api/orders/{id}/name")]
    public static Update<Order> Put(UpdateOrderRequest request, [Entity] Order order)
    {
        order.ProductName = request.ProductName;
        return Storage.Update(order);
    }
}
#endregion

#region sample_mvc_method_injection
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
#endregion

public record CreateProduct(string Name);
public record Product(Guid Id, string Name);

public interface IProductService
{
    Task<Product> CreateAsync(CreateProduct command);
}

public class ProductService : IProductService
{
    public Task<Product> CreateAsync(CreateProduct command)
        => Task.FromResult(new Product(Guid.CreateVersion7(), command.Name));
}

public record ProductSearch(string Category, string? Name, string? CorrelationId, int Page, int PageSize);

public static class SearchProductsEndpoint
{
    #region sample_mvc_model_binding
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
    #endregion
}

#region sample_mvc_return_types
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

    // A 202 with a Location header, for work that finishes later
    [WolverinePost("/api/returns/{id}/refund")]
    public static AcceptResponse Refund(Guid id) => new($"/api/returns/{id}/refund");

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
#endregion

#region sample_mvc_fluent_validation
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
#endregion

#region sample_mvc_data_annotations
public record CreateShipment([property: Required] string? Address, [property: Range(1, 100)] int Boxes);

public static class CreateShipmentEndpoint
{
    [WolverinePost("/api/shipments")]
    public static CreateShipment Post(CreateShipment command) => command;
}
#endregion

public static class AuditMiddleware
{
    public static void Before(HttpContext context) => context.Response.Headers["X-Audited"] = "true";
}

#region sample_mvc_class_middleware
[Authorize]
[Middleware(typeof(AuditMiddleware))]
public static class AdminEndpoints
{
    [WolverinePost("/api/admin/reset")]
    public static void Reset() { }

    [WolverinePost("/api/admin/purge")]
    public static void Purge() { }
}
#endregion

#region sample_mvc_request_body
public record CreateCustomer(string Name);

public record Customer(Guid Id, string Name);

public static class CreateCustomerEndpoint
{
    // Wolverine deserializes "command" from the JSON body, because
    // the first complex type parameter is always the body
    [WolverinePost("/api/customers")]
    public static Customer Post(CreateCustomer command) => new(Guid.CreateVersion7(), command.Name);
}
#endregion

// A controller that hasn't been converted yet
[ApiController]
[Route("api/legacy-orders")]
public class LegacyOrdersController : ControllerBase
{
    [HttpGet("{id}")]
    public ActionResult<string> Get(Guid id) => Ok($"Order {id} from a controller");
}

public static class MvcConfiguration
{
    public static void Wolverine(WolverineOptions opts)
    {
        #region sample_mvc_fluent_validation_wolverine
        // Inside of UseWolverine(), to find and register the validators
        opts.UseFluentValidation();
        #endregion
    }

    public static void Http(WolverineHttpOptions opts)
    {
        #region sample_mvc_fluent_validation_http
        // Inside of MapWolverineEndpoints()
        opts.UseFluentValidationProblemDetailMiddleware();
        #endregion

        #region sample_mvc_data_annotations_http
        // Inside of MapWolverineEndpoints()
        opts.UseDataAnnotationsValidationProblemDetailMiddleware();
        #endregion
    }
}

public static class MvcProgram
{
    public static async Task<int> RunAsync(string[] args)
    {
        #region sample_mvc_registration
        var builder = WebApplication.CreateBuilder(args);

        // Your controllers keep working while you convert them
        builder.Services.AddControllers();

        builder.Host.UseWolverine();

        // Required for Wolverine.HTTP
        builder.Services.AddWolverineHttp();

        var app = builder.Build();

        app.MapControllers();

        // Discovers endpoints by attribute scanning
        app.MapWolverineEndpoints();

        return await app.RunJasperFxCommands(args);
        #endregion
    }
}
