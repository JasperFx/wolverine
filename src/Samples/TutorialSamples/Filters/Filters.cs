using System.ComponentModel.DataAnnotations;
using System.Diagnostics;
using System.Security.Claims;
using JasperFx;
using JasperFx.CodeGeneration;
using JasperFx.CodeGeneration.Services;
using JasperFx.Core.Reflection;
using Marten;
using Microsoft.AspNetCore.Builder;
using Microsoft.AspNetCore.Http;
using Microsoft.AspNetCore.Http.HttpResults;
using Microsoft.AspNetCore.Mvc;
using Microsoft.Extensions.Logging;
using Wolverine;
using Wolverine.Attributes;
using Wolverine.Configuration;
using Wolverine.Http;
using Wolverine.Marten;
using Wolverine.Persistence;

namespace TutorialSamples.Filters;

public class Order
{
    public Guid Id { get; set; }
    public string Name { get; set; } = "";
}

public record UpdateOrderRequest(string Name);
public record CancelOrder(Guid Id);

#region sample_filters_logging_middleware
public static class LoggingMiddleware
{
    // Dependencies are method parameters, so there's no constructor
    public static void Before(HttpContext context, ILogger logger)
    {
        logger.LogInformation("Executing {Path}", context.Request.Path);
    }
}
#endregion

public static class LoggedOrderEndpoint
{
    #region sample_filters_middleware_attribute
    [Middleware(typeof(LoggingMiddleware))]
    [WolverineGet("/orders/{id}")]
    public static Order Get([Entity] Order order) => order;
    #endregion
}

#region sample_filters_before_on_endpoint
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
#endregion

#region sample_filters_api_key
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
#endregion

#region sample_filters_nullable_result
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
#endregion

#region sample_filters_load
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
#endregion

#region sample_filters_entity
public static class RenameOrderEndpoint
{
    [WolverinePut("/orders/{id}/name")]
    public static Update<Order> Put(UpdateOrderRequest request, [Entity] Order order)
    {
        order.Name = request.Name;
        return Storage.Update(order);
    }
}
#endregion

#region sample_filters_after
public static class CustomHeaderMiddleware
{
    public static void After(HttpContext context)
    {
        context.Response.Headers["X-Custom"] = "value";
    }
}
#endregion

public class CustomHeaderEndpoint
{
    [Middleware(typeof(CustomHeaderMiddleware))]
    [WolverineGet("/custom-header")]
    public static Order Get() => new() { Name = "Hat" };
}

#region sample_filters_stopwatch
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
#endregion

#region sample_filters_inline_before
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
#endregion

#region sample_filters_attribute_placement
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
#endregion

public static class SeveralMiddlewareEndpoint
{
    #region sample_filters_several_middleware
    [Middleware(typeof(LoggingMiddleware), typeof(AuthMiddleware))]
    [WolverinePost("/orders/import")]
    public static string Post() => "imported";
    #endregion
}

public class NotFoundException(string message) : Exception(message);

#region sample_filters_not_found_middleware
public static class NotFoundMiddleware
{
    public static IResult OnException(NotFoundException ex)
    {
        return Results.NotFound();
    }
}
#endregion

public static class FindOrderEndpoint
{
    [WolverineGet("/orders/named/{name}")]
    public static async Task<Order> Get(string name, IQuerySession session)
    {
        return await session.Query<Order>().FirstOrDefaultAsync(x => x.Name == name)
               ?? throw new NotFoundException($"No order named {name}");
    }
}

// Records the order of things for the test, when the endpoint throws
public static class RecordingMiddleware
{
    public static readonly List<string> Calls = [];

    public static void Before() => Calls.Add("Before");

    public static IResult OnException(InvalidOperationException ex)
    {
        Calls.Add("OnException");
        return Results.StatusCode(422);
    }

    public static void Finally() => Calls.Add("Finally");
}

public static class ThrowingEndpoint
{
    [Middleware(typeof(RecordingMiddleware))]
    [WolverineGet("/throws")]
    public static string Get()
    {
        RecordingMiddleware.Calls.Add("Endpoint");
        throw new InvalidOperationException("Nope");
    }
}

// The same, with the methods on the endpoint class itself
public static class InlineThrowingEndpoint
{
    public static readonly List<string> Calls = [];

    public static IResult OnException(InvalidOperationException ex)
    {
        Calls.Add("OnException");
        return Results.StatusCode(422);
    }

    public static void Finally() => Calls.Add("Finally");

    [WolverineGet("/throws/inline")]
    public static string Get()
    {
        Calls.Add("Endpoint");
        throw new InvalidOperationException("Nope");
    }
}

#region sample_filters_configure_chain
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
#endregion

public static class AuditMiddleware
{
    public static void Before(HttpContext context) => context.Response.Headers["X-Audited"] = "true";
}

public interface IReportService
{
    string Build();
}

public class ReportService : IReportService
{
    public string Build() => "report";
}

public static class ReportEndpoint
{
    [WolverineGet("/report")]
    public static string Get(IReportService reports) => reports.Build();
}

#region sample_filters_http_policy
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
#endregion

#region sample_filters_tuple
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
#endregion

public static class FilterConfiguration
{
    public static void Configure(WolverineHttpOptions opts)
    {
        #region sample_filters_global_middleware
        // Every Wolverine endpoint
        opts.AddMiddleware(typeof(LoggingMiddleware));

        // Only the endpoints a filter picks
        opts.AddMiddleware(typeof(AuditMiddleware),
            chain => chain.Method.HandlerType == typeof(WarehouseEndpoints));

        // Or a policy, for more complicated rules
        opts.AddPolicy<AuditReportsPolicy>();
        #endregion

        #region sample_filters_not_found_registration
        opts.AddMiddleware(typeof(NotFoundMiddleware));
        #endregion
    }
}
