using Alba;
using IntegrationTests;
using JasperFx;
using Microsoft.AspNetCore.Http.Metadata;
using Marten;
using Microsoft.AspNetCore.Builder;
using Microsoft.AspNetCore.Mvc;
using Microsoft.Extensions.DependencyInjection;
using Microsoft.Extensions.Hosting;
using Shouldly;
using Wolverine.Marten;
using Xunit;

namespace Wolverine.Http.Tests;

/// <summary>
/// GH-6874. The unknown tenant mapping was only ever tested with an endpoint that threw
/// UnknownTenantIdException itself. With Marten's database per tenant, the exception comes from opening the
/// session, which the generated endpoint did before the try block that holds the OnException handlers.
/// </summary>
public class unknown_tenant_from_marten_6874
{
    [Fact]
    public async Task an_unknown_tenant_thrown_opening_the_marten_session_is_a_404_problem_details()
    {
        await using var host = await startHostAsync(_ => { });

        var result = await host.Scenario(x =>
        {
            x.Get.Url("/gh6874/ghost/things");
            x.StatusCodeShouldBe(404);
        });

        var problem = await result.ReadAsJsonAsync<ProblemDetails>();
        problem.ShouldNotBeNull();
        problem.Title.ShouldBe("Unknown tenant");
        problem.Detail.ShouldNotBeNull();
        problem.Detail.ShouldContain("ghost");
    }

    [Fact]
    public async Task a_known_tenant_still_reads_through_its_session()
    {
        await using var host = await startHostAsync(_ => { });

        var result = await host.Scenario(x =>
        {
            x.Get.Url("/gh6874/acme/things");
            x.StatusCodeShouldBeOk();
        });

        (await result.ReadAsTextAsync()).ShouldBe("0");
    }

    [Fact]
    public async Task an_endpoint_with_no_tenancy_attribute_is_mapped_when_every_endpoint_detects_a_tenant()
    {
        // No [RequiresTenant] here: the tenant comes from the application wide detection
        await using var host = await startHostAsync(_ => { });

        var result = await host.Scenario(x =>
        {
            x.Get.Url("/gh6874/ghost/plain");
            x.StatusCodeShouldBe(404);
        });

        (await result.ReadAsJsonAsync<ProblemDetails>())!.Title.ShouldBe("Unknown tenant");

        var chain = host.Services.GetRequiredService<WolverineHttpOptions>().Endpoints!.Chains
            .Single(x => x.Method.Method.Name == nameof(Gh6874Endpoint.Plain));

        chain.BuildEndpoint(RouteWarmup.Lazy)
            .Metadata.OfType<IProducesResponseTypeMetadata>()
            .Select(x => x.StatusCode)
            .ShouldContain(404);
    }

    [Fact]
    public async Task an_endpoint_that_is_not_tenanted_does_not_advertise_the_404()
    {
        await using var host = await startHostAsync(_ => { });

        var chain = host.Services.GetRequiredService<WolverineHttpOptions>().Endpoints!.Chains
            .Single(x => x.Method.Method.Name == nameof(Gh6874Endpoint.NotTenanted));

        chain.BuildEndpoint(RouteWarmup.Lazy)
            .Metadata.OfType<IProducesResponseTypeMetadata>()
            .Select(x => x.StatusCode)
            .ShouldNotContain(404);
    }

    [Fact]
    public async Task opted_out_the_unknown_tenant_is_not_a_404()
    {
        await using var host = await startHostAsync(opts => opts.DoNotMapUnknownTenantToNotFound());

        try
        {
            var response = await host.Scenario(x =>
            {
                x.Get.Url("/gh6874/ghost/things");
                x.IgnoreStatusCode();
            });

            response.Context.Response.StatusCode.ShouldNotBe(404);
        }
        catch (JasperFx.MultiTenancy.UnknownTenantIdException)
        {
            // The other way an unmapped failure surfaces, as in unknown_tenant_problem_details_4516
        }
    }

    private static async Task<IAlbaHost> startHostAsync(Action<WolverineHttpOptions> configure)
    {
        var builder = WebApplication.CreateBuilder([]);

        builder.Services.AddMarten(opts =>
        {
            opts.MultiTenantedDatabases(x => x.AddSingleTenantDatabase(Servers.PostgresConnectionString, "acme"));
            opts.DatabaseSchemaName = "gh6874";
            opts.DisableNpgsqlLogging = true;
        }).IntegrateWithWolverine(x =>
        {
            x.MainDatabaseConnectionString = Servers.PostgresConnectionString;
            x.MessageStorageSchemaName = "gh6874";
        });

        builder.Host.UseWolverine(opts =>
        {
            opts.Durability.Mode = DurabilityMode.Solo;
            opts.Discovery.DisableConventionalDiscovery();
            opts.Discovery.IncludeAssembly(typeof(unknown_tenant_from_marten_6874).Assembly);
        });

        builder.Services.AddWolverineHttp();

        return await AlbaHost.For(builder, app => app.MapWolverineEndpoints(opts =>
        {
            opts.TenantId.IsRouteArgumentNamed("tenant");
            opts.TenantId.AssertExists();
            configure(opts);

            opts.CustomizeHttpEndpointDiscovery(q =>
                q.Excludes.WithCondition("Not the GH-6874 endpoint", type => type != typeof(Gh6874Endpoint)));
        }));
    }
}

public record Gh6874Thing(Guid Id);

public static class Gh6874Endpoint
{
    [RequiresTenant]
    [WolverineGet("/gh6874/{tenant}/things")]
    public static async Task<string> Get(string tenant, IQuerySession session)
    {
        var count = await session.Query<Gh6874Thing>().CountAsync();
        return count.ToString();
    }

    [WolverineGet("/gh6874/{tenant}/plain")]
    public static async Task<string> Plain(string tenant, IQuerySession session)
    {
        var count = await session.Query<Gh6874Thing>().CountAsync();
        return count.ToString();
    }

    [NotTenanted]
    [WolverineGet("/gh6874/anonymous")]
    public static string NotTenanted() => "no tenant here";
}
