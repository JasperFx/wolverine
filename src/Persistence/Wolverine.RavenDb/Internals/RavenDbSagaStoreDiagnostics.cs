using System.Diagnostics.CodeAnalysis;
using System.Reflection;
using System.Text.Json;
using JasperFx.Core.Reflection;
using JasperFx.Descriptors;
using JasperFx.Documents;
using Raven.Client.Documents;
using Raven.Client.Documents.Operations;
using Raven.Client.Documents.Session;
using Wolverine.Configuration.Capabilities;
using Wolverine.Persistence.Sagas;
using Wolverine.Runtime;

namespace Wolverine.RavenDb.Internals;

/// <summary>
/// RavenDB-backed implementation of <see cref="ISagaStoreDiagnostics"/>.
/// Walks the Wolverine handler graph for every saga state type the
/// <see cref="RavenDbPersistenceFrameProvider"/> can persist, then
/// routes <c>ReadSaga</c> and <c>ListSagaInstances</c> calls through
/// the registered <see cref="IDocumentStore"/> so monitoring tools can
/// surface saga state JSON without reaching into Raven directly.
/// </summary>
/// <remarks>
/// Wolverine's runtime aggregator fans out across every registered
/// <see cref="ISagaStoreDiagnostics"/>, so this provider participates
/// alongside Marten / EF Core / any other saga storage when a host
/// wires more than one. RavenDB sagas use string identifiers
/// regardless of the saga's id member type - see
/// <see cref="RavenDbPersistenceFrameProvider.DetermineSagaIdType"/>.
/// </remarks>
internal sealed class RavenDbSagaStoreDiagnostics : ISagaStoreDiagnostics, ISagaIdleDiagnostics, ISagaRetentionSweeper
{
    private readonly IWolverineRuntime _runtime;
    private readonly IDocumentStore _store;
    private readonly object _gate = new();
    private Dictionary<string, Type>? _sagaIndex;

    public RavenDbSagaStoreDiagnostics(IWolverineRuntime runtime, IDocumentStore store)
    {
        _runtime = runtime;
        _store = store;
    }

    public Task<IReadOnlyList<SagaDescriptor>> GetRegisteredSagasAsync(CancellationToken ct)
    {
        var distinct = sagaIndex().Values.Distinct().ToArray();
        var descriptors = distinct.Select(buildDescriptor).ToArray();
        return Task.FromResult<IReadOnlyList<SagaDescriptor>>(descriptors);
    }

    // session.LoadAsync<TSaga>(string id, ct) is invoked reflectively because
    // sagaType is only known at runtime. The Task<TSaga> return value is
    // unwrapped via Result-property reflection. AOT-clean apps that need
    // saga diagnostics on RavenDb preserve their saga state types via
    // TrimmerRootDescriptor (or use the Wolverine codegen-static path which
    // bakes the typed LoadAsync invocation into source-generated code).
    [UnconditionalSuppressMessage("Trimming", "IL2060",
        Justification = "Generic IAsyncDocumentSession.LoadAsync<TSaga> invoked reflectively; saga types statically rooted via handler discovery. See AOT guide.")]
    [UnconditionalSuppressMessage("AOT", "IL3050",
        Justification = "Generic IAsyncDocumentSession.LoadAsync<TSaga> invoked reflectively; saga types statically rooted via handler discovery. See AOT guide.")]
    [UnconditionalSuppressMessage("Trimming", "IL2075",
        Justification = "task.GetType().GetProperty(\"Result\") on a Task<TSaga>; the closed Task<TSaga> type has Result by construction. See AOT guide.")]
    public async Task<SagaInstanceState?> ReadSagaAsync(string sagaTypeName, object identity, CancellationToken ct)
    {
        if (!sagaIndex().TryGetValue(sagaTypeName, out var sagaType)) return null;

        using var session = _store.OpenAsyncSession();
        var id = identity?.ToString();
        if (id is null) return null;

        // session.LoadAsync<TSaga>(string id, ct) - generic; reflection
        // because the saga type is only known at runtime.
        var loadAsync = typeof(IAsyncDocumentSession)
            .GetMethods()
            .FirstOrDefault(m => m.Name == nameof(IAsyncDocumentSession.LoadAsync)
                                 && m.IsGenericMethodDefinition
                                 && m.GetParameters().Length == 2
                                 && m.GetParameters()[0].ParameterType == typeof(string)
                                 && m.GetParameters()[1].ParameterType == typeof(CancellationToken));
        if (loadAsync is null) return null;

        var task = (Task)loadAsync.MakeGenericMethod(sagaType).Invoke(session, [id, ct])!;
        await task.ConfigureAwait(false);
        var saga = task.GetType().GetProperty("Result")!.GetValue(task);
        if (saga is null) return null;

        return buildInstance(sagaType, identity!, saga);
    }

