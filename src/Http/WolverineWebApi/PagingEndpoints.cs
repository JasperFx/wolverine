using JasperFx.Pagination;
using Marten;
using Wolverine.Http;
using Wolverine.Http.Marten;
using Wolverine.Http.Paging;

namespace WolverineWebApi;

// GH-6281: PageRequest binding and the paged response envelope

public class PagedItem
{
    public Guid Id { get; set; }
    public string Batch { get; set; } = null!;
    public int Number { get; set; }
}

#region sample_paged_endpoint_with_marten
public static class PagedItemEndpoints
{
    // PageRequest is bound from ?page=2&pageSize=10. ToPagedListAsync(page) from
    // Wolverine.Http.Marten returns JasperFx's IPagedList<T>, which Wolverine writes
    // as the paged envelope with Link headers
    [WolverineGet("/paging/items")]
    public static Task<IPagedList<PagedItem>> Get(
        string batch,
        PageRequest page,
        IQuerySession session,
        CancellationToken token)
    {
        return session.Query<PagedItem>()
            .Where(x => x.Batch == batch)
            .OrderBy(x => x.Number)
            .ToPagedListAsync(page, token);
    }
}
#endregion

public static class PagedNumberEndpoints
{
    // 95 numbers, no database
    private static IPagedList<int> pageOf(PageRequest page)
    {
        var all = Enumerable.Range(1, 95).ToArray();
        return new PagedList<int>(all.Skip(page.Skip).Take(page.PageSize).ToArray(), all.Length, page.Page,
            page.PageSize);
    }

    [WolverineGet("/paging/numbers")]
    public static IPagedList<int> Get(PageRequest page) => pageOf(page);

    #region sample_paging_attribute
    // This endpoint's own page sizes
    [Paging(DefaultPageSize = 5, MaxPageSize = 10)]
    [WolverineGet("/paging/numbers/small")]
    public static IPagedList<int> GetSmall(PageRequest page) => pageOf(page);
    #endregion

    // No PageRequest, so the paged list is written as it always was, a JSON array
    [WolverineGet("/paging/numbers/unpaged")]
    public static IPagedList<int> GetUnpaged() => pageOf(new PageRequest(1, 3));
}
