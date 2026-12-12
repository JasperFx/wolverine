using System.Text;
using System.Text.Json;
using JasperFx.Pagination;
using Microsoft.AspNetCore.Http;
using Microsoft.AspNetCore.Http.Extensions;
using Microsoft.Extensions.Primitives;

namespace Wolverine.Http.Paging;

/// <summary>
///     GH-6281. The JSON envelope <see cref="PagedListEnvelopeWriter" /> writes for a page of results
/// </summary>
/// <param name="Items">The items on this page</param>
/// <param name="TotalCount">How many items match, across every page</param>
/// <param name="Page">The 1-based page number</param>
/// <param name="PageSize">The number of items on a page</param>
/// <param name="PageCount">How many pages there are</param>
public sealed record PagedResponse<T>(IReadOnlyList<T> Items, long TotalCount, int Page, int PageSize, int PageCount);

/// <summary>
///     GH-6281. Writes the response of an endpoint that takes a <see cref="PageRequest" /> and returns an
///     <c>IPagedList&lt;T&gt;</c>. Replace <see cref="PagingOptions.Writer" /> to write your own format
/// </summary>
public interface IPagedListWriter
{
    /// <summary>
    ///     Write <paramref name="page" /> to the response. The <c>Link</c> headers are already written when
    ///     <see cref="PagingOptions.WriteLinkHeaders" /> is on
    /// </summary>
    Task WriteAsync<T>(HttpContext context, IPagedList<T> page, JsonSerializerOptions jsonOptions);

    /// <summary>
    ///     The type the OpenAPI document describes as the 200 response body for a page of
    ///     <paramref name="elementType" />. <see cref="PagedResponse{T}" /> unless the writer says otherwise
    /// </summary>
    [System.Diagnostics.CodeAnalysis.UnconditionalSuppressMessage("AOT", "IL3050",
        Justification = "OpenAPI description at startup, never on the request path")]
    Type DescribeResponseType(Type elementType) => typeof(PagedResponse<>).MakeGenericType(elementType);
}

/// <summary>
///     GH-6281. The default <see cref="IPagedListWriter" />: a <see cref="PagedResponse{T}" /> as JSON, with the
///     application's JSON settings
/// </summary>
public class PagedListEnvelopeWriter : IPagedListWriter
{
    public Task WriteAsync<T>(HttpContext context, IPagedList<T> page, JsonSerializerOptions jsonOptions)
    {
        var envelope = new PagedResponse<T>(page.ToArray(), page.TotalItemCount, page.PageNumber, page.PageSize,
            page.PageCount);

        return context.Response.WriteAsJsonAsync(envelope, jsonOptions, context.RequestAborted);
    }
}

/// <summary>
///     GH-6281. RFC 8288 <c>Link</c> headers for a page: the request's own URL with <c>page</c> and <c>pageSize</c>
///     set, every other query string value kept
/// </summary>
public static class PageLinks
{
    /// <summary>
    ///     The <c>Link</c> header value for <paramref name="page" />: first and last always, prev and next when there is
    ///     such a page
    /// </summary>
    public static string Build<T>(HttpRequest request, IPagedList<T> page)
    {
        var lastPage = Math.Max(1, page.PageCount);
        var links = new StringBuilder();

        append(links, request, 1, page.PageSize, "first");
        if (page.PageNumber > 1)
        {
            append(links, request, Math.Min(page.PageNumber - 1, lastPage), page.PageSize, "prev");
        }

        if (page.PageNumber < page.PageCount)
        {
            append(links, request, page.PageNumber + 1, page.PageSize, "next");
        }

        append(links, request, lastPage, page.PageSize, "last");

        return links.ToString();
    }

    private static void append(StringBuilder links, HttpRequest request, int pageNumber, int pageSize, string rel)
    {
        var query = new QueryBuilder();
        foreach (var pair in request.Query)
        {
            if (pair.Key.Equals(PageRequest.PageParameter, StringComparison.OrdinalIgnoreCase) ||
                pair.Key.Equals(PageRequest.PageSizeParameter, StringComparison.OrdinalIgnoreCase))
            {
                continue;
            }

            query.Add(pair.Key, (IEnumerable<string>)pair.Value);
        }

        query.Add(PageRequest.PageParameter, pageNumber.ToString());
        query.Add(PageRequest.PageSizeParameter, pageSize.ToString());

        if (links.Length > 0) links.Append(", ");
        links.Append('<').Append(request.PathBase).Append(request.Path).Append(query.ToQueryString()).Append(">; rel=\"")
            .Append(rel).Append('"');
    }
}
