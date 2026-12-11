using System.Net.Http;
using Alba;
using Microsoft.AspNetCore.Builder;
using Microsoft.AspNetCore.Http;
using Microsoft.AspNetCore.Mvc;
using Shouldly;
using Wolverine.Attributes;

namespace Wolverine.Http.Tests;

/// <summary>
///     GH-6322. Follows GH-6320. An <c>IFormFile</c> argument has to be read by its <c>[FromForm(Name = …)]</c>,
///     like every other form value. A binding name that is a keyword, that matches a name the generated method
///     already declares, or that turns into the same identifier as another binding on the endpoint, still has to
///     compile.
/// </summary>
public class binding_name_clashes_6322 : IAsyncLifetime
{
    private IAlbaHost theHost = null!;

    public async ValueTask InitializeAsync()
    {
        var builder = WebApplication.CreateBuilder([]);

        builder.Host.UseWolverine(opts =>
        {
            opts.Durability.Mode = DurabilityMode.MediatorOnly;
            opts.ApplicationAssembly = typeof(binding_name_clashes_6322).Assembly;
            opts.Discovery.DisableConventionalDiscovery().IncludeType(typeof(BindingNameClashEndpoints));
        });

        builder.Services.AddWolverineHttp();

        theHost = await AlbaHost.For(builder, app => app.MapWolverineEndpoints(opts =>
            opts.CustomizeHttpEndpointDiscovery(q =>
            {
                q.Excludes.WithCondition("Not the binding name clash endpoints",
                    type => type != typeof(BindingNameClashEndpoints));
                q.Includes.WithCondition("The binding name clash endpoints",
                    type => type == typeof(BindingNameClashEndpoints));
            })));
    }

    async ValueTask IAsyncDisposable.DisposeAsync()
    {
        if (theHost != null)
        {
            await theHost.StopAsync();
            theHost.Dispose();
        }
    }

    private async Task<string> get(string url)
    {
        var result = await theHost.Scenario(x =>
        {
            x.Get.Url(url);
            x.StatusCodeShouldBeOk();
        });

        return await result.ReadAsTextAsync();
    }

    private async Task<string> postForm(string url, Dictionary<string, string> form)
    {
        var result = await theHost.Scenario(x =>
        {
            x.Post.FormData(form).ToUrl(url);
            x.StatusCodeShouldBeOk();
        });

        return await result.ReadAsTextAsync();
    }

    private async Task<string> postFile(string url, string partName)
    {
        var content = new MultipartFormDataContent();
        content.Add(new ByteArrayContent([1, 2, 3]), partName, "test.txt");

        var response = await theHost.Server.CreateClient()
            .PostAsync(url, content, TestContext.Current.CancellationToken);
        response.EnsureSuccessStatusCode();

        return await response.Content.ReadAsStringAsync(TestContext.Current.CancellationToken);
    }

    [Fact]
    public async Task a_form_file_argument_is_read_by_its_form_name()
    {
        (await postFile("/binding-clashes/file", "upload")).ShouldBe("test.txt|3");
    }

    [Fact]
    public async Task a_form_file_argument_is_not_read_by_its_parameter_name()
    {
        (await postFile("/binding-clashes/file", "file")).ShouldBe("none");
    }

    [Fact]
    public async Task a_form_model_constructor_file_is_read_by_its_form_name()
    {
        (await postFile("/binding-clashes/model-file", "doc")).ShouldBe("test.txt|3");
    }

    [Fact]
    public async Task a_query_name_that_is_a_keyword()
    {
        (await get("/binding-clashes/query/keyword?class=gold")).ShouldBe("gold");
    }

    [Fact]
    public async Task a_parsed_query_name_that_is_a_keyword()
    {
        (await get("/binding-clashes/query/int-keyword?int=7")).ShouldBe("7");
    }

    [Fact]
    public async Task a_query_array_name_that_is_a_keyword()
    {
        (await get("/binding-clashes/query/array-keyword?params=1&params=2")).ShouldBe("1,2");
    }

    [Fact]
    public async Task a_query_list_name_that_is_a_keyword()
    {
        (await get("/binding-clashes/query/list-keyword?object=1&object=2")).ShouldBe("1,2");
    }

    [Fact]
    public async Task a_query_name_that_the_generated_method_already_declares()
    {
        (await get("/binding-clashes/query/http-context?httpContext=mine")).ShouldBe("mine");
    }

