using System.Text.Json;
using Alba;
using Microsoft.AspNetCore.Builder;
using Microsoft.AspNetCore.Http;
using Microsoft.AspNetCore.Routing;
using Microsoft.Extensions.DependencyInjection;
using Wolverine.Http.Compat.Tests.Names.Alpha;

namespace Wolverine.Http.Compat.Tests;

/// <summary>
///     GH-6291. In 7.0 an endpoint's OpenAPI operationId comes from its handler method, it has no summary or description
///     unless it supplies one, and its default tag is its class name. The endpoint name LinkGenerator looks endpoints up
///     by does not change.
/// </summary>
public class openapi_operation_names_6291 : IAsyncLifetime
{
    private IAlbaHost _host = null!;
    private JsonDocument _document = null!;

    public async ValueTask InitializeAsync()
    {
        _host = await CompatHost.For(
            configureHttp: opts => opts.ConfigureEndpoints(chain =>
            {
                switch (chain.RoutePattern?.RawText)
                {
                    case "/compat/names/chosen/policy":
                        chain.OperationId = "ChosenByPolicy";
                        break;

                    case "/compat/names/chosen/with-name/{id}":
                        chain.Metadata.WithName("ChosenByWithName").WithTags("Fluent");
                        break;
                }
            }),
            configureServices: services => services.AddOpenApi(),
            configureApp: app => app.MapOpenApi());

        _document = JsonDocument.Parse(await _host.GetAsText("/openapi/v1.json"));
    }

    public async ValueTask DisposeAsync()
    {
        _document.Dispose();
        await _host.DisposeAsync();
    }

    private JsonElement operation(string verb, string path) =>
        _document.RootElement.GetProperty("paths").GetProperty(path).GetProperty(verb);

    private string? operationId(string verb, string path) =>
        operation(verb, path).TryGetProperty("operationId", out var id) ? id.GetString() : null;

    private string[] tags(string verb, string path) =>
        operation(verb, path).GetProperty("tags").EnumerateArray().Select(x => x.GetString()!).ToArray();

    [Theory]
    [InlineData("post", "/compat/names/orders", "NamedOrderEndpoint_Post")]
    [InlineData("get", "/compat/names/orders/{id}", "NamedOrderEndpoint_Get")]
    [InlineData("get", "/compat/names/orders", "FindNamedOrders")]
    [InlineData("get", "/compat/names/orders/count", "CountNamedOrders")]
    [InlineData("get", "/compat/names/reports/summary", "NamedReportEndpoint_Summarize")]
    [InlineData("get", "/compat/names/invoices/summary", "NamedInvoiceEndpoint_Summarize")]
    [InlineData("get", "/compat/names/alpha", "Wolverine_Http_Compat_Tests_Names_Alpha_DuplicateNameEndpoint_Get")]
    [InlineData("get", "/compat/names/beta", "Wolverine_Http_Compat_Tests_Names_Beta_DuplicateNameEndpoint_Get")]
    public void the_default_operation_id_comes_from_the_handler(string verb, string path, string expected)
    {
        operationId(verb, path).ShouldBe(expected);
    }

    [Theory]
    [InlineData("get", "/compat/names/chosen/attribute", "ChosenByAttribute")]
    [InlineData("get", "/compat/names/chosen/endpoint-name", "ChosenByEndpointName")]
    [InlineData("get", "/compat/names/chosen/with-name/{id}", "ChosenByWithName")]
    [InlineData("get", "/compat/names/chosen/policy", "ChosenByPolicy")]
    public void a_chosen_name_wins(string verb, string path, string expected)
    {
        operationId(verb, path).ShouldBe(expected);
    }

    [Fact]
    public void every_operation_id_in_the_document_is_unique()
    {
        var ids = _document.RootElement.GetProperty("paths").EnumerateObject()
            .SelectMany(path => path.Value.EnumerateObject())
            .Where(x => x.Value.ValueKind == JsonValueKind.Object && x.Value.TryGetProperty("responses", out _))
            .Select(x => x.Value.GetProperty("operationId").GetString())
            .ToArray();

        ids.ShouldNotBeEmpty();
        ids.ShouldBeUnique();
    }

