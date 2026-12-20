using System.Collections.Concurrent;
using Alba;
using JasperFx;
using Microsoft.AspNetCore.Builder;
using Microsoft.AspNetCore.Http;
using Microsoft.AspNetCore.Http.Metadata;
using Microsoft.AspNetCore.Mvc;
using Microsoft.AspNetCore.Mvc.ApiExplorer;
using Microsoft.AspNetCore.Mvc.Formatters;
using Microsoft.AspNetCore.Routing;
using Microsoft.Extensions.DependencyInjection;
using Shouldly;
using Swashbuckle.AspNetCore.Swagger;
using Wolverine.Attributes;
using Wolverine.Middleware;

namespace Wolverine.Http.Tests;

// GH-6773 follow-up. An endpoint is never middleware of its class, whatever convention name it has: every Before, After,
// AfterCommit, OnCommitFailed, Finally and OnException name, and nothing of what it returns is described on its siblings
public class endpoint_named_like_middleware_6773_conventions
{
    private static async Task<IAlbaHost> startHostAsync(Type endpointType)
    {
        var builder = WebApplication.CreateBuilder([]);

        builder.Host.UseWolverine(opts =>
        {
            opts.Durability.Mode = DurabilityMode.MediatorOnly;
            opts.ApplicationAssembly = typeof(endpoint_named_like_middleware_6773_conventions).Assembly;
            opts.Discovery.DisableConventionalDiscovery();
        });

        builder.Services.AddWolverineHttp();
        builder.Services.AddEndpointsApiExplorer();
        builder.Services.AddSwaggerGen();

        return await AlbaHost.For(builder, app => app.MapWolverineEndpoints(opts =>
        {
            opts.CustomizeHttpEndpointDiscovery(q =>
            {
                q.Excludes.WithCondition("Not the endpoint under test", t => t != endpointType);
                q.Includes.WithCondition("The endpoint under test", t => t == endpointType);
            });
        }));
    }

    // Every name MiddlewarePolicy looks for on a handler or endpoint class
    public static string[] ConventionNames =>
    [
        ..MiddlewarePolicy.BeforeMethodNames,
        ..MiddlewarePolicy.AfterMethodNames,
        ..MiddlewarePolicy.AfterCommitMethodNames,
        ..MiddlewarePolicy.OnCommitFailedMethodNames,
        ..MiddlewarePolicy.FinallyMethodNames,
        ..MiddlewarePolicy.OnExceptionMethodNames
    ];

    public static TheoryData<string> EveryConventionName => new(ConventionNames);

    // One class per name, so each name is tried on its own: a GET sibling, and the endpoint with that name
    private static Type endpointsNamed(string name) =>
        typeof(endpoint_named_like_middleware_6773_conventions).Assembly
            .GetType($"{typeof(Gh6773Calls).Namespace}.{name}NamedGh6773Endpoints")
        ?? throw new Exception($"No {name}NamedGh6773Endpoints class for the convention name {name}");

    [Theory]
    [MemberData(nameof(EveryConventionName))]
    public async Task an_endpoint_with_a_convention_name_is_only_an_endpoint(string name)
    {
        var endpointType = endpointsNamed(name);
        await using var host = await startHostAsync(endpointType);
        var route = $"/gh-6773/{name.ToLowerInvariant()}";

        // The sibling doesn't run it
        var before = Gh6773Calls.Snapshot();
        (await (await host.Scenario(x => x.Get.Url($"{route}/sibling"))).ReadAsTextAsync()).ShouldBe("Get");
        Gh6773Calls.Since(before).ShouldBeEmpty();

        // Its own request runs it once
        before = Gh6773Calls.Snapshot();
        (await (await host.Scenario(x => x.Post.Url(route))).ReadAsTextAsync()).ShouldBe(name);
        Gh6773Calls.Since(before).ShouldBe([$"{name}: 1"]);

        // AfterCommit and OnCommitFailed only run under a transaction, OnException only on an exception, so the
        // generated code is where adoption shows for every lifecycle: the method is called by its own chain only
        var call = $"{endpointType.Name}.{name}(";
        foreach (var chain in host.Services.GetRequiredService<WolverineHttpOptions>().Endpoints!.Chains
                     .Where(x => x.Method.HandlerType == endpointType))
        {
            var expected = chain.Method.Method.Name == name ? 1 : 0;
            countOf(chain.SourceCode!, call)
                .ShouldBe(expected, $"Calls of {name}() in {chain.RoutePattern!.RawText}:\n{chain.SourceCode}");
        }
    }

