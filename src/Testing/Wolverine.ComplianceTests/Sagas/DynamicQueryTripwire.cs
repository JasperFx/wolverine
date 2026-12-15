using JasperFx.Documents;
using JasperFx.Linq;
using Microsoft.Extensions.DependencyInjection;
using Microsoft.Extensions.Hosting;
using Shouldly;
using Wolverine.Persistence.Sagas;
using Wolverine.Tracking;

namespace Wolverine.ComplianceTests.Sagas;

/// <summary>
///     GH-6596. Everything a monitoring tool or a durability sweep reads from a saga storage without criteria of its own,
///     run where the dynamic query engine is forbidden (<see cref="DynamicQueryTripwire" />): the listing, a default query
///     page, the count, the idle queries and the retention sweep. None of them may need the <c>JasperFx.DynamicLinq</c>
///     package.
/// </summary>
public static class SagaReadsWithoutDynamicQueries
{
    /// <summary>
    ///     Runs every default read of <paramref name="sagaType" /> on <paramref name="host" /> with the engine forbidden,
    ///     asserts none reached it, and returns the default query's page: ordered by identity.
    /// </summary>
    public static async Task<SagaQueryResult> ReadAsync(IHost host, Type sagaType)
    {
        var name = sagaType.FullName!;
        var sagas = host.GetRuntime().SagaStorage;

        using var scope = DynamicQueryTripwire.Forbid();

        var listed = await sagas.ListSagaInstancesAsync(name, 50, CancellationToken.None);
        var page = await sagas.QuerySagasAsync(name, new DocumentQueryOptions(1, SagaQueryCriteria.MaxPageSize),
            CancellationToken.None);
        page.Instances.Count.ShouldBeGreaterThanOrEqualTo(listed.Count);

        // Only that the count runs: what it includes is each storage's own business (CosmosDB's shared container holds
        // documents a listing shows and an open-saga count leaves out)
        if (sagas.SupportsSagaCounts(name))
        {
            (await sagas.CountSagasAsync(name, null, CancellationToken.None)).ShouldBeGreaterThanOrEqualTo(0);
        }

        if (sagas is ISagaIdleDiagnostics idle && idle.SupportsIdleQueries(name))
        {
            var future = DateTimeOffset.UtcNow.AddDays(1);
            await idle.CountIdleSagasAsync(name, future, null, CancellationToken.None);
            await idle.QuerySagasByLastModifiedAsync(name, new SagaLastModifiedRange(ModifiedBefore: future),
                new DocumentQueryOptions(1, 50), CancellationToken.None);
        }

        // Deletes nothing (nothing completed fifty years ago), but runs each sweeper's query
        foreach (var sweeper in host.Services.GetServices<ISagaStoreDiagnostics>().OfType<ISagaRetentionSweeper>()
                     .Where(x => x.SagaTypesForRetention().Contains(sagaType)))
        {
            await sweeper.DeleteCompletedSagasAsync(sagaType, DateTimeOffset.UtcNow.AddYears(-50), CancellationToken.None);
        }

        scope.Reached.ShouldBeEmpty();
        return page;
    }
}

/// <summary>
///     GH-6596. Proves a code path never reaches the dynamic query engine (the <c>JasperFx.DynamicLinq</c> package) in a
///     test process that deploys it, as an application without the package would need.
/// </summary>
/// <remarks>
///     <para>
///     JasperFx finds the engine once per process and has no public way to forget it, so a suite that also tests saga
///     filters cannot take the package away for one test. Instead this registers, once, an engine that hands every call to
///     the engine JasperFx found, except inside <see cref="Forbid" />, where a call fails with the refusal JasperFx gives
///     when there is no engine. The forbidden scope is an <see cref="AsyncLocal{T}" />, so tests running in parallel with
///     their own filters are untouched.
///     </para>
///     <para>
///     In a process without the package, which has no engine to wrap, nothing is registered: the engine is absent for
///     real there, and <see cref="Forbid" /> only reports whether it was reached.
///     </para>
/// </remarks>
public static class DynamicQueryTripwire
{
    private static readonly AsyncLocal<Scope?> _scope = new();
    private static readonly object _lock = new();
    private static bool _installed;

    /// <summary>
    ///     Until the returned scope is disposed, any use of the dynamic query engine from this async flow fails, and is
    ///     recorded on <see cref="Scope.Reached" />.
    /// </summary>
    public static Scope Forbid()
    {
        install();
        var scope = new Scope();
        _scope.Value = scope;
        return scope;
    }

    private static void install()
    {
        lock (_lock)
        {
            if (_installed) return;

            var found = DynamicQuery.Engine;
            if (found != null && found is not TripwireEngine)
            {
                DynamicQuery.RegisterEngine(new TripwireEngine(found));
            }

            _installed = true;
        }
    }

    public sealed class Scope : IDisposable
    {
        /// <summary>The engine calls made in this scope's flow, each refused.</summary>
        public List<string> Reached { get; } = [];

        public void Dispose()
        {
            if (ReferenceEquals(_scope.Value, this)) _scope.Value = null;
        }
    }

    private sealed class TripwireEngine(IDynamicQueryEngine inner) : IDynamicQueryEngine
    {
        public IQueryable<T> Apply<T>(IQueryable<T> source, DynamicQueryText query, DynamicQueryPolicy policy)
        {
            refuseIfForbidden(query);
            return inner.Apply(source, query, policy);
        }

        public IQueryable Apply(IQueryable source, DynamicQueryText query, DynamicQueryPolicy policy)
        {
            refuseIfForbidden(query);
            return inner.Apply(source, query, policy);
        }

        public void Validate(Type elementType, DynamicQueryText query, DynamicQueryPolicy policy)
        {
            refuseIfForbidden(query);
            inner.Validate(elementType, query, policy);
        }

        private static void refuseIfForbidden(DynamicQueryText query)
        {
            if (_scope.Value is not { } scope) return;

            scope.Reached.Add($"Where: '{query.Where}', OrderBy: '{query.OrderBy}'");
            throw new NotSupportedException(
                $"Dynamic queries are not available: no dynamic query engine is registered. Text predicates and orderings need the {DynamicQuery.EnginePackage} package deployed with the application. (GH-6596 tripwire)");
        }
    }
}