    [Fact]
    public void an_endpoint_without_a_summary_or_description_has_none()
    {
        var get = operation("get", "/compat/names/orders/{id}");
        get.TryGetProperty("summary", out _).ShouldBeFalse();
        get.TryGetProperty("description", out _).ShouldBeFalse();
    }

    [Fact]
    public void a_summary_and_description_the_endpoint_supplies_are_kept()
    {
        var byAttribute = operation("get", "/compat/names/chosen/attribute");
        byAttribute.GetProperty("summary").GetString().ShouldBe("Chosen by the attribute");
        byAttribute.GetProperty("description").GetString().ShouldBe("Described by the attribute");

        var byEndpointSummary = operation("get", "/compat/names/chosen/endpoint-name");
        byEndpointSummary.GetProperty("summary").GetString().ShouldBe("Chosen by [EndpointSummary]");
        byEndpointSummary.GetProperty("description").GetString().ShouldBe("Described by [EndpointDescription]");

        var byConfigure = operation("get", "/compat/names/chosen/configure");
        byConfigure.GetProperty("summary").GetString().ShouldBe("Summarized in Configure()");
        byConfigure.GetProperty("description").GetString().ShouldBe("Described in Configure()");
    }

    [Fact]
    public void the_default_tag_is_the_endpoint_class_name()
    {
        tags("post", "/compat/names/orders").ShouldBe(["NamedOrderEndpoint"]);
        tags("get", "/compat/names/alpha").ShouldBe(["DuplicateNameEndpoint"]);
    }

    [Fact]
    public void a_chosen_tag_wins()
    {
        tags("get", "/compat/names/chosen/endpoint-name").ShouldBe(["Chosen"]);
        tags("get", "/compat/names/chosen/with-name/{id}").ShouldBe(["Fluent"]);
    }

    [Fact]
    public void the_chain_knows_its_openapi_operation_id()
    {
        _host.Chain("/compat/names/orders/{id}").OpenApiOperationId.ShouldBe("NamedOrderEndpoint_Get");
        _host.Chain("/compat/names/chosen/with-name/{id}").OpenApiOperationId.ShouldBe("ChosenByWithName");

        // OperationId itself keeps its 6.x value
        _host.Chain("/compat/names/alpha").OperationId
            .ShouldBe($"{typeof(DuplicateNameEndpoint).FullName}.{nameof(DuplicateNameEndpoint.Get)}");
    }

    [Fact]
    public void the_endpoint_name_is_still_the_generated_file_name()
    {
        var chain = _host.Chain("/compat/names/orders/{id}");
        var endpoint = endpointFor("/compat/names/orders/{id}");

        endpoint.Metadata.GetMetadata<IEndpointNameMetadata>()!.EndpointName.ShouldBe(chain.ToString());
        chain.ToString().ShouldBe("GET_compat_names_orders_id");
    }

    [Fact]
    public void link_generator_still_resolves_endpoints_by_their_existing_names()
    {
        var links = _host.Services.GetRequiredService<LinkGenerator>();

        // The name a 6.x application looked a Wolverine endpoint up by: the generated file name
        links.GetPathByName("GET_compat_names_orders_id", new { id = 5 }).ShouldBe("/compat/names/orders/5");

        // Explicit names, as before
        links.GetPathByName("ChosenByAttribute", values: null).ShouldBe("/compat/names/chosen/attribute");
        links.GetPathByName("ChosenByEndpointName", values: null).ShouldBe("/compat/names/chosen/endpoint-name");
        links.GetPathByName("ChosenByWithName", new { id = 3 }).ShouldBe("/compat/names/chosen/with-name/3");

        // The derived OpenAPI name is only in the document, never a second endpoint name
        links.GetPathByName("NamedOrderEndpoint_Get", new { id = 5 }).ShouldBeNull();
    }

    [Fact]
    public async Task the_openapi_command_document_has_the_same_names()
    {
        var provider = Commands.OpenApiDocumentProvider.Resolve(_host.Services);
        provider.ShouldNotBeNull();

        var writer = new StringWriter();
        await provider.GenerateAsync("v1", writer);

        using var document = JsonDocument.Parse(writer.ToString());
        document.RootElement.GetProperty("paths").GetProperty("/compat/names/orders").GetProperty("post")
            .GetProperty("operationId").GetString().ShouldBe("NamedOrderEndpoint_Post");
    }