    public async Task<IReadOnlyList<SagaInstanceState>> ListSagaInstancesAsync(string sagaTypeName, int count, CancellationToken ct)
    {
        if (!sagaIndex().ContainsKey(sagaTypeName) || count <= 0)
            return Array.Empty<SagaInstanceState>();

        // Ordered by document id (the QuerySagasAsync default) so the sample is repeatable.
        var result = await QuerySagasAsync(sagaTypeName, new DocumentQueryOptions(1, count), ct).ConfigureAwait(false);
        return result.Instances;
    }

    public SagaQueryCapabilities GetQueryCapabilities(string sagaTypeName)
        => sagaIndex().ContainsKey(sagaTypeName)
            ? DocumentQueryCriteria.IsAvailable
                ? SagaQueryCapabilities.Full
                : SagaQueryCapabilities.PagingOnly("Saga filters and orderings need runtime code generation, which is unavailable in a Native AOT process.")
            : SagaQueryCapabilities.None;

    public Task<SagaQueryResult> QuerySagasAsync(string sagaTypeName, DocumentQueryOptions options, CancellationToken ct)
    {
        return QuerySagasAsync(sagaTypeName, options, false, ct);
    }

    public async Task<SagaQueryResult> QuerySagasAsync(string sagaTypeName, DocumentQueryOptions options,
        bool includeCompleted, CancellationToken ct)
    {
        var (pageNumber, pageSize) = SagaQueryCriteria.Page(options);
        SagaQueryCriteria.RefuseCriteria(options, GetQueryCapabilities(sagaTypeName));
        if (!sagaIndex().TryGetValue(sagaTypeName, out var sagaType))
            return SagaQueryResult.Empty(pageNumber, pageSize);

        using var session = _store.OpenAsyncSession();
        var helper = typeof(RavenDbSagaStoreDiagnostics)
            .GetMethod(nameof(querySagasAsync), BindingFlags.Instance | BindingFlags.NonPublic)!
            .MakeGenericMethod(sagaType);

        var task = (Task<SagaQueryResult>)helper.Invoke(this,
            [session, sagaType, options, includeCompleted, pageNumber, pageSize, ct])!;
        return await task.ConfigureAwait(false);
    }

    [UnconditionalSuppressMessage("AOT", "IL3050",
        Justification = "Saga criteria are refused through GetQueryCapabilities when dynamic code is unavailable.")]
    [UnconditionalSuppressMessage("Trimming", "IL2026",
        Justification = "Saga criteria are refused through GetQueryCapabilities when dynamic code is unavailable.")]
    private async Task<SagaQueryResult> querySagasAsync<TSaga>(
        IAsyncDocumentSession session, Type sagaType, DocumentQueryOptions options, bool includeCompleted,
        int pageNumber, int pageSize, CancellationToken ct) where TSaga : class
    {
        // Completion updates must be indexed before applying the open-saga filter.
        var source = SagaCompletionQueries.OpenOnly(
            session.Query<TSaga>().Customize(x => x.WaitForNonStaleResults(NonStaleWait)), includeCompleted);
        var queryable = SagaQueryCriteria.Apply(options, source, "Id");
        try
        {
            var total = await queryable.CountAsync(ct).ConfigureAwait(false);
            var sagas = await queryable.Skip((pageNumber - 1) * pageSize).Take(pageSize).ToListAsync(ct)
                .ConfigureAwait(false);
            var list = new List<SagaInstanceState>(sagas.Count);
            foreach (var saga in sagas)
            {
                var id = session.Advanced.GetDocumentId(saga) ?? extractIdentity(saga, sagaType);
                list.Add(buildInstance(sagaType, id ?? string.Empty, saga));
            }

            return new SagaQueryResult(list, total, pageNumber, pageSize);
        }
        catch (Exception e) when (DocumentQueryCriteria.IsTranslationFailure(e))
        {
            throw options.Untranslatable(e);
        }
    }

