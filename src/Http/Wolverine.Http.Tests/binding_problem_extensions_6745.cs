using System.Text.Json;
using System.Text.Json.Serialization;
using Alba;
using JasperFx;
using Microsoft.AspNetCore.Builder;
using Microsoft.AspNetCore.Mvc;
using Microsoft.Extensions.DependencyInjection;
using Shouldly;
using Wolverine.Http.Paging;

namespace Wolverine.Http.Tests;

public class binding_problem_extensions_6745 : IAsyncLifetime
{
    private IAlbaHost theHost = null!;

    public async ValueTask InitializeAsync()
    {
        var builder = WebApplication.CreateBuilder([]);

        builder.Host.UseWolverine(opts =>
        {
            opts.Durability.Mode = DurabilityMode.MediatorOnly;
            opts.Discovery.DisableConventionalDiscovery();
            opts.Discovery.IncludeAssembly(typeof(binding_problem_extensions_6745).Assembly);
        });

        builder.Services.AddWolverineHttp();

        theHost = await AlbaHost.For(builder, app => app.MapWolverineEndpoints(opts =>
            opts.CustomizeHttpEndpointDiscovery(q =>
                q.Excludes.WithCondition("Not a GH-6745 endpoint", type => type != typeof(BindingProblemEndpoints6745)))));
    }

    public async ValueTask DisposeAsync()
    {
        await theHost.DisposeAsync();
    }

    [Fact]
    public async Task a_wrong_typed_body_names_the_json_path()
    {
        var problem = await postAsync("""{"customer":"Han","total":"abc"}""", 422);

        problem.Title.ShouldBe(ProblemDetailsConstants.InvalidJsonFormatTitle);
        problem.Extensions[ProblemDetailsConstants.PathExtension]!.ToString().ShouldBe("$.total");
        problem.Extensions.ShouldContainKey(ProblemDetailsConstants.LineNumberExtension);
        problem.Extensions.ShouldContainKey(ProblemDetailsConstants.BytePositionInLineExtension);
    }

    [Fact]
    public async Task a_converter_that_words_its_own_json_exception_still_names_the_json_path()
    {
        // System.Text.Json adds the path only to its own messages, so the detail has none here
        var problem = await postAsync("""{"customer":"Han","total":10,"items":[{"sku":"ABC"},{"sku":"toolong"}]}""", 422);

        problem.Title.ShouldBe(ProblemDetailsConstants.InvalidJsonFormatTitle);
        problem.Detail.ShouldBe(Sku6745Converter.Message);
        problem.Extensions[ProblemDetailsConstants.PathExtension]!.ToString().ShouldBe("$.items[1].sku");
    }

    [Fact]
    public async Task a_json_null_body_is_titled_with_the_constant()
    {
        var problem = await postAsync("null", 422);

        problem.Title.ShouldBe(ProblemDetailsConstants.RequestBodyRequiredTitle);
    }

    [Fact]
    public async Task an_unparseable_query_string_value_carries_the_parameter_and_the_raw_value()
    {
        var problem = await getAsync("/gh-6745/query?count=a%20b", null, null);

        problem.Title.ShouldBe(ProblemDetailsConstants.InvalidQueryStringValueTitle);
        problem.Extensions[ProblemDetailsConstants.ParameterExtension]!.ToString().ShouldBe("count");
        problem.Extensions[ProblemDetailsConstants.ValueExtension]!.ToString().ShouldBe("a b");
    }

    [Fact]
    public async Task an_unparseable_header_value_carries_the_header_and_the_raw_value()
    {
        var problem = await getAsync("/gh-6745/header", "x-count", "abc");

        problem.Title.ShouldBe(ProblemDetailsConstants.InvalidHeaderValueTitle);
        problem.Extensions[ProblemDetailsConstants.HeaderExtension]!.ToString().ShouldBe("x-count");
        problem.Extensions[ProblemDetailsConstants.ValueExtension]!.ToString().ShouldBe("abc");
    }

    [Fact]
    public async Task an_out_of_range_page_carries_the_parameter_and_the_raw_value()
    {
        var problem = await getAsync("/gh-6745/paged?pageSize=0", null, null);

        problem.Title.ShouldBe(ProblemDetailsConstants.InvalidQueryStringValueTitle);
        problem.Extensions[ProblemDetailsConstants.ParameterExtension]!.ToString().ShouldBe(PageRequest.PageSizeParameter);
        problem.Extensions[ProblemDetailsConstants.ValueExtension]!.ToString().ShouldBe("0");
    }

    private async Task<ProblemDetails> postAsync(string body, int status)
    {
        var result = await theHost.Scenario(x =>
        {
            x.Post.Text(body).ToUrl("/gh-6745/orders");
            x.WithRequestHeader("content-type", "application/json");
            x.StatusCodeShouldBe(status);
        });

        return (await result.ReadAsJsonAsync<ProblemDetails>()).ShouldNotBeNull();
    }

    private async Task<ProblemDetails> getAsync(string url, string? header, string? value)
    {
        var result = await theHost.Scenario(x =>
        {
            x.Get.Url(url);
            if (header != null) x.WithRequestHeader(header, value!);
            x.StatusCodeShouldBe(400);
        });

        return (await result.ReadAsJsonAsync<ProblemDetails>()).ShouldNotBeNull();
    }
}

public record Order6745(string Customer, decimal Total, Item6745[]? Items);

public record Item6745(Sku6745 Sku);

[JsonConverter(typeof(Sku6745Converter))]
public record Sku6745(string Value);

public class Sku6745Converter : JsonConverter<Sku6745>
{
    public const string Message = "A SKU is three letters";

    public override Sku6745 Read(ref Utf8JsonReader reader, Type typeToConvert, JsonSerializerOptions options)
    {
        var value = reader.GetString();
        return value is { Length: 3 } ? new Sku6745(value) : throw new JsonException(Message);
    }

    public override void Write(Utf8JsonWriter writer, Sku6745 value, JsonSerializerOptions options)
        => writer.WriteStringValue(value.Value);
}

public static class BindingProblemEndpoints6745
{
    [WolverinePost("/gh-6745/orders")]
    public static string Post(Order6745 order) => order.Customer;

    [WolverineGet("/gh-6745/query")]
    public static string Query(int count) => count.ToString();

    [WolverineGet("/gh-6745/header")]
    public static string Header([FromHeader(Name = "x-count")] int count) => count.ToString();

    [WolverineGet("/gh-6745/paged")]
    public static string Paged(PageRequest page) => page.PageSize.ToString();
}
