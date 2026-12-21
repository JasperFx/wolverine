using Alba;
using Microsoft.AspNetCore.Builder;
using Microsoft.AspNetCore.Mvc;
using Microsoft.Extensions.DependencyInjection;
using Microsoft.OpenApi;
using Shouldly;
using Swashbuckle.AspNetCore.Swagger;

namespace Wolverine.Http.Tests;

/// <summary>
/// GH-6861. A <c>DateOnly</c> bound from a route, the query string, a header or a form parses with
/// <c>DateOnly.TryParse()</c> and the invariant culture, which also takes <c>12/01/2026</c> as December 1st.
/// <see cref="WolverineHttpOptions.ParseDateOnlyAsIsoOnly"/> narrows that to <c>yyyy-MM-dd</c>, and anything else is
/// treated like any other value that does not parse. Off by default, so the default host pins today's behaviour.
/// </summary>
public class IsoDateOnlyFixture : IAsyncLifetime
{
    public IAlbaHost IsoHost { get; private set; } = null!;
    public IAlbaHost DefaultHost { get; private set; } = null!;

    public async ValueTask InitializeAsync()
    {
        IsoHost = await buildHost(isoOnly: true);
        DefaultHost = await buildHost(isoOnly: false);
    }

    public async ValueTask DisposeAsync()
    {
        await IsoHost.DisposeAsync();
        await DefaultHost.DisposeAsync();
    }

    private static async Task<IAlbaHost> buildHost(bool isoOnly)
    {
        var builder = WebApplication.CreateBuilder([]);

        builder.Host.UseWolverine(opts =>
        {
            opts.Durability.Mode = DurabilityMode.MediatorOnly;
            opts.ApplicationAssembly = typeof(IsoDateOnly6861Endpoints).Assembly;
            opts.Discovery.DisableConventionalDiscovery();
        });

        builder.Services.AddWolverineHttp();
        builder.Services.AddEndpointsApiExplorer();
        builder.Services.AddSwaggerGen(x =>
            x.SwaggerDoc("default", new OpenApiInfo { Title = "GH-6861", Version = "default" }));

        return await AlbaHost.For(builder, app =>
        {
            if (!isoOnly)
            {
                app.MapWolverineEndpoints(onlyTheseEndpoints);
                return;
            }

            #region sample_parse_date_only_as_iso_only

            app.MapWolverineEndpoints(opts =>
            {
                // Read every DateOnly route, query string, header and form value as yyyy-MM-dd
                // with the invariant culture, and nothing else
                opts.ParseDateOnlyAsIsoOnly = true;

                // Only for this test host
                onlyTheseEndpoints(opts);
            });

            #endregion
        });
    }

    private static void onlyTheseEndpoints(WolverineHttpOptions opts)
    {
        opts.CustomizeHttpEndpointDiscovery(q =>
        {
            q.Excludes.WithCondition("Not the GH-6861 endpoints", type => type != typeof(IsoDateOnly6861Endpoints));
            q.Includes.WithCondition("The GH-6861 endpoints", type => type == typeof(IsoDateOnly6861Endpoints));
        });

        // The form endpoint is posted without an antiforgery token
        opts.DisableAutoAntiforgeryOnFormEndpoints();
    }
}

public class iso_date_only_binding_6861 : IClassFixture<IsoDateOnlyFixture>
{
    private const string Iso = "2026-12-01";

    // Not ISO, but DateOnly.TryParse() with the invariant culture reads both as December 1st, 2026
    private const string UsShortDate = "12/01/2026";
    private const string LongDateInARoute = "01%20Dec%202026";

    private readonly IsoDateOnlyFixture _fixture;

    public iso_date_only_binding_6861(IsoDateOnlyFixture fixture)
    {
        _fixture = fixture;
    }

    private static async Task<string> get(IAlbaHost host, string url, string? header = null)
    {
        var result = await host.Scenario(x =>
        {
            if (header != null)
            {
                x.WithRequestHeader("x-day", header);
            }

            x.Get.Url(url);
        });

        return await result.ReadAsTextAsync();
    }

    private static async Task<ProblemDetails> problem(IAlbaHost host, string url, string? header = null)
    {
        var result = await host.Scenario(x =>
        {
            if (header != null)
            {
                x.WithRequestHeader("x-day", header);
            }

            x.Get.Url(url);
            x.StatusCodeShouldBe(400);
            x.ContentTypeShouldBe("application/problem+json");
        });

        return (await result.ReadAsJsonAsync<ProblemDetails>())!;
    }

    private static async Task<string> postForm(IAlbaHost host, string? day)
    {
        var values = day == null ? new Dictionary<string, string>() : new Dictionary<string, string> { ["day"] = day };
        var result = await host.Scenario(x => x.Post.FormData(values).ToUrl("/iso-6861/form"));
        return await result.ReadAsTextAsync();
    }

    // ---------------------------------------------------------------------------------------------------------------
    // Off by default: today's behaviour, pinned
    // ---------------------------------------------------------------------------------------------------------------

