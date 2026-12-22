using Alba;
using JasperFx;
using JasperFx.CodeGeneration;
using JasperFx.CodeGeneration.Frames;
using Microsoft.AspNetCore.Builder;
using Shouldly;
using Wolverine.Attributes;
using Xunit;

namespace Wolverine.Http.Tests.ErrorPolicies;

/// <summary>
///     GH-6873. With dynamic code generation, the first request to an endpoint builds the endpoint's code, and that
///     used to count against the request's retry budget. About a second locally and several on a busy CI runner,
///     against a 2 second default, so a race lost on the first request was answered 409 with no retry at all. The
///     budget now starts once the endpoint's code is built.
/// </summary>
public class retry_budget_starts_after_the_endpoint_is_built_6873 : IAsyncLifetime
{
    private IAlbaHost theHost = null!;

    public async ValueTask InitializeAsync()
    {
        var builder = WebApplication.CreateBuilder([]);

        builder.Host.UseWolverine(opts =>
        {
            opts.Durability.Mode = DurabilityMode.Solo;
            opts.Discovery.DisableConventionalDiscovery();
            opts.Discovery.IncludeAssembly(typeof(retry_budget_starts_after_the_endpoint_is_built_6873).Assembly);

            // The endpoint's code is built on its first request
            opts.CodeGeneration.TypeLoadMode = TypeLoadMode.Dynamic;
        });

        builder.Services.AddWolverineHttp();

        theHost = await AlbaHost.For(builder, app => app.MapWolverineEndpoints(opts =>
        {
            opts.WarmUpRoutes = RouteWarmup.Lazy;
            opts.CustomizeHttpEndpointDiscovery(q =>
            {
                q.Includes.WithCondition("The slow to build endpoint", type => type == typeof(SlowToBuildEndpoint));
                q.Excludes.WithCondition("Not the slow to build endpoint", type => type != typeof(SlowToBuildEndpoint));
            });
        }));
    }

    public async ValueTask DisposeAsync()
    {
        await theHost.DisposeAsync();
    }

    [Fact]
    public async Task the_first_request_is_retried_even_though_building_the_endpoint_took_longer_than_the_budget()
    {
        var request = new ErrorPolicyRequest(Guid.NewGuid().ToString(), 1);

        var result = await theHost.Scenario(x =>
        {
            x.Post.Json(request).ToUrl("/error-policies/slow-to-build");
            x.StatusCodeShouldBe(200);
        });

        (await result.ReadAsTextAsync()).ShouldBe("attempt 2");
    }
}

public class SlowToBuildException : Exception;

// [WolverineIgnore]: only the host built for it maps it
[WolverineIgnore]
public static class SlowToBuildEndpoint
{
    public static void Configure(HttpChain chain)
    {
        // Building this endpoint's code takes longer than its whole retry budget
        chain.RetryBudget = TimeSpan.FromMilliseconds(250);
        chain.Middleware.Add(new SlowToGenerateFrame(TimeSpan.FromSeconds(1)));
    }

    [RetryNow(typeof(SlowToBuildException), 0)]
    [WolverinePost("/error-policies/slow-to-build")]
    public static string Post(ErrorPolicyRequest request) => Attempts.Fail<SlowToBuildException>(request);
}

/// <summary>Stands in for a slow code generation and compilation on a busy build agent</summary>
internal class SlowToGenerateFrame(TimeSpan delay) : SyncFrame
{
    public override void GenerateCode(GeneratedMethod method, ISourceWriter writer)
    {
        Thread.Sleep(delay);
        writer.WriteLine("// GH-6873: slow to generate");
        Next?.GenerateCode(method, writer);
    }
}
