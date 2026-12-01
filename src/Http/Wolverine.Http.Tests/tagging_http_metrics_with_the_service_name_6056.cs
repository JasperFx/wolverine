using System.Collections.Concurrent;
using System.Diagnostics.Metrics;
using Alba;
using Microsoft.AspNetCore.Builder;
using Microsoft.AspNetCore.Http;
using Microsoft.Extensions.Hosting;
using Shouldly;

namespace Wolverine.Http.Tests;

// GH-6056. ASP.NET Core's http.server.request.duration carries the route but no service identity. The opt-in adds
// the same "source" tag every Wolverine instrument carries, on every endpoint, Wolverine's or not
public class tagging_http_metrics_with_the_service_name_6056 : IDisposable
{
    private readonly ConcurrentBag<Dictionary<string, object?>> _measurements = new();
    private readonly MeterListener _listener = new();

    public tagging_http_metrics_with_the_service_name_6056()
    {
        _listener.InstrumentPublished = (instrument, listener) =>
        {
            if (instrument.Meter.Name == "Microsoft.AspNetCore.Hosting" &&
                instrument.Name == "http.server.request.duration")
            {
                listener.EnableMeasurementEvents(instrument);
            }
        };

        _listener.SetMeasurementEventCallback<double>((_, _, tags, _) =>
        {
            var copy = new Dictionary<string, object?>();
            foreach (var tag in tags) copy[tag.Key] = tag.Value;
            _measurements.Add(copy);
        });

        _listener.Start();
    }

    public void Dispose() => _listener.Dispose();

    private static async Task<IAlbaHost> buildHost(string route, bool tagWithServiceName)
    {
        var builder = WebApplication.CreateBuilder([]);

        builder.Host.UseWolverine(opts =>
        {
            opts.ServiceName = "TripService";
            opts.Discovery.DisableConventionalDiscovery();
        });

        builder.Services.AddWolverineHttp();

        if (tagWithServiceName)
        {
            #region sample_tag_http_metrics_with_service_name

            // Tag ASP.NET Core's http.server.request.duration with source = the Wolverine service name
            builder.Services.TagHttpMetricsWithServiceName();

            #endregion
        }

        return await AlbaHost.For(builder, app => app.MapGet(route, () => "ok"));
    }

    private Dictionary<string, object?>[] measurementsFor(string route) =>
        _measurements.Where(x => x.TryGetValue("http.route", out var r) && Equals(r, route)).ToArray();

    [Fact]
    public async Task tags_the_request_duration_with_the_service_name_when_opted_in()
    {
        var route = "/metrics-6056/" + Guid.NewGuid().ToString("N");
        await using var host = await buildHost(route, true);

        await host.Scenario(x => x.Get.Url(route));

        var measurement = measurementsFor(route).ShouldHaveSingleItem();
        measurement[MetricsConstants.SourceKey].ShouldBe("TripService");
    }

    [Fact]
    public async Task leaves_the_request_duration_alone_by_default()
    {
        var route = "/metrics-6056/" + Guid.NewGuid().ToString("N");
        await using var host = await buildHost(route, false);

        await host.Scenario(x => x.Get.Url(route));

        var measurement = measurementsFor(route).ShouldHaveSingleItem();
        measurement.ContainsKey(MetricsConstants.SourceKey).ShouldBeFalse();
    }
}
