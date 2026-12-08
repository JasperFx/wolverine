# Claims, Cookies and BindAsync <Badge type="tip" text="7.0" />

<!-- Jeremy to review -->

Besides the route, the query string, headers, forms and the request body, a Wolverine.HTTP endpoint parameter can be
bound from a claim of the current user, from a request cookie, or by a static `BindAsync()` method on the parameter's
type.

## Claims

<!-- Jeremy to review -->

`[FromClaim("claim type")]` binds a parameter to the value of that claim on `HttpContext.User`:

<!-- snippet: sample_from_claim_binding -->
<a id='snippet-sample_from_claim_binding'></a>
```cs
[WolverineGet("/binding/claims/me")]
public static string WhoAmI(
    // The value of the current user's "sub" claim
    [FromClaim("sub")] string? userId,

    // Parsed from the claim, a 400 when it cannot be
    [FromClaim("tenure")] int tenure)
    => $"{userId ?? "anonymous"}:{tenure}";
```
<sup><a href='https://github.com/JasperFx/wolverine/blob/main/src/Http/WolverineWebApi/BindingGapEndpoints.cs#L10-L19' title='Snippet source file'>snippet source</a> | <a href='#snippet-sample_from_claim_binding' title='Start of snippet'>anchor</a></sup>
<!-- endSnippet -->

A `string` gets the claim's value as it is. Any other type Wolverine can parse from the query string (numbers, `Guid`,
enums, dates, booleans and their nullable versions) is parsed from the claim. A missing claim binds the parameter's
default, or its declared C# default value, just like a missing query string value. A claim that is present but cannot
be parsed is answered with a 400 `ProblemDetails`.

A claim is not something the client sends, so it does not appear in the OpenAPI description. Remember that the claim
is only there if the request is authenticated: combine `[FromClaim]` with `[Authorize]` when the endpoint needs it.

## Cookies

<!-- Jeremy to review -->

`[FromCookie]` binds a parameter to a request cookie, by the name you give it or by the parameter's name:

<!-- snippet: sample_from_cookie_binding -->
<a id='snippet-sample_from_cookie_binding'></a>
```cs
[WolverineGet("/binding/cookies")]
public static string ReadCookies(
    // The "session" cookie
    [FromCookie("session")] string? session,

    // The "visits" cookie, parsed, and 1 when there is no such cookie
    [FromCookie("visits")] int visits = 1,

    // Without a name, the parameter name is the cookie name
    [FromCookie] string? theme = null)
    => $"{session ?? "none"}:{visits}:{theme ?? "default"}";
```
<sup><a href='https://github.com/JasperFx/wolverine/blob/main/src/Http/WolverineWebApi/BindingGapEndpoints.cs#L28-L40' title='Snippet source file'>snippet source</a> | <a href='#snippet-sample_from_cookie_binding' title='Start of snippet'>anchor</a></sup>
<!-- endSnippet -->

The same rules apply as for claims: strings as they are, parsed types parsed, a missing cookie binds the default, and
a cookie that cannot be parsed is a 400 `ProblemDetails`. ASP.NET Core's API description has no binding source for
cookies, so cookie parameters are not described in the OpenAPI document yet.

## BindAsync

<!-- Jeremy to review -->

ASP.NET Core Minimal API binds a parameter whose type has a static `BindAsync(HttpContext)` or
`BindAsync(HttpContext, ParameterInfo)` method returning `ValueTask<T?>` by calling that method. Wolverine can do the
same, which gives you an escape hatch for any binding Wolverine does not do on its own:

<!-- snippet: sample_bind_async_parameter_type -->
<a id='snippet-sample_bind_async_parameter_type'></a>
```cs
public record Paging(int Page, int Size)
{
    // The same convention ASP.NET Core Minimal API uses
    public static ValueTask<Paging?> BindAsync(HttpContext context)
    {
        int.TryParse(context.Request.Query["page"], out var page);
        int.TryParse(context.Request.Query["size"], out var size);
        return ValueTask.FromResult<Paging?>(new Paging(page == 0 ? 1 : page, size == 0 ? 10 : size));
    }
}
```
<sup><a href='https://github.com/JasperFx/wolverine/blob/main/src/Http/Wolverine.Http.Tests/binding_gaps_6276.cs#L303-L314' title='Snippet source file'>snippet source</a> | <a href='#snippet-sample_bind_async_parameter_type' title='Start of snippet'>anchor</a></sup>
<!-- endSnippet -->

This is **off by default**, because an existing endpoint may already bind such a type some other way -- most likely as
its JSON body. Turn it on for the application:

<!-- snippet: sample_use_bind_async_for_parameters -->
<a id='snippet-sample_use_bind_async_for_parameters'></a>
```cs
// Bind any parameter whose type has a static BindAsync(HttpContext)
// or BindAsync(HttpContext, ParameterInfo) method by calling it
opts.UseBindAsyncForParameters = true;
```
<sup><a href='https://github.com/JasperFx/wolverine/blob/main/src/Http/Wolverine.Http.Tests/binding_gaps_6276.cs#L222-L226' title='Snippet source file'>snippet source</a> | <a href='#snippet-sample_use_bind_async_for_parameters' title='Start of snippet'>anchor</a></sup>
<!-- endSnippet -->

With it on:

* A parameter with an explicit source -- `[FromBody]`, `[FromServices]`, `[FromQuery]`, `[FromRoute]`,
  `[FromHeader]`, `[FromForm]` or `[FromKeyedServices]` -- keeps that source.
* When the type has both methods, `BindAsync(HttpContext, ParameterInfo)` is used, as in Minimal API.
* A `null` from `BindAsync` for a parameter that cannot be null is a 400 `ProblemDetails`. A nullable parameter binds
  the `null`.
* A type bound by `BindAsync` is not the request body, so the endpoint advertises no request body for it.
