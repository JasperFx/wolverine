using Alba;
using JasperFx;
using JasperFx.CodeGeneration.Frames;
using Microsoft.AspNetCore.Builder;
using Shouldly;
using Wolverine.Attributes;

namespace Wolverine.Http.Tests;

// GH-6790: an endpoint routed only through HttpGraph.Add has no HTTP method attribute, so a sibling endpoint used to
// adopt it as middleware when its name was a convention name (Load here).
// GH-6791: a middleware class with two before methods ran its Finally methods once per before method.
public class middleware_entry_points_6790_6791
{
    private static async Task<IAlbaHost> startHostAsync(Type endpointType, Action<WolverineHttpOptions>? configure = null)
    {
        var builder = WebApplication.CreateBuilder([]);

        builder.Host.UseWolverine(opts =>
        {
            opts.Durability.Mode = DurabilityMode.MediatorOnly;
            opts.ApplicationAssembly = typeof(middleware_entry_points_6790_6791).Assembly;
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

            configure?.Invoke(opts);
        }));
    }

    [Fact]
    public async Task a_sibling_endpoint_does_not_run_an_endpoint_routed_only_through_http_graph_add()
    {
        await using var host = await startHostAsync(typeof(LoadGh6790Endpoints), opts =>
        {
            // The same timing as PublishMessage() / SendMessage(): before discovery builds the attributed endpoints
            opts.Endpoints!.Add(new MethodCall(typeof(LoadGh6790Endpoints), typeof(LoadGh6790Endpoints).GetMethod(nameof(LoadGh6790Endpoints.Load))!),
                HttpMethod.Post, "/gh-6790/items/load");
        });

        var before = LoadGh6790Endpoints.LoadCalls;

        var id = Guid.NewGuid();
        var result = await host.Scenario(x => x.Get.Url($"/gh-6790/items/{id}"));

        (await result.ReadAsJsonAsync<Gh6790Item>())!.Id.ShouldBe(id);
        LoadGh6790Endpoints.LoadCalls.ShouldBe(before);

        await host.Scenario(x => x.Post.Json(new LoadGh6790Item { Id = id }).ToUrl("/gh-6790/items/load"));
        (LoadGh6790Endpoints.LoadCalls - before).ShouldBe(1);
    }

    [Fact]
    public void a_chain_added_after_its_http_graph_add_sibling_does_not_adopt_it()
    {
        var graph = new HttpGraph(new WolverineOptions(), ServiceContainer.Empty());

        graph.Add(new MethodCall(typeof(LoadGh6790Endpoints), typeof(LoadGh6790Endpoints).GetMethod(nameof(LoadGh6790Endpoints.Load))!), HttpMethod.Post,
            "/gh-6790/items/load");

        var sibling = graph.Add(new MethodCall(typeof(LoadGh6790Endpoints), typeof(LoadGh6790Endpoints).GetMethod(nameof(LoadGh6790Endpoints.Get))!),
            HttpMethod.Get, "/gh-6790/items/{id}");

        sibling.Middleware.OfType<MethodCall>().ShouldNotContain(x => x.Method.Name == "Load");
    }

    [Fact]
    public async Task finally_runs_once_when_the_middleware_has_two_before_methods()
    {
        await using var host = await startHostAsync(typeof(FinallyGh6791Endpoints),
            opts => opts.AddMiddleware<TwoBeforesGh6791HttpMiddleware>(chain =>
                chain.Method.HandlerType == typeof(FinallyGh6791Endpoints)));

        var calls = TwoBeforesGh6791HttpMiddleware.Calls;
        var finals = TwoBeforesGh6791HttpMiddleware.FinallyCalls;

        await host.Scenario(x => x.Get.Url("/gh-6791/finally"));

        (TwoBeforesGh6791HttpMiddleware.Calls - calls).ShouldBe(2); // Before and Load, once each
        (TwoBeforesGh6791HttpMiddleware.FinallyCalls - finals).ShouldBe(1);
    }
}

public class LoadGh6790Item
{
    public Guid Id { get; set; }
}

public record Gh6790Item(Guid Id);

// [WolverineIgnore]d so other hosts scanning this assembly never build them; the tests above opt them back in
[WolverineIgnore]
public static class LoadGh6790Endpoints
{
    public static int LoadCalls;

    // Routed only through HttpGraph.Add, so it carries no HTTP method attribute
    public static Gh6790Item Load(LoadGh6790Item command)
    {
        Interlocked.Increment(ref LoadCalls);
        return new Gh6790Item(command.Id);
    }

    [WolverineGet("/gh-6790/items/{id}")]
    public static Gh6790Item Get(Guid id) => new(id);
}

[WolverineIgnore]
public static class FinallyGh6791Endpoints
{
    [WolverineGet("/gh-6791/finally")]
    public static string Get() => "ok";
}

public class TwoBeforesGh6791HttpMiddleware
{
    public static int Calls;
    public static int FinallyCalls;

    public void Before() => Interlocked.Increment(ref Calls);

    public void Load() => Interlocked.Increment(ref Calls);

    public void Finally() => Interlocked.Increment(ref FinallyCalls);
}
