#if NET11_0_OR_GREATER
using System.ComponentModel.Design;
using System.Net;
using System.Net.Http.Json;
using System.Text.Json;
using Alba;
using Microsoft.AspNetCore.Builder;
using Microsoft.AspNetCore.Mvc;
using Microsoft.AspNetCore.Mvc.ApiExplorer;
using Microsoft.Extensions.Logging;
using Microsoft.Extensions.DependencyInjection;
using Microsoft.OpenApi;
using Swashbuckle.AspNetCore.Swagger;
using Wolverine.Http.Resources;
using Wolverine.Http.Commands;

namespace Wolverine.Http.Compat.Tests;

/// <summary>
///     GH-5147: Microsoft.AspNetCore.OpenApi 11 writes OpenAPI 3.2 documents. Wolverine's endpoints have to come
///     out of one with the same shape they have in 3.1, through both the live endpoint and the 'openapi' command's
///     document provider.
/// </summary>
public class openapi_3_2_document_shape : IAsyncLifetime
{
    private IAlbaHost _host = null!;

    public async ValueTask InitializeAsync()
    {
        _host = await CompatHost.For(
            configureServices: services =>
            {
                services.AddOpenApi(o => o.OpenApiVersion = OpenApiSpecVersion.OpenApi3_2);
                services.AddOpenApi("v31", o => o.OpenApiVersion = OpenApiSpecVersion.OpenApi3_1);
                services.AddOpenApi("v30", o => o.OpenApiVersion = OpenApiSpecVersion.OpenApi3_0);
            },
            configureApp: app => app.MapOpenApi());
    }

    public async ValueTask DisposeAsync()
    {
        await _host.DisposeAsync();
    }

    [Fact]
    public async Task the_live_document()
    {
        var text = await _host.GetAsText("/openapi/v1.json");
        assertShape(text);
    }

    [Fact]
    public async Task the_openapi_command_document()
    {
        var provider = OpenApiDocumentProvider.Resolve(_host.Services);
        provider.ShouldNotBeNull();

        var writer = new StringWriter();
        await provider.GenerateAsync("v1", writer);

        assertShape(writer.ToString());
    }

    [Fact]
    public async Task swashbuckle_describes_query_on_net11()
    {
        await using var host = await CompatHost.For(
            configureServices: services =>
            {
                services.AddEndpointsApiExplorer();
                services.AddSwaggerGen(options => options.OperationFilter<UnionOneOfOperationFilter>());
            },
            configureApp: app => app.UseSwagger(),
            configureHttp: options => options.UnionOneOfFiltersRegistered = OpenApiGenerators.Swashbuckle);

        var document = host.Services.GetRequiredService<ISwaggerProvider>().GetSwagger("v1");
        document.Paths["/compat/search"].Operations!.ContainsKey(HttpMethod.Query).ShouldBeTrue();

        // Swashbuckle 11 writes OpenAPI 3.0 by default, which has no QUERY field: Microsoft.OpenApi puts the operation
        // under x-oai-additionalOperations, so the document stays valid
        using var json = JsonDocument.Parse(await host.GetAsText("/swagger/v1/swagger.json"));
        json.RootElement.GetProperty("openapi").GetString()!.ShouldStartWith("3.0");
        var path = json.RootElement.GetProperty("paths").GetProperty("/compat/search");
        path.TryGetProperty("query", out _).ShouldBeFalse();
        assertQueryOperation(path.GetProperty("x-oai-additionalOperations").GetProperty("QUERY"));
    }

    [Fact]
    public void api_explorer_describes_query_on_net11()
    {
        // GH-6576. Detected through the application's own container: nothing but Microsoft.AspNetCore.OpenApi here
        var description = _host.Services.GetRequiredService<IApiDescriptionGroupCollectionProvider>()
            .ApiDescriptionGroups.Items.SelectMany(x => x.Items)
            .Single(x => x.RelativePath == "compat/search");

        description.HttpMethod.ShouldBe("QUERY");
        // GH-6619: the 422 ProblemDetails an unreadable JSON body is answered with
        description.SupportedResponseTypes.ShouldContain(x => x.StatusCode == 422 && x.Type == typeof(ProblemDetails));
    }

    [Fact]
    public void query_is_omitted_when_the_container_cannot_report_registrations()
    {
        using var services = new ServiceContainer();
        services.AddService(typeof(WolverineHttpOptions), _host.Services.GetRequiredService<WolverineHttpOptions>());
        services.AddService(typeof(ILogger<WolverineApiDescriptionProvider>),
            _host.Services.GetRequiredService<ILogger<WolverineApiDescriptionProvider>>());

        var provider = ActivatorUtilities.CreateInstance<WolverineApiDescriptionProvider>(services);
        var context = new ApiDescriptionProviderContext([]);
        provider.OnProvidersExecuting(context);

        context.Results.ShouldContain(x => x.RelativePath == "compat/csrf/get");
        context.Results.ShouldNotContain(x => x.HttpMethod == "QUERY");
    }

