using System.Security.Claims;
using Marten;
using Microsoft.AspNetCore.Authorization;
using Microsoft.AspNetCore.Builder;
using JasperFx;
using Microsoft.AspNetCore.Http;
using Microsoft.Extensions.DependencyInjection;
using Microsoft.Extensions.Hosting;
using Microsoft.AspNetCore.Mvc;
using Microsoft.Extensions.Logging;
using JasperFx.Core.Reflection;
using Wolverine;
using Wolverine.Http;
using Wolverine.Persistence;

namespace TutorialSamples.MinimalApi.FirstVersion
{
    #region sample_minimal_api_get_with_repository
    public static class GetOrderEndpoint
    {
        [WolverineGet("/api/orders/{id}")]
        public static async Task<IResult> Get(Guid id, IOrderRepository repo)
        {
            var order = await repo.GetByIdAsync(id);
            return order is not null ? Results.Ok(order) : Results.NotFound();
        }
    }
    #endregion

    #region sample_minimal_api_post_with_repository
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
    #endregion
}

namespace TutorialSamples.MinimalApi
{
    #region sample_minimal_api_get_with_entity
    public static class GetOrderEndpoint
    {
        [WolverineGet("/api/orders/{id}")]
        public static Order Get([Entity] Order order) => order;
    }
    #endregion

    public static class ListOrdersEndpoint
    {
        #region sample_minimal_api_parameter_binding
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
        #endregion
    }

    #region sample_minimal_api_query_object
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
    #endregion

    #region sample_minimal_api_as_parameters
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
    #endregion

    #region sample_minimal_api_accept_response
    public static class ShipOrderEndpoint
    {
        // A 202 with the Location header
        [WolverinePost("/api/orders/{id}/ship")]
        public static AcceptResponse Post(Guid id) => new($"/api/orders/{id}/shipment");
    }
    #endregion

    #region sample_minimal_api_validate_messages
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
    #endregion

    #region sample_minimal_api_route_prefix_attribute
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
    #endregion

    public record UploadResult(string FileName, string Description, int Length);

    public static class UploadEndpoint
    {
        #region sample_minimal_api_upload
        [WolverinePost("/api/upload")]
        public static async Task<UploadResult> Post([FromForm] string description, IFormFile file)
        {
            using var reader = new StreamReader(file.OpenReadStream());
            var text = await reader.ReadToEndAsync();

            return new UploadResult(file.FileName, description, text.Length);
        }
        #endregion
    }

    #region sample_minimal_api_authorization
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
    #endregion

    #region sample_minimal_api_validate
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
    #endregion

    #region sample_minimal_api_cascading_message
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
    #endregion

    #region sample_minimal_api_several_messages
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
    #endregion

    public static class OpenApiEndpoint
    {
        #region sample_minimal_api_openapi
        [Tags("Orders")]
        [EndpointDescription("Get an order by ID")]
        [WolverineGet("/api/orders/{id}/details", OperationId = "GetOrderDetails")]
        public static Order Get([Entity] Order order) => order;
        #endregion
    }

    public static class LoggingMiddleware
    {
        public static void Before(HttpContext context, ILogger logger)
        {
            logger.LogInformation("Executing {Path}", context.Request.Path);
            context.Response.Headers["X-Logged"] = "true";
        }
    }

    public static class Configuration
    {
        public static void PolicyForNamespace(WolverineHttpOptions opts)
        {
            #region sample_minimal_api_middleware_by_namespace
            opts.AddMiddleware(typeof(LoggingMiddleware),
                chain => chain.Method.HandlerType.IsInNamespace("TutorialSamples.MinimalApi"));
            #endregion
        }

        public static void RoutePrefixForNamespace(WolverineHttpOptions opts)
        {
            #region sample_minimal_api_route_prefix_namespace
            // Every endpoint in this namespace, and its child namespaces
            opts.RoutePrefix("api/shipping", forEndpointsInNamespace: "TutorialSamples.MinimalApi.Shipping");
            #endregion
        }

        public static void RequireAuthorization(WebApplication app)
        {
            #region sample_minimal_api_require_authorization
            app.MapWolverineEndpoints(opts =>
            {
                opts.RequireAuthorizeOnAll();
            });
            #endregion
        }

        public static void MapToHandlers(WebApplication app)
        {
            #region sample_minimal_api_map_to_wolverine
            // The same as app.MapPost("/orders", (CreateOrder cmd, IMessageBus bus) => bus.InvokeAsync(cmd));
            app.MapPostToWolverine<CreateOrder>("/orders");

            // With a response type
            app.MapPostToWolverine<CreateOrder, OrderConfirmation>("/orders/confirmed");

            // For PUT and DELETE too. The message always comes from the request body
            app.MapPutToWolverine<UpdateOrder>("/orders");
            app.MapDeleteToWolverine<DeleteOrder>("/orders");
            #endregion
        }
    }
}

namespace TutorialSamples.MinimalApi.Shipping
{
    public static class ShipmentEndpoints
    {
        // GET /api/shipping/shipments, from the prefix for this namespace
        [WolverineGet("/shipments")]
        public static string[] Get() => ["One", "Two"];
    }
}

namespace TutorialSamples.MinimalApi
{
    public static class MinimalApiProgram
    {
        public static async Task<int> RunAsync(string[] args)
        {
            #region sample_minimal_api_registration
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
            #endregion
        }
    }
}
