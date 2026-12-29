using System.Collections.Concurrent;
using Bobcat;
using JasperFx.Core;
using Microsoft.Extensions.DependencyInjection;
using Microsoft.Extensions.Hosting;
using Microsoft.Extensions.Logging;
using Shouldly;
using Wolverine.Tracking;
using Xunit;

namespace Wolverine.ComplianceTests.Sagas;

public record StartNeverStartedCountedSaga(string Id);

/// <summary>
/// GH-6429. A saga type the application declares and never starts, so its storage (a table, a collection) is never
/// created by the application itself
/// </summary>
public class NeverStartedCountedSaga : Saga
{
    public string Id { get; set; } = string.Empty;

    public static NeverStartedCountedSaga Start(StartNeverStartedCountedSaga command)
    {
        return new NeverStartedCountedSaga { Id = command.Id };
    }
}

/// <summary>
/// GH-6429. Counting the open instances of a saga type whose storage does not exist yet must not create that storage,
/// must not log an error, and reads as zero open sagas, both through <c>CountSagasAsync</c> and through the durability
/// metrics sweep that publishes the count.
/// </summary>
public abstract class SagaCountWithoutStorageCompliance : IAsyncLifetime
{
    protected static readonly string SagaTypeName = typeof(NeverStartedCountedSaga).FullName!;

    protected IHost Host { get; private set; } = null!;

    private readonly ErrorLogCapture _errors = new();

    /// <summary>
    /// Configure the saga storage under test. Handler discovery is already restricted to
    /// <see cref="NeverStartedCountedSaga" />, and the metrics sweep and saga counts are already on a short period.
    /// </summary>
    protected abstract void ConfigureStorage(WolverineOptions opts);

    /// <summary>
    /// Remove the saga type's storage if an earlier run left it behind, before the host starts
    /// </summary>
    protected abstract Task DropSagaStorageAsync();

    /// <summary>Whether the saga type's storage (its table, collection or index) exists now</summary>
    protected abstract Task<bool> SagaStorageExistsAsync();

    public async ValueTask InitializeAsync()
    {
        await DropSagaStorageAsync();

        Host = await Microsoft.Extensions.Hosting.Host.CreateDefaultBuilder()
            .ConfigureLogging(x => x.AddProvider(_errors))
            .UseWolverine(opts =>
            {
                opts.Discovery.DisableConventionalDiscovery().IncludeType<NeverStartedCountedSaga>();
                opts.Durability.UpdateMetricsPeriod = 250.Milliseconds();
                opts.Durability.SagaCountPeriod = 250.Milliseconds();
                ConfigureStorage(opts);
            }).StartAsync(TestContext.Current.CancellationToken);
    }

    public async ValueTask DisposeAsync()
    {
        await Host.StopAsync();
        Host.Dispose();
        await CleanUpAsync();
    }

    /// <summary>Release anything <see cref="ConfigureStorage" /> created, such as a SQLite database file.</summary>
    protected virtual ValueTask CleanUpAsync() => ValueTask.CompletedTask;

    [Fact]
    public async Task counting_a_saga_type_whose_storage_does_not_exist_creates_nothing_logs_no_error_and_reads_zero()
    {
        var runtime = Host.GetRuntime();
        var observer = new SagaCountRecordingObserver(runtime.Observer);
        runtime.Observer = observer;

        (await SagaStorageExistsAsync()).ShouldBeFalse("the saga's storage should not exist before anything counts it");

        // The direct call
        runtime.SagaStorage.SupportsSagaCounts(SagaTypeName).ShouldBeTrue();
        (await runtime.SagaStorage.CountSagasAsync(SagaTypeName, null, TestContext.Current.CancellationToken))
            .ShouldBe(0);

        // And the sweep, which publishes the zero rather than leaving the saga type out
        var published = await observer.WaitForAsync(SagaTypeName, 0, 60.Seconds());
        published.TenantId.ShouldBeNull();

        // Let a few more sweeps count it
        (await SpecAssert.ContinuallyAsync(async () => !await SagaStorageExistsAsync(), 1.Seconds(), 250.Milliseconds(),
                cancellation: TestContext.Current.CancellationToken))
            .ShouldBeTrue("counting the saga created its storage: SagaStorageExistsAsync() stays false for 1.Seconds()");

        _errors.Entries.Where(x => x.Contains(nameof(NeverStartedCountedSaga), StringComparison.OrdinalIgnoreCase))
            .ShouldBeEmpty();
    }

    private sealed class ErrorLogCapture : ILoggerProvider
    {
        public ConcurrentQueue<string> Entries { get; } = new();

        public ILogger CreateLogger(string categoryName) => new Logger(this);

        public void Dispose()
        {
        }

        private sealed class Logger(ErrorLogCapture parent) : ILogger
        {
            public IDisposable? BeginScope<TState>(TState state) where TState : notnull => null;

            public bool IsEnabled(LogLevel logLevel) => logLevel >= LogLevel.Error;

            public void Log<TState>(LogLevel logLevel, EventId eventId, TState state, Exception? exception,
                Func<TState, Exception?, string> formatter)
            {
                if (logLevel < LogLevel.Error) return;
                parent.Entries.Enqueue(formatter(state, exception) + " " + exception);
            }
        }
    }
}
