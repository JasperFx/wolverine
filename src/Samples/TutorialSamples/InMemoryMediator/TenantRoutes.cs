using InMemoryMediator.Items;
using Microsoft.AspNetCore.Builder;
using Microsoft.AspNetCore.Http;
using Microsoft.AspNetCore.Routing;
using Wolverine;
using Wolverine.Http;

namespace InMemoryMediator.Tenancy;

public static class TenantRoutes
{
    public static void MapWithMediator(WebApplication app)
    {
        #region sample_inmemorymediator_invoke_for_tenant
        app.MapPost("/{tenant}/items/create", (string tenant, CreateItemCommand cmd, IMessageBus bus)
            => bus.InvokeForTenantAsync(tenant, cmd));
        #endregion
    }

    public static void MapWithWolverineHttp(WebApplication app)
    {
        #region sample_inmemorymediator_http_tenant_detection
        app.MapWolverineEndpoints(opts =>
        {
            // Applies to every Wolverine.HTTP endpoint with a {tenant} route argument
            opts.TenantId.IsRouteArgumentNamed("tenant");
        });
        #endregion
    }
}

public static class CurrentTenantEndpoint
{
    [WolverineGet("/{tenant}/tenant")]
    public static string Get(string tenant, IMessageContext context) => context.TenantId ?? "none";
}
