using System.Collections.Concurrent;
using System.Diagnostics.Metrics;
using JasperFx.Core;
using JasperFx.Events;
using JasperFx.Events.Daemon;
using Microsoft.Extensions.Hosting;
using Shouldly;
using Wolverine.Configuration;
using Wolverine.ErrorHandling;
using Wolverine.Logging;
using Wolverine.Persistence;
using Wolverine.Persistence.Sagas;
using Wolverine.Runtime;
using Wolverine.Runtime.Agents;
using Wolverine.Runtime.Metrics;
using Wolverine.Runtime.Routing;
using Wolverine.Tracking;
using Wolverine.Transports;
using Xunit;

namespace Wolverine.ComplianceTests.Sagas;

// String ids, not Guid ids, because RavenDB only stores a saga with a string identity
public record StartCountedSaga(string Id);

public record FinishCountedSaga(string Id);

public class CountedSaga : Saga
{
    public string Id { get; set; } = string.Empty;

    public static CountedSaga Start(StartCountedSaga command)
    {
        return new CountedSaga { Id = command.Id };
    }

    public void Handle(FinishCountedSaga command)
    {
        MarkCompleted();
    }
}

/// <summary>
/// GH-6426. What every saga storage must do for <see cref="ISagaStoreDiagnostics.CountSagasAsync" />, and that the
/// durability metrics sweep publishes the count to <see cref="IWolverineObserver.SagaCounts" /> and the
/// <see cref="MetricsConstants.SagasOpen" /> gauge, against a real host. Counts are compared by difference, so
/// instances left over from earlier runs never change the answer.
/// </summary>
public abstract class SagaCountCompliance : IAsyncLifetime
{
    private static readonly string SagaTypeName = typeof(CountedSaga).FullName!;

    protected IHost Host { get; private set; } = null!;

    /// <summary>
    /// Configure the saga storage under test. The handler discovery is already restricted to
    /// <see cref="CountedSaga" />, and the metrics sweep and saga counts are already on a short period.
    /// </summary>
    protected abstract void ConfigureStorage(WolverineOptions opts);