    [Fact]
    public async Task a_sibling_endpoint_does_not_describe_what_an_authorize_endpoint_returns()
    {
        await using var host = await startHostAsync(typeof(DescribedAuthorizeGh6773Endpoints));

        // Its own 403 ProblemDetails is still described
        describeMetadata(host, "/gh-6773/described/authorize").ShouldContain("403 ProblemDetails application/problem+json");
        describeOperation(host, "/gh-6773/described/authorize", "post").ShouldContain("403");

        // As before-middleware it was the 403 and the default 400 of the ProblemDetails it returns, on the GET too
        describeMetadata(host, "/gh-6773/described/{id}").ShouldNotContain(x => x.Contains(nameof(ProblemDetails)));
        var sibling = describeOperation(host, "/gh-6773/described/{id}", "get");
        sibling.ShouldContain("200");
        sibling.ShouldNotContain("400");
        sibling.ShouldNotContain("403");
    }

    [Fact]
    public async Task a_sibling_endpoint_does_not_describe_the_400_of_a_validate_endpoint()
    {
        await using var host = await startHostAsync(typeof(DescribedValidateGh6773Endpoints));

        // Its string[] is its 200 body, not messages written as a 400 ProblemDetails
        describeMetadata(host, "/gh-6773/described-validate/{name}").ShouldContain(x => x.StartsWith("200 String[]"));
        describeMetadata(host, "/gh-6773/described-validate/{name}").ShouldNotContain(x => x.Contains(nameof(ProblemDetails)));
        describeOperation(host, "/gh-6773/described-validate/{name}", "get").ShouldNotContain("400");

        describeMetadata(host, "/gh-6773/described-checks/{name}").ShouldNotContain(x => x.Contains(nameof(ProblemDetails)));
        describeOperation(host, "/gh-6773/described-checks/{name}", "get").ShouldNotContain("400");
    }

    [Fact]
    public async Task a_plain_validate_method_is_still_described_on_the_endpoints_of_its_class()
    {
        // The other side of the line: a Validate method that is not an endpoint is middleware, and its 400 is described
        await using var host = await startHostAsync(typeof(DescribedValidateMethodGh6773Endpoints));

        describeMetadata(host, "/gh-6773/described-validated/{name}").ShouldContain("400 ProblemDetails application/problem+json");
        describeOperation(host, "/gh-6773/described-validated/{name}", "get").ShouldContain("400");
    }

    private static int countOf(string source, string text)
    {
        var count = 0;
        var index = source.IndexOf(text, StringComparison.Ordinal);
        while (index >= 0)
        {
            count++;
            index = source.IndexOf(text, index + text.Length, StringComparison.Ordinal);
        }

        return count;
    }

    private static string[] describeMetadata(IAlbaHost host, string route)
    {
        var endpoint = host.Services.GetRequiredService<EndpointDataSource>().Endpoints.OfType<RouteEndpoint>()
            .Single(x => x.RoutePattern.RawText == route);

        // [ProducesResponseType] is an IApiResponseMetadataProvider, the computed responses IProducesResponseTypeMetadata
        var attributes = endpoint.Metadata.OfType<IApiResponseMetadataProvider>().Select(x =>
        {
            var contentTypes = new MediaTypeCollection();
            x.SetContentTypes(contentTypes);
            return $"{x.StatusCode} {x.Type?.Name} {string.Join(",", contentTypes)}".Trim();
        });

        return endpoint.Metadata.OfType<IProducesResponseTypeMetadata>()
            .Select(x => $"{x.StatusCode} {x.Type?.Name} {string.Join(",", x.ContentTypes)}".Trim())
            .Concat(attributes)
            .Distinct()
            .OrderBy(x => x)
            .ToArray();
    }

    private static string[] describeOperation(IAlbaHost host, string path, string method)
    {
        var document = host.Services.GetRequiredService<ISwaggerProvider>().GetSwagger("v1");
        var operation = document.Paths[path].Operations!
            .Single(x => x.Key.Method.Equals(method, StringComparison.OrdinalIgnoreCase)).Value;

        return operation.Responses!.Keys.OrderBy(x => x).ToArray();
    }
}

public static class Gh6773Calls
{
    private static readonly ConcurrentDictionary<string, int> _calls = new();

    public static Dictionary<string, int> Snapshot() => new(_calls);

    public static string[] Since(Dictionary<string, int> snapshot) => _calls
        .Select(x => (x.Key, Count: x.Value - snapshot.GetValueOrDefault(x.Key)))
        .Where(x => x.Count != 0)
        .Select(x => $"{x.Key}: {x.Count}")
        .OrderBy(x => x)
        .ToArray();

