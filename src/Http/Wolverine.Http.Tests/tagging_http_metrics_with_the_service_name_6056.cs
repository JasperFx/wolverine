using System.Collections.Concurrent;
using System.Diagnostics;
using System.Diagnostics.Metrics;
using Alba;
using Microsoft.AspNetCore.Builder;
using Microsoft.AspNetCore.Http;
using Microsoft.Extensions.DependencyInjection;
using Microsoft.Extensions.Hosting;
using Shouldly;

namespace Wolverine.Http.Tests;

// GH-6056. ASP.NET Core's http.server.request.duration carries the route but no service identity. The opt-in adds
// the same "source" tag every Wolverine instrument carries, on every endpoint, Wolverine's or not
public class tagging_http_metrics_with_the_service_name_6056
{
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

    [Fact]
    public async Task tags_the_request_duration_with_the_service_name_when_opted_in()
    {
        var route = "/metrics-6056/" + Guid.NewGuid().ToString("N");
        await using var host = await buildHost(route, true);
        using var durations = new RequestDurations(host);

        await host.Scenario(x => x.Get.Url(route));

        var measurement = await durations.SingleFor(route);
        measurement[MetricsConstants.SourceKey].ShouldBe("TripService");
    }

    [Fact]
    public async Task leaves_the_request_duration_alone_by_default()
    {
        var route = "/metrics-6056/" + Guid.NewGuid().ToString("N");
        await using var host = await buildHost(route, false);
        using var durations = new RequestDurations(host);

        await host.Scenario(x => x.Get.Url(route));

        var measurement = await durations.SingleFor(route);
        measurement.ContainsKey(MetricsConstants.SourceKey).ShouldBeFalse();
    }

    /// <summary>
    /// Listens to http.server.request.duration on this one host's hosting meter only. ASP.NET Core creates that meter
    /// through the host's own IMeterFactory, so the meter's Scope tells this host's instrument apart from the one every
    /// other host in the test process publishes under the same name.
    /// </summary>
    private sealed class RequestDurations : IDisposable
    {
        private readonly ConcurrentQueue<Dictionary<string, object?>> _measurements = new();
        private readonly MeterListener _listener = new();

        public RequestDurations(IAlbaHost host)
        {
            var meterFactory = host.Services.GetRequiredService<IMeterFactory>();

            _listener.InstrumentPublished = (instrument, listener) =>
            {
                if (ReferenceEquals(instrument.Meter.Scope, meterFactory) &&
                    instrument.Meter.Name == "Microsoft.AspNetCore.Hosting" &&
                    instrument.Name == "http.server.request.duration")
                {
                    listener.EnableMeasurementEvents(instrument);
                }
            };

            _listener.SetMeasurementEventCallback<double>((_, _, tags, _) =>
            {
                var copy = new Dictionary<string, object?>();
                foreach (var tag in tags) copy[tag.Key] = tag.Value;
                _measurements.Enqueue(copy);
            });

            // Start() publishes the host's existing instruments to InstrumentPublished, so listening after the host
            // is built still enables the hosting meter's request duration before the first request
            _listener.Start();
        }

        // ASP.NET Core records the request duration when it disposes the request context, which comes after the
        // response is complete, so the client can have the response before the measurement exists
        public async Task<Dictionary<string, object?>> SingleFor(string route)
        {
            var timeout = Stopwatch.StartNew();
            while (!measurementsFor(route).Any() && timeout.Elapsed < TimeSpan.FromSeconds(5))
            {
                await Task.Delay(10);
            }

            return measurementsFor(route).ShouldHaveSingleItem();
        }

        private Dictionary<string, object?>[] measurementsFor(string route) =>
            _measurements.Where(x => x.TryGetValue("http.route", out var r) && Equals(r, route)).ToArray();

        public void Dispose() => _listener.Dispose();
    }
}
