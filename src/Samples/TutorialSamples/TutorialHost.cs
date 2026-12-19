using Alba;
using IntegrationTests;
using JasperFx.CodeGeneration;
using JasperFx.Resources;
using Marten;
using Microsoft.AspNetCore.Builder;
using Microsoft.Extensions.DependencyInjection;
using Wolverine;
using Wolverine.Http;
using Wolverine.Marten;

[assembly: Xunit.v3.Parallelization(Mode = Xunit.Sdk.ParallelMode.None)]

namespace TutorialSamples;

/// <summary>
/// Starts an application made of one tutorial's code. Every tutorial lives in its own namespace of this one assembly,
/// so each host only discovers the handlers and endpoints of the namespaces it is given
/// </summary>
public static class TutorialHost
{
    public static WebApplicationBuilder CreateBuilder(params string[] args)
        // Development, as "dotnet run" is with the launchSettings.json of the project templates
        => WebApplication.CreateBuilder(["--environment=Development", .. args]);

    public static void OnlyDiscover(this WolverineOptions opts, params string[] namespaces)
    {
        opts.ApplicationAssembly = typeof(TutorialHost).Assembly;
        opts.Durability.Mode = DurabilityMode.Solo;
        opts.Discovery.CustomizeHandlerDiscovery(q =>
            q.Excludes.WithCondition("Other tutorials", t => !namespaces.Contains(t.Namespace)));
    }

    public static void OnlyDiscover(this WolverineHttpOptions opts, params string[] namespaces)
        => opts.CustomizeHttpEndpointDiscovery(q =>
            q.Excludes.WithCondition("Other tutorials", t => !namespaces.Contains(t.Namespace)));

    public static async Task<IAlbaHost> StartWithMartenAsync(string schema, string[] namespaces,
        Action<WebApplicationBuilder>? configure = null,
        Action<WolverineOptions>? wolverine = null,
        Action<WolverineHttpOptions>? http = null,
        Action<WebApplication>? routes = null)
    {
        var builder = CreateBuilder();

        builder.Services.AddMarten(opts =>
        {
            opts.Connection(Servers.PostgresConnectionString);
            opts.DatabaseSchemaName = schema;
            opts.DisableNpgsqlLogging = true;
        }).IntegrateWithWolverine();

        builder.Host.UseWolverine(opts =>
        {
            opts.OnlyDiscover(namespaces);
            opts.Policies.AutoApplyTransactions();
            wolverine?.Invoke(opts);
        });

        builder.Services.AddResourceSetupOnStartup();
        builder.Services.AddWolverineHttp();
        configure?.Invoke(builder);

        var host = await AlbaHost.For(builder, app =>
        {
            routes?.Invoke(app);
            app.MapWolverineEndpoints(opts =>
            {
                opts.OnlyDiscover(namespaces);
                http?.Invoke(opts);
            });
        });

        await host.ResetAllMartenDataAsync();
        return host;
    }

    public static async Task StoreAsync<T>(this IAlbaHost host, T document) where T : notnull
    {
        await using var session = host.DocumentStore().LightweightSession();
        session.Store(document);
        await session.SaveChangesAsync();
    }

    public static async Task<T?> LoadAsync<T>(this IAlbaHost host, object id) where T : notnull
    {
        await using var session = host.DocumentStore().QuerySession();
        return await session.LoadAsync<T>(id);
    }
}
