# Content Negotiation

Wolverine supports content negotiation for HTTP endpoints, allowing you to serve different response formats based on the client's `Accept` header. This is done through the `[Writes]` attribute and the `WriteResponse` naming convention.

## Response Content Negotiation

To add content negotiation support for responses, add methods with the `[Writes("content-type")]` attribute to your endpoint class. These methods will be called instead of the default JSON serialization when the client's `Accept` header matches:

<!-- snippet: sample_conneg_write_response -->
<a id='snippet-sample_conneg_write_response'></a>
```cs
/// <summary>
/// Demonstrates content negotiation with [Writes] attribute.
/// Multiple WriteResponse methods handle different content types.
/// </summary>
public static class ConnegWriteEndpoints
{
    [WolverineGet("/conneg/write")]
    public static ConnegItem GetItem()
    {
        return new ConnegItem("Widget", 42);
    }

    /// <summary>
    /// Writes the response as plain text when Accept: text/plain
    /// </summary>
    [Writes("text/plain")]
    public static Task WriteResponse(HttpContext context, ConnegItem response)
    {
        context.Response.ContentType = "text/plain";
        return context.Response.WriteAsync($"{response.Name}: {response.Value}");
    }

    /// <summary>
    /// Writes the response as CSV when Accept: text/csv
    /// </summary>
    [Writes("text/csv")]
    public static Task WriteResponseCsv(HttpContext context, ConnegItem response)
    {
        context.Response.ContentType = "text/csv";
        return context.Response.WriteAsync($"Name,Value\n{response.Name},{response.Value}");
    }
}
```
<sup><a href='https://github.com/JasperFx/wolverine/blob/main/src/Http/WolverineWebApi/ConnegEndpoints.cs#L10-L44' title='Snippet source file'>snippet source</a> | <a href='#snippet-sample_conneg_write_response' title='Start of snippet'>anchor</a></sup>
<!-- endSnippet -->

Key points:
- Methods must have the `[Writes("content-type")]` attribute to specify which content type they handle
- The method name can be anything -- it's the `[Writes]` attribute that matters
- Methods receive the `HttpContext` and the response resource as parameters
- Methods can be sync (`void`) or async (`Task`)
- Multiple `[Writes]` methods can coexist on the same class for different content types

## Loose vs Strict Mode

By default, content negotiation uses **Loose** mode: if no `[Writes]` method matches the client's `Accept` header, Wolverine falls back to JSON serialization. This ensures clients always get a response.

### Strict Mode

Use `[StrictConneg]` to enable **Strict** mode. In strict mode, if no `[Writes]` method matches, Wolverine returns HTTP 406 Not Acceptable:

<!-- snippet: sample_conneg_strict -->
<a id='snippet-sample_conneg_strict'></a>
```cs
/// <summary>
/// Strict content negotiation — returns 406 when Accept header doesn't match
/// </summary>
[StrictConneg]
public static class StrictConnegEndpoints
{
    [WolverineGet("/conneg/strict")]
    public static ConnegItem GetStrictItem()
    {
        return new ConnegItem("StrictWidget", 99);
    }

    [Writes("text/plain")]
    public static Task WriteResponse(HttpContext context, ConnegItem response)
    {
        context.Response.ContentType = "text/plain";
        return context.Response.WriteAsync($"{response.Name}: {response.Value}");
    }
}
```
<sup><a href='https://github.com/JasperFx/wolverine/blob/main/src/Http/WolverineWebApi/ConnegEndpoints.cs#L46-L67' title='Snippet source file'>snippet source</a> | <a href='#snippet-sample_conneg_strict' title='Start of snippet'>anchor</a></sup>
<!-- endSnippet -->

### Global Configuration

You can set the default `ConnegMode` for all endpoints using a policy:

```csharp
app.MapWolverineEndpoints(opts =>
{
    // Set strict mode globally
    opts.ConfigureEndpoints(chain =>
    {
        chain.ConnegMode = ConnegMode.Strict;
    });
});
```

Per-endpoint configuration (via `[StrictConneg]` attribute) overrides the global setting.

## Loose Mode Fallback

In the default **Loose** mode, when no `[Writes]` method matches the `Accept` header, the response falls back to JSON serialization -- exactly the same as an endpoint without any content negotiation:

<!-- snippet: sample_conneg_loose_fallback -->
<a id='snippet-sample_conneg_loose_fallback'></a>
```cs
/// <summary>
/// Loose content negotiation (default) — falls back to JSON when no match
/// </summary>
public static class LooseConnegEndpoints
{
    [WolverineGet("/conneg/loose")]
    public static ConnegItem GetLooseItem()
    {
        return new ConnegItem("LooseWidget", 77);
    }

    [Writes("text/plain")]
    public static Task WriteResponse(HttpContext context, ConnegItem response)
    {
        context.Response.ContentType = "text/plain";
        return context.Response.WriteAsync($"{response.Name}: {response.Value}");
    }
}
```
<sup><a href='https://github.com/JasperFx/wolverine/blob/main/src/Http/WolverineWebApi/ConnegEndpoints.cs#L69-L89' title='Snippet source file'>snippet source</a> | <a href='#snippet-sample_conneg_loose_fallback' title='Start of snippet'>anchor</a></sup>
<!-- endSnippet -->

## How It Works

At code generation time, Wolverine generates branching code that checks the `Accept` header and dispatches to the correct writer:

```csharp
// Generated code (simplified)
var acceptHeader = httpContext.Request.Headers.Accept.ToString();

if (acceptHeader.Contains("text/plain"))
{
    httpContext.Response.ContentType = "text/plain";
    await ConnegWriteEndpoints.WriteResponse(httpContext, item_response);
}
else if (acceptHeader.Contains("text/csv"))
{
    httpContext.Response.ContentType = "text/csv";
    await ConnegWriteEndpoints.WriteResponseCsv(httpContext, item_response);
}
else
{
    // Loose: fallback to JSON
    await WriteJsonAsync(httpContext, item_response);
    // Strict: httpContext.Response.StatusCode = 406;
}
```

This means there is **zero runtime reflection** -- the content type dispatching is compiled at startup.

## Request Content Type Negotiation

For request-side content negotiation (dispatching based on `Content-Type` header), use the existing `[AcceptsContentType]` attribute to create separate endpoint methods for different request formats:

```csharp
public static class RequestConnegEndpoints
{
    [WolverinePost("/items"), AcceptsContentType("application/vnd.item.v1+json")]
    public static ItemCreated CreateV1(CreateItemV1 command)
    {
        return new ItemCreated(command.Name, "v1");
    }

    [WolverinePost("/items"), AcceptsContentType("application/vnd.item.v2+json")]
    public static ItemCreated CreateV2(CreateItemV2 command)
    {
        return new ItemCreated(command.Name, "v2");
    }
}
```

This allows the same route and HTTP method to handle different request body formats.

A request whose `Content-Type` none of the endpoints on the route declares gets a `415 Unsupported Media Type`.
That includes a request that sends **no** `Content-Type` header at all, which returned a `404` before Wolverine
6.23 -- the route exists, so a media-type status is the honest answer. Matching compares only the media type, so
parameters such as `charset=utf-8` do not defeat it, but it is otherwise exact: `application/json` does **not**
match a declared `application/vnd.item.v1+json`, and a wildcard in the attribute never matches anything.

## RFC 9110 Content Negotiation <Badge type="tip" text="7.0" />

<!-- Jeremy to review -->