    public static string Called(string name)
    {
        _calls.AddOrUpdate(name, 1, (_, count) => count + 1);
        return name;
    }
}

// One class per convention name: an endpoint with that name, and a GET beside it. No arguments, so as adopted
// middleware each would fit its sibling, and only the rule keeps it out. [WolverineIgnore]d so other hosts scanning
// this assembly never build them; the tests above opt them back in

[WolverineIgnore]
public static class BeforeNamedGh6773Endpoints
{
    [WolverinePost("/gh-6773/before")] public static string Before() => Gh6773Calls.Called(nameof(Before));
    [WolverineGet("/gh-6773/before/sibling")] public static string Get() => "Get";
}

[WolverineIgnore]
public static class BeforeAsyncNamedGh6773Endpoints
{
    [WolverinePost("/gh-6773/beforeasync")] public static Task<string> BeforeAsync() => Task.FromResult(Gh6773Calls.Called(nameof(BeforeAsync)));
    [WolverineGet("/gh-6773/beforeasync/sibling")] public static string Get() => "Get";
}

[WolverineIgnore]
public static class LoadNamedGh6773Endpoints
{
    [WolverinePost("/gh-6773/load")] public static string Load() => Gh6773Calls.Called(nameof(Load));
    [WolverineGet("/gh-6773/load/sibling")] public static string Get() => "Get";
}

[WolverineIgnore]
public static class LoadAsyncNamedGh6773Endpoints
{
    [WolverinePost("/gh-6773/loadasync")] public static Task<string> LoadAsync() => Task.FromResult(Gh6773Calls.Called(nameof(LoadAsync)));
    [WolverineGet("/gh-6773/loadasync/sibling")] public static string Get() => "Get";
}

[WolverineIgnore]
public static class ValidateNamedGh6773Endpoints
{
    [WolverinePost("/gh-6773/validate")] public static string Validate() => Gh6773Calls.Called(nameof(Validate));
    [WolverineGet("/gh-6773/validate/sibling")] public static string Get() => "Get";
}

[WolverineIgnore]
public static class ValidateAsyncNamedGh6773Endpoints
{
    [WolverinePost("/gh-6773/validateasync")] public static Task<string> ValidateAsync() => Task.FromResult(Gh6773Calls.Called(nameof(ValidateAsync)));
    [WolverineGet("/gh-6773/validateasync/sibling")] public static string Get() => "Get";
}

[WolverineIgnore]
public static class AuthorizeNamedGh6773Endpoints
{
    [WolverinePost("/gh-6773/authorize")] public static string Authorize() => Gh6773Calls.Called(nameof(Authorize));
    [WolverineGet("/gh-6773/authorize/sibling")] public static string Get() => "Get";
}

[WolverineIgnore]
public static class AuthorizeAsyncNamedGh6773Endpoints
{
    [WolverinePost("/gh-6773/authorizeasync")] public static Task<string> AuthorizeAsync() => Task.FromResult(Gh6773Calls.Called(nameof(AuthorizeAsync)));
    [WolverineGet("/gh-6773/authorizeasync/sibling")] public static string Get() => "Get";
}

[WolverineIgnore]
public static class AfterNamedGh6773Endpoints
{
    [WolverinePost("/gh-6773/after")] public static string After() => Gh6773Calls.Called(nameof(After));
    [WolverineGet("/gh-6773/after/sibling")] public static string Get() => "Get";
}

[WolverineIgnore]
public static class AfterAsyncNamedGh6773Endpoints
{
    [WolverinePost("/gh-6773/afterasync")] public static Task<string> AfterAsync() => Task.FromResult(Gh6773Calls.Called(nameof(AfterAsync)));
    [WolverineGet("/gh-6773/afterasync/sibling")] public static string Get() => "Get";
}

[WolverineIgnore]
public static class PostProcessNamedGh6773Endpoints
{
    [WolverinePost("/gh-6773/postprocess")] public static string PostProcess() => Gh6773Calls.Called(nameof(PostProcess));
    [WolverineGet("/gh-6773/postprocess/sibling")] public static string Get() => "Get";
}

[WolverineIgnore]
public static class PostProcessAsyncNamedGh6773Endpoints
{
    [WolverinePost("/gh-6773/postprocessasync")] public static Task<string> PostProcessAsync() => Task.FromResult(Gh6773Calls.Called(nameof(PostProcessAsync)));
    [WolverineGet("/gh-6773/postprocessasync/sibling")] public static string Get() => "Get";
}

