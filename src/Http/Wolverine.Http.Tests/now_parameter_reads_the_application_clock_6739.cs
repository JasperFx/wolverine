using Alba;
using JasperFx;
using Microsoft.AspNetCore.Builder;
using Microsoft.Extensions.DependencyInjection;
using Shouldly;

namespace Wolverine.Http.Tests;

/// <summary>
///     GH-6739. An endpoint's <c>now</c> parameter comes from the registered TimeProvider, as a message handler's does
/// </summary>
public class now_parameter_reads_the_application_clock_6739 : IAsyncLifetime
{
    private static readonly DateTimeOffset Frozen = new(2025, 1, 15, 12, 0, 0, TimeSpan.Zero);
    private IAlbaHost _host = null!;

    public async ValueTask InitializeAsync()
    {
        var builder = WebApplication.CreateBuilder([]);
        builder.Services.AddSingleton<TimeProvider>(new FixedClock6739(Frozen));

        builder.Host.UseWolverine(opts =>
        {
            opts.Durability.Mode = DurabilityMode.MediatorOnly;
            opts.Discovery.DisableConventionalDiscovery();
            opts.Discovery.IncludeAssembly(typeof(now_parameter_reads_the_application_clock_6739).Assembly);
        });

        builder.Services.AddWolverineHttp();

        _host = await AlbaHost.For(builder, app => app.MapWolverineEndpoints(opts =>
            opts.CustomizeHttpEndpointDiscovery(q => q.Excludes.WithCondition("Not a GH-6739 endpoint",
                type => type != typeof(NowClock6739Endpoint)))));
    }

    public async ValueTask DisposeAsync()
    {
        await _host.DisposeAsync();
    }

    [Fact]
    public async Task an_endpoint_now_parameter_follows_the_registered_time_provider()
    {
        var result = await _host.Scenario(x =>
        {
            x.Get.Url("/gh-6739/now");
            x.StatusCodeShouldBeOk();
        });

        DateTimeOffset.Parse(await result.ReadAsTextAsync()).ShouldBe(Frozen);
    }

    [Fact]
    public async Task an_ordinary_date_query_string_parameter_is_still_the_callers_value()
    {
        var result = await _host.Scenario(x =>
        {
            x.Get.Url("/gh-6739/since?from=2020-01-01T00:00:00Z");
            x.StatusCodeShouldBeOk();
        });

        DateTimeOffset.Parse(await result.ReadAsTextAsync()).ShouldBe(new DateTimeOffset(2020, 1, 1, 0, 0, 0, TimeSpan.Zero));
    }
}

public class FixedClock6739(DateTimeOffset now) : TimeProvider
{
    public override DateTimeOffset GetUtcNow() => now;
}

public static class NowClock6739Endpoint
{
    [WolverineGet("/gh-6739/now")]
    public static string GetNow(DateTimeOffset now) => now.ToString("O");

    [WolverineGet("/gh-6739/since")]
    public static string GetSince(DateTimeOffset from) => from.ToString("O");
}
