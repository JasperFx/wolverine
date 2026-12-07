using Microsoft.AspNetCore.Mvc;
using Wolverine.Http;

namespace WolverineWebApi;

// GH-6276: claims, cookies and header collections bound straight to endpoint parameters

public static class ClaimBindingEndpoints
{
    #region sample_from_claim_binding
    [WolverineGet("/binding/claims/me")]
    public static string WhoAmI(
        // The value of the current user's "sub" claim
        [FromClaim("sub")] string? userId,

        // Parsed from the claim, a 400 when it cannot be
        [FromClaim("tenure")] int tenure)
        => $"{userId ?? "anonymous"}:{tenure}";
    #endregion

    [WolverineGet("/binding/claims/guid")]
    public static string ClaimAsGuid([FromClaim("account")] Guid? account)
        => account?.ToString() ?? "none";
}

public static class CookieBindingEndpoints
{
    #region sample_from_cookie_binding
    [WolverineGet("/binding/cookies")]
    public static string ReadCookies(
        // The "session" cookie
        [FromCookie("session")] string? session,

        // The "visits" cookie, parsed, and 1 when there is no such cookie
        [FromCookie("visits")] int visits = 1,

        // Without a name, the parameter name is the cookie name
        [FromCookie] string? theme = null)
        => $"{session ?? "none"}:{visits}:{theme ?? "default"}";
    #endregion
}

public static class HeaderCollectionEndpoints
{
    #region sample_header_collection_binding
    // Every value of the x-tag header, whether the header was sent more than
    // once or as a comma separated list
    [WolverineGet("/binding/headers/tags")]
    public static string Tags([FromHeader(Name = "x-tag")] string[] tags)
        => string.Join("|", tags);

    // Each element parsed like a query string array element
    [WolverineGet("/binding/headers/ids")]
    public static string SumIds([FromHeader(Name = "x-id")] IReadOnlyList<int> ids)
        => ids.Sum().ToString();
    #endregion

    [WolverineGet("/binding/headers/list")]
    public static string ListOfGuids([FromHeader(Name = "x-guid")] List<Guid> guids)
        => guids.Count.ToString();
}
