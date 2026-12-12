using System.Diagnostics.CodeAnalysis;
using Marten.Pagination;
using Wolverine.Http.Paging;

namespace Wolverine.Http.Marten;

/// <summary>
///     GH-6281. Pages a Marten query by a <see cref="PageRequest" />
/// </summary>
public static class PageRequestQueryableExtensions
{
    /// <summary>
    ///     Run the query for one page. Returns JasperFx's <see cref="JasperFx.Pagination.IPagedList{T}" />, the paged list
    ///     Polecat and Fisher return too, so an endpoint that takes the <see cref="PageRequest" /> writes the paged
    ///     response envelope and <c>Link</c> headers. Marten's own <c>ToPagedListAsync(pageNumber, pageSize)</c> returns
    ///     <c>Marten.Pagination.IPagedList&lt;T&gt;</c>, which is written as a plain JSON array
    /// </summary>
    [RequiresUnreferencedCode("Executes a Marten LINQ query")]
    [RequiresDynamicCode("Executes a Marten LINQ query")]
    public static async Task<JasperFx.Pagination.IPagedList<T>> ToPagedListAsync<T>(this IQueryable<T> queryable,
        PageRequest page, CancellationToken token = default)
    {
        var marten = await PagedListQueryableExtensions.ToPagedListAsync(queryable, page.Page, page.PageSize, token)
            .ConfigureAwait(false);

        return new JasperFx.Pagination.PagedList<T>(marten.ToArray(), marten.TotalItemCount, page.Page, page.PageSize);
    }
}
