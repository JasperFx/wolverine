using System.Text.Json;
using Alba;
using Microsoft.AspNetCore.Builder;
using Microsoft.Extensions.DependencyInjection;

namespace Wolverine.Http.Compat.Tests;

/// <summary>
///     GH-6575. A request an endpoint's error policies defer to a durable message is answered 202 with a Location
///     header, and the OpenAPI document says both
/// </summary>
public class deferred_to_message_openapi_6575 : IAsyncLifetime
{
    private IAlbaHost _host = null!;

    public async ValueTask InitializeAsync() => _host = await CompatHost.For(
        configureHttp: opts => opts.CustomizeHttpEndpointDiscovery(q =>
            q.Includes.WithCondition("The GH-6575 endpoint", type => type == typeof(ReserveTableEndpoint))),
        configureServices: services =>
        {
            services.AddEndpointsApiExplorer();
#if NET11_0_OR_GREATER
            services.AddOpenApi();
#endif
        },
        configureApp: app =>
        {
#if NET11_0_OR_GREATER
            app.MapOpenApi();
#endif
        },
        configureWolverine: opts =>
        {
            opts.Discovery.IncludeType(typeof(ReserveTableHandler));
            opts.LocalQueueFor<ReserveTable>().UseDurableInbox();
        });

    public async ValueTask DisposeAsync() => await _host.DisposeAsync();

    [Fact]
    public async Task the_deferred_request_is_answered_202_with_its_location()
    {
        var tableId = Guid.NewGuid();
        var result = await _host.Scenario(x =>
        {
            x.Post.Json(new ReserveTable(tableId, "Alice")).ToUrl($"/tables/{tableId}/reservations");
            x.StatusCodeShouldBe(202);
        });

        result.Context.Response.Headers.Location.ToString().ShouldBe($"/tables/{tableId}");
    }

#if NET11_0_OR_GREATER
    [Fact]
    public async Task the_openapi_document_has_the_202_and_its_location_header()
    {
        var result = await _host.Scenario(x => x.Get.Url("/openapi/v1.json"));
        using var document = JsonDocument.Parse(await result.ReadAsTextAsync());

        var accepted = document.RootElement.GetProperty("paths").GetProperty("/tables/{tableId}/reservations")
            .GetProperty("post").GetProperty("responses").GetProperty("202");

        accepted.GetProperty("description").GetString()!.ShouldContain("Location");
        accepted.GetProperty("headers").GetProperty("Location").GetProperty("schema").GetProperty("type").GetString()
            .ShouldBe("string");
    }
#endif
}