    // GH-5839: complete one saga from outside its handlers. The session uses optimistic concurrency, so a saga a handler
    // changed after it was loaded here is refused by its change vector

    public bool SupportsSagaCompletion(string sagaTypeName)
        => sagaIndex().TryGetValue(sagaTypeName, out var sagaType) && sagaType.CanBeCastTo<global::Wolverine.Saga>();

    [UnconditionalSuppressMessage("AOT", "IL3050",
        Justification = "Saga state types are classes rooted by handler discovery, and a generic method closed over a reference type shares canonical code.")]
    public async Task<SagaTerminationResult> CompleteSagaAsync(string sagaTypeName, object identity, string reason,
        CancellationToken ct)
    {
        if (!SupportsSagaCompletion(sagaTypeName))
        {
            throw SagaTermination.NotSupported(sagaTypeName, "RavenDB saga storage");
        }

        var sagaType = sagaIndex()[sagaTypeName];
        var task = (Task<SagaTerminationOutcome>)typeof(RavenDbSagaStoreDiagnostics)
            .GetMethod(nameof(completeAsync), BindingFlags.Static | BindingFlags.NonPublic)!
            .MakeGenericMethod(sagaType)
            .Invoke(null, [_store, identity.ToString()!, SagaTermination.IsRetained(sagaType, _runtime.Options), ct])!;

        var outcome = await task.ConfigureAwait(false);
        return new SagaTerminationResult(sagaType.FullNameInCode(), identity, outcome);
    }

    private static async Task<SagaTerminationOutcome> completeAsync<TSaga>(IDocumentStore store, string id, bool retained,
        CancellationToken ct) where TSaga : global::Wolverine.Saga
    {
        using var session = store.OpenAsyncSession();
        session.Advanced.UseOptimisticConcurrency = true;

        var saga = await session.LoadAsync<TSaga>(id, ct).ConfigureAwait(false);
        if (saga is null) return SagaTerminationOutcome.NotFound;
        if (saga.IsCompleted()) return SagaTerminationOutcome.AlreadyCompleted;

        if (retained)
        {
            SagaTermination.MarkRetainedCompleted(saga);
        }
        else
        {
            session.Delete(saga);
        }

        try
        {
            await session.SaveChangesAsync(ct).ConfigureAwait(false);
        }
        catch (Raven.Client.Exceptions.ConcurrencyException e)
        {
            throw SagaTermination.Concurrency(typeof(TSaga), id, e);
        }

        return retained ? SagaTerminationOutcome.Retained : SagaTerminationOutcome.Deleted;
    }

    // GH-5558: idle saga diagnostics over the LastModified member of the saga document. RavenDB answers queries
    // from an index that catches up after each write, so these wait (bounded) for it: an idle count that missed
    // the last writes would be wrong in exactly the direction an alert cares about

    private static readonly TimeSpan NonStaleWait = TimeSpan.FromSeconds(15);

    private const string TenantRefusal =
        "Idle saga queries on RavenDB read the registered document store's database, not a tenant's.";

    public bool SupportsIdleQueries(string sagaTypeName)
        => sagaIndex().TryGetValue(sagaTypeName, out var sagaType) && sagaType.CanBeCastTo<global::Wolverine.Saga>();

