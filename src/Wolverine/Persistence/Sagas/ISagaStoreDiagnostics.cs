using JasperFx.Descriptors;
using JasperFx.Documents;
using Wolverine.Configuration.Capabilities;

namespace Wolverine.Persistence.Sagas;

/// <summary>
/// Operator-facing diagnostic surface for the saga storages
/// registered with this Wolverine application. Mirrors the shape that
/// CritterWatch (and any other monitoring tool) needs to render saga
/// state for an event-store explorer: list the saga types this service
/// knows about, fetch a single saga instance by type-name + identity,
/// and list recent instances for a given saga type. Its one write,
/// <see cref="CompleteSagaAsync(string, object, string, CancellationToken)" /> (GH-5839), ends a single saga instance.
/// </summary>
/// <remarks>
/// One implementation per registered saga storage (Marten, EF Core,
/// RavenDB, …). Wolverine wraps every registered implementation in an
/// internal aggregator and exposes that aggregator through
/// <see cref="Wolverine.Runtime.IWolverineRuntime.SagaStorage"/> so
/// callers always see one unified view, even when a host registers
/// multiple saga storages for different saga types.
/// </remarks>
public interface ISagaStoreDiagnostics
{
    /// <summary>
    /// Every saga type this storage knows about, with full per-message
    /// role classification + cascading PublishedTypes + a storage-provider
    /// tag (e.g. <c>Marten</c>, <c>EntityFrameworkCore</c>) used by
    /// monitoring tools to group sagas by their backing store.
    /// </summary>
    /// <param name="ct">Token to cancel the diagnostic call.</param>
    Task<IReadOnlyList<SagaDescriptor>> GetRegisteredSagasAsync(CancellationToken ct);

    /// <summary>
    /// Load a single saga instance by its type name and identity. Returns
    /// <c>null</c> when the saga type isn't owned by this storage, or
    /// when no instance with that identity exists.
    /// </summary>
    /// <param name="sagaTypeName">
    /// The saga type's full name in code (matches
    /// <see cref="SagaDescriptor.StateType"/>'s <c>Name</c>).
    /// </param>
    /// <param name="identity">
    /// The saga identity. Wolverine boxes whatever the saga's id member
    /// returns — Guid, int, long, string, or a strong-typed id — and the
    /// implementation is expected to coerce as needed.
    /// </param>
    /// <param name="ct">Token to cancel the diagnostic call.</param>
    Task<SagaInstanceState?> ReadSagaAsync(string sagaTypeName, object identity, CancellationToken ct);

    /// <summary>
    /// Return up to <paramref name="count"/> saga instances of
    /// type <paramref name="sagaTypeName"/> that have not completed, ordered by saga identity
    /// ascending, as the store itself compares the key, so the same call returns the same instances. This is a
    /// bounded peek for monitoring UIs, never an unbounded scan, and it
    /// says nothing about recency: use <see cref="QuerySagasAsync(string, DocumentQueryOptions, CancellationToken)"/> to
    /// filter, order by a saga member, page and count. Returns an empty list when this storage does not
    /// own the requested saga type.
    /// </summary>
    /// <param name="sagaTypeName">The saga type's full name in code.</param>
    /// <param name="count">Maximum instances to return. Implementations
    /// may clamp to a sensible upper bound to protect the store.</param>
    /// <param name="ct">Token to cancel the diagnostic call.</param>
    Task<IReadOnlyList<SagaInstanceState>> ListSagaInstancesAsync(string sagaTypeName, int count, CancellationToken ct);

    /// <summary>
    /// What <see cref="QuerySagasAsync(string, DocumentQueryOptions, CancellationToken)"/> can honour for <paramref name="sagaTypeName"/> on this
    /// storage, so a UI offers only what works. The default says nothing is supported, which is what a
    /// storage written before querying existed does.
    /// </summary>
    SagaQueryCapabilities GetQueryCapabilities(string sagaTypeName) => SagaQueryCapabilities.None;

    /// <summary>
    /// Query instances of <paramref name="sagaTypeName"/>: a filter and ordering over the saga's own
    /// members (<see cref="DocumentQueryOptions.Where"/> / <see cref="DocumentQueryOptions.OrderBy"/>, as
    /// Dynamic LINQ text), a page, and the total count. Ordered by saga identity when no ordering is given.
    /// The page size is clamped to <see cref="SagaQueryCriteria.MaxPageSize"/>. Retained, completed sagas are left
    /// out (GH-5572); the overload taking <c>includeCompleted</c> can include them.
    /// </summary>
    /// <remarks>
    /// A storage that cannot honour a criterion throws <see cref="DocumentCriteriaNotSupportedException"/>;
    /// it never returns an unfiltered page. An unknown saga type reads as an empty page. Default-implemented
    /// so that a storage built against an older Wolverine still loads: the default throws
    /// <see cref="NotSupportedException"/>. GH-6514 / GH-6540: <see cref="DocumentQueryOptions.TenantId"/> reads the
    /// tenant's sagas where <see cref="ReadSagaAsync(string, object, string?, CancellationToken)"/> reads them, on every
    /// storage that can scope to a tenant (<see cref="SagaQueryCapabilities.CanScopeToTenant"/>): the document stores
    /// (Marten, Polecat, Fisher) under database-per-tenant or conjoined tenancy, the lightweight RDBMS tables under
    /// database-per-tenant message storage, and EF Core under Wolverine-managed multi-tenancy. A storage that cannot
    /// scope to a tenant refuses one rather than answer with every tenant's sagas. GH-6539: a document store with no
    /// default tenant refuses a query that names none.
    /// </remarks>
    Task<SagaQueryResult> QuerySagasAsync(string sagaTypeName, DocumentQueryOptions options, CancellationToken ct)
        => throw new NotSupportedException($"{GetType().FullName} does not support querying saga instances.");