    private RouteEndpoint endpointFor(string route)
    {
        return _host.Services.GetRequiredService<EndpointDataSource>().Endpoints.OfType<RouteEndpoint>()
            .Single(x => x.RoutePattern.RawText == route);
    }
}

/// <summary>
///     GH-6291. <c>RestoreV6Defaults()</c> and <see cref="WolverineHttpOptions.OpenApiNaming" /> put back the 6.x names:
///     the generated file name as the operationId, summary and description, and the full class name as the tag. An
///     explicit setting wins over both.
/// </summary>
public class restore_v6_openapi_names
{
    private static async Task<(IAlbaHost Host, JsonDocument Document)> startAsync(bool restoreV6Defaults,
        OpenApiNamingStyle? naming = null)
    {
        var host = await CompatHost.For(
            configureHttp: opts =>
            {
                if (naming.HasValue) opts.OpenApiNaming = naming.Value;
            },
            configureServices: services => services.AddOpenApi(),
            configureApp: app => app.MapOpenApi(),
            configureWolverine: opts =>
            {
                if (restoreV6Defaults) opts.RestoreV6Defaults();
            });

        return (host, JsonDocument.Parse(await host.GetAsText("/openapi/v1.json")));
    }

    private static JsonElement ordersPost(JsonDocument document) =>
        document.RootElement.GetProperty("paths").GetProperty("/compat/names/orders").GetProperty("post");

    private static void shouldHaveTheGeneratedFileNames(JsonDocument document)
    {
        var post = ordersPost(document);
        post.GetProperty("operationId").GetString().ShouldBe("POST_compat_names_orders");
        post.GetProperty("summary").GetString().ShouldBe("POST_compat_names_orders");
        post.GetProperty("description").GetString().ShouldBe("POST_compat_names_orders");
        post.GetProperty("tags")[0].GetString().ShouldBe(typeof(NamedOrderEndpoint).FullName);
    }

    [Fact]
    public async Task the_7_0_default_is_handler_names()
    {
        var (host, document) = await startAsync(restoreV6Defaults: false);
        await using var disposeHost = host;
        using var disposeDocument = document;

        host.Services.GetRequiredService<WolverineHttpOptions>().OpenApiNaming
            .ShouldBe(OpenApiNamingStyle.HandlerNames);

        var post = ordersPost(document);
        post.GetProperty("operationId").GetString().ShouldBe("NamedOrderEndpoint_Post");
        post.TryGetProperty("summary", out _).ShouldBeFalse();
        post.GetProperty("tags")[0].GetString().ShouldBe(nameof(NamedOrderEndpoint));
    }

    [Fact]
    public async Task restoring_the_v6_defaults_puts_back_the_generated_file_names()
    {
        var (host, document) = await startAsync(restoreV6Defaults: true);
        await using var disposeHost = host;
        using var disposeDocument = document;

        host.Services.GetRequiredService<WolverineHttpOptions>().OpenApiNaming
            .ShouldBe(OpenApiNamingStyle.GeneratedFileNames);
        host.Services.GetRequiredService<WolverineHttpOptions>().Endpoints!.ChainFor("POST", "/compat/names/orders")!
            .OpenApiOperationId.ShouldBeNull();

        shouldHaveTheGeneratedFileNames(document);

        // A chosen name still wins
        document.RootElement.GetProperty("paths").GetProperty("/compat/names/chosen/attribute").GetProperty("get")
            .GetProperty("operationId").GetString().ShouldBe("ChosenByAttribute");
    }

    [Fact]
    public async Task the_option_alone_chooses_the_generated_file_names()
    {
        var (host, document) = await startAsync(restoreV6Defaults: false, OpenApiNamingStyle.GeneratedFileNames);
        await using var disposeHost = host;
        using var disposeDocument = document;

        shouldHaveTheGeneratedFileNames(document);
    }

    [Fact]
    public async Task an_explicit_setting_wins_over_restoring_the_v6_defaults()
    {
        var (host, document) = await startAsync(restoreV6Defaults: true, OpenApiNamingStyle.HandlerNames);
        await using var disposeHost = host;
        using var disposeDocument = document;

        ordersPost(document).GetProperty("operationId").GetString().ShouldBe("NamedOrderEndpoint_Post");
    }
}