[WolverineIgnore]
public static class AfterCommitNamedGh6773Endpoints
{
    [WolverinePost("/gh-6773/aftercommit")] public static string AfterCommit() => Gh6773Calls.Called(nameof(AfterCommit));
    [WolverineGet("/gh-6773/aftercommit/sibling")] public static string Get() => "Get";
}

[WolverineIgnore]
public static class AfterCommitAsyncNamedGh6773Endpoints
{
    [WolverinePost("/gh-6773/aftercommitasync")] public static Task<string> AfterCommitAsync() => Task.FromResult(Gh6773Calls.Called(nameof(AfterCommitAsync)));
    [WolverineGet("/gh-6773/aftercommitasync/sibling")] public static string Get() => "Get";
}

[WolverineIgnore]
public static class OnCommitFailedNamedGh6773Endpoints
{
    [WolverinePost("/gh-6773/oncommitfailed")] public static string OnCommitFailed() => Gh6773Calls.Called(nameof(OnCommitFailed));
    [WolverineGet("/gh-6773/oncommitfailed/sibling")] public static string Get() => "Get";
}

[WolverineIgnore]
public static class OnCommitFailedAsyncNamedGh6773Endpoints
{
    [WolverinePost("/gh-6773/oncommitfailedasync")] public static Task<string> OnCommitFailedAsync() => Task.FromResult(Gh6773Calls.Called(nameof(OnCommitFailedAsync)));
    [WolverineGet("/gh-6773/oncommitfailedasync/sibling")] public static string Get() => "Get";
}

[WolverineIgnore]
public static class FinallyNamedGh6773Endpoints
{
    [WolverinePost("/gh-6773/finally")] public static string Finally() => Gh6773Calls.Called(nameof(Finally));
    [WolverineGet("/gh-6773/finally/sibling")] public static string Get() => "Get";
}

[WolverineIgnore]
public static class FinallyAsyncNamedGh6773Endpoints
{
    [WolverinePost("/gh-6773/finallyasync")] public static Task<string> FinallyAsync() => Task.FromResult(Gh6773Calls.Called(nameof(FinallyAsync)));
    [WolverineGet("/gh-6773/finallyasync/sibling")] public static string Get() => "Get";
}

[WolverineIgnore]
public static class OnExceptionNamedGh6773Endpoints
{
    [WolverinePost("/gh-6773/onexception")] public static string OnException() => Gh6773Calls.Called(nameof(OnException));
    [WolverineGet("/gh-6773/onexception/sibling")] public static string Get() => "Get";
}

[WolverineIgnore]
public static class OnExceptionAsyncNamedGh6773Endpoints
{
    [WolverinePost("/gh-6773/onexceptionasync")] public static Task<string> OnExceptionAsync() => Task.FromResult(Gh6773Calls.Called(nameof(OnExceptionAsync)));
    [WolverineGet("/gh-6773/onexceptionasync/sibling")] public static string Get() => "Get";
}

public record Gh6773DescribedGrant(Guid Id);

[WolverineIgnore]
public static class DescribedAuthorizeGh6773Endpoints
{
    // As before-middleware, its [ProducesResponseType] and the ProblemDetails it returns were described on the GET too
    [WolverinePost("/gh-6773/described/authorize")]
    [ProducesResponseType(typeof(ProblemDetails), StatusCodes.Status403Forbidden, "application/problem+json")]
    public static ProblemDetails Authorize() => new() { Status = 403, Detail = "Not yours" };

    [WolverineGet("/gh-6773/described/{id}")]
    public static Gh6773DescribedGrant Get(Guid id) => new(id);
}

[WolverineIgnore]
public static class DescribedValidateGh6773Endpoints
{
    // As before-middleware, the string[] it returns is written as a 400 ProblemDetails, so the GET described one
    [WolverineGet("/gh-6773/described-validate/{name}")]
    public static string[] Validate(string name) => [name];

    [WolverineGet("/gh-6773/described-checks/{name}")]
    public static Gh6773DescribedGrant Get(string name) => new(Guid.Empty);
}

[WolverineIgnore]
public static class DescribedValidateMethodGh6773Endpoints
{
    public static ProblemDetails Validate(string name) => WolverineContinue.NoProblems;

    [WolverineGet("/gh-6773/described-validated/{name}")]
    public static Gh6773DescribedGrant Get(string name) => new(Guid.Empty);
}