    public async ValueTask InitializeAsync()
    {
        Host = await Microsoft.Extensions.Hosting.Host.CreateDefaultBuilder()
            .UseWolverine(opts =>
            {
                opts.Discovery.DisableConventionalDiscovery().IncludeType<CountedSaga>();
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

    private ISagaStoreDiagnostics storage => Host.GetRuntime().SagaStorage;

    private Task<long> countAsync(string? sagaTypeName = null)
        => storage.CountSagasAsync(sagaTypeName ?? SagaTypeName, null, TestContext.Current.CancellationToken);

    private async Task<string[]> startAsync(int count)
    {
        var ids = new List<string>();
        for (var i = 0; i < count; i++)
        {
            var id = Guid.NewGuid().ToString();
            await Host.InvokeMessageAndWaitAsync(new StartCountedSaga(id));
            ids.Add(id);
        }

        return ids.ToArray();
    }

    [Fact]
    public void the_storage_supports_counts_for_its_saga_type()
    {
        storage.SupportsSagaCounts(SagaTypeName).ShouldBeTrue();
        storage.SupportsSagaCounts(nameof(CountedSaga)).ShouldBeTrue();
        storage.SupportsSagaCounts("NotASagaAnyoneOwns").ShouldBeFalse();
    }

    [Fact]
    public async Task the_count_follows_starting_and_completing_sagas()
    {
        var before = await countAsync();

        var ids = await startAsync(4);
        (await countAsync() - before).ShouldBe(4);

        // The short type name works too
        (await countAsync(nameof(CountedSaga)) - before).ShouldBe(4);

        // A completed saga is no longer open
        await Host.InvokeMessageAndWaitAsync(new FinishCountedSaga(ids[0]));
        await Host.InvokeMessageAndWaitAsync(new FinishCountedSaga(ids[1]));
        (await countAsync() - before).ShouldBe(2);
    }

    [Fact]
    public async Task an_unknown_saga_type_counts_zero()
    {
        (await countAsync("NotASagaAnyoneOwns")).ShouldBe(0);
    }

    [Fact]
    public async Task the_metrics_sweep_publishes_the_count_to_the_observer_and_the_gauge()
    {
        var runtime = Host.GetRuntime();
        var observer = new SagaCountRecordingObserver(runtime.Observer);
        runtime.Observer = observer;

        await startAsync(2);
        var expected = await countAsync();
        expected.ShouldBeGreaterThanOrEqualTo(2);

        // The durability agent that owns the main database counts on the sweep, once it is running
        var published = await observer.WaitForAsync(SagaTypeName, expected, 60.Seconds());
        published.TenantId.ShouldBeNull();

        var gauge = SagaGauge.Read(runtime.Meter, SagaTypeName);
        gauge.ShouldContain(expected);
    }
}

/// <summary>GH-6426. Reads the <see cref="MetricsConstants.SagasOpen" /> gauge of one runtime's meter</summary>
public static class SagaGauge
{
    public static IReadOnlyList<long> Read(Meter meter, string sagaTypeName)
    {
        var values = new List<long>();
        using var listener = new MeterListener
        {
            InstrumentPublished = (instrument, l) =>
            {
                if (ReferenceEquals(instrument.Meter, meter) && instrument.Name == MetricsConstants.SagasOpen)
                {
                    l.EnableMeasurementEvents(instrument);
                }
            }
        };

        listener.SetMeasurementEventCallback<long>((_, measurement, tags, _) =>
        {
            foreach (var tag in tags)
            {
                if (tag.Key == MetricsConstants.SagaTypeKey && Equals(tag.Value, sagaTypeName))
                {
                    lock (values) values.Add(measurement);
                }
            }
        });

        listener.Start();
        listener.RecordObservableInstruments();
        return values;
    }
}

/// <summary>
/// GH-6426. Records <see cref="IWolverineObserver.SagaCounts" /> and passes everything on to the observer it replaces
/// </summary>
public class SagaCountRecordingObserver : IWolverineObserver
{
    private readonly IWolverineObserver _inner;

    public SagaCountRecordingObserver(IWolverineObserver inner)
    {
        _inner = inner;
    }

    public ConcurrentQueue<(Uri StoreUri, IReadOnlyList<SagaCount> Counts)> Published { get; } = new();

    public void SagaCounts(Uri storeUri, IReadOnlyList<SagaCount> counts)
    {
        Published.Enqueue((storeUri, counts));
        _inner.SagaCounts(storeUri, counts);
    }

    public Task<SagaCount> WaitForAsync(string sagaType, long count, TimeSpan timeout)
        => waitForAsync(sagaType, null, false, count, timeout);

    public Task<SagaCount> WaitForTenantAsync(string sagaType, string? tenantId, long count, TimeSpan timeout)
        => waitForAsync(sagaType, tenantId, true, count, timeout);

    private async Task<SagaCount> waitForAsync(string sagaType, string? tenantId, bool matchTenant, long count,
        TimeSpan timeout)
    {
        using var cancellation = new CancellationTokenSource(timeout);
        while (true)
        {
            var match = Published.SelectMany(x => x.Counts)
                .LastOrDefault(x => x.SagaType == sagaType && x.Count == count &&
                                    (!matchTenant || x.TenantId == tenantId));
            if (match != null) return match;

            if (cancellation.IsCancellationRequested)
            {
                var seen = Published.SelectMany(x => x.Counts).Where(x => x.SagaType == sagaType)
                    .Select(x => x.Count.ToString()).Join(", ");
                throw new TimeoutException(
                    $"The saga count sweep never published {count} for {sagaType} within {timeout}. Published so far: [{seen}]");
            }

            await Task.Delay(100.Milliseconds());
        }
    }

    public Task AssumedLeadership() => _inner.AssumedLeadership();
    public Task LostLeadership() => _inner.LostLeadership();
    public Task NodeStarted() => _inner.NodeStarted();
    public Task NodeStopped() => _inner.NodeStopped();
    public Task AgentStarted(Uri agentUri) => _inner.AgentStarted(agentUri);
    public Task AgentStopped(Uri agentUri) => _inner.AgentStopped(agentUri);
    public Task AgentPaused(Uri agentUri, ShardFailure? failure) => _inner.AgentPaused(agentUri, failure);
    public Task AgentReleased(Uri agentUri, ShardFailure? failure) => _inner.AgentReleased(agentUri, failure);

    public Task AgentStartFailed(Uri agentUri, ShardStartFailureReason reason, Exception exception)
        => _inner.AgentStartFailed(agentUri, reason, exception);

    public Task NoLiveNodeRunsMessaging() => _inner.NoLiveNodeRunsMessaging();
    public Task AssignmentsChanged(AssignmentGrid grid, AgentCommands commands) => _inner.AssignmentsChanged(grid, commands);
    public Task StaleNodes(IReadOnlyList<WolverineNode> staleNodes) => _inner.StaleNodes(staleNodes);
    public Task RuntimeIsFullyStarted() => _inner.RuntimeIsFullyStarted();
    public void EndpointAdded(Endpoint endpoint) => _inner.EndpointAdded(endpoint);
    public void MessageRouted(Type messageType, IMessageRouter router) => _inner.MessageRouted(messageType, router);
    public Task BackPressureTriggered(Endpoint endpoint, IListeningAgent agent) => _inner.BackPressureTriggered(endpoint, agent);
    public Task BackPressureLifted(Endpoint endpoint) => _inner.BackPressureLifted(endpoint);
    public Task ListenerLatched(Endpoint endpoint) => _inner.ListenerLatched(endpoint);

    public Task CircuitBreakerTripped(Endpoint endpoint, CircuitBreakerOptions options)
        => _inner.CircuitBreakerTripped(endpoint, options);

    public Task CircuitBreakerReset(Endpoint endpoint) => _inner.CircuitBreakerReset(endpoint);

    public Task CircuitBreakerReset(Endpoint endpoint, CircuitBreakerResetReason reason)
        => _inner.CircuitBreakerReset(endpoint, reason);

    public Task ListenerPaused(Endpoint endpoint, TimeSpan pauseTime, Exception? exception)
        => _inner.ListenerPaused(endpoint, pauseTime, exception);

    public Task ListenerResumed(Endpoint endpoint) => _inner.ListenerResumed(endpoint);
    public void PersistedCounts(Uri storeUri, PersistedCounts counts) => _inner.PersistedCounts(storeUri, counts);
    public void MessageHandlingMetricsExported(MessageHandlingMetrics metrics) => _inner.MessageHandlingMetricsExported(metrics);

    public void MessageCausedBy(string incomingMessageType, string outgoingMessageType, string handlerType, string? endpointUri)
        => _inner.MessageCausedBy(incomingMessageType, outgoingMessageType, handlerType, endpointUri);

    public void EventsAppended(IReadOnlyList<IEvent> events) => _inner.EventsAppended(events);
    public void ConnectionBudget(ConnectionBudgetSnapshot snapshot) => _inner.ConnectionBudget(snapshot);
}