    [Fact]
    public async Task a_host_with_nswag_omits_query_from_both_documents()
    {
        await using var host = await CompatHost.For(
            configureServices: services =>
            {
                services.AddOpenApi(options => options.OpenApiVersion = OpenApiSpecVersion.OpenApi3_2);
                services.AddOpenApiDocument();
            },
            configureApp: app =>
            {
                app.MapOpenApi();
                app.UseOpenApi();
            },
            configureHttp: options => options.UnionOneOfFiltersRegistered = OpenApiGenerators.NSwag);

        foreach (var url in new[] { "/openapi/v1.json", "/swagger/v1/swagger.json" })
        {
            using var document = JsonDocument.Parse(await host.GetAsText(url));
            var paths = document.RootElement.GetProperty("paths");
            paths.TryGetProperty("/compat/csrf/get", out _).ShouldBeTrue();
            paths.TryGetProperty("/compat/search", out _).ShouldBeFalse();

            // No QUERY operation anywhere, in either form: NSwag's 3.0 document stays valid
            foreach (var path in paths.EnumerateObject())
            {
                path.Value.TryGetProperty("query", out _).ShouldBeFalse();
                path.Value.TryGetProperty("x-oai-additionalOperations", out _).ShouldBeFalse();
            }
        }

        using var nswag = JsonDocument.Parse(await host.GetAsText("/swagger/v1/swagger.json"));
        nswag.RootElement.GetProperty("openapi").GetString()!.ShouldStartWith("3.0");

        host.Services.GetRequiredService<IApiDescriptionGroupCollectionProvider>()
            .ApiDescriptionGroups.Items.SelectMany(x => x.Items)
            .ShouldNotContain(x => x.HttpMethod == "QUERY");

        // Left out of the documents only: the route still answers
        await assertTheQueryRouteAnswers(host);
    }

    [Fact]
    public async Task the_query_route_answers_with_microsoft_openapi()
    {
        await assertTheQueryRouteAnswers(_host);
    }

    private static async Task assertTheQueryRouteAnswers(IAlbaHost host)
    {
        using var request = new HttpRequestMessage(HttpMethod.Query, "/compat/search")
        {
            Content = JsonContent.Create(new CompatDto("widget"))
        };

        using var response = await host.Server.CreateClient().SendAsync(request, TestContext.Current.CancellationToken);
        response.StatusCode.ShouldBe(HttpStatusCode.OK);
        (await response.Content.ReadFromJsonAsync<CompatDto>(TestContext.Current.CancellationToken))!.Name
            .ShouldBe("widget");
    }

    [Theory]
    [InlineData("v1", "query")]
    [InlineData("v31", "QUERY")]
    [InlineData("v30", "QUERY")]
    public async Task query_retains_its_request_and_response(string document, string method)
    {
        using var json = JsonDocument.Parse(await _host.GetAsText($"/openapi/{document}.json"));
        var path = json.RootElement.GetProperty("paths").GetProperty("/compat/search");
        var operation = method == "query" ? path.GetProperty(method) :
            path.GetProperty("x-oai-additionalOperations").GetProperty(method);
        assertQueryOperation(operation);
    }

    /// <summary>
    ///     The request body, the resource and, as for every endpoint reading a JSON body (GH-6565), the
    ///     ProblemDetails a malformed body is answered with, a 422 since GH-6619
    /// </summary>
    private static void assertQueryOperation(JsonElement operation)
    {
        operation.GetProperty("requestBody").GetProperty("content").GetProperty("application/json")
            .GetProperty("schema").GetProperty("$ref").GetString().ShouldBe("#/components/schemas/CompatDto");

        var responses = operation.GetProperty("responses");
        responses.GetProperty("200").GetProperty("content").GetProperty("application/json").GetProperty("schema")
            .GetProperty("$ref").GetString().ShouldBe("#/components/schemas/CompatDto");
        responses.GetProperty("422").GetProperty("content").GetProperty("application/problem+json")
            .GetProperty("schema").GetProperty("$ref").GetString().ShouldBe("#/components/schemas/ProblemDetails");
        responses.TryGetProperty("400", out _).ShouldBeFalse();
    }

