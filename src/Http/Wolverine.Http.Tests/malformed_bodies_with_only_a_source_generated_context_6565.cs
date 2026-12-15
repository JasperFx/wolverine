using System.Text.Json;
using System.Text.Json.Serialization;
using System.Text.Json.Serialization.Metadata;
using Alba;
using Microsoft.AspNetCore.Builder;
using Microsoft.AspNetCore.Http;
using Microsoft.AspNetCore.Http.Metadata;
using Microsoft.AspNetCore.Mvc;
using Microsoft.Extensions.DependencyInjection;
using Microsoft.Extensions.Options;
using Shouldly;
using Wolverine.Http.Runtime;
using JsonOptions = Microsoft.AspNetCore.Http.Json.JsonOptions;

namespace Wolverine.Http.Tests;

/// <summary>
/// GH-6565. A Native AOT application's HTTP JSON options carry only its own source generated context. Writing the 400
/// (a 422 since GH-6619)
/// for a malformed, empty or wrong-typed body needs metadata for the <c>long</c> line number Wolverine puts in
/// <c>ProblemDetails.Extensions</c>, so that 400 threw <c>NotSupportedException</c> and Kestrel answered 500 with no
/// body. Reproduced here under the JIT by giving the options nothing but a source generated context, exactly as a
/// native application does.
/// </summary>
public class malformed_bodies_with_only_a_source_generated_context_6565 : IAsyncLifetime
{
    private IAlbaHost theHost = null!;

    public async ValueTask InitializeAsync()
    {
        var builder = WebApplication.CreateBuilder([]);

        builder.Host.UseWolverine(opts =>
        {
            opts.Durability.Mode = DurabilityMode.MediatorOnly;
            opts.ApplicationAssembly = typeof(SourceGeneratedOnlyEndpoints6565).Assembly;
            opts.Discovery.DisableConventionalDiscovery().IncludeType(typeof(SourceGeneratedOnlyEndpoints6565));
        });

        // What a Native AOT application does: its own context, and no reflection behind it
        builder.Services.ConfigureHttpJsonOptions(o =>
            o.SerializerOptions.TypeInfoResolver = SourceGeneratedOnlyJsonContext6565.Default);

        builder.Services.AddWolverineHttp();

        theHost = await AlbaHost.For(builder, app => app.MapWolverineEndpoints(opts =>
            opts.CustomizeHttpEndpointDiscovery(q =>
            {
                q.Excludes.WithCondition("Not the GH-6565 endpoints",
                    type => type != typeof(SourceGeneratedOnlyEndpoints6565));
                q.Includes.WithCondition("The GH-6565 endpoints",
                    type => type == typeof(SourceGeneratedOnlyEndpoints6565));
            })));
    }

    async ValueTask IAsyncDisposable.DisposeAsync()
    {
        if (theHost != null)
        {
            await theHost.StopAsync();
            theHost.Dispose();
        }
    }

    private async Task<ProblemDetails> postRaw(string body)
    {
        var result = await theHost.Scenario(x =>
        {
            x.Post.Text(body).ToUrl("/aot-6565/orders");
            x.WithRequestHeader("Content-Type", "application/json");
            // GH-6619: a 422, where GH-6565 answered 400
            x.StatusCodeShouldBe(422);
            x.ContentTypeShouldBe("application/problem+json");
        });

        var text = await result.ReadAsTextAsync();
        text.ShouldNotBeNullOrEmpty();
        return JsonSerializer.Deserialize<ProblemDetails>(text, JsonSerializerOptions.Web)!;
    }

    [Fact]
    public async Task a_well_formed_body_is_served()
    {
        await theHost.Scenario(x =>
        {
            x.Post.Text("""{"customer":"Jeremy","total":10}""").ToUrl("/aot-6565/orders");
            x.WithRequestHeader("Content-Type", "application/json");
            x.StatusCodeShouldBe(204);
        });
    }

    [Fact]
    public async Task a_truncated_body_is_a_422_problem()
    {
        var problem = await postRaw("""{"customer":""");

        problem.Title.ShouldBe("Invalid JSON format");
        problem.Extensions.ShouldContainKey("lineNumber");
        problem.Extensions.ShouldContainKey("bytePositionInLine");
    }

