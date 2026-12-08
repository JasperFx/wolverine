using Alba;
using Microsoft.AspNetCore.Builder;
using Microsoft.AspNetCore.Http;
using Shouldly;
using Wolverine.Attributes;
using Wolverine.Http.ContentNegotiation;
using WolverineWebApi;

namespace Wolverine.Http.Tests;

// GH-6278: RFC 9110 content negotiation for Accept and Content-Type, opted into with [NegotiateMediaTypes] or
// WolverineHttpOptions.NegotiateMediaTypes
public class media_type_negotiation_6278 : IntegrationContext
{
    public media_type_negotiation_6278(AppFixture fixture) : base(fixture)
    {
    }

    private async Task<(int Status, string? ContentType, string Body)> getAsync(string url, string? accept)
    {
        var result = await Scenario(x =>
        {
            x.Get.Url(url);
            if (accept != null) x.WithRequestHeader("Accept", accept);
            x.IgnoreStatusCode();
        });

        return (result.Context.Response.StatusCode, result.Context.Response.ContentType,
            await result.ReadAsTextAsync());
    }

    #region sample_testing_quality_values
    [Fact]
    public async Task the_highest_quality_wins()
    {
        var (_, contentType, body) =
            await getAsync("/negotiated/report", "text/plain;q=0.4, text/csv;q=0.9, application/json;q=0.1");

        contentType.ShouldStartWith("text/csv");
        body.ShouldStartWith("Title,Pages");
    }
    #endregion

    [Theory]
    [InlineData(null, "application/json")]
    [InlineData("*/*", "application/json")]
    [InlineData("text/*", "text/plain")]
    [InlineData("text/html, text/*;q=0.5", "text/plain")]
    [InlineData("text/plain;q=0, text/*", "text/csv")]
    [InlineData("application/json;q=0, */*", "text/plain")]
    [InlineData("text/csv, application/json", "application/json")]
    public async Task wildcards_quality_and_server_order(string? accept, string expected)
    {
        var (status, contentType, _) = await getAsync("/negotiated/report", accept);

        status.ShouldBe(200);
        contentType!.ShouldStartWith(expected);
    }

    [Fact]
    public async Task nothing_acceptable_is_a_406()
    {
        var (status, _, _) = await getAsync("/negotiated/report", "text/html, image/png");
        status.ShouldBe(406);
    }

    [Fact]
    public async Task a_suffix_wildcard_matches_a_structured_suffix()
    {
        var (status, _, body) = await getAsync("/negotiated/report/strict", "application/*+json");

        status.ShouldBe(200);
        body.ShouldBe("{\"report\":\"Annual\"}");
    }

    [Fact]
    public async Task a_media_type_containing_another_is_not_a_match()
    {
        // A substring test takes "application/json-patch+json" for "application/json"
        var (status, _, _) = await getAsync("/negotiated/report/strict", "application/json-patch+json");
        status.ShouldBe(406);
    }

    [Fact]
    public async Task without_the_attribute_accept_still_matches_by_substring()
    {
        var (status, contentType, _) = await getAsync("/negotiated/report/substring", "text/html, image/png");

        // Loose and not negotiated: no writer matches, so JSON
        status.ShouldBe(200);
        contentType!.ShouldStartWith("application/json");

        var (_, plain, _) = await getAsync("/negotiated/report/substring", "text/plain;q=0");
        plain!.ShouldStartWith("text/plain");
    }

    #region sample_testing_a_reads_method
    [Fact]
    public async Task the_content_type_selects_a_reader()
    {
        await Scenario(x =>
        {
            x.Post.Text("Weekly,3").ToUrl("/negotiated/report");
            x.WithRequestHeader("Content-Type", "text/csv");
            x.ContentShouldBe("Weekly:3");
        });

        await Scenario(x =>
        {
            x.Post.Json(new Report("Daily", 1)).ToUrl("/negotiated/report");
            x.ContentShouldBe("Daily:1");
        });
    }
    #endregion

    [Fact]
    public async Task a_content_type_nothing_reads_is_a_415()
    {
        await Scenario(x =>
        {
            x.Post.Text("<report/>").ToUrl("/negotiated/report");
            x.WithRequestHeader("Content-Type", "application/xml");
            x.StatusCodeShouldBe(415);
        });
    }
}

// The application wide switch, on a host of its own
public class media_type_negotiation_globally_6278
{
    [Fact]
    public async Task the_option_turns_it_on_for_every_endpoint()
    {
        var builder = WebApplication.CreateBuilder([]);

        builder.Host.UseWolverine(opts =>
        {
            opts.Durability.Mode = DurabilityMode.MediatorOnly;
            opts.ApplicationAssembly = typeof(media_type_negotiation_globally_6278).Assembly;
            opts.Discovery.DisableConventionalDiscovery();
        });

        builder.Services.AddWolverineHttp();

        await using var host = await AlbaHost.For(builder, app => app.MapWolverineEndpoints(opts =>
        {
            opts.CustomizeHttpEndpointDiscovery(q =>
            {
                q.Excludes.WithCondition("Not the GH-6278 endpoints", t => t != typeof(GloballyNegotiatedEndpoints));
                q.Includes.WithCondition("The GH-6278 endpoints", t => t == typeof(GloballyNegotiatedEndpoints));
            });

            #region sample_negotiate_media_types_option
            // RFC 9110 content negotiation for every endpoint with [Writes] or [Reads] methods
            opts.NegotiateMediaTypes = true;
            #endregion
        }));

        await host.Scenario(x =>
        {
            x.Get.Url("/global-negotiated");
            x.WithRequestHeader("Accept", "text/plain;q=0.9, application/json;q=0.2");
            x.ContentShouldBe("global");
        });

        await host.Scenario(x =>
        {
            x.Get.Url("/global-negotiated");
            x.WithRequestHeader("Accept", "image/png");
            x.StatusCodeShouldBe(406);
        });
    }
}

public record GlobalNegotiated(string Name);

[WolverineIgnore]
public static class GloballyNegotiatedEndpoints
{
    [WolverineGet("/global-negotiated")]
    public static GlobalNegotiated Get() => new("global");

    [Writes("text/plain")]
    public static Task WriteText(HttpContext context, GlobalNegotiated value) => context.Response.WriteAsync(value.Name);
}
