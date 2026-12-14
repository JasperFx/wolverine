using JasperFx.Core.Reflection;
using Microsoft.AspNetCore.Mvc.ApiExplorer;
using Microsoft.AspNetCore.Routing;
using Microsoft.Extensions.DependencyInjection;
using Microsoft.Extensions.Logging;
using Wolverine.Http.Resources;

namespace Wolverine.Http;

internal class WolverineApiDescriptionProvider : IApiDescriptionProvider
{
    private readonly WolverineHttpOptions _options;
    private readonly ILogger<WolverineApiDescriptionProvider> _logger;

    // Swashbuckle 10 rejects QUERY and fails generation for the entire document.
    private readonly bool _omitQuery = true;

    public WolverineApiDescriptionProvider(WolverineHttpOptions options,
        ILogger<WolverineApiDescriptionProvider> logger, IServiceProvider services)
    {
        _options = options;
        _logger = logger;
#if NET11_0_OR_GREATER
        // NSwag 14 writes QUERY as a standard operation in a 3.0 document. All generators share ApiExplorer.
        _omitQuery = services.GetService<IServiceProviderIsService>() is not { } registrations ||
                     OpenApiGeneratorDetection.HasNSwag(registrations);
#endif
    }

    public void OnProvidersExecuting(ApiDescriptionProviderContext context)
    {
        // Read the HttpGraph: it is complete as soon as MapWolverineEndpoints() has run,
        // while the composite EndpointDataSource only fills at server start — and ASP.NET
        // Core caches the first ApiExplorer read for the host lifetime, however early it is.
        if (_options.Endpoints is not { } graph)
        {
            return;
        }

        warnIfTheRouteTableIsIncomplete();

        foreach (var chain in graph.Chains)
        {
            // A chain added to the graph after MapWolverineEndpoints() has run never gets a
            // built RouteEndpoint, and CreateApiDescription() requires one
            if (chain.Endpoint == null)
            {
                continue;
            }

            if (chain.Method.HandlerType.HasAttribute<ExcludeFromDescriptionAttribute>() ||
                chain.Method.Method.HasAttribute<ExcludeFromDescriptionAttribute>())
            {
                continue;
            }

            foreach (var httpMethod in chain.HttpMethods)
            {
                if (_omitQuery && string.Equals(httpMethod, "QUERY", StringComparison.OrdinalIgnoreCase))
                {
                    continue;
                }

                context.Results.Add(chain.CreateApiDescription(httpMethod));
            }
        }
    }

    /// <summary>
    /// Making Wolverine's own descriptions start-independent (GH-3373) is only half an answer on a
    /// hybrid host: the minimal API and MVC providers that run after this one read the host's endpoints
    /// through an EndpointDataSource that ASP.NET Core does not fill until the server starts. Left alone,
    /// a pre-start read caches a document carrying every Wolverine route and none of theirs — which reads
    /// as correct and is not. MapWolverineEndpoints() publishes a view of the host's endpoints so that
    /// whatever is described here is the whole route table; this says so when it could not. See GH-3421.
    /// </summary>
    /// <remarks>
    /// Reading the ApiExplorer must not itself publish anything. The collection publishing writes is one
    /// ASP.NET Core enumerates unsynchronized on the startup thread, so a read from any other thread while
    /// the host is starting — a monitoring snapshot, say — would abort startup with "Collection was
    /// modified". See GH-4500.
    /// </remarks>
    private void warnIfTheRouteTableIsIncomplete()
    {
        if (_options.HostEndpointsPublished)
        {
            return;
        }

        if (_options.RouteBuilder is not { } routeBuilder)
        {
            return;
        }

        // The host has started, so ASP.NET Core has published its own endpoints and this read is complete
        // whatever Wolverine did or did not do at map time.
        if (HostEndpointDataSources.AnyPublished(routeBuilder.ServiceProvider))
        {
            return;
        }

        // Left: a pre-start read that Wolverine cannot complete — Wolverine's endpoints were mapped into a
        // route group, or a future ASP.NET Core moved RouteOptions.EndpointDataSources. ASP.NET Core caches
        // this read for the lifetime of the host, so say out loud that what it cached is partial. Discovering
        // that downstream — in a client team that cannot find an endpoint, or a generated SDK silently
        // missing one — costs far more than a warning here.
        _logger.LogWarning(
            "Wolverine could not publish this application's endpoints to ASP.NET Core's ApiExplorer, which " +
            "was read before the host started. ASP.NET Core caches that first read for the lifetime of the " +
            "host, and it describes Wolverine's HTTP endpoints while omitting any minimal API or MVC endpoint " +
            "in this application. Either read the ApiExplorer (OpenAPI/Swagger document generation) after " +
            "IHost.StartAsync(), or call MapWolverineEndpoints() on the WebApplication itself rather than on " +
            "a route group, which is the one shape Wolverine cannot publish from.");
    }

    public void OnProvidersExecuted(ApiDescriptionProviderContext context)
    {
    }

    // Ahead of ASP.NET Core's own providers (EndpointMetadataApiDescriptionProvider at -1100, MVC's
    // DefaultApiDescriptionProvider at -1000), so publishHostEndpoints() lands before they read.
    public int Order => -2000;
}
