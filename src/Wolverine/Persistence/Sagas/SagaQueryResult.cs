using JasperFx.Descriptors;
using JasperFx.Documents;

namespace Wolverine.Persistence.Sagas;

/// <summary>
/// One page of saga instances answered by <see cref="ISagaStoreDiagnostics.QuerySagasAsync(string, DocumentQueryOptions, CancellationToken)"/>.
/// </summary>
/// <param name="Instances">The page's instances, in the requested order (by saga identity when none was requested).</param>
/// <param name="TotalCount">How many instances matched the criteria across all pages.</param>
/// <param name="PageNumber">The 1-based page that was read.</param>
/// <param name="PageSize">The page size actually applied, after clamping to <see cref="SagaQueryCriteria.MaxPageSize"/>.</param>
public record SagaQueryResult(IReadOnlyList<SagaInstanceState> Instances, long TotalCount, int PageNumber, int PageSize)
{
    public static SagaQueryResult Empty(int pageNumber, int pageSize) => new([], 0, pageNumber, pageSize);
}

/// <summary>
/// What a saga storage can honour in <see cref="ISagaStoreDiagnostics.QuerySagasAsync(string, DocumentQueryOptions, CancellationToken)"/> for one saga type,
/// so a UI offers only what works.
/// </summary>
/// <param name="CanQuery">Whether <c>QuerySagasAsync</c> answers at all (paging, ordering by identity and a total count).</param>
/// <param name="CanFilter">Whether <c>DocumentQueryOptions.Where</c> is honoured. When false it is refused, never ignored.</param>
/// <param name="CanOrder">Whether <c>DocumentQueryOptions.OrderBy</c> is honoured. When false it is refused, never ignored.</param>
/// <param name="Reason">Why something is unavailable, for display.</param>
public record SagaQueryCapabilities(bool CanQuery, bool CanFilter, bool CanOrder, string? Reason = null)
{
    /// <summary>
    /// GH-6540. Whether <see cref="DocumentQueryOptions.TenantId" /> scopes the query to one tenant's sagas: a tenant's
    /// own database under database-per-tenant storage, or a tenant's rows under conjoined tenancy. When false, a named
    /// tenant is refused with <see cref="DocumentCriteriaNotSupportedException" />, never answered with every tenant's
    /// sagas, so a monitoring tool offers a tenant picker only where this is true.
    /// </summary>
    public bool CanScopeToTenant { get; init; }

    /// <summary>A storage that does not implement <c>QuerySagasAsync</c>, or does not own the saga type.</summary>
    public static SagaQueryCapabilities None { get; } =
        new(false, false, false, "This saga storage does not support querying saga instances.");

    /// <summary>Paging and a count, ordered by identity only: the filter and ordering text are refused.</summary>
    public static SagaQueryCapabilities PagingOnly(string reason) => new(true, false, false, reason);

    /// <summary>Everything: filter, ordering, paging and count.</summary>
    public static SagaQueryCapabilities Full { get; } = new(true, true, true);

    /// <summary>
    /// GH-6596. What a LINQ-backed saga storage honours in this process: everything when the dynamic query engine (the
    /// <c>JasperFx.DynamicLinq</c> package) is available, and otherwise paging and a count ordered by identity, with
    /// the filter and ordering text refused for the reason JasperFx gives, which names the package.
    /// </summary>
    internal static SagaQueryCapabilities ForDynamicQueries()
        => DocumentQueryCriteria.IsAvailable
            ? Full
            : PagingOnly($"Saga filters and orderings are not available: {JasperFx.Linq.DynamicQuery.UnavailableReason}");
}
