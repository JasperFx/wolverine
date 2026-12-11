using System.Diagnostics.Metrics;
using CoreTests.Runtime;
using JasperFx.Core;
using JasperFx.Descriptors;
using JasperFx.Documents;
using Microsoft.Extensions.Logging.Abstractions;
using NSubstitute;
using Shouldly;
using Wolverine;
using Wolverine.Configuration.Capabilities;
using Wolverine.Logging;
using Wolverine.Persistence;
using Wolverine.Persistence.Durability;
using Wolverine.ComplianceTests.Sagas;
using Wolverine.Persistence.Sagas;
using Xunit;

namespace CoreTests.Persistence;

// GH-6426: the durability metrics sweep counts the open sagas against the main message database, publishes them to the
// wolverine.sagas.open gauge and IWolverineObserver.SagaCounts, and does so at most once per SagaCountPeriod
public class saga_counts_6426
{
    private const string TheServiceName = "saga-svc";

    private readonly MockWolverineRuntime theRuntime = new();
    private readonly CountingSagaStorage theSagas = new();
    private readonly IMessageStore theStore = Substitute.For<IMessageStore>();
    private readonly SagaCountRecordingObserver theObserver;

    public saga_counts_6426()
    {
        theObserver = new SagaCountRecordingObserver(theRuntime.Observer);
        theRuntime.Observer = theObserver;
        theRuntime.Options.ServiceName = TheServiceName;
        theRuntime.SagaStorage = theSagas;

        theStore.Uri.Returns(new Uri("wolverinedb://test/main"));
        theRuntime.Storage = theStore;

        theSagas.Counts[typeof(FirstCountedSaga).FullName!] = 3;
        theSagas.Counts[typeof(SecondCountedSaga).FullName!] = 0;
    }

    private PersistenceMetrics buildMetrics(string? databaseName = "main")
        => new(theRuntime, theRuntime.Options.Durability, databaseName);

    private Task updateAsync(PersistenceMetrics metrics, IMessageStore? store = null)
        => metrics.UpdateSagaCountsAsync(store ?? theStore, NullLogger.Instance, CancellationToken.None);

    private List<(string Name, Dictionary<string, object?> Tags, long Value)> readGauges()
    {
        var captured = new List<(string, Dictionary<string, object?>, long)>();
        using var listener = new MeterListener
        {
            InstrumentPublished = (instrument, l) =>
            {
                if (ReferenceEquals(instrument.Meter, theRuntime.Meter)) l.EnableMeasurementEvents(instrument);
            }
        };

        listener.SetMeasurementEventCallback<long>((instrument, measurement, tags, _) =>
        {
            // GH-6451: measurement tags only; OpenTelemetry does not export Instrument.Tags
            var dict = new Dictionary<string, object?>();
            foreach (var tag in tags) dict[tag.Key] = tag.Value;
            captured.Add((instrument.Name, dict, measurement));
        });

        listener.Start();
        listener.RecordObservableInstruments();
        return captured;
    }

    [Fact]
    public async Task counts_every_countable_saga_type_for_the_main_database_and_hands_them_to_the_observer()
    {
        using var metrics = buildMetrics();
        await updateAsync(metrics);

        var expected = new[]
        {
            new SagaCount(typeof(FirstCountedSaga).FullName!, null, 3),
            new SagaCount(typeof(SecondCountedSaga).FullName!, null, 0)
        };

        metrics.SagaCounts.ShouldBe(expected, ignoreOrder: true);

        var published = theObserver.Published.ShouldHaveSingleItem();
        published.StoreUri.ShouldBe(theStore.Uri);
        published.Counts.ShouldBe(expected, ignoreOrder: true);
    }

    [Fact]
    public async Task a_saga_type_the_storage_cannot_count_is_left_out_rather_than_reported_as_zero()
    {
        theSagas.Uncountable.Add(typeof(SecondCountedSaga).FullName!);

        using var metrics = buildMetrics();
        await updateAsync(metrics);

        metrics.SagaCounts.Select(x => x.SagaType).ShouldBe([typeof(FirstCountedSaga).FullName!]);
    }

    [Fact]
    public async Task a_failing_count_is_left_out_and_does_not_stop_the_others()
    {
        theSagas.Failing.Add(typeof(FirstCountedSaga).FullName!);

        using var metrics = buildMetrics();
        await updateAsync(metrics);

        metrics.SagaCounts.Select(x => x.SagaType).ShouldBe([typeof(SecondCountedSaga).FullName!]);
    }

    [Fact]
    public async Task publishes_the_open_sagas_gauge_per_saga_type_with_the_source_and_database_tags()
    {
        using var metrics = buildMetrics("main_db");
        await updateAsync(metrics);

        var gauges = readGauges().Where(x => x.Name == MetricsConstants.SagasOpen).ToArray();
        gauges.Length.ShouldBe(2);

        var first = gauges.Single(x => Equals(x.Tags[MetricsConstants.SagaTypeKey], typeof(FirstCountedSaga).FullName));
        first.Value.ShouldBe(3);
        first.Tags[MetricsConstants.SourceKey].ShouldBe(TheServiceName);
        first.Tags[MetricsConstants.DatabaseKey].ShouldBe("main_db");

        // The tenant is never a tag
        first.Tags.ContainsKey(MetricsConstants.TenantIdKey).ShouldBeFalse();
    }