    [Fact]
    public async Task every_wolverine_operation_is_described_the_same_as_in_3_1()
    {
        var v32 = await _host.GetAsText("/openapi/v1.json");
        var v31 = await _host.GetAsText("/openapi/v31.json");

        using var doc31 = JsonDocument.Parse(v31);
        doc31.RootElement.GetProperty("openapi").GetString()!.ShouldStartWith("3.1");

        var expected = operations(v31);
        expected.ShouldNotBeEmpty();
        operations(v32).ShouldBe(expected);
    }

    /// <summary>
    ///     route + verb -> request content types, then each response code with its content types and schemas: the
    ///     shape a client is generated from. GH-6113 added the response schemas, which is where a nullable
    ///     <c>oneOf: [null, T]</c> would show up.
    /// </summary>
    private static string[] operations(string text)
    {
        using var document = JsonDocument.Parse(text);
        var list = new List<string>();
        foreach (var path in document.RootElement.GetProperty("paths").EnumerateObject())
        {
            foreach (var operation in path.Value.EnumerateObject().SelectMany(property =>
                         property.Name == "x-oai-additionalOperations" ? property.Value.EnumerateObject().ToArray() : [property]))
            {
                var content = operation.Value.TryGetProperty("requestBody", out var body)
                    ? string.Join(",", body.GetProperty("content").EnumerateObject().Select(x => x.Name))
                    : "";
                var responses = string.Join(",",
                    operation.Value.GetProperty("responses").EnumerateObject().Select(describeResponse));
                list.Add($"{operation.Name.ToUpperInvariant()} {path.Name} [{content}] -> {responses}");
            }
        }

        return list.OrderBy(x => x).ToArray();
    }

    private static string describeResponse(JsonProperty response)
    {
        if (!response.Value.TryGetProperty("content", out var content))
        {
            return response.Name;
        }

        var media = content.EnumerateObject().Select(x =>
            x.Value.TryGetProperty("schema", out var schema) || tryReadStreamItem(x.Name, x.Value, out schema)
                ? $"{x.Name}={JsonSerializer.Serialize(schema)}"
                : x.Name);

        return $"{response.Name}{{{string.Join(";", media)}}}";
    }

    /// <summary>
    ///     GH-6293. 3.2 describes the item of a [StreamResponse] with itemSchema where 3.1 has schema: the item itself
    ///     for NDJSON, and an event whose data is the item for Server-Sent Events. Read back to the item, it has to be what
    ///     3.1 describes.
    /// </summary>
    private static bool tryReadStreamItem(string contentType, JsonElement media, out JsonElement item)
    {
        item = default;
        if (!media.TryGetProperty("itemSchema", out var itemSchema)) return false;

        item = contentType == "text/event-stream" ? itemSchema.GetProperty("properties").GetProperty("data") : itemSchema;
        return true;
    }

    private static void assertShape(string text)
    {
        using var document = JsonDocument.Parse(text);
        var root = document.RootElement;

        root.GetProperty("openapi").GetString()!.ShouldStartWith("3.2");

        var paths = root.GetProperty("paths");

        var get = paths.GetProperty("/compat/csrf/get").GetProperty("get");
        get.GetProperty("responses").TryGetProperty("200", out _).ShouldBeTrue();

        var json = paths.GetProperty("/compat/csrf/json").GetProperty("post");
        json.GetProperty("requestBody").GetProperty("content").TryGetProperty("application/json", out _)
            .ShouldBeTrue();

        var form = paths.GetProperty("/compat/csrf/form").GetProperty("post").GetProperty("requestBody")
            .GetProperty("content");
        // A lone [FromForm] scalar is described as url-encoded only, in 3.1 as much as 3.2
        form.TryGetProperty("application/x-www-form-urlencoded", out _).ShouldBeTrue();

        var file = paths.GetProperty("/compat/csrf/file").GetProperty("post").GetProperty("requestBody")
            .GetProperty("content");
        file.TryGetProperty("multipart/form-data", out _).ShouldBeTrue();

        // DataAnnotations middleware advertises its validation problem response
        var validated = paths.GetProperty("/compat/validation/sync").GetProperty("post").GetProperty("responses");
        validated.TryGetProperty("400", out _).ShouldBeTrue();

        // GH-6113: a Task<T?> endpoint's 200 and 400 are the resource and ProblemDetails, never oneOf [null, T]
        var nullable = paths.GetProperty("/compat/nullable/{name}").GetProperty("get").GetProperty("responses");
        nullable.GetProperty("200").GetProperty("content").GetProperty("application/json").GetProperty("schema")
            .GetProperty("$ref").GetString().ShouldBe("#/components/schemas/CompatDto");
        nullable.GetProperty("400").GetProperty("content").GetProperty("application/problem+json")
            .GetProperty("schema").GetProperty("$ref").GetString().ShouldBe("#/components/schemas/ProblemDetails");
    }
}
#endif
