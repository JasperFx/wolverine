using System.Diagnostics;
using System.Diagnostics.Metrics;
using JasperFx.Core;
using Microsoft.Extensions.Logging;
using Wolverine.Logging;
using Wolverine.Persistence.Durability;
using Wolverine.Persistence.Sagas;
using Wolverine.Runtime;
using Wolverine.Runtime.Agents;

namespace Wolverine.Persistence;

public class PersistenceMetrics : IDisposable
{
    private readonly DurabilitySettings _settings;
    private readonly ObservableGauge<int> _incoming;
    private readonly ObservableGauge<int> _outgoing;
    private readonly ObservableGauge<int> _scheduled;
    private readonly ObservableGauge<long> _sagas;
    private readonly KeyValuePair<string, object?>[] _tags;
    private CancellationTokenSource _cancellation;
    private Task _task = null!;
    private readonly IWolverineObserver _observer;
    private readonly IWolverineRuntime _runtime;
    private long? _lastSagaCount;
    private readonly HashSet<string> _failingSagaCounts = new();
    private bool _disposed;

    public PersistenceMetrics(IWolverineRuntime runtime, DurabilitySettings settings, string? databaseName)
    {
        _settings = settings;
        _cancellation = CancellationTokenSource.CreateLinkedTokenSource(settings.Cancellation);
        _observer = runtime.Observer;
        _runtime = runtime;
        var meter = runtime.Meter;

        // GH-3225: tag the queue-depth gauges dimensionally so an external TSDB can slice inbox/outbox/scheduled
        // depth per service ("source") and per database. The database is a dimensional tag rather than a per-database
        // instrument *name* suffix (the old behavior) so a single series can be grouped/filtered by database.
        //
        // GH-6451: the tags go on every Measurement the callbacks return, never on the instrument. Instrument-level
        // tags (the last argument of CreateObservableGauge) end up in Instrument.Tags, which a MeterListener does not
        // see as measurement tags and the OpenTelemetry exporters do not export as series attributes, so the gauges
        // reached a TSDB with no source and no database
        var tags = new List<KeyValuePair<string, object?>>
        {
            new(MetricsConstants.SourceKey, runtime.Options.ServiceName)
        };

        if (databaseName.IsNotEmpty())
        {
            tags.Add(new KeyValuePair<string, object?>(MetricsConstants.DatabaseKey, databaseName));
        }

        _tags = tags.ToArray();

        _incoming = meter.CreateObservableGauge(MetricsConstants.InboxCount,
            () => new Measurement<int>(Counts.Incoming, _tags), MetricsConstants.Messages, "Inbox messages");
        _outgoing = meter.CreateObservableGauge(MetricsConstants.OutboxCount,
            () => new Measurement<int>(Counts.Outgoing, _tags), MetricsConstants.Messages, "Outbox messages");
        _scheduled = meter.CreateObservableGauge(MetricsConstants.ScheduledCount,
            () => new Measurement<int>(Counts.Scheduled, _tags), MetricsConstants.Messages, "Scheduled messages");

        // GH-6426. One measurement per saga type, summed over the tenants counted against this database. The tenant is
        // deliberately not a tag; IWolverineObserver.SagaCounts carries it
        _sagas = meter.CreateObservableGauge(MetricsConstants.SagasOpen, observeSagas, MetricsConstants.Sagas,
            "Open saga instances");
    }

    public PersistedCounts Counts { get; set; } = new();

    /// <summary>
    /// GH-6426. The open saga instances last counted against this database, one per saga type and tenant. Empty until
    /// the first count, and again once the durability agent that owns the database stops here, so that a database that
    /// moved to another node is not reported from this one too.
    /// </summary>
    public IReadOnlyList<SagaCount> SagaCounts { get; set; } = [];

    private IEnumerable<Measurement<long>> observeSagas()
    {
        return SagaCounts
            .GroupBy(x => x.SagaType)
            .Select(group => new Measurement<long>(group.Sum(x => x.Count),
                // GH-6451: source and database ride on each measurement, next to the saga type
                _tags.Append(new KeyValuePair<string, object?>(MetricsConstants.SagaTypeKey, group.Key)).ToArray()))
            .ToArray();
    }

    /// <summary>
    /// GH-6426. Count the open saga instances kept with <paramref name="store" />, if saga counts are enabled and
    /// <see cref="DurabilitySettings.SagaCountPeriod" /> has passed since the last count, then publish them to the
    /// <see cref="MetricsConstants.SagasOpen" /> gauge and <see cref="IWolverineObserver.SagaCounts" />. Called from the
    /// durability metrics sweep right after the envelope counts, so it runs on the node that owns the database's
    /// durability agent and inside the sweep's one-query-at-a-time budget.
    /// </summary>
    internal async Task UpdateSagaCountsAsync(IMessageStore store, ILogger logger, CancellationToken cancellation)
    {
        if (!_settings.SagaCountsEnabled || _disposed) return;

        if (_lastSagaCount.HasValue &&
            Stopwatch.GetElapsedTime(_lastSagaCount.Value) < _settings.SagaCountPeriod)
        {
            return;
        }

        var tenants = SagaCountSweep.TenantsCountedWith(_runtime, store);
        if (tenants.Count == 0) return;

        _lastSagaCount = Stopwatch.GetTimestamp();

        var counts = await SagaCountSweep.CountAsync(_runtime.SagaStorage, tenants, logger, store.Uri,
                _failingSagaCounts, cancellation)
            .ConfigureAwait(false);
        if (counts == null || _disposed) return;

        SagaCounts = counts;
        if (counts.Count == 0) return;

        try
        {
            // Read live, as the sweep reads it for PersistedCounts, so an observer installed after startup hears it
            _runtime.Observer.SagaCounts(store.Uri, counts);
        }
        catch (Exception e)
        {
            // A misbehaving observer must not take down the metrics sweep for every database on the node
            logger.LogError(e, "Error publishing the saga counts for {Store}", store.Uri);
        }
    }

    public void StartPolling(ILogger logger, IMessageStore store)
    {
        _task = Task.Run(async () =>
        {
            using var timer = new PeriodicTimer(_settings.UpdateMetricsPeriod);

            // Read once: Dispose() cancels and then disposes the source, after which its Token property throws
            var token = _cancellation.Token;

            while (!token.IsCancellationRequested)
            {
                try
                {
                    Counts = await store.Admin.FetchCountsAsync();
                    _observer.PersistedCounts(store.Uri, Counts);

                    // GH-6426
                    await UpdateSagaCountsAsync(store, logger, token);
                }
                catch (TaskCanceledException)
                {
                    continue;
                }
                catch (OperationCanceledException)
                {
                    continue;
                }
                catch (Exception e)
                {
                    logger.LogError(e, "Error trying to update the metrics on envelope storage for {Store}", store);
                }
                
                try
                {
                    await timer.WaitForNextTickAsync(token);
                }
                catch (OperationCanceledException)
                {
                    // stopping
                }
            }
        });
    }

    public void Dispose()
    {
        // GH-6426: stop reporting this database's saga counts from here; the node that takes the database over counts them
        _disposed = true;
        SagaCounts = [];

        _cancellation.Cancel();
        _cancellation.Dispose();
        _task?.SafeDispose();
    }
}