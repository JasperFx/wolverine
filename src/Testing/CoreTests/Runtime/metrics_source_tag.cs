using Wolverine.Runtime;
using Microsoft.Extensions.DependencyInjection;
using System.Collections.Concurrent;
using System.Diagnostics.Metrics;
using Microsoft.Extensions.Hosting;
using Shouldly;
using Wolverine;
using Wolverine.ErrorHandling;
using Wolverine.Tracking;
using Wolverine.Util;
using Xunit;

namespace CoreTests.Runtime;

// GH-3221: the `source` (service name) tag must be present on EVERY Wolverine metric instrument, not just
// wolverine.messages.sent / .received, so a shared metrics backend can slice each series per service.
public class metrics_source_tag : IAsyncLifetime
{
    private const string TheServiceName = "metrics-source-test";

    private IHost _host = null!;
    private MeterListener _listener = null!;

    // instrument name -> list of tag dictionaries captured for each recorded measurement
    private readonly ConcurrentDictionary<string, ConcurrentBag<Dictionary<string, object?>>> _measurements = new();

    public async ValueTask InitializeAsync()
    {
        _host = await Host.CreateDefaultBuilder()
            .UseWolverine(opts =>
            {
                opts.ServiceName = TheServiceName;

                // A matching exception is moved to the error queue on the first failure, which drives the
                // execution-failure + dead-letter-queue instruments.
                opts.OnException<InvalidOperationException>().MoveToErrorQueue();

                opts.Discovery.DisableConventionalDiscovery()
                    .IncludeType<MetricSuccessHandler>()
                    .IncludeType<MetricFailHandler>();
            }).StartAsync();

        var theMeter = _host.Services.GetRequiredService<IWolverineRuntime>().Meter;

        _listener = new MeterListener
        {
            InstrumentPublished = (instrument, l) =>
            {
                // Every runtime publishes on a meter named "Wolverine" (GH-5128), so isolate THIS host's
                // instruments from parallel tests by the Meter instance rather than its name.
                if (ReferenceEquals(instrument.Meter, theMeter))
                {
                    l.EnableMeasurementEvents(instrument);
                }
            }
        };

        _listener.SetMeasurementEventCallback<int>((inst, _, tags, _) => Record(inst, tags));
        _listener.SetMeasurementEventCallback<long>((inst, _, tags, _) => Record(inst, tags));
        _listener.SetMeasurementEventCallback<double>((inst, _, tags, _) => Record(inst, tags));
        _listener.Start();
    }

    public async ValueTask DisposeAsync()
    {
        _listener.Dispose();
        await _host.StopAsync();
        _host.Dispose();
    }

    private void Record(Instrument instrument, ReadOnlySpan<KeyValuePair<string, object?>> tags)
    {
        var dict = new Dictionary<string, object?>();
        foreach (var tag in tags)
        {
            dict[tag.Key] = tag.Value;
        }

        _measurements.GetOrAdd(instrument.Name, _ => new ConcurrentBag<Dictionary<string, object?>>()).Add(dict);
    }

    [Fact]
    public async Task every_instrument_carries_the_source_tag()
    {
        // Success path -> execution-time, messages-succeeded, effective-time.
        await _host.TrackActivity().SendMessageAndWaitAsync(new MetricSuccess());

        // Failure path -> execution-failure, dead-letter-queue (+ effective-time).
        await _host.TrackActivity()
            .DoNotAssertOnExceptionsDetected()
            .SendMessageAndWaitAsync(new MetricFail());

        // The instruments this issue is specifically about must all have recorded.
        foreach (var name in new[]
                 {
                     MetricsConstants.ExecutionTime,
                     MetricsConstants.MessagesSucceeded,
                     MetricsConstants.EffectiveMessageTime,
                     MetricsConstants.MessagesFailed,
                     MetricsConstants.DeadLetterQueue
                 })
        {
            _measurements.ContainsKey(name).ShouldBeTrue($"instrument {name} did not record");
        }

        // Invariant: NO Wolverine instrument records a measurement without the source tag.
        foreach (var (name, records) in _measurements)
        {
            foreach (var tags in records)
            {
                tags.ContainsKey(MetricsConstants.SourceKey).ShouldBeTrue($"instrument {name} missing source");
                tags[MetricsConstants.SourceKey].ShouldBe(TheServiceName, $"instrument {name} wrong source");
            }
        }
    }

    [Fact]
    public async Task a_failed_execution_tags_only_the_failure_counter_with_the_exception_type()
    {
        // GH-5146: the failure path builds one tag set for both the execution-time histogram and the
        // execution-failure counter. The exception type belongs on the failure counter alone.
        await _host.TrackActivity()
            .DoNotAssertOnExceptionsDetected()
            .SendMessageAndWaitAsync(new MetricFail());

        var failures = _measurements[MetricsConstants.MessagesFailed].ToArray();
        failures.ShouldNotBeEmpty();
        foreach (var tags in failures)
        {
            // GH-6448: the full name, as OpenTelemetry's exception.type convention has it
            tags[MetricsConstants.ExceptionType].ShouldBe(typeof(InvalidOperationException).FullName);
            tags[MetricsConstants.MessageTypeKey].ShouldBe(typeof(MetricFail).ToMessageTypeName());
        }

        if (_measurements.TryGetValue(MetricsConstants.ExecutionTime, out var executions))
        {
            foreach (var tags in executions)
            {
                tags.ContainsKey(MetricsConstants.ExceptionType).ShouldBeFalse();
            }
        }
    }
}

public record MetricSuccess;

public record MetricFail;

public class MetricSuccessHandler
{
    public async Task Handle(MetricSuccess _)
    {
        // Ensure a measurable, non-zero execution time so the wolverine.execution.time histogram actually
        // records — ExecutionFinished only records when StopTiming() (truncated to whole milliseconds) is
        // > 0. Without this the histogram has no data points on a fast machine, which made the source-tag
        // and bucket-boundary tests flaky in CI.
        await Task.Delay(5);
    }
}

public class MetricFailHandler
{
    public void Handle(MetricFail _) => throw new InvalidOperationException("boom");
}