    [Fact]
    public async Task by_default_a_non_iso_route_value_still_parses()
    {
        (await get(_fixture.DefaultHost, $"/iso-6861/route/{LongDateInARoute}")).ShouldBe(Iso);
    }

    [Fact]
    public async Task by_default_a_non_iso_query_string_value_still_parses()
    {
        (await get(_fixture.DefaultHost, $"/iso-6861/query?day={UsShortDate}")).ShouldBe(Iso);
        (await get(_fixture.DefaultHost, $"/iso-6861/query/nullable?day={UsShortDate}")).ShouldBe(Iso);
    }

    [Fact]
    public async Task by_default_a_non_iso_header_value_still_parses()
    {
        (await get(_fixture.DefaultHost, "/iso-6861/header", UsShortDate)).ShouldBe(Iso);
    }

    [Fact]
    public async Task by_default_a_non_iso_form_value_still_parses()
    {
        (await postForm(_fixture.DefaultHost, UsShortDate)).ShouldBe(Iso);
    }

    [Fact]
    public async Task by_default_a_wrapper_around_a_date_only_still_parses_a_non_iso_value()
    {
        (await get(_fixture.DefaultHost, $"/iso-6861/wrapper/{LongDateInARoute}")).ShouldBe(Iso);
    }

    // ---------------------------------------------------------------------------------------------------------------
    // ParseDateOnlyAsIsoOnly: an ISO value binds everywhere
    // ---------------------------------------------------------------------------------------------------------------

    [Fact]
    public async Task an_iso_route_value_binds()
    {
        (await get(_fixture.IsoHost, $"/iso-6861/route/{Iso}")).ShouldBe(Iso);
    }

    [Fact]
    public async Task an_iso_query_string_value_binds()
    {
        (await get(_fixture.IsoHost, $"/iso-6861/query?day={Iso}")).ShouldBe(Iso);
    }

    [Fact]
    public async Task an_iso_header_value_binds()
    {
        (await get(_fixture.IsoHost, "/iso-6861/header", Iso)).ShouldBe(Iso);
    }

    [Fact]
    public async Task an_iso_form_value_binds()
    {
        (await postForm(_fixture.IsoHost, Iso)).ShouldBe(Iso);
    }

    [Fact]
    public async Task iso_values_bind_to_a_wrapper_around_a_date_only()
    {
        (await get(_fixture.IsoHost, $"/iso-6861/wrapper/{Iso}")).ShouldBe(Iso);
        (await get(_fixture.IsoHost, $"/iso-6861/wrapper?day={Iso}")).ShouldBe(Iso);
    }

    [Fact]
    public async Task repeated_iso_query_string_values_bind_to_an_array()
    {
        (await get(_fixture.IsoHost, $"/iso-6861/query/many?days={Iso}&days=2026-12-25"))
            .ShouldBe($"{Iso},2026-12-25");
    }

    // ---------------------------------------------------------------------------------------------------------------
    // ParseDateOnlyAsIsoOnly: anything else is a value that does not parse
    // ---------------------------------------------------------------------------------------------------------------

    [Fact]
    public async Task a_non_iso_query_string_value_is_a_400_naming_the_parameter()
    {
        var details = await problem(_fixture.IsoHost, $"/iso-6861/query?day={UsShortDate}");
        details.Detail!.ShouldContain("day");
        details.Detail!.ShouldContain(UsShortDate);
    }

    [Fact]
    public async Task a_non_iso_nullable_query_string_value_is_a_400()
    {
        await problem(_fixture.IsoHost, $"/iso-6861/query/nullable?day={UsShortDate}");
    }

    [Fact]
    public async Task one_non_iso_value_in_a_query_string_array_is_a_400()
    {
        await problem(_fixture.IsoHost, $"/iso-6861/query/many?days={Iso}&days={UsShortDate}");
    }

    [Fact]
    public async Task a_date_and_time_in_the_query_string_is_a_400()
    {
        await problem(_fixture.IsoHost, "/iso-6861/query?day=2026-12-01T00:00:00");
    }

    [Fact]
    public async Task a_non_iso_header_value_is_a_400_naming_the_header()
    {
        var details = await problem(_fixture.IsoHost, "/iso-6861/header", UsShortDate);
        details.Detail!.ShouldContain("x-day");
    }

    [Fact]
    public async Task a_non_iso_wrapper_query_string_value_is_a_400()
    {
        await problem(_fixture.IsoHost, $"/iso-6861/wrapper?day={UsShortDate}");
    }

    [Fact]
    public async Task a_non_iso_route_value_is_a_404_like_any_route_value_that_does_not_parse()
    {
        await _fixture.IsoHost.Scenario(x =>
        {
            x.Get.Url($"/iso-6861/route/{LongDateInARoute}");
            x.StatusCodeShouldBe(404);
        });

        await _fixture.IsoHost.Scenario(x =>
        {
            x.Get.Url($"/iso-6861/wrapper/{LongDateInARoute}");
            x.StatusCodeShouldBe(404);
        });
    }

