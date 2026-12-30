using CoreTests.Runtime.Partitioning;
using CoreTests.Runtime.WorkerQueues;
using JasperFx.Core;
using Microsoft.Extensions.DependencyInjection;
using Microsoft.Extensions.Hosting;
using Microsoft.Extensions.Logging;
using Shouldly;
using Wolverine;
using Wolverine.Configuration;
using Wolverine.ErrorHandling;
using Wolverine.Runtime;
using Wolverine.Tracking;
using Wolverine.Transports;
using Xunit;

namespace CoreTests.Transports;

/// <summary>
/// GH-7148. The end of a timed pause tried to start the listener once. When the broker could not be reached at that moment,
/// the listener stayed paused until somebody restarted it, with nothing in the log
/// </summary>
public class a_pause_ends_although_the_start_fails_7148 : IAsyncLifetime
{
    private readonly CapturedLogs theLogs = new();
    private IHost _host = null!;
    private WolverineRuntime theRuntime = null!;
    private OrderedBrokerQueue theQueue = null!;
    private int _builds;
    private bool _stopped;

    public ValueTask InitializeAsync()
    {
        FailedStartHandler.Handled = new TaskCompletionSource(TaskCreationOptions.RunContinuationsAsynchronously);
        return ValueTask.CompletedTask;
    }

    public async ValueTask DisposeAsync() => await stopHostAsync();

    private async Task stopHostAsync()
    {
        if (_stopped || _host == null) return;
        _stopped = true;
        await _host.StopAsync();
        _host.Dispose();
    }

    private ListeningAgent theListener => (ListeningAgent)theRuntime.Endpoints.FindListeningAgent(theQueue.Uri)!;

    // From here on, the first starts of the listener fail
    private async Task startAsync(PauseFrom from, int failures)
    {
        _host = await Host.CreateDefaultBuilder()
            .UseWolverine(opts =>
            {
                opts.Durability.Mode = DurabilityMode.Solo;
                opts.Durability.StoreRecoveryProbeFirstDelay = 50.Milliseconds();
                opts.Discovery.DisableConventionalDiscovery().IncludeType(typeof(FailedStartHandler));
                opts.Services.AddSingleton<ILoggerProvider>(theLogs);

                theQueue = opts.Transports.GetOrCreate<OrderedBrokerTransport>().Queues["paused"];
                theQueue.IsListener = true;
                theQueue.Mode = EndpointMode.BufferedInMemory;

                var rule = opts.OnException<FailedStartException>().Discard();
                if (from == PauseFrom.ErrorPolicy) rule.AndPauseProcessing(100.Milliseconds());
                if (from == PauseFrom.CircuitBreaker)
                {
                    theQueue.CircuitBreakerOptions = new CircuitBreakerOptions
                    {
                        MinimumThreshold = 1,
                        FailurePercentageThreshold = 1,
                        SamplingPeriod = 50.Milliseconds(),
                        PauseTime = 100.Milliseconds()
                    };
                }
            }).StartAsync(TestContext.Current.CancellationToken);

        theRuntime = _host.GetRuntime();
        theListener.Status.ShouldBe(ListeningStatus.Accepting);

        theQueue.BeforeBuild = () => Interlocked.Increment(ref _builds) <= failures
            ? throw new DivideByZeroException("The broker cannot be reached")
            : Task.CompletedTask;

        if (from == PauseFrom.StoreOutage)
        {
            // The store answers the first probe
            await theListener.PauseForStoreOutageAsync(theRuntime.Storage, new InvalidOperationException("No database"));
        }
        else
        {
            theQueue.Publish(new FailedStartMessage(true), "one");
        }

        await waitForAsync(() => Volatile.Read(ref _builds) >= 1);
    }

    private static async Task waitForAsync(Func<bool> condition)
    {
        var deadline = DateTime.UtcNow.Add(15.Seconds());
        while (!condition())
        {
            if (DateTime.UtcNow > deadline) throw new TimeoutException("The condition was never met");
            await Task.Delay(10.Milliseconds(), TestContext.Current.CancellationToken);
        }
    }

    [Theory]
    [InlineData(PauseFrom.ErrorPolicy)]
    [InlineData(PauseFrom.CircuitBreaker)]
    [InlineData(PauseFrom.StoreOutage)]
    public async Task the_listener_starts_once_the_broker_is_back(PauseFrom from)
    {
        await startAsync(from, failures: 2);

        // Reported as paused for as long as it tries
        await waitForAsync(() => Volatile.Read(ref _builds) == 2);
        await Task.Delay(100.Milliseconds(), TestContext.Current.CancellationToken);
        theListener.Status.ShouldBe(ListeningStatus.Paused);

        await waitForAsync(() => theListener.Status == ListeningStatus.Accepting);
        _builds.ShouldBe(3);
        theLogs.Warnings.Count(x => x.Contains("could not start again")).ShouldBe(2);

        theQueue.Publish(new FailedStartMessage(false), "one");
        await FailedStartHandler.Handled.Task.WaitAsync(10.Seconds(), TestContext.Current.CancellationToken);
    }

    [Theory]
    [InlineData(true)]
    [InlineData(false)]
    public async Task it_stops_trying_once_the_listener_or_the_application_is_stopped(bool application)
    {
        await startAsync(PauseFrom.ErrorPolicy, failures: int.MaxValue);
        await waitForAsync(() => theLogs.Warnings.Any(x => x.Contains("could not start again")));

        if (application)
        {
            await stopHostAsync();
        }
        else
        {
            await theRuntime.Endpoints.StopListenerAsync(theQueue, TestContext.Current.CancellationToken);
            theListener.Status.ShouldBe(ListeningStatus.Stopped);
        }

        var builds = _builds;
        await Task.Delay(2500.Milliseconds(), TestContext.Current.CancellationToken);
        _builds.ShouldBe(builds);
    }

    [Fact]
    public async Task it_stops_trying_once_somebody_started_the_listener()
    {
        await startAsync(PauseFrom.ErrorPolicy, failures: 1);
        await waitForAsync(() => theLogs.Warnings.Any(x => x.Contains("could not start again")));

        await theRuntime.Endpoints.StartListenerAsync(theQueue, TestContext.Current.CancellationToken);
        theListener.Status.ShouldBe(ListeningStatus.Accepting);

        await Task.Delay(2500.Milliseconds(), TestContext.Current.CancellationToken);
        _builds.ShouldBe(2);
        theListener.Status.ShouldBe(ListeningStatus.Accepting);
    }
}

public enum PauseFrom
{
    ErrorPolicy,
    CircuitBreaker,
    StoreOutage
}

public record FailedStartMessage(bool Fails);

public class FailedStartException : Exception;

public static class FailedStartHandler
{
    public static TaskCompletionSource Handled { get; set; } = new();

    public static void Handle(FailedStartMessage message)
    {
        if (message.Fails) throw new FailedStartException();
        Handled.TrySetResult();
    }
}