    [UnconditionalSuppressMessage("AOT", "IL3050",
        Justification = "Saga state types are classes rooted by handler discovery, and a generic method closed over a reference type shares canonical code.")]
    public async Task<long> CountIdleSagasAsync(string sagaTypeName, DateTimeOffset modifiedBefore, string? tenantId,
        CancellationToken ct)
    {
        SagaQueryCriteria.RefuseTenant(tenantId, TenantRefusal);
        if (!SupportsIdleQueries(sagaTypeName)) return 0;
        var sagaType = sagaIndex()[sagaTypeName];

        using var session = _store.OpenAsyncSession();
        var task = (Task<long>)typeof(RavenDbSagaStoreDiagnostics)
            .GetMethod(nameof(countIdleAsync), BindingFlags.Static | BindingFlags.NonPublic)!
            .MakeGenericMethod(sagaType)
            .Invoke(null, [session, modifiedBefore.ToUniversalTime(), ct])!;
        return await task.ConfigureAwait(false);
    }

    private static async Task<long> countIdleAsync<TSaga>(IAsyncDocumentSession session, DateTimeOffset modifiedBefore,
        CancellationToken ct) where TSaga : global::Wolverine.Saga
    {
        return await session.Query<TSaga>()
            .Customize(x => x.WaitForNonStaleResults(NonStaleWait))
            .Where(x => x.CompletedAt == null && x.LastModified < modifiedBefore)
            .LongCountAsync(ct).ConfigureAwait(false);
    }

    // GH-6426: an open saga count is a count over the saga's collection. The registered document store reads one
    // database, so a tenant is refused.
    //
    // GH-6429: a count must not create anything in the database, and a RavenDB query on a field creates an auto-index
    // for it. So the count is read from the collection statistics, which the server keeps without any index: a saga type
    // that is not retained deletes its completed sagas, so every document in its collection is open. A retained saga type
    // keeps its completed sagas, so that count is a query on CompletedAt (waiting, bounded, for the index like the idle
    // queries), and only once the collection holds documents. A collection that does not exist yet counts zero

    private const string CountTenantRefusal =
        "Saga counts on RavenDB read the registered document store's database, not a tenant's.";

    public bool SupportsSagaCounts(string sagaTypeName) => sagaIndex().ContainsKey(sagaTypeName);

    [UnconditionalSuppressMessage("AOT", "IL3050",
        Justification = "Saga state types are classes rooted by handler discovery, and a generic method closed over a reference type shares canonical code.")]
    public async Task<long> CountSagasAsync(string sagaTypeName, string? tenantId, CancellationToken ct)
    {
        SagaQueryCriteria.RefuseTenant(tenantId, CountTenantRefusal);
        if (!sagaIndex().TryGetValue(sagaTypeName, out var sagaType)) return 0;

        var statistics = await _store.Maintenance.SendAsync(new GetCollectionStatisticsOperation(), ct)
            .ConfigureAwait(false);
        var collection = _store.Conventions.FindCollectionName(sagaType);
        var stored = statistics.Collections.TryGetValue(collection, out var documents) ? documents : 0;

        if (stored == 0 || !SagaTermination.IsRetained(sagaType, _runtime.Options)) return stored;

        using var session = _store.OpenAsyncSession();
        var task = (Task<long>)typeof(RavenDbSagaStoreDiagnostics)
            .GetMethod(nameof(countOpenAsync), BindingFlags.Static | BindingFlags.NonPublic)!
            .MakeGenericMethod(sagaType)
            .Invoke(null, [session, ct])!;
        return await task.ConfigureAwait(false);
    }

    private static async Task<long> countOpenAsync<TSaga>(IAsyncDocumentSession session, CancellationToken ct)
        where TSaga : class
    {
        return await SagaCompletionQueries.OpenOnly(
                session.Query<TSaga>().Customize(x => x.WaitForNonStaleResults(NonStaleWait)))
            .LongCountAsync(ct).ConfigureAwait(false);
    }

    // GH-5572: retained, completed sagas are found by query and deleted by id, a page at a time. The query waits
    // (bounded) for the index, like the idle queries; deleting by query would need a field predicate in the RQL,
    // which RavenDB refuses on a stale index

    private const int SweepPageSize = 1024;

    public string RetentionStoreName => "RavenDb";

    public IReadOnlyList<Type> SagaTypesForRetention()
        => sagaIndex().Values.Where(x => x.CanBeCastTo<global::Wolverine.Saga>()).Distinct().ToArray();

