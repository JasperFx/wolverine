using System.Globalization;
using Microsoft.AspNetCore.Http;
using Microsoft.AspNetCore.Mvc;

namespace Wolverine.Http.Paging;

/// <summary>
///     GH-6281. The page a caller asked for, bound from the <c>page</c> and <c>pageSize</c> query string values. Take one
///     as an endpoint parameter. A missing <c>page</c> is the first page, and a missing <c>pageSize</c> is the default
///     page size (<see cref="PagingOptions.DefaultPageSize" />, or <see cref="PagingAttribute" /> on the endpoint). A
///     value that is not a number, a page below 1, or a page size below 1 or above the maximum is a 400.
/// </summary>
/// <param name="Page">The 1-based page number</param>
/// <param name="PageSize">The number of items on a page</param>
public sealed record PageRequest(int Page, int PageSize)
{
    /// <summary>
    ///     The query string value for the page number
    /// </summary>
    public const string PageParameter = "page";

    /// <summary>
    ///     The query string value for the page size
    /// </summary>
    public const string PageSizeParameter = "pageSize";

    /// <summary>
    ///     How many items come before this page
    /// </summary>
    public int Skip => (Page - 1) * PageSize;

    /// <summary>
    ///     Bind the page from the query string. Used by the generated code; writes a 400 and returns null for a value
    ///     out of range
    /// </summary>
    public static async Task<PageRequest?> ReadAsync(HttpContext context, int defaultPageSize, int maxPageSize)
    {
        var query = context.Request.Query;

        var page = 1;
        if (query.TryGetValue(PageParameter, out var pageValues) &&
            (!int.TryParse(pageValues.ToString(), NumberStyles.Integer, CultureInfo.InvariantCulture, out page) || page < 1))
        {
            await writeProblemAsync(context, PageParameter, pageValues.ToString(), "a whole number of 1 or more");
            return null;
        }

        var pageSize = defaultPageSize;
        if (query.TryGetValue(PageSizeParameter, out var sizeValues) &&
            (!int.TryParse(sizeValues.ToString(), NumberStyles.Integer, CultureInfo.InvariantCulture, out pageSize) ||
             pageSize < 1 || pageSize > maxPageSize))
        {
            await writeProblemAsync(context, PageSizeParameter, sizeValues.ToString(),
                $"a whole number from 1 to {maxPageSize}");
            return null;
        }

        return new PageRequest(page, pageSize);
    }

    private static Task writeProblemAsync(HttpContext context, string name, string value, string expected)
    {
        var details = new ProblemDetails
        {
            Status = StatusCodes.Status400BadRequest,
            Title = ProblemDetailsConstants.InvalidQueryStringValueTitle,
            Detail = $"Query string parameter '{name}' has the value '{value}', but it must be {expected}"
        };

        details.Extensions[ProblemDetailsConstants.ParameterExtension] = name;
        details.Extensions[ProblemDetailsConstants.ValueExtension] = value;

        return Results.Problem(details).ExecuteAsync(context);
    }
}
