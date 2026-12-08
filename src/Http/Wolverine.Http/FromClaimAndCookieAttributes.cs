namespace Wolverine.Http;

/// <summary>
///     GH-6276. Bind an HTTP endpoint parameter to the value of a claim of the current user
///     (<c>HttpContext.User</c>), like <c>[FromClaim("sub")] string userId</c>. A <c>string</c> gets the claim's value
///     as it is; any other type the route and query string binders can parse (numbers, <c>Guid</c>, enums, dates,
///     nullable versions of those, single value wrappers) is parsed from it.
/// </summary>
/// <remarks>
///     A missing claim binds the parameter's default (or its declared C# default value), as a missing query string
///     value does. A claim that is present but cannot be parsed is answered with a 400 <c>ProblemDetails</c>. Claims
///     are not part of the request a client sends, so they are left out of the OpenAPI description.
/// </remarks>
[AttributeUsage(AttributeTargets.Parameter)]
public sealed class FromClaimAttribute : Attribute
{
    public FromClaimAttribute(string claimType)
    {
        if (string.IsNullOrWhiteSpace(claimType))
        {
            throw new ArgumentOutOfRangeException(nameof(claimType), "A claim type is required");
        }

        ClaimType = claimType;
    }

    /// <summary>
    ///     The claim type to read, for example <c>"sub"</c> or <c>ClaimTypes.NameIdentifier</c>
    /// </summary>
    public string ClaimType { get; }
}

/// <summary>
///     GH-6276. Bind an HTTP endpoint parameter to a request cookie, like <c>[FromCookie("session")] string session</c>.
///     A <c>string</c> gets the cookie's value as it is; any other type the route and query string binders can parse
///     is parsed from it. Without a name, the parameter's name is the cookie name.
/// </summary>
/// <remarks>
///     A missing cookie binds the parameter's default (or its declared C# default value), as a missing query string
///     value does. A cookie that is present but cannot be parsed is answered with a 400 <c>ProblemDetails</c>.
/// </remarks>
[AttributeUsage(AttributeTargets.Parameter)]
public sealed class FromCookieAttribute : Attribute
{
    public FromCookieAttribute()
    {
    }

    public FromCookieAttribute(string name)
    {
        Name = name;
    }

    /// <summary>
    ///     The cookie name. Null uses the parameter's name
    /// </summary>
    public string? Name { get; }
}
