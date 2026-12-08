using System.Security.Claims;
using Alba;
using JasperFx.CodeGeneration;
using Microsoft.AspNetCore.Builder;
using Microsoft.AspNetCore.Http;
using Shouldly;
using Wolverine.Http.CodeGen;
using Wolverine.Http.ContentNegotiation;
using WolverineWebApi;

namespace Wolverine.Http.Tests;

/// <summary>
///     GH-6323. Text a generated endpoint embeds between quotes has to come out as an escaped string literal.
///     SourceWriter turns every backtick into a double quote, and a quote or a backslash ends or escapes a
///     hand-written literal, so a claim type, a content type, a user name claim type or a route pattern holding
///     any of them produced an endpoint that did not compile.
/// </summary>
public class text_embedded_in_generated_endpoints_6323 : IAsyncLifetime
{
    private IAlbaHost theHost = null!;

    public async ValueTask InitializeAsync()
    {
        var builder = WebApplication.CreateBuilder([]);

        builder.Host.UseWolverine(opts =>
        {
            opts.Durability.Mode = DurabilityMode.MediatorOnly;
            opts.ApplicationAssembly = typeof(text_embedded_in_generated_endpoints_6323).Assembly;
            opts.Discovery.DisableConventionalDiscovery();

            // Every endpoint records its causation with the route pattern as its origin
            opts.Tracking.EnableMessageCausationTracking = true;
        });

        builder.Services.AddWolverineHttp();

        theHost = await AlbaHost.For(builder, app => app.MapWolverineEndpoints(opts =>
        {
            opts.UserNameClaimType = LiteralEmbedEndpoints.TextNeedingEscapes;
            opts.CustomizeHttpEndpointDiscovery(q =>
                q.Excludes.WithCondition("Not the literal embed endpoints",
                    type => type != typeof(LiteralEmbedEndpoints) &&
                            type != typeof(LegacyConnegEmbedEndpoints) &&
                            type != typeof(NegotiatedConnegEmbedEndpoints)));
        }));
    }

    async ValueTask IAsyncDisposable.DisposeAsync()
    {
        if (theHost != null)
        {
            await theHost.StopAsync();
            theHost.Dispose();
        }
    }

    private static ClaimsPrincipal userWith(string value)
    {
        return new ClaimsPrincipal(new ClaimsIdentity(
            [new Claim(LiteralEmbedEndpoints.TextNeedingEscapes, value)], "Test"));
    }

    [Fact]
    public async Task string_claim_whose_type_needs_escaping()
    {
        var result = await theHost.Scenario(x =>
        {
            x.Get.Url("/literal-embeds/claim/string");
            x.ConfigureHttpContext(c => c.User = userWith("user-123"));
        });

        (await result.ReadAsTextAsync()).ShouldBe("user-123");
    }

    [Fact]
    public async Task parsed_claim_whose_type_needs_escaping()
    {
        var result = await theHost.Scenario(x =>
        {
            x.Get.Url("/literal-embeds/claim/int");
            x.ConfigureHttpContext(c => c.User = userWith("42"));
        });

        (await result.ReadAsTextAsync()).ShouldBe("42");
    }

    [Fact]
    public async Task user_name_claim_type_that_needs_escaping()
    {
        var result = await theHost.Scenario(x =>
        {
            x.Get.Url("/literal-embeds/user");
            x.ConfigureHttpContext(c => c.User = userWith("jo"));
        });

        (await result.ReadAsTextAsync()).ShouldBe("jo");
    }

    [Fact]
    public async Task written_content_type_that_needs_escaping()
    {
        var result = await theHost.Scenario(x =>
        {
            x.Get.Url("/literal-embeds/content-type");
        });

        result.Context.Response.ContentType.ShouldBe(LiteralEmbedEndpoints.TextNeedingEscapes);
        (await result.ReadAsTextAsync()).ShouldBe("ok");
    }

