using Alba;
using Asp.Versioning;
using Microsoft.AspNetCore.Builder;
using Microsoft.AspNetCore.Http;
using Microsoft.AspNetCore.Http.Metadata;
using Microsoft.AspNetCore.Routing;
using Microsoft.Extensions.DependencyInjection;
using Shouldly;

namespace Wolverine.Http.AspVersioning.Tests.Parity;

/// <summary>
/// A host whose native twins share one <c>NewVersionedApi(name)</c> across their routes, as a minimal API
/// application usually declares them, with a sunset policy keyed by that name.
/// </summary>
public class NamedApiParityFixture : ParityFixture
{
    public const string ApiName = "Shipments";

    public override async ValueTask InitializeAsync() =>
        await BuildHost(
            services =>
                services.AddApiVersioning(options =>
                {
                    options.ReportApiVersions = true;
                    options
                        .Policies.Sunset(ApiName)
                        .SetEffectiveDate(new DateTimeOffset(2030, 1, 1, 0, 0, 0, TimeSpan.Zero));
                }),
            app =>
            {
                var shipments = app.NewVersionedApi(ApiName);
                shipments.MapGet("/native/shipments", () => Results.Text("shipments-v1")).HasApiVersion(1.0);
                shipments.MapGet("/native/shipments", () => Results.Text("shipments-v2")).HasApiVersion(2.0);
                shipments.MapGet("/native/parcels", () => Results.Text("parcels-v1")).HasApiVersion(1.0);
            }
        );
}

[CollectionDefinition("named-api")]
public class NamedApiParityCollection : ICollectionFixture<NamedApiParityFixture>;

[ApiName(NamedApiParityFixture.ApiName)]
[ApiVersion("1.0")]
public class WolverineShipmentsV1Endpoint
{
    [WolverineGet("/wolverine/shipments")]
    public string Get() => "shipments-v1";
}

[ApiName(NamedApiParityFixture.ApiName)]
[ApiVersion("2.0")]
public class WolverineShipmentsV2Endpoint
{
    [WolverineGet("/wolverine/shipments")]
    public string Get() => "shipments-v2";
}

[ApiName(NamedApiParityFixture.ApiName)]
[ApiVersion("1.0")]
public class WolverineParcelsV1Endpoint
{
    [WolverineGet("/wolverine/parcels")]
    public string Get() => "parcels-v1";
}

[Collection("named-api")]
public class NamedApiParityTests
{
    private readonly IAlbaHost _host;

    public NamedApiParityTests(NamedApiParityFixture fixture) => _host = fixture.Host;

    private Task<IScenarioResult> get(string url) =>
        _host.Scenario(x =>
        {
            x.Get.Url(url);
            x.IgnoreStatusCode();
        });

    // 2.0 is only served by the API's other route, so this fails unless both routes belong to one API.
    [Theory]
    [InlineData("1.0", StatusCodes.Status200OK)]
    [InlineData("2.0", StatusCodes.Status400BadRequest)]
    public async Task route_reports_every_version_of_its_api_as_native_does(string version, int expectedStatus)
    {
        var native = await get($"/native/parcels?api-version={version}");
        var wolverine = await get($"/wolverine/parcels?api-version={version}");

        native.Context.Response.StatusCode.ShouldBe(expectedStatus);
        wolverine.Context.Response.StatusCode.ShouldBe(expectedStatus);

        var nativeReport = native.Context.Response.Headers["api-supported-versions"].ToString();
        nativeReport.ShouldBe("1.0, 2.0");
        wolverine.Context.Response.Headers["api-supported-versions"].ToString().ShouldBe(nativeReport);
    }

    [Fact]
    public async Task policy_keyed_by_api_name_applies_as_it_does_natively()
    {
        var native = await get("/native/parcels?api-version=1.0");
        var wolverine = await get("/wolverine/parcels?api-version=1.0");

        var nativeSunset = native.Context.Response.Headers["Sunset"].ToString();
        nativeSunset.ShouldNotBeEmpty();
        wolverine.Context.Response.Headers["Sunset"].ToString().ShouldBe(nativeSunset);
    }

    [Fact]
    public void endpoint_is_tagged_with_the_api_name_as_it_is_natively()
    {
        tagsOf("/native/parcels").ShouldBe([NamedApiParityFixture.ApiName]);
        tagsOf("/wolverine/parcels").ShouldBe([NamedApiParityFixture.ApiName]);
    }

    private string[] tagsOf(string route) =>
        _host
            .Services.GetRequiredService<EndpointDataSource>()
            .Endpoints.OfType<RouteEndpoint>()
            .Single(x => x.RoutePattern.RawText == route)
            .Metadata.GetOrderedMetadata<ITagsMetadata>()
            .SelectMany(x => x.Tags)
            .Distinct()
            .ToArray();
}
