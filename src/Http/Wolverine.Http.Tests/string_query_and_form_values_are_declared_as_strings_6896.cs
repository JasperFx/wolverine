using Alba;
using Microsoft.AspNetCore.Builder;
using Microsoft.AspNetCore.Mvc;
using Microsoft.Extensions.DependencyInjection;
using Shouldly;
using Wolverine.Http.CodeGen;

namespace Wolverine.Http.Tests;

/// <summary>
///     GH-6896. A string bound from the query string or the form used to be generated as
///     <c>var name = httpContext.Request.Query["name"];</c>, so the local was a <c>StringValues</c> while its
///     variable claimed to be a string. Passing it to the endpoint worked through the implicit conversion, but any
///     other generated code that used a string member on it did not compile. Each endpoint here puts
///     <see cref="WriteContentLength" />, which reads <c>.Length</c>, in front of the endpoint call.
/// </summary>
public class string_query_and_form_values_are_declared_as_strings_6896 : IAsyncLifetime
{
    private static readonly Type[] EndpointTypes =
    [
        typeof(QueryLength6896Endpoint), typeof(QueryLengthWithDefault6896Endpoint), typeof(FormLength6896Endpoint)
    ];

    private IAlbaHost theHost = null!;

    public async ValueTask InitializeAsync()
    {
        var builder = WebApplication.CreateBuilder([]);

        builder.Host.UseWolverine(opts =>
        {
            opts.Durability.Mode = DurabilityMode.MediatorOnly;
            opts.ApplicationAssembly = typeof(string_query_and_form_values_are_declared_as_strings_6896).Assembly;
            opts.Discovery.DisableConventionalDiscovery();
        });

        builder.Services.AddWolverineHttp();

        theHost = await AlbaHost.For(builder, app => app.MapWolverineEndpoints(opts =>
            opts.CustomizeHttpEndpointDiscovery(q =>
            {
                q.Excludes.WithCondition("Not the GH-6896 endpoints", type => !EndpointTypes.Contains(type));
                q.Includes.WithCondition("The GH-6896 endpoints", type => EndpointTypes.Contains(type));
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

    private HttpChain chainFor(string method, string route)
        => theHost.Services.GetRequiredService<WolverineHttpOptions>().Endpoints!.ChainFor(method, route)!;

    [Fact]
    public async Task a_string_member_of_a_query_string_value_compiles_and_reads_the_string()
    {
        var result = await theHost.Scenario(x =>
        {
            x.Get.Url("/gh6896/query?name=Wolverine");
            x.StatusCodeShouldBeOk();
        });

        (await result.ReadAsTextAsync()).ShouldBe("Wolverine");
        result.Context.Response.ContentLength.ShouldBe("Wolverine".Length);

        chainFor("GET", "/gh6896/query").SourceCode!
            .ShouldContain("string? name = httpContext.Request.Query[\"name\"];");
    }

    [Fact]
    public async Task a_missing_query_string_value_keeps_its_declared_default()
    {
        var result = await theHost.Scenario(x =>
        {
            x.Get.Url("/gh6896/query-with-default");
            x.StatusCodeShouldBeOk();
        });

        (await result.ReadAsTextAsync()).ShouldBe("Critter");
        result.Context.Response.ContentLength.ShouldBe("Critter".Length);
    }

    [Fact]
    public async Task a_present_query_string_value_overrides_the_declared_default()
    {
        var result = await theHost.Scenario(x =>
        {
            x.Get.Url("/gh6896/query-with-default?name=Marten");
            x.StatusCodeShouldBeOk();
        });

        (await result.ReadAsTextAsync()).ShouldBe("Marten");
        result.Context.Response.ContentLength.ShouldBe("Marten".Length);
    }

    [Fact]
    public async Task a_string_member_of_a_form_value_compiles_and_reads_the_string()
    {
        var result = await theHost.Scenario(x =>
        {
            x.Post.FormData(new Dictionary<string, string> { ["name"] = "Polecat" }).ToUrl("/gh6896/form");
            x.StatusCodeShouldBeOk();
        });

        (await result.ReadAsTextAsync()).ShouldBe("Polecat");
        result.Context.Response.ContentLength.ShouldBe("Polecat".Length);

        chainFor("POST", "/gh6896/form").SourceCode!
            .ShouldContain("string? name = formCollection[\"name\"];");
    }
}

public static class QueryLength6896Endpoint
{
    // Generated code that uses a string member, .Length, on the query string value
    public static void Configure(HttpChain chain)
    {
        chain.FindQuerystringVariable(typeof(string), "name", out var name).ShouldBeTrue();
        chain.Middleware.Add(new WriteContentLength(name!));
    }

    [WolverineGet("/gh6896/query")]
    public static string Get(string name) => name;
}

public static class QueryLengthWithDefault6896Endpoint
{
    public static void Configure(HttpChain chain)
    {
        chain.FindQuerystringVariable(typeof(string), "name", out var name).ShouldBeTrue();
        chain.Middleware.Add(new WriteContentLength(name!));
    }

    [WolverineGet("/gh6896/query-with-default")]
    public static string Get(string name = "Critter") => name;
}

public static class FormLength6896Endpoint
{
    public static void Configure(HttpChain chain)
    {
        var parameter = chain.Method.Method.GetParameters().Single(x => x.Name == "name");
        chain.Middleware.Add(new WriteContentLength(chain.TryFindOrCreateFormValue(parameter)!));
    }

    [WolverinePost("/gh6896/form")]
    public static string Post([FromForm] string name) => name;
}
