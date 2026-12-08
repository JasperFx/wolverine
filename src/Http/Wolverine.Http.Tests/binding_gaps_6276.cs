using System.Reflection;
using System.Security.Claims;
using Alba;
using Microsoft.AspNetCore.Builder;
using Microsoft.AspNetCore.Http;
using Microsoft.AspNetCore.Mvc;
using Microsoft.Extensions.Primitives;
using Microsoft.OpenApi;
using Shouldly;
using Wolverine.Attributes;
using WolverineWebApi;
using WolverineWebApi.TestSupport;

namespace Wolverine.Http.Tests;

// GH-6276: claims, cookies and header collections bound to endpoint parameters
public class binding_gaps_6276 : IntegrationContext
{
    public binding_gaps_6276(AppFixture fixture) : base(fixture)
    {
    }

    private static void signIn(HttpContext context, params Claim[] claims)
    {
        context.User = new ClaimsPrincipal(new ClaimsIdentity(claims, "test"));
    }

    [Fact]
    public async Task bind_claims()
    {
        await Scenario(x =>
        {
            x.ConfigureHttpContext(c => signIn(c, new Claim("sub", "jeremy"), new Claim("tenure", "12")));
            x.Get.Url("/binding/claims/me");
            x.ContentShouldBe("jeremy:12");
        });
    }

    [Fact]
    public async Task a_missing_claim_binds_the_default()
    {
        await Scenario(x =>
        {
            x.Get.Url("/binding/claims/me");
            x.ContentShouldBe("anonymous:0");
        });
    }

    [Fact]
    public async Task an_unparseable_claim_is_a_400()
    {
        var result = await Scenario(x =>
        {
            x.ConfigureHttpContext(c => signIn(c, new Claim("sub", "jeremy"), new Claim("tenure", "forever")));
            x.Get.Url("/binding/claims/me");
            x.StatusCodeShouldBe(400);
            x.ContentTypeShouldBe("application/problem+json");
        });

        var problem = await result.ReadAsJsonAsync<ProblemDetails>();
        problem!.Detail!.ShouldContain("tenure");
    }

    [Fact]
    public async Task a_nullable_parsed_claim()
    {
        var account = Guid.NewGuid();
        await Scenario(x =>
        {
            x.ConfigureHttpContext(c => signIn(c, new Claim("account", account.ToString())));
            x.Get.Url("/binding/claims/guid");
            x.ContentShouldBe(account.ToString());
        });

        await Scenario(x =>
        {
            x.Get.Url("/binding/claims/guid");
            x.ContentShouldBe("none");
        });
    }

    [Fact]
    public async Task bind_cookies()
    {
        await Scenario(x =>
        {
            x.ConfigureHttpContext(c => c.Request.Headers.Cookie = "session=abc; visits=7; theme=dark");
            x.Get.Url("/binding/cookies");
            x.ContentShouldBe("abc:7:dark");
        });
    }

    [Fact]
    public async Task missing_cookies_bind_their_declared_defaults()
    {
        await Scenario(x =>
        {
            x.Get.Url("/binding/cookies");
            x.ContentShouldBe("none:1:default");
        });
    }

    [Fact]
    public async Task an_unparseable_cookie_is_a_400()
    {
        await Scenario(x =>
        {
            x.ConfigureHttpContext(c => c.Request.Headers.Cookie = "visits=lots");
            x.Get.Url("/binding/cookies");
            x.StatusCodeShouldBe(400);
            x.ContentTypeShouldBe("application/problem+json");
        });
    }

    [Fact]
    public async Task bind_a_comma_separated_header_to_an_array()
    {
        await Scenario(x =>
        {
            x.WithRequestHeader("x-tag", "red, green,blue");
            x.Get.Url("/binding/headers/tags");
            x.ContentShouldBe("red|green|blue");
        });
    }

    [Fact]
    public async Task bind_a_repeated_header_to_an_array()
    {
        await Scenario(x =>
        {
            x.ConfigureHttpContext(c => c.Request.Headers["x-tag"] = new StringValues(["red", "green,blue"]));
            x.Get.Url("/binding/headers/tags");
            x.ContentShouldBe("red|green|blue");
        });
    }

    [Fact]
    public async Task a_missing_header_binds_an_empty_collection()
    {
        await Scenario(x =>
        {
            x.Get.Url("/binding/headers/tags");
            x.ContentShouldBe("");
        });
    }

    [Fact]
    public async Task bind_a_header_to_a_list_of_parsed_values()
    {
        await Scenario(x =>
        {
            x.WithRequestHeader("x-id", "1,2,3");
            x.Get.Url("/binding/headers/ids");
            x.ContentShouldBe("6");
        });

        await Scenario(x =>
        {
            x.WithRequestHeader("x-guid", $"{Guid.NewGuid()},{Guid.NewGuid()}");
            x.Get.Url("/binding/headers/list");
            x.ContentShouldBe("2");
        });
    }

    [Fact]
    public async Task an_unparseable_header_element_is_a_400()
    {
        await Scenario(x =>
        {
            x.WithRequestHeader("x-id", "1,two,3");
            x.Get.Url("/binding/headers/ids");
            x.StatusCodeShouldBe(400);
        });
    }

    [Fact]
    public void header_collections_are_described_as_header_parameters()
    {
        var (_, operation) = FindOpenApiDocument(OperationType.Get, "/binding/headers/ids");
        operation.Parameters!.ShouldContain(x => x.Name == "x-id" && x.In == ParameterLocation.Header);
    }

