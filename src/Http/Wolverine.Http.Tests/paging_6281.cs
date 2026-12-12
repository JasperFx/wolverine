using System.Text.Json;
using Alba;
using JasperFx.Pagination;
using Marten;
using Microsoft.AspNetCore.Builder;
using Microsoft.AspNetCore.Http;
using Microsoft.AspNetCore.Mvc;
using Microsoft.OpenApi;
using Shouldly;
using Wolverine.Attributes;
using Wolverine.Http.Paging;
using WolverineWebApi;
using WolverineWebApi.TestSupport;

namespace Wolverine.Http.Tests;

// GH-6281: PageRequest binding, the paged envelope and RFC 8288 Link headers
public class paging_6281 : IntegrationContext
{
    public paging_6281(AppFixture fixture) : base(fixture)
    {
    }

    private async Task<PagedResponse<T>> getPageAsync<T>(string url)
    {
        var result = await Scenario(x => x.Get.Url(url));

        return (await result.ReadAsJsonAsync<PagedResponse<T>>())!;
    }

    [Fact]
    public async Task defaults_to_the_first_page_and_the_default_page_size()
    {
        var page = await getPageAsync<int>("/paging/numbers");

        page.Page.ShouldBe(1);
        page.PageSize.ShouldBe(20);
        page.TotalCount.ShouldBe(95);
        page.PageCount.ShouldBe(5);
        page.Items.ShouldBe(Enumerable.Range(1, 20));
    }

    [Fact]
    public async Task binds_page_and_page_size_from_the_query_string()
    {
        var result = await Scenario(x => x.Get.Url("/paging/numbers").QueryString("page", "3").QueryString("pageSize", "10"));
        var page = (await result.ReadAsJsonAsync<PagedResponse<int>>())!;

        page.Page.ShouldBe(3);
        page.PageSize.ShouldBe(10);
        page.PageCount.ShouldBe(10);
        page.Items.ShouldBe(Enumerable.Range(21, 10));
    }

    [Fact]
    public async Task writes_the_envelope_property_names()
    {
        var result = await Scenario(x => x.Get.Url("/paging/numbers").QueryString("pageSize", "2"));
        using var json = JsonDocument.Parse(await result.ReadAsTextAsync());

        var names = json.RootElement.EnumerateObject().Select(x => x.Name).ToArray();
        names.ShouldBe(["items", "totalCount", "page", "pageSize", "pageCount"]);
    }

    [Theory]
    [InlineData("page", "0")]
    [InlineData("page", "-1")]
    [InlineData("page", "two")]
    [InlineData("pageSize", "0")]
    [InlineData("pageSize", "101")]
    [InlineData("pageSize", "ten")]
    public async Task an_out_of_range_value_is_a_400(string name, string value)
    {
        var result = await Scenario(x =>
        {
            x.Get.Url("/paging/numbers").QueryString(name, value);
            x.StatusCodeShouldBe(400);
            x.ContentTypeShouldBe("application/problem+json");
        });

        (await result.ReadAsJsonAsync<ProblemDetails>())!.Detail!.ShouldContain($"'{name}'");
    }

    [Fact]
    public async Task the_attribute_overrides_the_page_sizes()
    {
        var page = await getPageAsync<int>("/paging/numbers/small");
        page.PageSize.ShouldBe(5);

        await Scenario(x =>
        {
            x.Get.Url("/paging/numbers/small").QueryString("pageSize", "11");
            x.StatusCodeShouldBe(400);
        });
    }

    #region sample_testing_paging_link_headers
    [Fact]
    public async Task writes_rfc_8288_link_headers()
    {
        var result = await Scenario(x =>
        {
            x.Get.Url("/paging/numbers").QueryString("page", "2").QueryString("pageSize", "30");
        });

        result.Context.Response.Headers["Link"].ToString().ShouldBe(
            "</paging/numbers?page=1&pageSize=30>; rel=\"first\", " +
            "</paging/numbers?page=1&pageSize=30>; rel=\"prev\", " +
            "</paging/numbers?page=3&pageSize=30>; rel=\"next\", " +
            "</paging/numbers?page=4&pageSize=30>; rel=\"last\"");
    }
    #endregion

    [Fact]
    public async Task the_first_and_last_pages_have_no_prev_or_next()
    {
        var first = await Scenario(x => x.Get.Url("/paging/numbers").QueryString("pageSize", "50"));
        var links = first.Context.Response.Headers["Link"].ToString();
        links.ShouldNotContain("rel=\"prev\"");
        links.ShouldContain("rel=\"next\"");

        var last = await Scenario(x => x.Get.Url("/paging/numbers").QueryString("page", "2").QueryString("pageSize", "50"));
        links = last.Context.Response.Headers["Link"].ToString();
        links.ShouldContain("rel=\"prev\"");
        links.ShouldNotContain("rel=\"next\"");
    }

