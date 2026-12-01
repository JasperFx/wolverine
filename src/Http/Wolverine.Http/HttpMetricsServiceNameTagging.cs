using Microsoft.AspNetCore.Builder;
using Microsoft.AspNetCore.Hosting;
using Microsoft.AspNetCore.Http;
using Microsoft.AspNetCore.Http.Features;
using Microsoft.Extensions.DependencyInjection;
using Microsoft.Extensions.DependencyInjection.Extensions;
using Wolverine.Runtime;

namespace Wolverine.Http;

public static class HttpMetricsServiceCollectionExtensions
{
    /// <summary>
    /// GH-6056. Opt in to tagging ASP.NET Core's own <c>http.server.request.duration</c> measurements (meter
    /// <c>Microsoft.AspNetCore.Hosting</c>) with this service's name, under the same <c>source</c> tag
    /// (<see cref="MetricsConstants.SourceKey" />) every Wolverine instrument carries. A middleware registered at
    /// the front of the request pipeline adds the tag, so it covers every endpoint: Wolverine.Http endpoints, Minimal
    /// API, MVC controllers and gRPC.
    /// </summary>
    /// <remarks>
    /// The application still exports the hosting meter itself (<c>AddMeter("Microsoft.AspNetCore.Hosting")</c> or
    /// <c>AddAspNetCoreInstrumentation()</c>); this only enriches it. When nothing listens to that meter, ASP.NET
    /// Core supplies no <see cref="IHttpMetricsTagsFeature" /> and the middleware does nothing. Opt-in because a new
    /// tag splits every existing series.
    /// </remarks>
    public static IServiceCollection TagHttpMetricsWithServiceName(this IServiceCollection services)
    {
        services.TryAddEnumerable(ServiceDescriptor.Singleton<IStartupFilter, HttpMetricsServiceNameStartupFilter>());
        return services;
    }
}

internal sealed class HttpMetricsServiceNameStartupFilter : IStartupFilter
{
    public Action<IApplicationBuilder> Configure(Action<IApplicationBuilder> next)
    {
        return app =>
        {
            var tag = new HttpMetricsServiceNameTag(app.ApplicationServices);
            app.Use(tag.Invoke);
            next(app);
        };
    }
}

internal sealed class HttpMetricsServiceNameTag
{
    private readonly IServiceProvider _services;
    private KeyValuePair<string, object?>? _tag;

    public HttpMetricsServiceNameTag(IServiceProvider services)
    {
        _services = services;
    }

    // Resolved on the first request rather than when the pipeline is built: Wolverine settles its service name
    // while it bootstraps
    internal KeyValuePair<string, object?> Tag =>
        _tag ??= new KeyValuePair<string, object?>(MetricsConstants.SourceKey,
            _services.GetRequiredService<IWolverineRuntime>().Options.ServiceName);

    public Task Invoke(HttpContext context, Func<Task> next)
    {
        context.Features.Get<IHttpMetricsTagsFeature>()?.Tags.Add(Tag);
        return next();
    }
}
