using ImTools;
using Microsoft.AspNetCore.Http;
using Microsoft.Net.Http.Headers;

namespace Wolverine.Http;

public abstract partial class HttpHandler
{
    private static ImHashMap<string, MediaTypeHeaderValue[]> _offeredMediaTypes =
        ImHashMap<string, MediaTypeHeaderValue[]>.Empty;

    // The media types an endpoint can write or read, parsed once per endpoint: the per-request work is parsing the
    // request's own header
    private static MediaTypeHeaderValue[] offeredMediaTypes(string offered)
    {
        if (_offeredMediaTypes.TryFind(offered, out var parsed)) return parsed;

        parsed = offered.Split("|").Select(x => MediaTypeHeaderValue.Parse(x)).ToArray();
        _offeredMediaTypes = _offeredMediaTypes.AddOrUpdate(offered, parsed);
        return parsed;
    }

    /// <summary>
    ///     GH-6278. Pick the response writer for the request's <c>Accept</c> header per RFC 9110: each offered media
    ///     type takes the quality of the most specific range that matches it, the highest quality above zero wins, and
    ///     ties go to the order offered. No <c>Accept</c> header accepts anything. Returns the index into
    ///     <paramref name="offered" /> (<c>|</c> separated), or -1 when nothing is acceptable. Public only because
    ///     generated code calls it.
    /// </summary>
    public static int NegotiateWriter(HttpContext context, string offered)
    {
        var accept = context.Request.Headers.Accept;
        if (accept.Count == 0) return 0;

        if (!MediaTypeHeaderValue.TryParseList(accept, out var ranges) || ranges.Count == 0)
        {
            return -1;
        }

        var candidates = offeredMediaTypes(offered);

        var best = -1;
        var bestQuality = 0.0;
        for (var i = 0; i < candidates.Length; i++)
        {
            var quality = qualityOf(candidates[i], ranges);
            if (quality > bestQuality)
            {
                best = i;
                bestQuality = quality;
            }
        }

        return best;
    }

    private static double qualityOf(MediaTypeHeaderValue candidate, IList<MediaTypeHeaderValue> ranges)
    {
        var specificity = -1;
        var quality = 0.0;

        foreach (var range in ranges)
        {
            if (!candidate.IsSubsetOf(range)) continue;

            var rangeSpecificity = specificityOf(range);
            if (rangeSpecificity <= specificity) continue;

            specificity = rangeSpecificity;
            quality = range.Quality ?? 1.0;
        }

        return quality;
    }

    private static int specificityOf(MediaTypeHeaderValue range)
    {
        if (range.MatchesAllTypes) return 0;
        if (range.MatchesAllSubTypesWithoutSuffix) return 2; // application/*+json
        if (range.MatchesAllSubTypes) return 1;

        // An exact type, more specific with every parameter other than q
        return 3 + range.Parameters.Count(x => !x.Name.Equals("q", StringComparison.OrdinalIgnoreCase));
    }

    /// <summary>
    ///     GH-6278. Pick the request reader for the request's <c>Content-Type</c>: the first offered media type the
    ///     content type falls within. A request without a <c>Content-Type</c> is read by the last one offered, JSON.
    ///     Returns -1 when none reads it. Public only because generated code calls it.
    /// </summary>
    public static int NegotiateReader(HttpContext context, string offered)
    {
        var candidates = offeredMediaTypes(offered);

        var contentType = context.Request.ContentType;
        if (string.IsNullOrEmpty(contentType)) return candidates.Length - 1;

        if (!MediaTypeHeaderValue.TryParse(contentType, out var requested)) return -1;

        for (var i = 0; i < candidates.Length; i++)
        {
            if (requested.IsSubsetOf(candidates[i])) return i;
        }

        return -1;
    }
}
