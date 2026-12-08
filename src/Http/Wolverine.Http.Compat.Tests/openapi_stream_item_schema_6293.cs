using System.Text.Json;
using Alba;
using Microsoft.AspNetCore.Builder;
using Microsoft.Extensions.DependencyInjection;
#if NET11_0_OR_GREATER
using Microsoft.OpenApi;
#endif

namespace Wolverine.Http.Compat.Tests;

/// <summary>
///     GH-6293. A [StreamResponse] writes a sequence of items. An OpenAPI 3.2 document (ASP.NET Core 11) describes the
///     item with <c>itemSchema</c> for NDJSON and Server-Sent Events. A 3.1 document, the only kind ASP.NET Core 10
///     writes, keeps describing the item with <c>schema</c>, and a JSON array stream is one array in both.
/// </summary>
public class openapi_stream_item_schema_6293 : IAsyncLifetime
{
    private IAlbaHost _host = null!;

    public async ValueTask InitializeAsync()
    {
        _host = await CompatHost.For(
            configureServices: services =>
            {
#if NET11_0_OR_GREATER
                services.AddOpenApi(o => o.OpenApiVersion = OpenApiSpecVersion.OpenApi3_2);
                services.AddOpenApi("v31", o => o.OpenApiVersion = OpenApiSpecVersion.OpenApi3_1);
#else
                services.AddOpenApi();
                services.AddOpenApi("v31");
#endif
            },
            configureApp: app => app.MapOpenApi());
    }

    public async ValueTask DisposeAsync() => await _host.DisposeAsync();

    private async Task<JsonElement> mediaType(string document, string path, string contentType)
    {
        using var json = JsonDocument.Parse(await _host.GetAsText($"/openapi/{document}.json"));
        return json.RootElement.GetProperty("paths").GetProperty(path).GetProperty("get").GetProperty("responses")
            .GetProperty("200").GetProperty("content").GetProperty(contentType).Clone();
    }

    private static void shouldReferToTheItem(JsonElement schema)
    {
        schema.GetProperty("$ref").GetString().ShouldBe("#/components/schemas/StreamedThing");
    }

    [Theory]
    [InlineData("/compat/stream/ndjson", "application/x-ndjson")]
    [InlineData("/compat/stream/sse", "text/event-stream")]
    [InlineData("/compat/stream/sse-plain", "text/event-stream")]
    public async Task openapi_3_1_describes_the_item_with_schema(string path, string contentType)
    {
        var media = await mediaType("v31", path, contentType);

        shouldReferToTheItem(media.GetProperty("schema"));
        media.TryGetProperty("itemSchema", out _).ShouldBeFalse();
        media.TryGetProperty("x-oai-itemSchema", out _).ShouldBeFalse();
    }

    [Fact]
    public async Task a_json_array_stream_is_an_array_in_openapi_3_1()
    {
        var media = await mediaType("v31", "/compat/stream/array", "application/json");

        var schema = media.GetProperty("schema");
        schema.GetProperty("type").GetString().ShouldBe("array");
        shouldReferToTheItem(schema.GetProperty("items"));
    }

#if NET11_0_OR_GREATER
    [Fact]
    public async Task openapi_3_2_describes_an_ndjson_item_with_item_schema()
    {
        var media = await mediaType("v1", "/compat/stream/ndjson", "application/x-ndjson");

        shouldReferToTheItem(media.GetProperty("itemSchema"));
        media.TryGetProperty("schema", out _).ShouldBeFalse();
    }

    [Theory]
    [InlineData("/compat/stream/sse")]
    [InlineData("/compat/stream/sse-plain")]
    public async Task openapi_3_2_describes_a_server_sent_event_with_item_schema(string path)
    {
        var media = await mediaType("v1", path, "text/event-stream");
        media.TryGetProperty("schema", out _).ShouldBeFalse();

        // The shape ASP.NET Core 11 gives TypedResults.ServerSentEvents(): one event, with the item as its data
        var item = media.GetProperty("itemSchema");
        item.GetProperty("type").GetString().ShouldBe("object");
        item.GetProperty("required").EnumerateArray().Select(x => x.GetString()).ShouldBe(["data"]);

        var properties = item.GetProperty("properties");
        shouldReferToTheItem(properties.GetProperty("data"));
        properties.GetProperty("event").GetProperty("type").GetString().ShouldBe("string");
        properties.GetProperty("id").GetProperty("type").GetString().ShouldBe("string");
    }

    [Fact]
    public async Task a_json_array_stream_is_still_an_array_in_openapi_3_2()
    {
        var media = await mediaType("v1", "/compat/stream/array", "application/json");

        media.TryGetProperty("itemSchema", out _).ShouldBeFalse();
        var schema = media.GetProperty("schema");
        schema.GetProperty("type").GetString().ShouldBe("array");
        shouldReferToTheItem(schema.GetProperty("items"));
    }
#endif
}