    [Fact]
    public void claims_are_left_out_of_the_open_api_description()
    {
        var (_, operation) = FindOpenApiDocument(OperationType.Get, "/binding/claims/me");
        (operation.Parameters ?? []).ShouldNotContain(x => x.Name == "sub" || x.Name == "tenure" || x.Name == "userId");
    }
}

// BindAsync is opt-in (WolverineHttpOptions.UseBindAsyncForParameters), so it runs on a host of its own
public class bind_async_binding_6276 : IAsyncLifetime
{
    private IAlbaHost _host = null!;

    public async ValueTask InitializeAsync()
    {
        _host = await startHostAsync(useBindAsync: true);
    }

    private static async Task<IAlbaHost> startHostAsync(bool useBindAsync)
    {
        var builder = WebApplication.CreateBuilder([]);

        builder.Host.UseWolverine(opts =>
        {
            opts.Durability.Mode = DurabilityMode.MediatorOnly;
            opts.ApplicationAssembly = typeof(bind_async_binding_6276).Assembly;
            opts.Discovery.DisableConventionalDiscovery();
        });

        builder.Services.AddWolverineHttp();

        return await AlbaHost.For(builder, app => app.MapWolverineEndpoints(opts =>
        {
            opts.CustomizeHttpEndpointDiscovery(q =>
            {
                q.Excludes.WithCondition("Not the GH-6276 endpoints", t => t != typeof(BindAsyncEndpoints));
                q.Includes.WithCondition("The GH-6276 endpoints", t => t == typeof(BindAsyncEndpoints));
            });

            #region sample_use_bind_async_for_parameters
            // Bind any parameter whose type has a static BindAsync(HttpContext)
            // or BindAsync(HttpContext, ParameterInfo) method by calling it
            opts.UseBindAsyncForParameters = true;
            #endregion

            if (!useBindAsync) opts.UseBindAsyncForParameters = false;
        }));
    }

    public async ValueTask DisposeAsync()
    {
        await _host.DisposeAsync();
    }

    [Fact]
    public async Task bind_with_bind_async_from_the_http_context()
    {
        await _host.Scenario(x =>
        {
            x.Get.Url("/bindasync/paging?page=3&size=20");
            x.ContentShouldBe("3/20");
        });
    }

    [Fact]
    public async Task bind_with_bind_async_and_its_parameter_info()
    {
        await _host.Scenario(x =>
        {
            x.WithRequestHeader("x-region", "emea");
            x.Get.Url("/bindasync/region");
            x.ContentShouldBe("region:emea");
        });
    }

    [Fact]
    public async Task a_null_for_a_non_nullable_parameter_is_a_400()
    {
        await _host.Scenario(x =>
        {
            x.Get.Url("/bindasync/region");
            x.StatusCodeShouldBe(400);
            x.ContentTypeShouldBe("application/problem+json");
        });
    }

    [Fact]
    public async Task a_null_for_a_nullable_parameter_binds_null()
    {
        await _host.Scenario(x =>
        {
            x.Get.Url("/bindasync/optional-region");
            x.ContentShouldBe("no region");
        });
    }

    [Fact]
    public async Task with_the_option_bind_async_wins_over_the_json_body()
    {
        await _host.Scenario(x =>
        {
            x.Post.Json(new Paging(5, 6)).ToUrl("/bindasync/paging-body").QueryString("page", "2").QueryString("size", "3");
            x.ContentShouldBe("2/3");
        });
    }

    [Fact]
    public async Task without_the_option_the_type_binds_as_it_always_did()
    {
        // The default: the type is still the JSON request body, and BindAsync is never called
        await using var host = await startHostAsync(useBindAsync: false);

        await host.Scenario(x =>
        {
            x.Post.Json(new Paging(5, 6)).ToUrl("/bindasync/paging-body").QueryString("page", "2").QueryString("size", "3");
            x.ContentShouldBe("5/6");
        });
    }
}

#region sample_bind_async_parameter_type
public record Paging(int Page, int Size)
{
    // The same convention ASP.NET Core Minimal API uses
    public static ValueTask<Paging?> BindAsync(HttpContext context)
    {
        int.TryParse(context.Request.Query["page"], out var page);
        int.TryParse(context.Request.Query["size"], out var size);
        return ValueTask.FromResult<Paging?>(new Paging(page == 0 ? 1 : page, size == 0 ? 10 : size));
    }
}
#endregion

public record Region(string Name)
{
    public static ValueTask<Region?> BindAsync(HttpContext context, ParameterInfo parameter)
    {
        var value = (string?)context.Request.Headers["x-region"];
        return ValueTask.FromResult(value == null ? null : new Region($"{parameter.Name}:{value}"));
    }
}

[WolverineIgnore]
public static class BindAsyncEndpoints
{
    [WolverineGet("/bindasync/paging")]
    public static string GetPage(Paging paging) => $"{paging.Page}/{paging.Size}";

    [WolverinePost("/bindasync/paging-body")]
    public static string PostPage(Paging paging) => $"{paging.Page}/{paging.Size}";

    [WolverineGet("/bindasync/region")]
    public static string GetRegion(Region region) => region.Name;

    [WolverineGet("/bindasync/optional-region")]
    public static string GetOptionalRegion(Region? region) => region?.Name ?? "no region";
}