    [Fact]
    public void the_gauge_sums_the_tenants_of_a_database()
    {
        using var metrics = buildMetrics();
        metrics.SagaCounts =
        [
            new SagaCount(typeof(FirstCountedSaga).FullName!, "red", 2),
            new SagaCount(typeof(FirstCountedSaga).FullName!, "blue", 5)
        ];

        var gauge = readGauges().Single(x => x.Name == MetricsConstants.SagasOpen);
        gauge.Value.ShouldBe(7);
    }

    [Fact]
    public async Task counts_at_most_once_per_saga_count_period()
    {
        theRuntime.Options.Durability.SagaCountPeriod = 1.Hours();

        using var metrics = buildMetrics();
        await updateAsync(metrics);
        await updateAsync(metrics);
        await updateAsync(metrics);

        theSagas.CountCalls.ShouldBe(2); // two saga types, counted once
        theObserver.Published.Count.ShouldBe(1);
    }

    [Fact]
    public async Task counts_again_once_the_period_has_passed()
    {
        theRuntime.Options.Durability.SagaCountPeriod = 50.Milliseconds();

        using var metrics = buildMetrics();
        await updateAsync(metrics);
        await Task.Delay(100.Milliseconds(), TestContext.Current.CancellationToken);
        await updateAsync(metrics);

        theSagas.CountCalls.ShouldBe(4);
    }

    [Fact]
    public async Task nothing_is_counted_when_saga_counts_are_disabled()
    {
        theRuntime.Options.Durability.SagaCountsEnabled = false;

        using var metrics = buildMetrics();
        await updateAsync(metrics);

        theSagas.CountCalls.ShouldBe(0);
        metrics.SagaCounts.ShouldBeEmpty();
        theObserver.Published.ShouldBeEmpty();
    }

    [Fact]
    public async Task a_database_that_is_not_the_main_one_counts_nothing()
    {
        var ancillary = Substitute.For<IMessageStore>();
        ancillary.Uri.Returns(new Uri("wolverinedb://test/ancillary"));

        using var metrics = buildMetrics("ancillary");
        await updateAsync(metrics, ancillary);

        theSagas.CountCalls.ShouldBe(0);
        metrics.SagaCounts.ShouldBeEmpty();
    }

    [Fact]
    public async Task disposing_the_metrics_stops_reporting_the_database_from_this_node()
    {
        var metrics = buildMetrics();
        await updateAsync(metrics);
        metrics.SagaCounts.ShouldNotBeEmpty();

        metrics.Dispose();

        metrics.SagaCounts.ShouldBeEmpty();
        readGauges().ShouldNotContain(x => x.Name == MetricsConstants.SagasOpen);
    }

    [Fact]
    public void the_saga_count_period_must_be_positive()
    {
        Should.Throw<ArgumentOutOfRangeException>(() =>
        {
            theRuntime.Options.Durability.SagaCountPeriod = TimeSpan.Zero;
        });
    }

    [Fact]
    public async Task the_sweep_counts_sagas_for_the_main_database()
    {
        theRuntime.Options.Durability.UpdateMetricsPeriod = 100.Milliseconds();
        var admin = Substitute.For<IMessageStoreAdmin>();
        admin.FetchCountsAsync().Returns(new PersistedCounts());
        theStore.Admin.Returns(admin);

        using var metrics = buildMetrics();
        using var registration = PersistenceMetricsSweeper.For(theRuntime).Register(theStore, metrics);

        var deadline = DateTimeOffset.UtcNow.AddSeconds(10);
        while (metrics.SagaCounts.Count == 0)
        {
            DateTimeOffset.UtcNow.ShouldBeLessThan(deadline, "timed out waiting for the sweep to count sagas");
            await Task.Delay(25, TestContext.Current.CancellationToken);
        }

        theObserver.Published.ShouldContain(x => x.StoreUri == theStore.Uri);
    }
}

// GH-6426: the default CountSagasAsync, for a storage written before counts existed, reads a one-row query's total
public class default_saga_count_6426
{
    [Fact]
    public async Task the_default_count_is_the_total_of_a_one_row_query()
    {
        ISagaStoreDiagnostics storage = new QueryOnlySagaStorage(42);

        storage.SupportsSagaCounts("Anything").ShouldBeTrue();
        (await storage.CountSagasAsync("Anything", null, CancellationToken.None)).ShouldBe(42);
    }

    [Fact]
    public async Task the_default_count_refuses_a_tenant()
    {
        ISagaStoreDiagnostics storage = new QueryOnlySagaStorage(42);

        await Should.ThrowAsync<NotSupportedException>(() =>
            storage.CountSagasAsync("Anything", "red", CancellationToken.None));
    }

