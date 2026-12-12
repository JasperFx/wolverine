# Paging <Badge type="tip" text="7.1" />

Wolverine.Http binds the page a caller asks for from the query string and writes a page of results in a standard
envelope, with RFC 8288 `Link` headers. You don't hand-bind `page` and `pageSize`, clamp them, or invent a response
format for every paged endpoint.

## Asking for a Page

Take a `PageRequest` parameter. Wolverine binds it from `?page=2&pageSize=10`:

* `page` is 1-based. When it's missing, the request gets the first page.
* `pageSize` defaults to `DefaultPageSize`, 20 unless you change it.
* A value that isn't a whole number, a `page` below 1, or a `pageSize` below 1 or above `MaxPageSize` (100 by
  default) is a 400 `ProblemDetails`. That matches the 7.0 rule for bad query string values.

`PageRequest.Skip` is the number of items before the page.

Set the defaults for every endpoint on `WolverineHttpOptions.Paging`:

```csharp
app.MapWolverineEndpoints(opts =>
{
    opts.Paging.DefaultPageSize = 25;
    opts.Paging.MaxPageSize = 200;
});
```

Override them for one endpoint, or every endpoint in a class, with `[Paging]`. A `Configure(HttpChain chain)` method
can set `chain.DefaultPageSize` and `chain.MaxPageSize` too:

<!-- snippet: sample_paging_attribute -->
<a id='snippet-sample_paging_attribute'></a>
```cs
// This endpoint's own page sizes
[Paging(DefaultPageSize = 5, MaxPageSize = 10)]
[WolverineGet("/paging/numbers/small")]
public static IPagedList<int> GetSmall(PageRequest page) => pageOf(page);
```
<sup><a href='https://github.com/JasperFx/wolverine/blob/main/src/Http/WolverineWebApi/PagingEndpoints.cs#L52-L57' title='Snippet source file'>snippet source</a> | <a href='#snippet-sample_paging_attribute' title='Start of snippet'>anchor</a></sup>
<!-- endSnippet -->

## Returning a Page

An endpoint that takes a `PageRequest` and returns an `IPagedList<T>` from `JasperFx.Pagination` gets a paged
response. Polecat's and Fisher's `ToPagedListAsync()` return that type. For Marten, use `ToPagedListAsync(PageRequest)`
from Wolverine.Http.Marten:

<!-- snippet: sample_paged_endpoint_with_marten -->
<a id='snippet-sample_paged_endpoint_with_marten'></a>
```cs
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
```
<sup><a href='https://github.com/JasperFx/wolverine/blob/main/src/Http/WolverineWebApi/PagingEndpoints.cs#L18-L37' title='Snippet source file'>snippet source</a> | <a href='#snippet-sample_paged_endpoint_with_marten' title='Start of snippet'>anchor</a></sup>
<!-- endSnippet -->

The response body is the envelope:

```json
{
  "items": [ ... ],
  "totalCount": 95,
  "page": 2,
  "pageSize": 20,
  "pageCount": 5
}
```

The `Link` header carries the first, prev, next and last pages. Each link is the request's own path and query string,
with `page` and `pageSize` replaced:

```
Link: </orders?status=open&page=1&pageSize=20>; rel="first", </orders?status=open&page=1&pageSize=20>; rel="prev",
      </orders?status=open&page=3&pageSize=20>; rel="next", </orders?status=open&page=5&pageSize=20>; rel="last"
```

`prev` is left out on the first page, and `next` on the last. Turn the header off with
`opts.Paging.WriteLinkHeaders = false`.

::: info
Both a `PageRequest` parameter and an `IPagedList<T>` return type are needed. An endpoint that returns an
`IPagedList<T>` without a `PageRequest` is written as a plain JSON array, as it was before 7.1. So is Marten's own
`Marten.Pagination.IPagedList<T>`, which is a different interface.
:::

## Your Own Format

The envelope comes from one writer, `PagedListEnvelopeWriter`. Replace it to write any format you like:

<!-- snippet: sample_custom_paged_list_writer -->
<a id='snippet-sample_custom_paged_list_writer'></a>
```cs
// Writes the bare items, with the total in a header
public class TotalCountHeaderWriter : IPagedListWriter
{
    public Task WriteAsync<T>(HttpContext context, IPagedList<T> page, JsonSerializerOptions jsonOptions)
    {
        context.Response.Headers["X-Total-Count"] = page.TotalItemCount.ToString();
        return context.Response.WriteAsJsonAsync(page.ToArray(), jsonOptions);
    }

    // What the OpenAPI document describes as the response body
    public Type DescribeResponseType(Type elementType) => elementType.MakeArrayType();
}
```
<sup><a href='https://github.com/JasperFx/wolverine/blob/main/src/Http/Wolverine.Http.Tests/paging_6281.cs#L229-L242' title='Snippet source file'>snippet source</a> | <a href='#snippet-sample_custom_paged_list_writer' title='Start of snippet'>anchor</a></sup>
<!-- endSnippet -->

<!-- snippet: sample_replacing_the_paged_list_writer -->
<a id='snippet-sample_replacing_the_paged_list_writer'></a>
```cs
opts.Paging.DefaultPageSize = 2;
opts.Paging.MaxPageSize = 4;
opts.Paging.Writer = new TotalCountHeaderWriter();
```
<sup><a href='https://github.com/JasperFx/wolverine/blob/main/src/Http/Wolverine.Http.Tests/paging_6281.cs#L209-L213' title='Snippet source file'>snippet source</a> | <a href='#snippet-sample_replacing_the_paged_list_writer' title='Start of snippet'>anchor</a></sup>
<!-- endSnippet -->

The `Link` headers are written before the writer runs, unless `WriteLinkHeaders` is off.

## OpenAPI

A paged endpoint documents optional `page` and `pageSize` query parameters, and describes its 200 response as
`PagedResponse<T>`, or as the type a replaced writer returns from `DescribeResponseType()`.

## Out of Scope

Cursor (keyset) paging isn't included. It needs a sort key for each query.