    [Fact]
    public async Task conneg_writer_content_type_that_needs_escaping()
    {
        var result = await theHost.Scenario(x =>
        {
            x.Get.Url("/literal-embeds/conneg/legacy");
            x.WithRequestHeader("Accept", LiteralEmbedEndpoints.TextNeedingEscapes);
        });

        result.Context.Response.ContentType.ShouldBe(LiteralEmbedEndpoints.TextNeedingEscapes);
        (await result.ReadAsTextAsync()).ShouldBe("legacy");
    }

    [Fact]
    public async Task negotiated_writer_content_type_with_a_backtick()
    {
        var result = await theHost.Scenario(x =>
        {
            x.Get.Url("/literal-embeds/conneg/negotiated");
            x.WithRequestHeader("Accept", LiteralEmbedEndpoints.MediaTypeWithBacktick);
        });

        result.Context.Response.ContentType.ShouldBe(LiteralEmbedEndpoints.MediaTypeWithBacktick);
        (await result.ReadAsTextAsync()).ShouldBe("negotiated");
    }

    [Fact]
    public async Task route_pattern_with_a_backtick_and_a_regex_backslash()
    {
        var result = await theHost.Scenario(x =>
        {
            x.Get.Url("/literal-embeds/tick%60d/12");
        });

        (await result.ReadAsTextAsync()).ShouldBe("12");
    }
}

public record EmbedReport(string Name);

public static class LiteralEmbedEndpoints
{
    // A backtick (rewritten to a quote by SourceWriter), a quote and a backslash
    public const string TextNeedingEscapes = "text/x-tick`d; note=\"C:\\path\"";

    public const string MediaTypeWithBacktick = "text/x-tick`d";

    [WolverineGet("/literal-embeds/claim/string")]
    public static string ClaimString([FromValueSource(FromClaim = TextNeedingEscapes)] string? value)
        => value ?? "none";

    [WolverineGet("/literal-embeds/claim/int")]
    public static string ClaimInt([FromValueSource(FromClaim = TextNeedingEscapes)] int value)
        => value.ToString();

    [WolverineGet("/literal-embeds/user")]
    public static string User(IMessageContext context) => context.UserName ?? "none";

    [WolverineGet("/literal-embeds/content-type")]
    [WriteContentTypeProbe(TextNeedingEscapes)]
    public static Task ContentType(HttpContext context) => context.Response.WriteAsync("ok");

    // The causation origin and the http.route tag both embed the raw route pattern
    [WolverineGet(@"/literal-embeds/tick`d/{id:regex(^\d+$)}")]
    public static string Regex(string id) => id;
}

public static class LegacyConnegEmbedEndpoints
{
    [WolverineGet("/literal-embeds/conneg/legacy")]
    public static EmbedReport Get() => new("legacy");

    [Writes(LiteralEmbedEndpoints.TextNeedingEscapes)]
    public static Task Write(HttpContext context, EmbedReport report) => context.Response.WriteAsync(report.Name);
}

[NegotiateMediaTypes]
public static class NegotiatedConnegEmbedEndpoints
{
    [WolverineGet("/literal-embeds/conneg/negotiated")]
    public static EmbedReport Get() => new("negotiated");

    [Writes(LiteralEmbedEndpoints.MediaTypeWithBacktick)]
    public static Task Write(HttpContext context, EmbedReport report) => context.Response.WriteAsync(report.Name);
}

/// <summary>
///     Sets the response content type through <see cref="WriteContentType" /> ahead of the endpoint.
/// </summary>
public class WriteContentTypeProbeAttribute : ModifyHttpChainAttribute
{
    private readonly string _contentType;

    public WriteContentTypeProbeAttribute(string contentType)
    {
        _contentType = contentType;
    }

    public override void Modify(HttpChain chain, GenerationRules rules)
    {
        chain.Middleware.Add(new WriteContentType(_contentType));
    }
}
