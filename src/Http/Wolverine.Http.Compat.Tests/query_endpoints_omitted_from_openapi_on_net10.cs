#if !NET11_0_OR_GREATER
using System.Net;
using System.Net.Http.Json;
using System.Text.Json;
using Alba;
using Microsoft.AspNetCore.Builder;
using Microsoft.AspNetCore.Mvc.ApiExplorer;
using Microsoft.Extensions.DependencyInjection;
using Swashbuckle.AspNetCore.Swagger;

namespace Wolverine.Http.Compat.Tests;

/// <summary>
///     GH-6576. On .NET 10 a QUERY endpoint stays out of ApiExplorer whatever generator is registered: Swashbuckle 10
///     throws on the verb, and Microsoft.AspNetCore.OpenApi 10 writes no more than OpenAPI 3.1. The .NET 11 side is in
///     <c>openapi_3_2_document_shape</c>.
/// </summary>
public class query_endpoints_omitted_from_openapi_on_net10 : IAsyncLifetime
{
    private IAlbaHost _host = null!;

    public async ValueTask InitializeAsync()
    {
        _host = await CompatHost.For(
            configureServices: services =>
            {
                services.AddOpenApi();
                services.AddEndpointsApiExplorer();
                services.AddSwaggerGen();
            },
            configureApp: app =>
            {
                app.MapOpenApi();
                app.UseSwagger();
            });
    }

    public async ValueTask DisposeAsync()
    {
        await _host.DisposeAsync();
    }

    [Fact]
    public void api_explorer_has_no_query_description()
    {
        var descriptions = _host.Services.GetRequiredService<IApiDescriptionGroupCollectionProvider>()
            .ApiDescriptionGroups.Items.SelectMany(x => x.Items).ToArray();

        descriptions.ShouldContain(x => x.RelativePath == "compat/csrf/get");
        descriptions.ShouldNotContain(x => x.HttpMethod == "QUERY");
    }

    [Theory]
    [InlineData("/openapi/v1.json")]
    [InlineData("/swagger/v1/swagger.json")]
    public async Task both_documents_generate_without_the_query_endpoint(string url)
    {
        using var document = JsonDocument.Parse(await _host.GetAsText(url));
        var paths = document.RootElement.GetProperty("paths");

        paths.TryGetProperty("/compat/csrf/get", out _).ShouldBeTrue();
        paths.TryGetProperty("/compat/search", out _).ShouldBeFalse();
    }

    [Fact]
    public void swashbuckle_generates_the_document()
    {
        _host.Services.GetRequiredService<ISwaggerProvider>().GetSwagger("v1").Paths.ContainsKey("/compat/search")
            .ShouldBeFalse();
    }

    [Fact]
    public async Task the_query_route_still_answers()
    {
        using var request = new HttpRequestMessage(new HttpMethod("QUERY"), "/compat/search")
        {
            Content = JsonContent.Create(new CompatDto("widget"))
        };

        using var response = await _host.Server.CreateClient().SendAsync(request, TestContext.Current.CancellationToken);
        response.StatusCode.ShouldBe(HttpStatusCode.OK);
        (await response.Content.ReadFromJsonAsync<CompatDto>(TestContext.Current.CancellationToken))!.Name
            .ShouldBe("widget");
    }
}
#endif