    /// <summary>
    /// GH-5572. <see cref="QuerySagasAsync(string, DocumentQueryOptions, CancellationToken)" />, choosing whether
    /// retained, completed sagas (<see cref="Saga.CompletedAt" />) are included. The overload without
    /// <paramref name="includeCompleted" /> leaves them out, as does <see cref="ListSagaInstancesAsync" />; a saga
    /// type that is not retained has no completed instances to include. <see cref="ReadSagaAsync(string, object, CancellationToken)" /> reads a
    /// completed saga by its id either way.
    /// </summary>
    /// <remarks>
    /// Default-implemented so that a storage built against an older Wolverine still loads: it answers without the
    /// completed sagas, and refuses to include them.
    /// </remarks>
    Task<SagaQueryResult> QuerySagasAsync(string sagaTypeName, DocumentQueryOptions options, bool includeCompleted,
        CancellationToken ct)
        => includeCompleted
            ? throw new NotSupportedException($"{GetType().FullName} cannot include completed sagas in a saga query.")
            : QuerySagasAsync(sagaTypeName, options, ct);

    /// <summary>
    /// GH-5839. Whether <see cref="CompleteSagaAsync(string, object, string, CancellationToken)" /> can complete instances of <paramref name="sagaTypeName" /> on
    /// this storage, so a monitoring tool offers the action only where it works. The default says no, which is what a
    /// storage written before completion existed does.
    /// </summary>
    bool SupportsSagaCompletion(string sagaTypeName) => false;

    /// <summary>
    /// GH-5839. Complete one saga instance from outside the saga's own handlers, for an operator ending an instance
    /// that will never finish. The instance is completed as <c>MarkCompleted()</c> would complete it: deleted, or kept
    /// with <see cref="Saga.CompletedAt" /> for a retained saga type (<see cref="RetainWhenCompletedAttribute" />,
    /// GH-5572). An event-sourced saga gets a <see cref="SagaCompleted" /> event carrying <paramref name="reason" />
    /// appended to its stream; its stream is not deleted. No handler of the saga runs, and no <c>NotFound</c> method or
    /// cascading message is involved.
    /// </summary>
    /// <param name="sagaTypeName">The saga type's full name in code, or its short name.</param>
    /// <param name="identity">The saga identity, coerced as <see cref="ReadSagaAsync(string, object, CancellationToken)" /> coerces it.</param>
    /// <param name="reason">Why the saga is being ended. Required. Wolverine logs it, and an event-sourced saga keeps it.</param>
    /// <param name="ct">Token to cancel the call.</param>
    /// <returns>
    /// What was done. An instance that does not exist reads as <see cref="SagaTerminationOutcome.NotFound" />, and one
    /// that had already completed as <see cref="SagaTerminationOutcome.AlreadyCompleted" />; neither changes anything.
    /// </returns>
    /// <exception cref="NotSupportedException">This storage does not keep, or cannot complete, the saga type.</exception>
    /// <exception cref="JasperFx.ConcurrencyException">
    /// The instance changed while it was being completed, where the storage can tell (a
    /// <see cref="SagaConcurrencyException" /> from Wolverine's own checks). Nothing was changed; read it again and retry.
    /// </exception>
    /// <remarks>
    /// Default-implemented so that a storage built against an older Wolverine still loads: the default throws
    /// <see cref="NotSupportedException" />. Like <see cref="ReadSagaAsync(string, object, CancellationToken)" />, it acts on the saga storage's default
    /// tenant or main database.
    /// </remarks>
    Task<SagaTerminationResult> CompleteSagaAsync(string sagaTypeName, object identity, string reason,
        CancellationToken ct)
        => throw new NotSupportedException($"{GetType().FullName} does not support completing saga instances.");

    /// <summary>
    /// GH-6336. Whether <see cref="CompleteSagaAsync(string, object, string, string?, CancellationToken)" /> can complete
    /// instances of <paramref name="sagaTypeName" /> that belong to <paramref name="tenantId" />. A null (or default)
    /// tenant asks the same as <see cref="SupportsSagaCompletion(string)" />. The default says no for any other tenant,
    /// which is what a storage written before tenant-aware completion existed does.
    /// </summary>
    bool SupportsSagaCompletion(string sagaTypeName, string? tenantId)
        => SagaTermination.IsDefaultTenant(tenantId) && SupportsSagaCompletion(sagaTypeName);