    [Fact]
    public async Task an_endpoint_without_a_page_request_is_unchanged()
    {
        var result = await Scenario(x => x.Get.Url("/paging/numbers/unpaged"));

        (await result.ReadAsJsonAsync<int[]>()).ShouldBe([1, 2, 3]);
        result.Context.Response.Headers.ContainsKey("Link").ShouldBeFalse();
    }

    [Fact]
    public async Task pages_a_marten_query_and_keeps_other_query_values_in_the_links()
    {
        var batch = Guid.NewGuid().ToString("N");
        await using (var session = Store.LightweightSession())
        {
            for (var i = 1; i <= 7; i++)
            {
                session.Store(new PagedItem { Id = Guid.NewGuid(), Batch = batch, Number = i });
            }

            await session.SaveChangesAsync(TestContext.Current.CancellationToken);
        }

        var result = await Scenario(x =>
        {
            x.Get.Url("/paging/items").QueryString("batch", batch).QueryString("page", "2").QueryString("pageSize", "3");
        });

        var page = (await result.ReadAsJsonAsync<PagedResponse<PagedItem>>())!;
        page.TotalCount.ShouldBe(7);
        page.PageCount.ShouldBe(3);
        page.Items.Select(x => x.Number).ShouldBe([4, 5, 6]);

        result.Context.Response.Headers["Link"].ToString()
            .ShouldContain($"</paging/items?batch={batch}&page=3&pageSize=3>; rel=\"next\"");
    }

    [Fact]
    public void openapi_describes_the_query_parameters_and_the_envelope()
    {
        var (_, operation) = FindOpenApiDocument(OperationType.Get, "/paging/numbers");

        operation.Parameters!.ShouldContain(x => x.Name == "page" && x.In == ParameterLocation.Query && !x.Required);
        operation.Parameters!.ShouldContain(x => x.Name == "pageSize" && x.In == ParameterLocation.Query && !x.Required);

        var schema = operation.Responses!["200"].Content!["application/json"].Schema!;
        var reference = schema switch
        {
            OpenApiSchemaReference r => r.Reference.Id,
            _ => null
        };
        reference.ShouldNotBeNull();
        reference.ShouldContain("PagedResponse");
    }
}

// A replaced writer, set on WolverineHttpOptions.Paging
public class paging_with_a_custom_writer_6281
{
    [Fact]
    public async Task the_writer_can_be_replaced()
    {
        var builder = WebApplication.CreateBuilder([]);

        builder.Host.UseWolverine(opts =>
        {
            opts.Durability.Mode = DurabilityMode.MediatorOnly;
            opts.ApplicationAssembly = typeof(paging_with_a_custom_writer_6281).Assembly;
            opts.Discovery.DisableConventionalDiscovery();
        });

        builder.Services.AddWolverineHttp();

        await using var host = await AlbaHost.For(builder, app => app.MapWolverineEndpoints(opts =>
        {
            opts.CustomizeHttpEndpointDiscovery(q =>
            {
                q.Excludes.WithCondition("Not the endpoint under test", t => t != typeof(CustomWriterPagingEndpoint));
                q.Includes.WithCondition("The endpoint under test", t => t == typeof(CustomWriterPagingEndpoint));
            });

            #region sample_replacing_the_paged_list_writer
            opts.Paging.DefaultPageSize = 2;
            opts.Paging.MaxPageSize = 4;
            opts.Paging.Writer = new TotalCountHeaderWriter();
            #endregion
        }));

        var result = await host.Scenario(x => x.Get.Url("/custom-paging"));

        result.Context.Response.Headers["X-Total-Count"].ToString().ShouldBe("9");
        (await result.ReadAsJsonAsync<string[]>()).ShouldBe(["a", "b"]);

        await host.Scenario(x =>
        {
            x.Get.Url("/custom-paging").QueryString("pageSize", "5");
            x.StatusCodeShouldBe(400);
        });
    }
}

#region sample_custom_paged_list_writer
// Writes the bare items, with the total in a header
public class TotalCountHeaderWriter : IPagedListWriter
{
    public Task WriteAsync<T>(HttpContext context, IPagedList<T> page, JsonSerializerOptions jsonOptions)
    {
        context.Response.Headers["X-Total-Count"] = page.TotalItemCount.ToString();
        return context.Response.WriteAsJsonAsync(page.ToArray(), jsonOptions);
    }

    // What the OpenAPI document describes as the response body
    public Type DescribeResponseType(Type elementType) => elementType.MakeArrayType();
}
#endregion

[WolverineIgnore]
public static class CustomWriterPagingEndpoint
{
    [WolverineGet("/custom-paging")]
    public static IPagedList<string> Get(PageRequest page)
    {
        string[] all = ["a", "b", "c", "d", "e", "f", "g", "h", "i"];
        return new PagedList<string>(all.Skip(page.Skip).Take(page.PageSize).ToArray(), all.Length, page.Page,
            page.PageSize);
    }
}
