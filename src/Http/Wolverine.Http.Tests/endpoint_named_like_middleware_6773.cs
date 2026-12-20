using Alba;
using JasperFx;
using JasperFx.CodeGeneration.Frames;
using Microsoft.AspNetCore.Builder;
using Shouldly;
using Wolverine.Attributes;

namespace Wolverine.Http.Tests;

// GH-6773: an endpoint method named Authorize (or Validate, Load, Before) is an endpoint, never middleware of its class.
// It used to be woven in front of every endpoint in the class, its own included.
public class endpoint_named_like_middleware_6773
{
    private static async Task<IAlbaHost> startHostAsync(Type endpointType)
    {
        var builder = WebApplication.CreateBuilder([]);

        builder.Host.UseWolverine(opts =>
        {
            opts.Durability.Mode = DurabilityMode.MediatorOnly;
            opts.ApplicationAssembly = typeof(endpoint_named_like_middleware_6773).Assembly;
            opts.Discovery.DisableConventionalDiscovery();
        });

        builder.Services.AddWolverineHttp();

        return await AlbaHost.For(builder, app => app.MapWolverineEndpoints(opts =>
        {
            opts.CustomizeHttpEndpointDiscovery(q =>
            {
                q.Excludes.WithCondition("Not the endpoint under test", t => t != endpointType);
                q.Includes.WithCondition("The endpoint under test", t => t == endpointType);
            });
        }));
    }

    [Fact]
    public async Task a_sibling_endpoint_does_not_run_the_authorize_endpoint()
    {
        await using var host = await startHostAsync(typeof(GrantGh6773Endpoints));
        var before = GrantGh6773Endpoints.AuthorizeCalls;

        var id = Guid.NewGuid();
        var result = await host.Scenario(x => x.Get.Url($"/gh-6773/grants/{id}"));

        (await result.ReadAsJsonAsync<Gh6773Grant>())!.Id.ShouldBe(id);
        GrantGh6773Endpoints.AuthorizeCalls.ShouldBe(before);
    }

    [Fact]
    public async Task the_authorize_endpoint_runs_once()
    {
        await using var host = await startHostAsync(typeof(GrantGh6773Endpoints));
        var before = GrantGh6773Endpoints.AuthorizeCalls;

        await host.Scenario(x => x.Post.Json(new AuthorizeGh6773Grant { Id = Guid.NewGuid() }).ToUrl("/gh-6773/grants/authorize"));

        (GrantGh6773Endpoints.AuthorizeCalls - before).ShouldBe(1);
    }

    [Fact]
    public async Task a_sibling_endpoint_compiles_when_the_authorize_request_has_required_members()
    {
        await using var host = await startHostAsync(typeof(RequiredGrantGh6773Endpoints));

        var id = Guid.NewGuid();
        var result = await host.Scenario(x => x.Get.Url($"/gh-6773/required-grants/{id}"));

        (await result.ReadAsJsonAsync<Gh6773Grant>())!.Id.ShouldBe(id);
    }

    [Fact]
    public void an_explicitly_routed_authorize_endpoint_is_not_its_own_middleware()
    {
        // HttpGraph.Add routes a method with no HTTP method attribute. This one is read off the base class that declares
        // it, so its ReflectedType is not the endpoint type the chain reads its middleware methods from
        var authorize = typeof(Gh6773AuthorizeEndpointBase).GetMethod(nameof(Gh6773AuthorizeEndpointBase.Authorize))!;
        var graph = new HttpGraph(new WolverineOptions(), ServiceContainer.Empty());

        var chain = graph.Add(new MethodCall(typeof(ExplicitlyRoutedGh6773Endpoint), authorize), HttpMethod.Post,
            "/gh-6773/explicit/authorize");

        chain.Middleware.OfType<MethodCall>().ShouldNotContain(x => x.Method.Name == "Authorize");
    }
}

public class AuthorizeGh6773Grant
{
    public Guid Id { get; set; }
}

public class AuthorizeRequiredGh6773Grant
{
    public required Guid Id { get; init; }
    public required string By { get; init; }
}

public record Gh6773Grant(Guid Id);

// [WolverineIgnore]d so other hosts scanning this assembly never build them; the tests above opt them back in
[WolverineIgnore]
public static class GrantGh6773Endpoints
{
    public static int AuthorizeCalls;

    [WolverinePost("/gh-6773/grants/authorize")]
    public static Gh6773Grant Authorize(AuthorizeGh6773Grant command)
    {
        Interlocked.Increment(ref AuthorizeCalls);
        return new Gh6773Grant(command.Id);
    }

    [WolverineGet("/gh-6773/grants/{id}")]
    public static Gh6773Grant Get(Guid id) => new(id);
}

[WolverineIgnore]
public static class RequiredGrantGh6773Endpoints
{
    [WolverinePost("/gh-6773/required-grants/authorize")]
    public static Gh6773Grant Authorize(AuthorizeRequiredGh6773Grant command) => new(command.Id);

    [WolverineGet("/gh-6773/required-grants/{id}")]
    public static Gh6773Grant Get(Guid id) => new(id);
}

public class Gh6773AuthorizeEndpointBase
{
    public Gh6773Grant Authorize(AuthorizeGh6773Grant command) => new(command.Id);
}

// Routed only by HttpGraph.Add in the test above
[WolverineIgnore]
public class ExplicitlyRoutedGh6773Endpoint : Gh6773AuthorizeEndpointBase;
