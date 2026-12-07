using System.Text.Json;
using Alba;
using Microsoft.AspNetCore.Builder;
using Microsoft.AspNetCore.Http;
using Microsoft.Extensions.DependencyInjection;
using Wolverine.Http.Commands;
#if NET11_0_OR_GREATER
using Microsoft.OpenApi;
#endif

namespace Wolverine.Http.Compat.Tests;

/// <summary>
///     GH-6113: an endpoint returning <c>Task&lt;T?&gt;</c> answers a null with an empty 404 and never writes a
///     <c>null</c> body. ASP.NET Core 11's OpenAPI generator wraps every response schema of such an endpoint in
///     <c>oneOf: [{ type: null }, T]</c>, the 400 ProblemDetails included. Wolverine.Http takes that wrapping off
///     again, so the document reads the same as it did on .NET 10.
/// </summary>
public class openapi_nullable_resource_responses : IAsyncLifetime
{
    private const string Route = "/compat/nullable/{name}";

    private IAlbaHost _host = null!;

    public async ValueTask InitializeAsync()
    {
        _host = await CompatHost.For(
            configureServices: services =>
            {
                services.AddOpenApi();
#if NET11_0_OR_GREATER
                services.AddOpenApi("v31", o => o.OpenApiVersion = OpenApiSpecVersion.OpenApi3_1);
                services.AddOpenApi("v32", o => o.OpenApiVersion = OpenApiSpecVersion.OpenApi3_2);
#endif
            },
            configureApp: app => app.MapOpenApi());
    }

    public async ValueTask DisposeAsync()
    {
        await _host.DisposeAsync();
    }

    [Fact]
    public async Task a_null_resource_is_an_empty_404()
    {
        var result = await _host.Scenario(x =>
        {
            x.Get.Url("/compat/nullable/missing");
            x.StatusCodeShouldBe(404);
        });

        (await result.ReadAsTextAsync()).ShouldBeEmpty();
    }

    [Fact]
    public async Task a_refusal_is_a_400_problem_details()
    {
        var result = await _host.Scenario(x =>
        {
            x.Get.Url("/compat/nullable/invalid");
            x.StatusCodeShouldBe(400);
            x.ContentTypeShouldBe("application/problem+json");
        });

        (await result.ReadAsJsonAsync<Microsoft.AspNetCore.Mvc.ProblemDetails>())!.Detail.ShouldBe("invalid name");
    }

    [Fact]
    public async Task the_default_document()
    {
        assertResponsesAreNotNullable(await _host.GetAsText("/openapi/v1.json"));
    }

#if NET11_0_OR_GREATER
    [Fact]
    public async Task the_openapi_3_1_document()
    {
        var text = await _host.GetAsText("/openapi/v31.json");
        text.ShouldContain("\"openapi\": \"3.1");
        assertResponsesAreNotNullable(text);
    }

    [Fact]
    public async Task the_openapi_3_2_document()
    {
        var text = await _host.GetAsText("/openapi/v32.json");
        text.ShouldContain("\"openapi\": \"3.2");
        assertResponsesAreNotNullable(text);
    }
#endif

    [Fact]
    public async Task the_openapi_command_document()
    {
        var provider = OpenApiDocumentProvider.Resolve(_host.Services);
        provider.ShouldNotBeNull();

        var writer = new StringWriter();
        await provider.GenerateAsync("v1", writer);

        assertResponsesAreNotNullable(writer.ToString());
    }

    private static void assertResponsesAreNotNullable(string text)
    {
        using var document = JsonDocument.Parse(text);
        var responses = document.RootElement.GetProperty("paths").GetProperty(Route).GetProperty("get")
            .GetProperty("responses");

        responses.EnumerateObject().Select(x => x.Name).OrderBy(x => x).ShouldBe(["200", "400", "404"]);

        // The resource itself, not oneOf [null, CompatDto]
        var ok = responses.GetProperty("200").GetProperty("content").GetProperty("application/json")
            .GetProperty("schema");
        ok.TryGetProperty("oneOf", out _).ShouldBeFalse(ok.GetRawText());
        ok.TryGetProperty("nullable", out _).ShouldBeFalse(ok.GetRawText());
        ok.GetProperty("$ref").GetString().ShouldBe("#/components/schemas/CompatDto");

        // The refusal never had anything to do with the resource's nullability
        var refused = responses.GetProperty("400").GetProperty("content").GetProperty("application/problem+json")
            .GetProperty("schema");
        refused.TryGetProperty("oneOf", out _).ShouldBeFalse(refused.GetRawText());
        refused.TryGetProperty("nullable", out _).ShouldBeFalse(refused.GetRawText());
        refused.GetProperty("$ref").GetString().ShouldBe("#/components/schemas/ProblemDetails");

        // A miss is described by the 404 with no body
        responses.GetProperty("404").TryGetProperty("content", out _).ShouldBeFalse();
    }
}
