using System.Net.Http;
using Alba;
using Microsoft.AspNetCore.Builder;
using Microsoft.AspNetCore.Http;
using Microsoft.AspNetCore.Mvc;
using Shouldly;

namespace Wolverine.Http.Tests;

/// <summary>
///     GH-6320. The name a query string, form or header value is bound by can hold characters that are
///     neither legal in a C# identifier nor safe between hand-written quotes: brackets from JSON:API or
///     Rails style names, a backtick (legal in a header name, and rewritten to a quote by SourceWriter), a
///     quote or a backslash. The generated code still has to compile and read the value by that name.
/// </summary>
public class binding_names_in_generated_code : IAsyncLifetime
{
    private IAlbaHost theHost = null!;

    public async ValueTask InitializeAsync()
    {
        var builder = WebApplication.CreateBuilder([]);

        builder.Host.UseWolverine(opts =>
        {
            opts.Durability.Mode = DurabilityMode.MediatorOnly;
            opts.ApplicationAssembly = typeof(binding_names_in_generated_code).Assembly;
            opts.Discovery.DisableConventionalDiscovery().IncludeType(typeof(BindingNameEndpoints));
        });

        builder.Services.AddWolverineHttp();

        theHost = await AlbaHost.For(builder, app => app.MapWolverineEndpoints(opts =>
            opts.CustomizeHttpEndpointDiscovery(q =>
                q.Excludes.WithCondition("Not the binding name endpoints",
                    type => type != typeof(BindingNameEndpoints)))));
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

    private async Task<string> getWithHeader(string url, string header, string value)
    {
        var result = await theHost.Scenario(x =>
        {
            x.Get.Url(url);
            x.WithRequestHeader(header, value);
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

    [Fact]
    public async Task query_string_with_brackets_in_its_name()
    {
        (await get("/binding-names/query/string?filter%5Bstatus%5D=open")).ShouldBe("open");
    }

    [Fact]
    public async Task nullable_query_value_with_brackets_in_its_name()
    {
        (await get("/binding-names/query/nullable-int?page%5Bsize%5D=25")).ShouldBe("25");
    }

    [Fact]
    public async Task query_array_with_brackets_in_its_name()
    {
        (await get("/binding-names/query/int-array?filter%5Bids%5D=1&filter%5Bids%5D=2")).ShouldBe("1,2");
    }

    [Fact]
    public async Task query_list_with_brackets_in_its_name()
    {
        (await get("/binding-names/query/int-list?filter%5Bcodes%5D=3&filter%5Bcodes%5D=4")).ShouldBe("3,4");
    }

    [Fact]
    public async Task query_string_with_quotes_in_its_name()
    {
        (await get("/binding-names/query/quoted?say%20%22hi%22=hello")).ShouldBe("hello");
    }

    [Fact]
    public async Task query_value_with_a_backtick_and_a_backslash_in_its_name()
    {
        (await get("/binding-names/query/backtick?tick%60d%5Cname=7")).ShouldBe("7");
    }

    [Fact]
    public async Task unparseable_query_value_with_a_backtick_in_its_name_names_it_in_the_problem()
    {
        var result = await theHost.Scenario(x =>
        {
            x.Get.Url("/binding-names/query/backtick?tick%60d%5Cname=seven");
            x.StatusCodeShouldBe(400);
        });

        var problem = (await result.ReadAsJsonAsync<ProblemDetails>()).ShouldNotBeNull();
        problem.Extensions["parameter"]!.ToString().ShouldBe("tick`d\\name");
    }

    [Fact]
    public async Task header_with_a_backtick_in_its_name()
    {
        (await getWithHeader("/binding-names/header/string", "x-tick`d", "hello")).ShouldBe("hello");
    }

    [Fact]
    public async Task parsed_header_with_a_backtick_in_its_name()
    {
        (await getWithHeader("/binding-names/header/int", "x-tick`d", "42")).ShouldBe("42");
    }

    [Fact]
    public async Task header_array_with_a_backtick_in_its_name()
    {
        (await getWithHeader("/binding-names/header/int-array", "x-tick`d", "1,2")).ShouldBe("1,2");
    }

    [Fact]
    public async Task vary_by_header_with_a_backtick_in_its_name()
    {
        var result = await theHost.Scenario(x =>
        {
            x.Get.Url("/binding-names/vary");
            x.StatusCodeShouldBeOk();
        });

        result.Context.Response.Headers.Vary.ToString().ShouldBe("x-tick`d");
    }

    [Fact]
    public async Task form_value_with_brackets_in_its_name()
    {
        (await postForm("/binding-names/form/string", new() { { "user[name]", "Jo" } })).ShouldBe("Jo");
    }

    [Fact]
    public async Task form_value_with_quotes_in_its_name()
    {
        (await postForm("/binding-names/form/quoted", new() { { "say \"hi\"", "hello" } })).ShouldBe("hello");
    }

    [Fact]
    public async Task form_string_array_bound_by_its_form_name()
    {
        (await postForm("/binding-names/form/string-array", new() { { "tag \"ids\"", "a" } })).ShouldBe("a");
    }

    [Fact]
    public async Task form_int_array_bound_by_its_form_name()
    {
        (await postForm("/binding-names/form/int-array", new() { { "page \"numbers\"", "5" } })).ShouldBe("5");
    }

    [Fact]
    public async Task form_model_arrays_bound_by_their_form_names()
    {
        (await postForm("/binding-names/form/model-arrays",
            new() { { "tag \"ids\"", "a" }, { "page \"numbers\"", "5" } })).ShouldBe("a|5");
    }

    [Fact]
    public async Task form_model_file_with_a_backtick_in_its_name()
    {
        var content = new MultipartFormDataContent();
        content.Add(new ByteArrayContent([1, 2, 3]), "upload`d", "test.txt");

        var response = await theHost.Server.CreateClient()
            .PostAsync("/binding-names/form/model-file", content, TestContext.Current.CancellationToken);
        response.EnsureSuccessStatusCode();

        (await response.Content.ReadAsStringAsync(TestContext.Current.CancellationToken)).ShouldBe("test.txt|3");
    }

    [Fact]
    public async Task form_list_whose_form_name_holds_a_letter_number()
    {
        // The parameter is named like the loop variable a sanitiser that drops the letter number would emit
        (await postForm("/binding-names/form/letter-number", new() { { "code\u2163", "7" } })).ShouldBe("7");
    }

    [Fact]
    public async Task form_list_whose_form_name_starts_with_a_combining_mark()
    {
        (await postForm("/binding-names/form/combining-mark", new() { { "\u0301codes", "8" } })).ShouldBe("8");
    }

    [Fact]
    public async Task form_list_with_a_dash_in_its_name()
    {
        (await postForm("/binding-names/form/int-list", new() { { "status-codes", "200" } })).ShouldBe("200");
    }

    [Fact]
    public async Task query_string_array_with_quotes_in_its_name()
    {
        (await get("/binding-names/query/string-array?say%20%22hi%22=a&say%20%22hi%22=b")).ShouldBe("a,b");
    }

    [Fact]
    public async Task query_list_with_quotes_in_its_name()
    {
        (await get("/binding-names/query/string-list?say%20%22hi%22=a&say%20%22hi%22=b")).ShouldBe("a,b");
    }
}

public static class BindingNameEndpoints
{
    [WolverineGet("/binding-names/query/string")]
    public static string QueryString([FromQuery(Name = "filter[status]")] string? status) => status ?? "none";

    [WolverineGet("/binding-names/query/nullable-int")]
    public static string QueryNullableInt([FromQuery(Name = "page[size]")] int? pageSize) =>
        pageSize?.ToString() ?? "none";

    [WolverineGet("/binding-names/query/int-array")]
    public static string QueryIntArray([FromQuery(Name = "filter[ids]")] int[] ids) => string.Join(",", ids);

    [WolverineGet("/binding-names/query/int-list")]
    public static string QueryIntList([FromQuery(Name = "filter[codes]")] List<int> codes) =>
        string.Join(",", codes);

    [WolverineGet("/binding-names/query/quoted")]
    public static string QueryQuoted([FromQuery(Name = "say \"hi\"")] string? greeting) => greeting ?? "none";

    [WolverineGet("/binding-names/query/backtick")]
    public static string QueryBacktick([FromQuery(Name = "tick`d\\name")] int count) => count.ToString();

    [WolverineGet("/binding-names/header/string")]
    public static string HeaderString([FromHeader(Name = "x-tick`d")] string? value) => value ?? "none";

    [WolverineGet("/binding-names/header/int")]
    public static string HeaderInt([FromHeader(Name = "x-tick`d")] int value) => value.ToString();

    [WolverineGet("/binding-names/header/int-array")]
    public static string HeaderIntArray([FromHeader(Name = "x-tick`d")] int[] values) => string.Join(",", values);

    [WolverineGet("/binding-names/vary")]
    [ResponseCache(Duration = 60, VaryByHeader = "x-tick`d")]
    public static string Vary() => "ok";

    [WolverinePost("/binding-names/form/string")]
    public static string FormString([FromForm(Name = "user[name]")] string? name) => name ?? "none";

    [WolverinePost("/binding-names/form/quoted")]
    public static string FormQuoted([FromForm(Name = "say \"hi\"")] string? greeting) => greeting ?? "none";

    [WolverinePost("/binding-names/form/string-array")]
    public static string FormStringArray([FromForm(Name = "tag \"ids\"")] string[] tags) => string.Join(",", tags);

    [WolverinePost("/binding-names/form/int-array")]
    public static string FormIntArray([FromForm(Name = "page \"numbers\"")] int[] pages) => string.Join(",", pages);

    [WolverinePost("/binding-names/form/model-arrays")]
    public static string FormModelArrays([FromForm] BindingNameFormArrays form) =>
        $"{string.Join(",", form.Tags)}|{string.Join(",", form.Pages)}";

    [WolverinePost("/binding-names/form/model-file")]
    public static string FormModelFile([FromForm] BindingNameFormFile form) =>
        $"{form.Upload?.FileName}|{form.Upload?.Length}";

    [WolverinePost("/binding-names/form/letter-number")]
    public static string FormLetterNumber([FromForm(Name = "code\u2163")] List<int> code_Value) =>
        string.Join(",", code_Value);

    [WolverinePost("/binding-names/form/combining-mark")]
    public static string FormCombiningMark([FromForm(Name = "\u0301codes")] List<int> codes) =>
        string.Join(",", codes);

    [WolverinePost("/binding-names/form/int-list")]
    public static string FormIntList([FromForm(Name = "status-codes")] List<int> codes) => string.Join(",", codes);

    [WolverineGet("/binding-names/query/string-array")]
    public static string QueryStringArray([FromQuery(Name = "say \"hi\"")] string[] values) => string.Join(",", values);

    [WolverineGet("/binding-names/query/string-list")]
    public static string QueryStringList([FromQuery(Name = "say \"hi\"")] List<string> values) =>
        string.Join(",", values);
}

public class BindingNameFormArrays
{
    [FromForm(Name = "tag \"ids\"")]
    public string[] Tags { get; set; } = [];

    [FromForm(Name = "page \"numbers\"")]
    public int[] Pages { get; set; } = [];
}

public class BindingNameFormFile
{
    [FromForm(Name = "upload`d")]
    public IFormFile? Upload { get; set; }
}
