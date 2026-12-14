#if NET11_0_OR_GREATER
using Alba;
using System.Text.Json;
using Microsoft.AspNetCore.Builder;
using Microsoft.AspNetCore.Http.Metadata;
using Microsoft.AspNetCore.Mvc.ApiExplorer;
using Microsoft.Extensions.DependencyInjection;
using Wolverine.Http.Resources;

namespace Wolverine.Http.Compat.Tests;

/// <summary>
///     GH-6406: several union cases on one status code, each written as it is and described as oneOf by
///     Microsoft.AspNetCore.OpenApi
/// </summary>
public class union_responses_6406 : IAsyncLifetime
{
    private IAlbaHost _host = null!;

    public async ValueTask InitializeAsync() => _host = await CompatHost.For(
        configureServices: services => services.AddOpenApi(),
        configureApp: app => app.MapOpenApi(),
        configureWolverine: opts => opts.Discovery.IncludeType(typeof(ShipOrderHandler)));

    public async ValueTask DisposeAsync() => await _host.DisposeAsync();

    private static string[] propertyNames(JsonElement element)
        => element.EnumerateObject().Select(x => x.Name).ToArray();

    [Fact]
    public async Task each_case_on_the_shared_status_code_is_written_as_it_is()
    {
        var held = await _host.Scenario(x =>
        {
            x.Post.Url("/union/seat/held");
            x.StatusCodeShouldBe(409);
            x.ContentTypeShouldBe("application/json; charset=utf-8");
        });

        using (var body = JsonDocument.Parse(await held.ReadAsTextAsync()))
        {
            propertyNames(body.RootElement).ShouldBe(["heldBy", "heldUntil"]);
            body.RootElement.GetProperty("heldBy").GetString().ShouldBe("Lando");
        }

        var invalid = await _host.Scenario(x =>
        {
            x.Post.Url("/union/seat/invalid");
            x.StatusCodeShouldBe(409);
        });

        using (var body = JsonDocument.Parse(await invalid.ReadAsTextAsync()))
        {
            propertyNames(body.RootElement).ShouldBe(["errors"]);
        }

        var taken = await _host.Scenario(x => x.Post.Url("/union/seat/taken"));
        (await taken.ReadAsJsonAsync<SeatTaken>())!.SeatId.ShouldBe("12A");
    }

    [Fact]
    public void the_endpoint_metadata_lists_every_case_on_the_shared_status_code()
    {
        var conflicts = _host.Chain("/union/seat/{kind}").Endpoint!.Metadata
            .OfType<IProducesResponseTypeMetadata>()
            .Where(x => x.StatusCode == 409)
            .Select(x => x.Type)
            .ToArray();

        conflicts.ShouldBe([typeof(SeatHeld), typeof(SeatInvalid)], ignoreOrder: true);
    }

    [Fact]
    public void the_api_description_has_one_response_for_the_shared_status_code()
    {
        var description = _host.Services.GetRequiredService<IApiDescriptionGroupCollectionProvider>()
            .ApiDescriptionGroups.Items.SelectMany(x => x.Items)
            .Single(x => x.RelativePath == "union/seat/{kind}");

        description.SupportedResponseTypes.Select(x => x.StatusCode).Order().ShouldBe([200, 404, 409]);
    }

    [Fact]
    public async Task the_openapi_document_describes_the_shared_status_code_as_one_of_the_cases()
    {
        using var document = JsonDocument.Parse(await _host.GetAsText("/openapi/v1.json"));
        var responses = document.RootElement.GetProperty("paths").GetProperty("/union/seat/{kind}")
            .GetProperty("post").GetProperty("responses");

        var schema = responses.GetProperty("409").GetProperty("content").GetProperty("application/json")
            .GetProperty("schema");

        schema.GetProperty("oneOf").EnumerateArray().Select(x => x.GetProperty("$ref").GetString())
            .ShouldBe(["#/components/schemas/SeatHeld", "#/components/schemas/SeatInvalid"], ignoreOrder: true);

        // Each case is a schema of its own, with its own properties and no discriminator
        var schemas = document.RootElement.GetProperty("components").GetProperty("schemas");
        propertyNames(schemas.GetProperty(nameof(SeatHeld)).GetProperty("properties")).ShouldBe(["heldBy", "heldUntil"]);
        propertyNames(schemas.GetProperty(nameof(SeatInvalid)).GetProperty("properties")).ShouldBe(["errors"]);
        schema.TryGetProperty("discriminator", out _).ShouldBeFalse();

        // The other status codes are described as before
        responses.GetProperty("200").GetProperty("content").GetProperty("application/json").GetProperty("schema")
            .GetProperty("$ref").GetString().ShouldBe("#/components/schemas/SeatTaken");
    }