    /// <summary>
    /// GH-6336. <see cref="CompleteSagaAsync(string, object, string, CancellationToken)" /> for a saga instance that
    /// belongs to a tenant: the storage completes it where that tenant's sagas are kept, such as a session or a
    /// <c>DbContext</c> for the tenant. A null (or default) tenant completes it as the overload without a tenant does.
    /// </summary>
    /// <remarks>
    /// Default-implemented so that a storage built against an older Wolverine still loads: for any tenant other than
    /// the default, the default throws <see cref="NotSupportedException" />. Ask
    /// <see cref="SupportsSagaCompletion(string, string?)" /> first.
    /// </remarks>
    Task<SagaTerminationResult> CompleteSagaAsync(string sagaTypeName, object identity, string reason,
        string? tenantId, CancellationToken ct)
        => SagaTermination.IsDefaultTenant(tenantId)
            ? CompleteSagaAsync(sagaTypeName, identity, reason, ct)
            : throw new NotSupportedException(
                $"{GetType().FullName} does not support completing a saga instance of tenant '{tenantId}'.");

    /// <summary>
    /// GH-6336. <see cref="ReadSagaAsync(string, object, CancellationToken)" /> for a saga instance that belongs to a
    /// tenant, read from where that tenant's sagas are kept. A null (or default) tenant reads as the overload without
    /// a tenant does.
    /// </summary>
    /// <remarks>
    /// Default-implemented so that a storage built against an older Wolverine still loads: for any tenant other than
    /// the default, the default throws <see cref="NotSupportedException" />.
    /// </remarks>
    Task<SagaInstanceState?> ReadSagaAsync(string sagaTypeName, object identity, string? tenantId,
        CancellationToken ct)
        => SagaTermination.IsDefaultTenant(tenantId)
            ? ReadSagaAsync(sagaTypeName, identity, ct)
            : throw new NotSupportedException(
                $"{GetType().FullName} does not support reading a saga instance of tenant '{tenantId}'.");

    /// <summary>
    /// GH-6426. Whether <see cref="CountSagasAsync(string, string?, CancellationToken)" /> can count the open instances
    /// of <paramref name="sagaTypeName" /> on this storage, so that "cannot count" is never read as zero. The default
    /// says yes wherever <see cref="QuerySagasAsync(string, DocumentQueryOptions, CancellationToken)" /> answers,
    /// because the default count is that query's total.
    /// </summary>
    bool SupportsSagaCounts(string sagaTypeName) => GetQueryCapabilities(sagaTypeName).CanQuery;

    /// <summary>
    /// GH-6426. The number of open instances of <paramref name="sagaTypeName" />: stored and not completed, the same set
    /// <see cref="QuerySagasAsync(string, DocumentQueryOptions, CancellationToken)" /> returns without
    /// <c>includeCompleted</c>. A count in the store, never a load. Zero for a saga type this storage does not own.
    /// Wolverine's durability metrics sweep calls it to publish the <c>wolverine.sagas.open</c> gauge and
    /// <see cref="Wolverine.Runtime.Agents.IWolverineObserver.SagaCounts" />.
    /// </summary>
    /// <param name="sagaTypeName">The saga type's full name in code, or its short name.</param>
    /// <param name="tenantId">
    /// The tenant whose sagas to count, or null for the default tenant. The count is read where that tenant's sagas are
    /// kept, such as the tenant's own database. A storage that cannot scope the count to the tenant throws
    /// <see cref="DocumentCriteriaNotSupportedException" /> rather than count another tenant's sagas.
    /// </param>
    /// <param name="ct">Token to cancel the call.</param>
    /// <exception cref="NotSupportedException">
    /// This storage cannot count the saga type. Ask <see cref="SupportsSagaCounts(string)" /> first.
    /// </exception>
    /// <remarks>
    /// Default-implemented so that a storage built against an older Wolverine still loads: for the default tenant it
    /// reads the total of a one-row <see cref="QuerySagasAsync(string, DocumentQueryOptions, CancellationToken)" />
    /// where that query answers, and otherwise throws <see cref="NotSupportedException" />.
    /// </remarks>
    async Task<long> CountSagasAsync(string sagaTypeName, string? tenantId, CancellationToken ct)
    {
        if (!SagaTermination.IsDefaultTenant(tenantId))
        {
            throw new NotSupportedException(
                $"{GetType().FullName} does not support counting the saga instances of tenant '{tenantId}'.");
        }

        if (!GetQueryCapabilities(sagaTypeName).CanQuery)
        {
            throw new NotSupportedException($"{GetType().FullName} does not support counting saga instances.");
        }

        var page = await QuerySagasAsync(sagaTypeName, new DocumentQueryOptions(1, 1), ct).ConfigureAwait(false);
        return page.TotalCount;
    }
}
