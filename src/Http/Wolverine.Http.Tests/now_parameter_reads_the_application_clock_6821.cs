using Alba;
using JasperFx;
using Microsoft.AspNetCore.Builder;
using Microsoft.AspNetCore.Http;
using Microsoft.Extensions.DependencyInjection;
using Microsoft.Extensions.Logging.Abstractions;
using Microsoft.Extensions.Time.Testing;
using Shouldly;
using Wolverine.Attributes;
using Wolverine.Http.Runtime;
using Wolverine.Runtime;

namespace Wolverine.Http.Tests;

/// <summary>
///     GH-6821. Every read of the current time in an HTTP endpoint goes through the registered TimeProvider: a
///     <c>DateTime now</c> parameter, a middleware method's <c>DateTimeOffset now</c>, and the expiry of a
///     <c>[DeduplicatedWithResponse]</c> claim
/// </summary>
public class now_parameter_reads_the_application_clock_6821 : IAsyncLifetime
{
    // A date in the real past, so anything still read from the real clock is years off
    private static readonly DateTimeOffset Start = new(2025, 1, 15, 12, 0, 0, TimeSpan.Zero);

    private readonly FakeTimeProvider _clock = new(Start);
    private IAlbaHost _host = null!;

    public async ValueTask InitializeAsync()
    {
        var builder = WebApplication.CreateBuilder([]);
        builder.Services.AddSingleton<TimeProvider>(_clock);

        builder.Host.UseWolverine(opts =>
        {
            opts.Durability.Mode = DurabilityMode.MediatorOnly;
            opts.Discovery.DisableConventionalDiscovery();
            opts.Discovery.IncludeAssembly(typeof(now_parameter_reads_the_application_clock_6821).Assembly);
        });

        builder.Services.AddWolverineHttp();

        _host = await AlbaHost.For(builder, app => app.MapWolverineEndpoints(opts =>
            opts.CustomizeHttpEndpointDiscovery(q => q.Excludes.WithCondition("Not a GH-6821 endpoint",
                type => type != typeof(NowClock6821Endpoint)))));
    }

    public async ValueTask DisposeAsync()
    {
        await _host.DisposeAsync();
    }

    [Fact]
    public async Task a_date_time_now_parameter_is_the_utc_date_time_of_the_registered_time_provider()
    {
        var result = await _host.Scenario(x =>
        {
            x.Get.Url("/gh-6821/now-utc");
            x.StatusCodeShouldBeOk();
        });

        var now = DateTime.Parse(await result.ReadAsTextAsync(), null, System.Globalization.DateTimeStyles.RoundtripKind);
        now.ShouldBe(Start.UtcDateTime);
        now.Kind.ShouldBe(DateTimeKind.Utc);

        // And it moves with the clock
        _clock.Advance(TimeSpan.FromHours(3));
        result = await _host.Scenario(x => x.Get.Url("/gh-6821/now-utc"));
        DateTime.Parse(await result.ReadAsTextAsync(), null, System.Globalization.DateTimeStyles.RoundtripKind)
            .ShouldBe(Start.AddHours(3).UtcDateTime);
    }

    [Fact]
    public async Task a_middleware_now_parameter_follows_the_registered_time_provider()
    {
        _clock.Advance(TimeSpan.FromMinutes(5));

        var result = await _host.Scenario(x =>
        {
            x.Get.Url("/gh-6821/stamped");
            x.StatusCodeShouldBeOk();
        });

        DateTimeOffset.Parse(result.Context.Response.Headers[StampNow6821Middleware.Header].ToString())
            .ShouldBe(Start.AddMinutes(5));
    }

    [Fact]
    public void a_deduplicated_response_claim_expires_one_window_after_now_on_the_registered_time_provider()
    {
        var runtime = _host.Services.GetRequiredService<IWolverineRuntime>();
        var responses = new DeduplicatedResponses(runtime, NullLogger<DeduplicatedResponses>.Instance);

        // The endpoint's work is done, so its claim is kept and gets an expiry
        var context = new DefaultHttpContext();
        HttpHandler.MarkDeduplicatedDatabaseCommitted(context);
        HttpHandler.KeepDeduplicatedClaimIfCommitted(context);

        _clock.Advance(TimeSpan.FromMinutes(1));
        var claim = responses.PrepareClaim(context, "order-1", "fingerprint", null, TimeSpan.FromMinutes(10));

        claim.ShouldNotBeNull();
        claim.Expires.ShouldBe(Start.AddMinutes(11));
    }
}

public static class StampNow6821Middleware
{
    public const string Header = "x-gh-6821-now";

    public static void Before(DateTimeOffset now, HttpContext context)
    {
        context.Response.Headers[Header] = now.ToString("O");
    }
}

public static class NowClock6821Endpoint
{
    [WolverineGet("/gh-6821/now-utc")]
    public static string GetNowUtc(DateTime now) => now.ToString("O");

    [WolverineGet("/gh-6821/stamped")]
    [Middleware(typeof(StampNow6821Middleware))]
    public static string GetStamped() => "stamped";
}