    [Fact]
    public async Task a_storage_that_cannot_query_cannot_count()
    {
        ISagaStoreDiagnostics storage = new NothingSagaStorage();

        storage.SupportsSagaCounts("Anything").ShouldBeFalse();
        await Should.ThrowAsync<NotSupportedException>(() =>
            storage.CountSagasAsync("Anything", null, CancellationToken.None));
    }

    private class NothingSagaStorage : ISagaStoreDiagnostics
    {
        public Task<IReadOnlyList<SagaDescriptor>> GetRegisteredSagasAsync(CancellationToken ct)
            => Task.FromResult<IReadOnlyList<SagaDescriptor>>([]);

        public Task<SagaInstanceState?> ReadSagaAsync(string sagaTypeName, object identity, CancellationToken ct)
            => Task.FromResult<SagaInstanceState?>(null);

        public Task<IReadOnlyList<SagaInstanceState>> ListSagaInstancesAsync(string sagaTypeName, int count,
            CancellationToken ct)
            => Task.FromResult<IReadOnlyList<SagaInstanceState>>([]);
    }

    private class QueryOnlySagaStorage(long total) : NothingSagaStorage, ISagaStoreDiagnostics
    {
        public SagaQueryCapabilities GetQueryCapabilities(string sagaTypeName) => SagaQueryCapabilities.Full;

        public Task<SagaQueryResult> QuerySagasAsync(string sagaTypeName, DocumentQueryOptions options,
            CancellationToken ct)
            => Task.FromResult(new SagaQueryResult([], total, options.PageNumber, options.PageSize));
    }
}

// GH-6426: the runtime's saga storage routes a count to the storage that owns the saga type
public class aggregate_saga_count_routing_6426
{
    [Fact]
    public async Task routes_the_count_to_the_owning_storage_and_counts_zero_for_an_unknown_type()
    {
        var first = new CountingSagaStorage(typeof(FirstCountedSaga));
        first.Counts[typeof(FirstCountedSaga).FullName!] = 3;

        var second = new CountingSagaStorage(typeof(SecondCountedSaga));
        second.Counts[typeof(SecondCountedSaga).FullName!] = 8;

        ISagaStoreDiagnostics aggregate = new AggregateSagaStoreDiagnostics([first, second]);

        (await aggregate.CountSagasAsync(typeof(SecondCountedSaga).FullName!, null, CancellationToken.None))
            .ShouldBe(8);
        (await aggregate.CountSagasAsync(nameof(FirstCountedSaga), null, CancellationToken.None)).ShouldBe(3);
        (await aggregate.CountSagasAsync("Unknown", null, CancellationToken.None)).ShouldBe(0);

        aggregate.SupportsSagaCounts(typeof(SecondCountedSaga).FullName!).ShouldBeTrue();
        aggregate.SupportsSagaCounts("Unknown").ShouldBeFalse();
    }
}

public class FirstCountedSaga : Saga
{
    public Guid Id { get; set; }
}

public class SecondCountedSaga : Saga
{
    public Guid Id { get; set; }
}

internal sealed class CountingSagaStorage : ISagaStoreDiagnostics
{
    private readonly Type[] _sagaTypes;

    public CountingSagaStorage(params Type[] sagaTypes)
    {
        _sagaTypes = sagaTypes.Length == 0 ? [typeof(FirstCountedSaga), typeof(SecondCountedSaga)] : sagaTypes;
    }

    public Dictionary<string, long> Counts { get; } = new();
    public HashSet<string> Uncountable { get; } = new();
    public HashSet<string> Failing { get; } = new();
    public int CountCalls { get; private set; }

    private bool owns(string sagaTypeName)
        => _sagaTypes.Any(x => x.FullName == sagaTypeName || x.Name == sagaTypeName);

    public Task<IReadOnlyList<SagaDescriptor>> GetRegisteredSagasAsync(CancellationToken ct)
        => Task.FromResult<IReadOnlyList<SagaDescriptor>>(_sagaTypes
            .Select(x => new SagaDescriptor(TypeDescriptor.For(x)) { StorageProvider = "Counting" }).ToArray());

    public Task<SagaInstanceState?> ReadSagaAsync(string sagaTypeName, object identity, CancellationToken ct)
        => Task.FromResult<SagaInstanceState?>(null);

    public Task<IReadOnlyList<SagaInstanceState>> ListSagaInstancesAsync(string sagaTypeName, int count,
        CancellationToken ct)
        => Task.FromResult<IReadOnlyList<SagaInstanceState>>([]);

    public bool SupportsSagaCounts(string sagaTypeName) => owns(sagaTypeName) && !Uncountable.Contains(sagaTypeName);

    public Task<long> CountSagasAsync(string sagaTypeName, string? tenantId, CancellationToken ct)
    {
        CountCalls++;
        var fullName = _sagaTypes.Single(x => x.FullName == sagaTypeName || x.Name == sagaTypeName).FullName!;
        if (Failing.Contains(fullName)) throw new InvalidOperationException("The database is down");
        return Task.FromResult(Counts.TryGetValue(fullName, out var count) ? count : 0);
    }
}