The matching described above is a substring test on the `Accept` header, and `[Reads]` methods are ignored. That does
not honour quality values (`q=`), wildcards (`*/*`, `text/*`) or structured suffixes (`application/*+json`), and a
media type that merely contains another one -- `application/json-patch+json` -- is taken for it. Opt an endpoint or
an endpoint class into content negotiation as [RFC 9110](https://www.rfc-editor.org/rfc/rfc9110#name-content-negotiation)
describes it with `[NegotiateMediaTypes]`:

<!-- snippet: sample_negotiate_media_types_writers -->
<a id='snippet-sample_negotiate_media_types_writers'></a>
```cs
[NegotiateMediaTypes]
public static class NegotiatedReportEndpoints
{
    [WolverineGet("/negotiated/report")]
    public static Report Get() => new("Quarterly", 12);

    [Writes("text/plain")]
    public static Task WriteText(HttpContext context, Report report)
        => context.Response.WriteAsync($"{report.Title} ({report.Pages} pages)");

    [Writes("text/csv")]
    public static Task WriteCsv(HttpContext context, Report report)
        => context.Response.WriteAsync($"Title,Pages\n{report.Title},{report.Pages}");
}
```
<sup><a href='https://github.com/JasperFx/wolverine/blob/main/src/Http/WolverineWebApi/MediaTypeNegotiationEndpoints.cs#L10-L25' title='Snippet source file'>snippet source</a> | <a href='#snippet-sample_negotiate_media_types_writers' title='Start of snippet'>anchor</a></sup>
<!-- endSnippet -->

With it:

* Each media type the endpoint can write takes the quality of the most specific `Accept` range that matches it. The
  highest quality above zero wins, `q=0` rules a media type out, and ties go to the order the endpoint offers them:
  JSON first in `Loose` mode, then the `[Writes]` methods in declaration order. A request without `Accept` gets JSON in
  `Loose` mode, the first `[Writes]` method in `Strict` mode.
* A request nothing matches is answered with `406 Not Acceptable` in both modes. `Loose` mode only means JSON is one
  of the choices.
* The writer choice is worked out per request from the parsed header; the media types the endpoint offers are parsed
  once.

<!-- snippet: sample_testing_quality_values -->
<a id='snippet-sample_testing_quality_values'></a>
```cs
[Fact]
public async Task the_highest_quality_wins()
{
    var (_, contentType, body) =
        await getAsync("/negotiated/report", "text/plain;q=0.4, text/csv;q=0.9, application/json;q=0.1");

    contentType.ShouldStartWith("text/csv");
    body.ShouldStartWith("Title,Pages");
}
```
<sup><a href='https://github.com/JasperFx/wolverine/blob/main/src/Http/Wolverine.Http.Tests/media_type_negotiation_6278.cs#L32-L42' title='Snippet source file'>snippet source</a> | <a href='#snippet-sample_testing_quality_values' title='Start of snippet'>anchor</a></sup>
<!-- endSnippet -->

### Reading the request by Content-Type

<!-- Jeremy to review -->

With `[NegotiateMediaTypes]`, `[Reads("content-type")]` methods on the endpoint class read the request body for their
content type. They are static, take the `HttpContext`, and return the request body type (or a `Task` / `ValueTask` of
it). JSON is always read too. A request without a `Content-Type` is read as JSON, and one with a `Content-Type` no
reader reads is a `415 Unsupported Media Type`:

<!-- snippet: sample_negotiate_media_types_readers -->
<a id='snippet-sample_negotiate_media_types_readers'></a>
```cs
[NegotiateMediaTypes]
public static class NegotiatedReportUploadEndpoints
{
    [WolverinePost("/negotiated/report")]
    public static string Post(Report report) => $"{report.Title}:{report.Pages}";

    // Reads a text/csv request body: "Title,Pages" on one line
    [Reads("text/csv")]
    public static async Task<Report> ReadCsv(HttpContext context)
    {
        using var reader = new StreamReader(context.Request.Body);
        var parts = (await reader.ReadToEndAsync()).Trim().Split(',');
        return new Report(parts[0], int.Parse(parts[1]));
    }
}
```
<sup><a href='https://github.com/JasperFx/wolverine/blob/main/src/Http/WolverineWebApi/MediaTypeNegotiationEndpoints.cs#L43-L59' title='Snippet source file'>snippet source</a> | <a href='#snippet-sample_negotiate_media_types_readers' title='Start of snippet'>anchor</a></sup>
<!-- endSnippet -->

<!-- snippet: sample_testing_a_reads_method -->
<a id='snippet-sample_testing_a_reads_method'></a>
```cs
[Fact]
public async Task the_content_type_selects_a_reader()
{
    await Scenario(x =>
    {
        x.Post.Text("Weekly,3").ToUrl("/negotiated/report");
        x.WithRequestHeader("Content-Type", "text/csv");
        x.ContentShouldBe("Weekly:3");
    });

    await Scenario(x =>
    {
        x.Post.Json(new Report("Daily", 1)).ToUrl("/negotiated/report");
        x.ContentShouldBe("Daily:1");
    });
}
```
<sup><a href='https://github.com/JasperFx/wolverine/blob/main/src/Http/Wolverine.Http.Tests/media_type_negotiation_6278.cs#L97-L114' title='Snippet source file'>snippet source</a> | <a href='#snippet-sample_testing_a_reads_method' title='Start of snippet'>anchor</a></sup>
<!-- endSnippet -->

### Turning it on for the application

<!-- Jeremy to review -->

<!-- snippet: sample_negotiate_media_types_option -->
<a id='snippet-sample_negotiate_media_types_option'></a>
```cs
// RFC 9110 content negotiation for every endpoint with [Writes] or [Reads] methods
opts.NegotiateMediaTypes = true;
```
<sup><a href='https://github.com/JasperFx/wolverine/blob/main/src/Http/Wolverine.Http.Tests/media_type_negotiation_6278.cs#L153-L156' title='Snippet source file'>snippet source</a> | <a href='#snippet-sample_negotiate_media_types_option' title='Start of snippet'>anchor</a></sup>
<!-- endSnippet -->

This is opt-in, and not the 7.0 default, because it changes which requests succeed: `Accept: text/html` on a `Loose`
endpoint used to get JSON and now gets a 406, and `[Reads]` methods start being called. Endpoints without `[Writes]` or
`[Reads]` methods are not affected by either the attribute or the option.