    [Fact]
    public async Task a_wrong_typed_body_is_a_422_problem()
    {
        var problem = await postRaw("""{"total":"abc"}""");
        problem.Title.ShouldBe("Invalid JSON format");
    }

    [Fact]
    public async Task an_empty_body_is_a_422_problem()
    {
        var problem = await postRaw("");
        problem.Status.ShouldBe(422);
    }

    [Fact]
    public void the_application_context_stays_first_and_wolverines_is_appended()
    {
        var options = theHost.Services.GetRequiredService<IOptions<JsonOptions>>().Value.SerializerOptions;

        options.TypeInfoResolverChain.First().ShouldBeSameAs(SourceGeneratedOnlyJsonContext6565.Default);
        options.TypeInfoResolverChain.Last().ShouldBeOfType<WolverineHttpJsonContext>();
    }

    [Fact]
    public void the_422_is_in_the_endpoint_metadata()
    {
        var chain = theHost.Services.GetRequiredService<WolverineHttpOptions>().Endpoints!
            .ChainFor("POST", "/aot-6565/orders")!;

        chain.BuildEndpoint(RouteWarmup.Lazy).Metadata.OfType<IProducesResponseTypeMetadata>()
            .ShouldContain(x => x.StatusCode == 422 && x.Type == typeof(ProblemDetails)
                                                    && x.ContentTypes.Contains("application/problem+json"));
    }
}

/// <summary>
/// The resolver-chain rules on their own, so a JIT application that resolves by reflection is left alone
/// </summary>
public class appending_the_wolverine_http_json_context_6565
{
    [Fact]
    public void it_is_not_added_behind_reflection()
    {
        var options = new JsonSerializerOptions { TypeInfoResolver = new DefaultJsonTypeInfoResolver() };
        WolverineHttpJsonContext.AppendTo(options);

        options.TypeInfoResolverChain.Count.ShouldBe(1);
    }

    [Fact]
    public void it_is_not_added_to_options_that_resolve_by_reflection_by_default()
    {
        // No resolver at all means reflection under the JIT; adding to the empty chain would replace it
        var options = new JsonSerializerOptions();
        WolverineHttpJsonContext.AppendTo(options);

        options.TypeInfoResolver.ShouldBeNull();
    }

    [Fact]
    public void it_is_appended_once_after_the_applications_context()
    {
        var options = new JsonSerializerOptions { TypeInfoResolver = SourceGeneratedOnlyJsonContext6565.Default };
        WolverineHttpJsonContext.AppendTo(options);
        WolverineHttpJsonContext.AppendTo(options);

        options.TypeInfoResolverChain.Count.ShouldBe(2);
        options.TypeInfoResolverChain[0].ShouldBeSameAs(SourceGeneratedOnlyJsonContext6565.Default);
        options.TypeInfoResolverChain[1].ShouldBeOfType<WolverineHttpJsonContext>();

        // The shapes Wolverine.Http writes now resolve
        options.GetTypeInfo(typeof(long)).ShouldNotBeNull();
        options.GetTypeInfo(typeof(string[])).ShouldNotBeNull();
        options.GetTypeInfo(typeof(ProblemDetails)).ShouldNotBeNull();
        options.GetTypeInfo(typeof(CreationResponse<Guid>)).ShouldNotBeNull();
        options.GetTypeInfo(typeof(AcceptResponse)).ShouldNotBeNull();
    }
}

public record PlaceOrder6565(string Customer, decimal Total);

public static class SourceGeneratedOnlyEndpoints6565
{
    [WolverinePost("/aot-6565/orders")]
    [EmptyResponse]
    public static void Post(PlaceOrder6565 command)
    {
        // Nothing to do; the body read is what is under test
    }
}

[JsonSourceGenerationOptions(JsonSerializerDefaults.Web)]
[JsonSerializable(typeof(PlaceOrder6565))]
internal partial class SourceGeneratedOnlyJsonContext6565 : JsonSerializerContext;