    [Fact]
    public void cases_on_one_status_code_are_allowed_without_swashbuckle_or_nswag()
    {
        UnionResponse.TryRead(typeof(SeatOutcome), null, out var cases).ShouldBeTrue();
        UnionResponse.SharedStatusCodes(cases).Single().Key.ShouldBe(409);
    }

    [Fact]
    public void cases_on_one_status_code_are_refused_with_swashbuckle_or_nswag()
    {
        var ex = Should.Throw<InvalidOperationException>(() =>
            UnionResponse.TryRead(typeof(SeatOutcome), "NSwag", out _));

        ex.Message.ShouldContain(nameof(SeatHeld));
        ex.Message.ShouldContain(nameof(SeatInvalid));
        ex.Message.ShouldContain("NSwag cannot describe several bodies for one status code");
        ex.Message.ShouldContain("WolverineHttpOptions.UnionOneOfFiltersRegistered (GH-6413)");
        ex.Message.ShouldContain("[JsonDerivedType]");
    }

    [Fact]
    public void only_json_cases_can_share_a_status_code()
    {
        var ex = Should.Throw<InvalidOperationException>(() =>
            UnionResponse.TryRead(typeof(MixedContentOn200), null, out _));

        ex.Message.ShouldContain("only cases written as JSON can share a status code");
    }
}

/// <summary>GH-6406. Swashbuckle would describe only one of the cases, so the application refuses to start</summary>
public class union_responses_6406_with_swashbuckle
{
    [Fact]
    public async Task a_union_with_cases_on_one_status_code_is_refused()
    {
        var ex = await Should.ThrowAsync<Exception>(async () =>
        {
            await using var host = await CompatHost.For(
                // Registered as an application registers Swashbuckle for minimal endpoints. AddSwaggerGen() alone fails
                // the container's validation in Development (as on CI, where ASPNETCORE_ENVIRONMENT=Development), since
                // Swashbuckle's generator needs ApiExplorer, and the host would never reach MapWolverineEndpoints()
                configureServices: services =>
                {
                    services.AddEndpointsApiExplorer();
                    services.AddSwaggerGen();
                },
                configureWolverine: opts => opts.Discovery.IncludeType(typeof(ShipOrderHandler)));
        });

        var refusal = ex.FindInnerException<InvalidOperationException>(x => x.Message.Contains("Swashbuckle"));
        refusal.ShouldNotBeNull(ex.ToString());
        refusal.Message.ShouldContain(nameof(SeatOutcome));
        refusal.Message.ShouldContain(nameof(WolverineHttpOptions.UnionOneOfFiltersRegistered));
    }

    [Fact]
    public void swashbuckle_is_found()
    {
        var services = new ServiceCollection();
        services.AddSwaggerGen();

        using var provider = services.BuildServiceProvider();
        var registered = OpenApiGeneratorDetection.Registered(provider).ShouldNotBeNull();
        OpenApiGeneratorDetection.WithoutUnionOneOf(registered).ShouldBe("Swashbuckle");
    }

    [Fact]
    public void nothing_is_found_with_microsoft_aspnetcore_openapi()
    {
        var services = new ServiceCollection();
        services.AddOpenApi();

        using var provider = services.BuildServiceProvider();
        var registered = OpenApiGeneratorDetection.Registered(provider).ShouldNotBeNull();
        OpenApiGeneratorDetection.WithoutUnionOneOf(registered).ShouldBeNull();
    }
}

internal static class ExceptionSearching
{
    public static T? FindInnerException<T>(this Exception exception, Func<T, bool> filter) where T : Exception
    {
        var queue = new Queue<Exception>([exception]);
        while (queue.Count > 0)
        {
            var current = queue.Dequeue();
            if (current is T matched && filter(matched)) return matched;
            if (current is AggregateException aggregate)
            {
                foreach (var inner in aggregate.InnerExceptions) queue.Enqueue(inner);
            }
            else if (current.InnerException != null)
            {
                queue.Enqueue(current.InnerException);
            }
        }

        return null;
    }
}
#endif
