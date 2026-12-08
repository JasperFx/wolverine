#if NET11_0_OR_GREATER
using System.Text.Json.Nodes;
using Alba;

namespace GeneratedClientTests;

/// <summary>
///     GH-6282: the client in OrdersApi.Client is generated from the committed openapi.json, so that document has to
///     stay what OrdersApi describes. The net11.0 document, because only it has the union endpoint.
/// </summary>
public class the_committed_openapi_document : IClassFixture<OrdersApiFixture>
{
    private readonly OrdersApiFixture _fixture;

    public the_committed_openapi_document(OrdersApiFixture fixture)
    {
        _fixture = fixture;
    }

    [Fact]
    public async Task is_what_the_application_describes()
    {
        var live = JsonNode.Parse(await _fixture.Host.GetAsText("/openapi/v1.json"))!.AsObject();

        // The live document names the server it was asked through, which the 'openapi' command cannot know
        live.Remove("servers");

        var committed = JsonNode.Parse(
            await File.ReadAllTextAsync(Path.Combine(AppContext.BaseDirectory, "openapi.json"),
                TestContext.Current.CancellationToken));

        JsonNode.DeepEquals(live, committed).ShouldBeTrue(
            "src/Samples/GeneratedClientSample/OrdersApi.Client/openapi.json is out of date with OrdersApi. " +
            "Run src/Samples/GeneratedClientSample/generate-client.sh and commit the document and the generated client.");
    }
}
#endif