    [UnconditionalSuppressMessage("AOT", "IL3050",
        Justification = "Saga state types are classes rooted by handler discovery, and a generic method closed over a reference type shares canonical code.")]
    public async Task<long> DeleteCompletedSagasAsync(Type sagaType, DateTimeOffset completedBefore, CancellationToken ct)
    {
        if (!sagaType.CanBeCastTo<global::Wolverine.Saga>() || !sagaIndex().ContainsKey(sagaType.FullName!)) return 0;

        var task = (Task<long>)typeof(RavenDbSagaStoreDiagnostics)
            .GetMethod(nameof(deleteCompletedAsync), BindingFlags.Static | BindingFlags.NonPublic)!
            .MakeGenericMethod(sagaType)
            .Invoke(null, [_store, completedBefore.ToUniversalTime(), ct])!;
        return await task.ConfigureAwait(false);
    }

    private static async Task<long> deleteCompletedAsync<TSaga>(IDocumentStore store, DateTimeOffset completedBefore,
        CancellationToken ct) where TSaga : global::Wolverine.Saga
    {
        long deleted = 0;
        while (!ct.IsCancellationRequested)
        {
            using var session = store.OpenAsyncSession();
            var page = await SagaCompletionQueries
                .CompletedBefore(session.Query<TSaga>().Customize(x => x.WaitForNonStaleResults(NonStaleWait)),
                    completedBefore)
                .Take(SweepPageSize)
                .ToListAsync(ct).ConfigureAwait(false);

            if (page.Count == 0) break;

            foreach (var saga in page) session.Delete(saga);
            await session.SaveChangesAsync(ct).ConfigureAwait(false);
            deleted += page.Count;

            if (page.Count < SweepPageSize) break;
        }

        return deleted;
    }

    [UnconditionalSuppressMessage("AOT", "IL3050",
        Justification = "Saga state types are classes rooted by handler discovery, and a generic method closed over a reference type shares canonical code.")]
    public async Task<SagaQueryResult> QuerySagasByLastModifiedAsync(string sagaTypeName, SagaLastModifiedRange range,
        DocumentQueryOptions options, CancellationToken ct)
    {
        var (tenantId, rest) = SagaQueryCriteria.TakeTenant(options);
        SagaQueryCriteria.RefuseTenant(tenantId, TenantRefusal);

        var (pageNumber, pageSize) = SagaQueryCriteria.Page(rest);
        SagaQueryCriteria.RefuseCriteria(rest, GetQueryCapabilities(sagaTypeName));
        if (!SupportsIdleQueries(sagaTypeName)) return SagaQueryResult.Empty(pageNumber, pageSize);
        var sagaType = sagaIndex()[sagaTypeName];

        using var session = _store.OpenAsyncSession();
        var utc = new SagaLastModifiedRange(range.ModifiedAfter?.ToUniversalTime(), range.ModifiedBefore?.ToUniversalTime());
        var task = (Task<SagaQueryResult>)typeof(RavenDbSagaStoreDiagnostics)
            .GetMethod(nameof(queryByLastModifiedAsync), BindingFlags.Static | BindingFlags.NonPublic)!
            .MakeGenericMethod(sagaType)
            .Invoke(null, [session, sagaType, utc, rest, pageNumber, pageSize, ct])!;
        return await task.ConfigureAwait(false);
    }

    private static async Task<SagaQueryResult> queryByLastModifiedAsync<TSaga>(IAsyncDocumentSession session,
        Type sagaType, SagaLastModifiedRange range, DocumentQueryOptions options, int pageNumber, int pageSize,
        CancellationToken ct) where TSaga : global::Wolverine.Saga
    {
        // GH-5572: a retained, completed saga is not idle
        IQueryable<TSaga> source = SagaCompletionQueries.OpenOnly<TSaga>(
            session.Query<TSaga>().Customize(x => x.WaitForNonStaleResults(NonStaleWait)));
        var queryable = SagaLastModifiedQueries.Order(SagaLastModifiedQueries.Filter(source, range), options, "Id");

        try
        {
            var total = await queryable.LongCountAsync(ct).ConfigureAwait(false);
            var sagas = await queryable.Skip((pageNumber - 1) * pageSize).Take(pageSize).ToListAsync(ct)
                .ConfigureAwait(false);
            var list = new List<SagaInstanceState>(sagas.Count);
            foreach (var saga in sagas)
            {
                var id = session.Advanced.GetDocumentId(saga) ?? extractIdentity(saga, sagaType);
                list.Add(buildInstance(sagaType, id ?? string.Empty, saga));
            }

            return new SagaQueryResult(list, total, pageNumber, pageSize);
        }
        catch (Exception e) when (DocumentQueryCriteria.IsTranslationFailure(e))
        {
            throw options.Untranslatable(e);
        }
    }