    [Fact]
    public async Task a_non_iso_form_value_binds_the_default_like_any_form_value_that_does_not_parse()
    {
        (await postForm(_fixture.IsoHost, UsShortDate)).ShouldBe("0001-01-01");
    }

    // ---------------------------------------------------------------------------------------------------------------
    // ParseDateOnlyAsIsoOnly: optional and nullable values
    // ---------------------------------------------------------------------------------------------------------------

    [Fact]
    public async Task a_missing_nullable_query_string_value_is_still_null()
    {
        (await get(_fixture.IsoHost, "/iso-6861/query/nullable")).ShouldBe("none");
        (await get(_fixture.IsoHost, $"/iso-6861/query/nullable?day={Iso}")).ShouldBe(Iso);
    }

    [Fact]
    public async Task a_missing_nullable_header_is_still_null()
    {
        (await get(_fixture.IsoHost, "/iso-6861/header/nullable")).ShouldBe("none");
        (await get(_fixture.IsoHost, "/iso-6861/header/nullable", Iso)).ShouldBe(Iso);
    }

    [Fact]
    public async Task an_optional_route_value_still_binds_or_is_left_out()
    {
        (await get(_fixture.IsoHost, "/iso-6861/optional")).ShouldBe("none");
        (await get(_fixture.IsoHost, $"/iso-6861/optional/{Iso}")).ShouldBe(Iso);
    }

    [Fact]
    public async Task a_missing_form_value_binds_the_default()
    {
        (await postForm(_fixture.IsoHost, null)).ShouldBe("0001-01-01");
    }

    // ---------------------------------------------------------------------------------------------------------------
    // OpenAPI: every DateOnly parameter is described as format: date
    // ---------------------------------------------------------------------------------------------------------------

    private static OpenApiOperation operation(IAlbaHost host, string path, HttpMethod method)
    {
        var document = host.Services.GetRequiredService<ISwaggerProvider>().GetSwagger("default");
        document.Paths.TryGetValue(path, out var item).ShouldBeTrue($"No path {path} in the OpenAPI document");
        return item!.Operations![method];
    }

    [Theory]
    [InlineData("/iso-6861/route/{day}", "day", ParameterLocation.Path)]
    [InlineData("/iso-6861/query", "day", ParameterLocation.Query)]
    [InlineData("/iso-6861/query/nullable", "day", ParameterLocation.Query)]
    [InlineData("/iso-6861/header", "x-day", ParameterLocation.Header)]
    [InlineData("/iso-6861/wrapper/{day}", "day", ParameterLocation.Path)]
    [InlineData("/iso-6861/wrapper", "day", ParameterLocation.Query)]
    public void date_only_parameters_are_described_as_dates(string path, string name, ParameterLocation location)
    {
        foreach (var host in new[] { _fixture.IsoHost, _fixture.DefaultHost })
        {
            var parameter = operation(host, path, HttpMethod.Get).Parameters!.Single(x => x.Name == name);
            parameter.In.ShouldBe(location);
            parameter.Schema!.Format.ShouldBe("date", path);
        }
    }

    [Fact]
    public void a_date_only_form_value_is_described_as_a_date()
    {
        var content = operation(_fixture.IsoHost, "/iso-6861/form", HttpMethod.Post).RequestBody!.Content!;
        content.Keys.ShouldContain("multipart/form-data");

        foreach (var (contentType, form) in content)
        {
            form.Schema!.Properties!["day"].Format.ShouldBe("date", contentType);
        }
    }
}

public readonly record struct BookingDay6861(DateOnly Value);

public static class IsoDateOnly6861Endpoints
{
    private static string write(DateOnly? day) => day?.ToString("yyyy-MM-dd") ?? "none";

    [WolverineGet("/iso-6861/route/{day}")]
    public static string Route(DateOnly day) => write(day);

    [WolverineGet("/iso-6861/optional/{day?}")]
    public static string Optional(DateOnly? day) => write(day);

    [WolverineGet("/iso-6861/query")]
    public static string Query(DateOnly day) => write(day);

    [WolverineGet("/iso-6861/query/nullable")]
    public static string QueryNullable(DateOnly? day) => write(day);

    [WolverineGet("/iso-6861/query/many")]
    public static string QueryMany(DateOnly[] days) => string.Join(",", days.Select(x => write(x)));

    [WolverineGet("/iso-6861/header")]
    public static string Header([FromHeader(Name = "x-day")] DateOnly day) => write(day);

    [WolverineGet("/iso-6861/header/nullable")]
    public static string HeaderNullable([FromHeader(Name = "x-day")] DateOnly? day) => write(day);

    [WolverinePost("/iso-6861/form")]
    public static string Form([FromForm] DateOnly day) => write(day);

    [WolverineGet("/iso-6861/wrapper/{day}")]
    public static string WrapperRoute(BookingDay6861 day) => write(day.Value);

    [WolverineGet("/iso-6861/wrapper")]
    public static string WrapperQuery(BookingDay6861 day) => write(day.Value);
}
