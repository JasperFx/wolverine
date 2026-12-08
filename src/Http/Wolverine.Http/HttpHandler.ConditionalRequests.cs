using System.Globalization;
using Microsoft.AspNetCore.Http;
using Microsoft.AspNetCore.Mvc;
using Microsoft.Net.Http.Headers;

namespace Wolverine.Http;

public abstract partial class HttpHandler
{
    /// <summary>
    ///     GH-6273. The strong entity tag for a version value, or null for no version
    /// </summary>
    public static string? FormatETag(object? version)
    {
        if (version == null) return null;

        var text = version switch
        {
            IFormattable formattable => formattable.ToString(null, CultureInfo.InvariantCulture),
            _ => version.ToString()
        };

        return string.IsNullOrEmpty(text) ? null : $"\"{text.Replace("\"", string.Empty)}\"";
    }

    /// <summary>
    ///     GH-6273. Write the <c>ETag</c> response header for the resource's version. On a read, answer an
    ///     <c>If-None-Match</c> that matches it with an empty 304 and return true, so the body is not written. Public
    ///     only because generated code calls it.
    /// </summary>
    public static bool WriteETag(HttpContext context, object? version, bool isRead)
    {
        var etag = FormatETag(version);
        if (etag == null) return false;

        context.Response.Headers.ETag = etag;

        if (!isRead) return false;

        var ifNoneMatch = context.Request.Headers.IfNoneMatch;
        if (ifNoneMatch.Count == 0) return false;

        if (!matchesAny(ifNoneMatch, etag, weakComparison: true)) return false;

        context.Response.StatusCode = StatusCodes.Status304NotModified;
        return true;
    }

    /// <summary>
    ///     GH-6273. Check the request's <c>If-Match</c> against the version of the loaded entity. True lets the request
    ///     through. False means a 412 (a mismatch) or a 428 (<paramref name="required" /> and no <c>If-Match</c>) has
    ///     already been written. Public only because generated code calls it.
    /// </summary>
    public static async ValueTask<bool> CheckIfMatchAsync(HttpContext context, object? version, bool required)
    {
        var ifMatch = context.Request.Headers.IfMatch;
        if (ifMatch.Count == 0)
        {
            if (!required) return true;

            await Results.Problem(new ProblemDetails
            {
                Status = StatusCodes.Status428PreconditionRequired,
                Title = "Precondition Required",
                Detail = "This request must carry an If-Match header with the resource's current ETag"
            }).ExecuteAsync(context).ConfigureAwait(false);

            return false;
        }

        var etag = FormatETag(version);

        // "*" matches any current representation of the resource
        if (etag != null && (ifMatch.Any(x => x?.Trim() == "*") || matchesAny(ifMatch, etag, weakComparison: false)))
        {
            return true;
        }

        var problem = new ProblemDetails
        {
            Status = StatusCodes.Status412PreconditionFailed,
            Title = "Precondition Failed",
            Detail = "The resource has changed since the ETag in If-Match was read"
        };

        if (etag != null)
        {
            context.Response.Headers.ETag = etag;
        }

        await Results.Problem(problem).ExecuteAsync(context).ConfigureAwait(false);
        return false;
    }

    private static bool matchesAny(Microsoft.Extensions.Primitives.StringValues header, string etag, bool weakComparison)
    {
        if (!EntityTagHeaderValue.TryParseList(header, out var tags)) return false;

        var current = new EntityTagHeaderValue(etag);
        foreach (var tag in tags)
        {
            if (tag.Equals(EntityTagHeaderValue.Any)) return true;
            if (tag.Compare(current, useStrongComparison: !weakComparison)) return true;
        }

        return false;
    }
}