    private SagaDescriptor buildDescriptor(Type sagaType)
    {
        return SagaDescriptorBuilder.Build(_runtime.Options.HandlerGraph, sagaType, "RavenDb");
    }

    // JsonSerializer.SerializeToElement(saga, sagaType) over a runtime-resolved
    // saga type. AOT-clean apps that need saga diagnostics on RavenDb supply
    // a JsonSerializerContext covering their saga types (or preserve via
    // TrimmerRootDescriptor). Same chunk D (default JSON serializer) pattern.
    [UnconditionalSuppressMessage("Trimming", "IL2026",
        Justification = "Reflection-based STJ over runtime saga type; AOT consumers supply a JsonSerializerContext for their saga types. See AOT guide.")]
    [UnconditionalSuppressMessage("AOT", "IL3050",
        Justification = "Reflection-based STJ over runtime saga type; AOT consumers supply a JsonSerializerContext for their saga types. See AOT guide.")]
    private static SagaInstanceState buildInstance(Type sagaType, object identity, object saga)
    {
        var stateJson = JsonSerializer.SerializeToElement(saga, sagaType);
        var isCompleted = saga is global::Wolverine.Saga sagaBase && sagaBase.IsCompleted();
        return new SagaInstanceState(
            sagaType.FullNameInCode(),
            identity,
            isCompleted,
            stateJson,
            null);
    }

    // GetProperty("Id") / GetField("Id") on a runtime-resolved saga type when
    // RavenDB's session.Advanced.GetDocumentId fails. Same chunk Q
    // (InMemorySagaPersistor) / chunk P (SagaChain.DetermineSagaIdMember)
    // pattern: saga types are statically rooted via handler discovery.
    [UnconditionalSuppressMessage("Trimming", "IL2070",
        Justification = "GetProperty/GetField(\"Id\") on runtime saga type; saga types statically rooted via handler discovery. See AOT guide.")]
    private static object? extractIdentity(object saga, Type sagaType)
    {
        var idMember = (MemberInfo?)sagaType.GetProperty("Id") ?? sagaType.GetField("Id");
        return idMember switch
        {
            PropertyInfo p => p.GetValue(saga),
            FieldInfo f => f.GetValue(saga),
            _ => null
        };
    }

    private Dictionary<string, Type> sagaIndex()
    {
        if (_sagaIndex is not null) return _sagaIndex;
        lock (_gate)
        {
            if (_sagaIndex is not null) return _sagaIndex;

            var index = new Dictionary<string, Type>(StringComparer.Ordinal);
            var providers = _runtime.Options.CodeGeneration.PersistenceProviders();
            var raven = providers.OfType<RavenDbPersistenceFrameProvider>().FirstOrDefault();
            if (raven is null)
            {
                _sagaIndex = index;
                return index;
            }

            var container = _runtime.Options.HandlerGraph.Container;
            var sagaTypes = _runtime.Options.HandlerGraph.SagaChains() // GH-5133: includes Separated saga chains
                .Select(c => c.SagaType)
                .Distinct();

            foreach (var sagaType in sagaTypes)
            {
                bool canPersist;
                try
                {
                    canPersist = raven.CanPersist(sagaType, container, out _);
                }
                catch
                {
                    canPersist = false;
                }

                if (!canPersist) continue;
                index.TryAdd(sagaType.FullName!, sagaType);
                index.TryAdd(sagaType.Name, sagaType);
            }

            _sagaIndex = index;
            return index;
        }
    }
}
