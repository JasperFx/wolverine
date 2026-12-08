using System.Text.Json;
using Alba;
using Microsoft.AspNetCore.Builder;
using Microsoft.Extensions.DependencyInjection;

namespace Wolverine.Http.Compat.Tests;

/// <summary>
///     GH-6290: a <c>MergePatch&lt;T&gt;</c> request body is described as <c>T</c>. MergePatch&lt;T&gt; has no public
///     members, so it used to be a schema with no properties, which Kiota turned into an untyped request body.
/// </summary>
public class openapi_merge_patch_request_body : IAsyncLifetime
{
    private IAlbaHost _host = null!;

    public async ValueTask InitializeAsync()
    {
        _host = await CompatHost.For(
            configureServices: services => services.AddOpenApi(),
            configureApp: app => app.MapOpenApi());
    }

    public async ValueTask DisposeAsync() => await _host.DisposeAsync();

    [Fact]
    public async Task the_body_is_described_as_the_patched_type_under_both_media_types()
    {
        using var document = JsonDocument.Parse(await _host.GetAsText("/openapi/v1.json"));

        var content = document.RootElement.GetProperty("paths").GetProperty("/compat/merge-patch")
            .GetProperty("patch").GetProperty("requestBody").GetProperty("content");

        foreach (var mediaType in new[] { "application/merge-patch+json", "application/json" })
        {
            content.GetProperty(mediaType).GetProperty("schema").GetProperty("$ref").GetString()
                .ShouldBe("#/components/schemas/PatchedThing");
        }

        var schemas = document.RootElement.GetProperty("components").GetProperty("schemas");
        schemas.GetProperty("PatchedThing").GetProperty("properties").TryGetProperty("color", out _).ShouldBeTrue();
        schemas.TryGetProperty("MergePatchOfPatchedThing", out _).ShouldBeFalse();
    }

    [Fact]
    public async Task the_endpoint_still_reads_a_merge_patch()
    {
        var result = await _host.Scenario(x =>
        {
            x.Patch.Url("/compat/merge-patch");
            x.ConfigureHttpContext(c =>
            {
                c.Request.ContentType = "application/merge-patch+json";
                c.Request.Body = new MemoryStream("""{ "name": "patched" }"""u8.ToArray());
            });
        });

        (await result.ReadAsTextAsync()).ShouldBe("patched");
    }
}
