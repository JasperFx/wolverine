using JasperFx.Descriptors;
using JasperFx.Documents;
using JasperFx.Core.Reflection;
using Wolverine.Configuration.Capabilities;
using Microsoft.Extensions.Logging;
using Wolverine.Runtime;

namespace Wolverine.Persistence.Sagas;

/// <summary>
/// Internal fan-out implementation of <see cref="ISagaStoreDiagnostics"/>
/// used when a Wolverine host registers more than one saga storage —
/// e.g. Marten for one set of saga types and EF Core for another.
/// Routes <see cref="ReadSagaAsync(string, object, CancellationToken)"/> and
/// <see cref="ListSagaInstancesAsync"/> to whichever child storage owns
/// the requested saga type, and concatenates
/// <see cref="GetRegisteredSagasAsync"/> across all children so the
/// caller sees one unified saga catalog. When no child owns the
/// requested type, read returns <c>null</c> and list returns empty —
/// the same contract a single child uses for unknown types.
/// </summary>
/// <remarks>
/// The (saga-type-name → child) routing table is built lazily on first
/// access by walking each child's
/// <see cref="ISagaStoreDiagnostics.GetRegisteredSagasAsync"/>, then
/// cached for the lifetime of this aggregator. If two children claim
/// the same saga-type name (a misconfiguration), the first registered
/// wins — Wolverine's saga handler routing is single-storage-per-type
/// at runtime, so any duplication here points at a duplicate
/// <c>IPersistenceFrameProvider</c> registration upstream.
/// </remarks>
internal sealed class AggregateSagaStoreDiagnostics : ISagaStoreDiagnostics, ISagaIdleDiagnostics, ISagaHistoryDiagnostics,
    ISagaKnownTenants, IDisposable
{
    private readonly IReadOnlyList<ISagaStoreDiagnostics> _children;
    private readonly SemaphoreSlim _routeLock = new(1, 1);
    private Dictionary<string, ISagaStoreDiagnostics>? _routes;

    private readonly IWolverineRuntime? _runtime;

    public AggregateSagaStoreDiagnostics(IEnumerable<ISagaStoreDiagnostics> children, IWolverineRuntime? runtime = null)
    {
        _children = children.Where(c => c is not AggregateSagaStoreDiagnostics).ToArray();
        _runtime = runtime;
    }

    public async Task<IReadOnlyList<SagaDescriptor>> GetRegisteredSagasAsync(CancellationToken ct)
    {
        if (_children.Count == 0) return Array.Empty<SagaDescriptor>();

        var all = new List<SagaDescriptor>();
        foreach (var child in _children)
        {
            var descriptors = await child.GetRegisteredSagasAsync(ct).ConfigureAwait(false);
            all.AddRange(descriptors);
        }

        // GH-5665: a document saga that records its message history keeps it in the message store, whatever its storage
        if (_runtime != null)
        {
            foreach (var descriptor in all)
            {
                if (descriptor.SupportsHistory) continue;
                if (messageHistorySagaType(descriptor.StateType.FullName) is { } sagaType)
                {
                    SagaHistory.Describe(_runtime, descriptor, sagaType);
                }
            }
        }

        return all;
    }

    /// <summary>
    /// GH-5665. The saga type named <paramref name="sagaTypeName" /> (full name or short name), when it keeps a message
    /// history in the message store
    /// </summary>
    private Type? messageHistorySagaType(string sagaTypeName)
    {
        if (_runtime == null) return null;

        var sagaType = _runtime.Options.HandlerGraph.SagaChains()
            .Select(x => x.SagaType)
            .FirstOrDefault(x => x.FullName == sagaTypeName || x.Name == sagaTypeName);

        return sagaType != null && SagaHistory.KeepsMessageHistory(_runtime, sagaType) ? sagaType : null;
    }

    public async Task<SagaInstanceState?> ReadSagaAsync(string sagaTypeName, object identity, CancellationToken ct)
    {
        var routes = await ensureRoutesAsync(ct).ConfigureAwait(false);
        return routes.TryGetValue(sagaTypeName, out var child)
            ? await child.ReadSagaAsync(sagaTypeName, identity, ct).ConfigureAwait(false)
            : null;
    }

    public async Task<IReadOnlyList<SagaInstanceState>> ListSagaInstancesAsync(string sagaTypeName, int count, CancellationToken ct)
    {
        var routes = await ensureRoutesAsync(ct).ConfigureAwait(false);
        return routes.TryGetValue(sagaTypeName, out var child)
            ? await child.ListSagaInstancesAsync(sagaTypeName, count, ct).ConfigureAwait(false)
            : Array.Empty<SagaInstanceState>();
    }

    public SagaQueryCapabilities GetQueryCapabilities(string sagaTypeName)
    {
        // Routes are built asynchronously from each child's catalog; the catalogs are synchronous in
        // practice, so ask each child directly and take the first that owns the type.
        foreach (var child in _children)
        {
            var capabilities = child.GetQueryCapabilities(sagaTypeName);
            if (capabilities.CanQuery) return capabilities;
        }

        return SagaQueryCapabilities.None;
    }

    public Task<SagaQueryResult> QuerySagasAsync(string sagaTypeName, DocumentQueryOptions options, CancellationToken ct)
    {
        return QuerySagasAsync(sagaTypeName, options, false, ct);
    }

    public async Task<SagaQueryResult> QuerySagasAsync(string sagaTypeName, DocumentQueryOptions options,
        bool includeCompleted, CancellationToken ct)
    {
        var routes = await ensureRoutesAsync(ct).ConfigureAwait(false);
        if (routes.TryGetValue(sagaTypeName, out var child))
            return await child.QuerySagasAsync(sagaTypeName, options, includeCompleted, ct).ConfigureAwait(false);

        var (pageNumber, pageSize) = SagaQueryCriteria.Page(options);
        return SagaQueryResult.Empty(pageNumber, pageSize);
    }

    // GH-5839: completing a saga from outside its handlers routes to the storage that owns the saga type, through the
    // same routes the reads use

    public bool SupportsSagaCompletion(string sagaTypeName)
    {
        foreach (var child in _children)
        {
            if (child.SupportsSagaCompletion(sagaTypeName)) return true;
        }

        return false;
    }

    public Task<SagaTerminationResult> CompleteSagaAsync(string sagaTypeName, object identity, string reason,
        CancellationToken ct)
    {
        return CompleteSagaAsync(sagaTypeName, identity, reason, null, ct);
    }

    // GH-6336: tenant-aware completion and reads route like the rest, to the storage that owns the saga type

    public bool SupportsSagaCompletion(string sagaTypeName, string? tenantId)
    {
        foreach (var child in _children)
        {
            if (child.SupportsSagaCompletion(sagaTypeName, tenantId)) return true;
        }

        return false;
    }

    public async Task<SagaInstanceState?> ReadSagaAsync(string sagaTypeName, object identity, string? tenantId,
        CancellationToken ct)
    {
        var routes = await ensureRoutesAsync(ct).ConfigureAwait(false);
        return routes.TryGetValue(sagaTypeName, out var child)
            ? await child.ReadSagaAsync(sagaTypeName, identity, tenantId, ct).ConfigureAwait(false)
            : null;
    }

    public async Task<SagaTerminationResult> CompleteSagaAsync(string sagaTypeName, object identity, string reason,
        string? tenantId, CancellationToken ct)
    {
        ArgumentNullException.ThrowIfNull(identity);
        if (string.IsNullOrWhiteSpace(reason))
        {
            throw new ArgumentException("Say why the saga is being completed.", nameof(reason));
        }

        var routes = await ensureRoutesAsync(ct).ConfigureAwait(false);
        if (!routes.TryGetValue(sagaTypeName, out var child))
        {
            throw new NotSupportedException($"No saga storage in this service keeps sagas of type {sagaTypeName}.");
        }

        var tenant = SagaTermination.TenantOf(tenantId);
        var result = tenant == null
            ? await child.CompleteSagaAsync(sagaTypeName, identity, reason, ct).ConfigureAwait(false)
            : await child.CompleteSagaAsync(sagaTypeName, identity, reason, tenant, ct).ConfigureAwait(false);

        if (result.Terminated && _runtime != null)
        {
            _runtime.Logger.LogInformation(
                "Saga {SagaType} with identity {SagaId} (tenant {TenantId}) was completed from outside its handlers ({Outcome}): {Reason}",
                result.SagaTypeName, identity, tenant ?? "default", result.Outcome, reason);
        }

        return result;
    }

    // GH-6426: open saga counts route to the storage that owns the saga type

    public bool SupportsSagaCounts(string sagaTypeName)
    {
        foreach (var child in _children)
        {
            if (child.SupportsSagaCounts(sagaTypeName)) return true;
        }

        return false;
    }

    public async Task<long> CountSagasAsync(string sagaTypeName, string? tenantId, CancellationToken ct)
    {
        var routes = await ensureRoutesAsync(ct).ConfigureAwait(false);
        if (!routes.TryGetValue(sagaTypeName, out var child)) return 0;

        return await child.CountSagasAsync(sagaTypeName, tenantId, ct).ConfigureAwait(false);
    }

    // GH-6534 / GH-6535: the tenants a storage keeps apart without a message database of their own route the same way

    public async Task<IReadOnlyList<string>> KnownTenantsAsync(string sagaTypeName, CancellationToken ct)
    {
        var routes = await ensureRoutesAsync(ct).ConfigureAwait(false);
        return routes.TryGetValue(sagaTypeName, out var child) && child is ISagaKnownTenants known
            ? await known.KnownTenantsAsync(sagaTypeName, ct).ConfigureAwait(false)
            : [];
    }

    // GH-5558: idle diagnostics route like everything else, to the storage that owns the saga type

    public bool SupportsIdleQueries(string sagaTypeName)
    {
        foreach (var child in _children)
        {
            if (child is ISagaIdleDiagnostics idle && idle.SupportsIdleQueries(sagaTypeName)) return true;
        }

        return false;
    }

    public async Task<long> CountIdleSagasAsync(string sagaTypeName, DateTimeOffset modifiedBefore, string? tenantId,
        CancellationToken ct)
    {
        var routes = await ensureRoutesAsync(ct).ConfigureAwait(false);
        if (!routes.TryGetValue(sagaTypeName, out var child)) return 0;

        return await idleFor(child, sagaTypeName).CountIdleSagasAsync(sagaTypeName, modifiedBefore, tenantId, ct)
            .ConfigureAwait(false);
    }

    public async Task<SagaQueryResult> QuerySagasByLastModifiedAsync(string sagaTypeName, SagaLastModifiedRange range,
        DocumentQueryOptions options, CancellationToken ct)
    {
        var routes = await ensureRoutesAsync(ct).ConfigureAwait(false);
        if (!routes.TryGetValue(sagaTypeName, out var child))
        {
            var (pageNumber, pageSize) = SagaQueryCriteria.Page(options);
            return SagaQueryResult.Empty(pageNumber, pageSize);
        }

        return await idleFor(child, sagaTypeName).QuerySagasByLastModifiedAsync(sagaTypeName, range, options, ct)
            .ConfigureAwait(false);
    }

    // GH-5415: history reads route to the storage that owns the saga type, if it keeps history

    // GH-5665: a document saga's message history is read from the message store, whichever storage keeps the saga

    public async Task<SagaHistoryPage> ReadSagaHistoryAsync(string sagaTypeName, object identity,
        SagaHistoryPageRequest page, CancellationToken ct)
    {
        if (messageHistorySagaType(sagaTypeName) is { } sagaType)
        {
            return await SagaHistory.ReadPageAsync(_runtime!, sagaType, identity, page, ct).ConfigureAwait(false);
        }

        return await (await historyFor(sagaTypeName, ct).ConfigureAwait(false))
            .ReadSagaHistoryAsync(sagaTypeName, identity, page, ct).ConfigureAwait(false);
    }

    public async Task<SagaInstanceState?> ReadSagaAtAsync(string sagaTypeName, object identity, long version,
        CancellationToken ct)
    {
        refuseMessageLog(sagaTypeName);
        return await (await historyFor(sagaTypeName, ct).ConfigureAwait(false))
            .ReadSagaAtAsync(sagaTypeName, identity, version, ct).ConfigureAwait(false);
    }

    public async Task<SagaInstanceState?> ReadSagaAtAsync(string sagaTypeName, object identity, DateTimeOffset timestamp,
        CancellationToken ct)
    {
        refuseMessageLog(sagaTypeName);
        return await (await historyFor(sagaTypeName, ct).ConfigureAwait(false))
            .ReadSagaAtAsync(sagaTypeName, identity, timestamp, ct).ConfigureAwait(false);
    }

    private void refuseMessageLog(string sagaTypeName)
    {
        if (messageHistorySagaType(sagaTypeName) is { } sagaType)
        {
            throw new NotSupportedException(
                $"{sagaType.FullNameInCode()} records a message history, which holds no saga state, so it cannot be read as it was at a version or a point in time. Only an event-sourced saga's history can.");
        }
    }

    private async Task<ISagaHistoryDiagnostics> historyFor(string sagaTypeName, CancellationToken ct)
    {
        var routes = await ensureRoutesAsync(ct).ConfigureAwait(false);
        if (!routes.TryGetValue(sagaTypeName, out var child))
        {
            throw new NotSupportedException($"No saga storage in this service keeps sagas of type {sagaTypeName}.");
        }

        return child as ISagaHistoryDiagnostics ?? throw new NotSupportedException(
            $"Saga type {sagaTypeName} is stored by {child.GetType().FullName}, which keeps no saga history ({nameof(ISagaHistoryDiagnostics)}).");
    }

    private static ISagaIdleDiagnostics idleFor(ISagaStoreDiagnostics child, string sagaTypeName)
    {
        return child as ISagaIdleDiagnostics ?? throw new NotSupportedException(
            $"Saga type {sagaTypeName} is stored by {child.GetType().FullName}, which does not support idle saga queries ({nameof(ISagaIdleDiagnostics)}).");
    }

    private async Task<Dictionary<string, ISagaStoreDiagnostics>> ensureRoutesAsync(CancellationToken ct)
    {
        if (_routes is not null) return _routes;

        await _routeLock.WaitAsync(ct).ConfigureAwait(false);
        try
        {
            if (_routes is not null) return _routes;

            // Index by FullName (canonical) AND Name (caller-friendly short form)
            // so CritterWatch can route on whichever the user typed.
            var map = new Dictionary<string, ISagaStoreDiagnostics>(StringComparer.Ordinal);
            foreach (var child in _children)
            {
                var descriptors = await child.GetRegisteredSagasAsync(ct).ConfigureAwait(false);
                foreach (var descriptor in descriptors)
                {
                    map.TryAdd(descriptor.StateType.FullName, child);
                    map.TryAdd(descriptor.StateType.Name, child);
                }
            }

            _routes = map;
            return _routes;
        }
        finally
        {
            _routeLock.Release();
        }
    }

    public void Dispose()
    {
        _routeLock.Dispose();
    }
}