    [Fact]
    public async Task a_query_property_name_that_is_a_keyword()
    {
        (await get("/binding-clashes/query/parameters?class=gold&namespace=a")).ShouldBe("gold|a");
    }

    [Fact]
    public async Task two_query_names_that_sanitise_to_the_same_identifier()
    {
        (await get("/binding-clashes/query/collide?a%5Bb%5D=first&a_b_=second")).ShouldBe("first|second");
    }

    [Fact]
    public async Task a_verbatim_looking_query_name_beside_its_plain_twin()
    {
        (await get("/binding-clashes/query/verbatim?%40id=first&_id=second")).ShouldBe("first|second");
    }

    [Fact]
    public async Task a_form_name_that_is_a_keyword()
    {
        (await postForm("/binding-clashes/form/keyword", new() { { "for", "you" } })).ShouldBe("you");
    }

    [Fact]
    public async Task a_form_array_name_that_is_a_keyword()
    {
        (await postForm("/binding-clashes/form/array-keyword", new() { { "event", "a" } })).ShouldBe("a");
    }

    [Fact]
    public async Task a_form_list_name_that_is_a_keyword()
    {
        (await postForm("/binding-clashes/form/list-keyword", new() { { "base", "5" } })).ShouldBe("5");
    }
}

// Kept out of every other host that scans this assembly: middleware applied to all endpoints there can bind a
// parameter named httpContext, which these endpoints deliberately use as a query name
[WolverineIgnore]
public static class BindingNameClashEndpoints
{
    #region sample_iformfile_with_a_form_field_name
    // The file is read from the multipart part named "upload", not "file"
    [WolverinePost("/binding-clashes/file")]
    public static string File([FromForm(Name = "upload")] IFormFile? file) =>
        file == null ? "none" : $"{file.FileName}|{file.Length}";
    #endregion

    [WolverinePost("/binding-clashes/model-file")]
    public static string ModelFile([FromForm] BindingNameClashFileModel form) =>
        form.Attachment == null ? "none" : $"{form.Attachment.FileName}|{form.Attachment.Length}";

    [WolverineGet("/binding-clashes/query/keyword")]
    public static string QueryKeyword([FromQuery(Name = "class")] string? value) => value ?? "none";

    [WolverineGet("/binding-clashes/query/int-keyword")]
    public static string QueryIntKeyword([FromQuery(Name = "int")] int? value) => value?.ToString() ?? "none";

    [WolverineGet("/binding-clashes/query/array-keyword")]
    public static string QueryArrayKeyword([FromQuery(Name = "params")] int[] values) => string.Join(",", values);

    [WolverineGet("/binding-clashes/query/list-keyword")]
    public static string QueryListKeyword([FromQuery(Name = "object")] List<int> values) => string.Join(",", values);

    [WolverineGet("/binding-clashes/query/http-context")]
    public static string QueryHttpContext([FromQuery(Name = "httpContext")] string? value) => value ?? "none";

    [WolverineGet("/binding-clashes/query/parameters")]
    public static string QueryParameters([AsParameters] BindingNameClashQuery query) =>
        $"{query.Kind}|{query.Space}";

    [WolverineGet("/binding-clashes/query/collide")]
    public static string QueryCollide([FromQuery(Name = "a[b]")] string? first,
        [FromQuery(Name = "a_b_")] string? second) => $"{first}|{second}";

    [WolverineGet("/binding-clashes/query/verbatim")]
    public static string QueryVerbatim([FromQuery(Name = "@id")] string? first,
        [FromQuery(Name = "_id")] string? second) => $"{first}|{second}";

    [WolverinePost("/binding-clashes/form/keyword")]
    public static string FormKeyword([FromForm(Name = "for")] string? value) => value ?? "none";

    [WolverinePost("/binding-clashes/form/array-keyword")]
    public static string FormArrayKeyword([FromForm(Name = "event")] string[] values) => string.Join(",", values);

    [WolverinePost("/binding-clashes/form/list-keyword")]
    public static string FormListKeyword([FromForm(Name = "base")] List<int> values) => string.Join(",", values);
}

public record BindingNameClashFileModel([FromForm(Name = "doc")] IFormFile? Attachment);

public class BindingNameClashQuery
{
    [FromQuery(Name = "class")] public string? Kind { get; set; }
    [FromQuery(Name = "namespace")] public string? Space { get; set; }
}
