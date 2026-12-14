# Conditional Requests <Badge type="tip" text="7.0" />

<!-- Jeremy to review -->

HTTP conditional requests ([RFC 9110](https://www.rfc-editor.org/rfc/rfc9110#name-conditional-requests)) let a
client skip downloading a resource it already has (`If-None-Match`, answered with `304 Not Modified`) and refuse to
overwrite a resource somebody else changed in the meantime (`If-Match`, answered with `412 Precondition Failed`). The
Marten `StreamOne` / `StreamAggregate` responses have done the read half for a while. `[ConditionalRequest]` brings
both halves to any Wolverine.HTTP endpoint, for every store `[Entity]` works with, because all it does is read the
version of the value Wolverine already loaded or the endpoint returned.

## The Version Member

<!-- Jeremy to review -->

The `ETag` is the version of the resource, entity or aggregate, written as a strong entity tag (`"3"`). Wolverine finds
the version member as follows:

1. the property or field named by `[ConditionalRequest(VersionMember = "...")]`
2. else a public property marked with an attribute named `[Version]`, such as Marten's
3. else a public property named `Version`
4. else a public property named `Revision`

Nothing is inferred from what the endpoint does. A Marten aggregate with a `Version` property, or a document using
Marten's numeric revisions, has its version kept for you.

<!-- snippet: sample_versioned_document_for_conditional_requests -->
<a id='snippet-sample_versioned_document_for_conditional_requests'></a>
```cs
public class VersionedNote
{
    public string Id { get; set; } = null!;
    public string Text { get; set; } = null!;

    // The version member, found by its name. A property marked [Version], or
    // one named Revision, works too, or name it with
    // [ConditionalRequest(VersionMember = "...")]
    public int Version { get; set; }
}
```
<sup><a href='https://github.com/JasperFx/wolverine/blob/main/src/Http/WolverineWebApi/ConditionalRequestEndpoints.cs#L11-L22' title='Snippet source file'>snippet source</a> | <a href='#snippet-sample_versioned_document_for_conditional_requests' title='Start of snippet'>anchor</a></sup>
<!-- endSnippet -->

## Reads

<!-- Jeremy to review -->

On a `GET` or `QUERY` endpoint, `[ConditionalRequest]` writes the `ETag` header from the version of the resource the
endpoint returns. A request whose `If-None-Match` matches it (weak comparison, a list of tags, or `*`) is answered with
an empty `304` and the body is not written.

<!-- snippet: sample_conditional_request_read -->
<a id='snippet-sample_conditional_request_read'></a>
```cs
// Writes ETag: "{Version}", and answers a matching If-None-Match with 304
[ConditionalRequest]
[WolverineGet("/conditional/notes/{id}")]
public static VersionedNote Get([Entity] VersionedNote note) => note;
```
<sup><a href='https://github.com/JasperFx/wolverine/blob/main/src/Http/WolverineWebApi/ConditionalRequestEndpoints.cs#L28-L33' title='Snippet source file'>snippet source</a> | <a href='#snippet-sample_conditional_request_read' title='Start of snippet'>anchor</a></sup>
<!-- endSnippet -->

<!-- snippet: sample_testing_if_none_match -->
<a id='snippet-sample_testing_if_none_match'></a>
```cs
[Fact]
public async Task a_matching_if_none_match_is_a_304()
{
    var note = await storeNoteAsync();

    var result = await Scenario(x =>
    {
        x.Get.Url("/conditional/notes/" + note.Id);
        x.WithRequestHeader("If-None-Match", "\"3\"");
        x.StatusCodeShouldBe(304);
    });

    (await result.ReadAsTextAsync()).ShouldBeEmpty();
}
```
<sup><a href='https://github.com/JasperFx/wolverine/blob/main/src/Http/Wolverine.Http.Tests/conditional_requests_6273.cs#L45-L60' title='Snippet source file'>snippet source</a> | <a href='#snippet-sample_testing_if_none_match' title='Start of snippet'>anchor</a></sup>
<!-- endSnippet -->

### Streaming results answer for themselves <Badge type="tip" text="7.2" />

The JSON streaming results of `Marten.AspNetCore`, `Polecat.AspNetCore` and `Fisher.AspNetCore` -- `StreamOne<T>`,
`StreamAggregate<T>` and the rest -- write their own `ETag` and answer a matching `If-None-Match` with their own `304`,
and advertise that `304` in OpenAPI. Wolverine recognizes them by their `EmitETag` property and leaves conditional
requests to them, so `[ConditionalRequest]` on such an endpoint (or `ConditionalRequestsOnAllEndpoints`) is accepted
and adds nothing: no second ETag, and no second `304` in the description. See
[Streaming JSON Responses](/guide/http/marten#streaming-json-responses).

## Writes

<!-- Jeremy to review -->

On any other endpoint, `[ConditionalRequest]` compares the `If-Match` header with the version of the entity or aggregate
the endpoint loads declaratively -- `[Entity]`, `[ReadAggregate]`, `[WriteAggregate]`, `[Aggregate]`, `[Document]` and
the like -- *before the endpoint runs*. A mismatch is a `412` `ProblemDetails` and the endpoint never runs. If the
endpoint returns a resource with a version, its response carries the new `ETag`.

<!-- snippet: sample_conditional_request_write -->
<a id='snippet-sample_conditional_request_write'></a>
```cs
// Compares If-Match with the version of the loaded note before the endpoint
// runs, and answers a mismatch with 412 Precondition Failed
[ConditionalRequest]
[WolverinePut("/conditional/notes/{id}")]
public static (VersionedNote, IMartenOp) Put(EditNote edit, [Entity] VersionedNote note)
{
    note.Text = edit.Text;
    note.Version++;
    return (note, MartenOps.Store(note));
}
```
<sup><a href='https://github.com/JasperFx/wolverine/blob/main/src/Http/WolverineWebApi/ConditionalRequestEndpoints.cs#L35-L46' title='Snippet source file'>snippet source</a> | <a href='#snippet-sample_conditional_request_write' title='Start of snippet'>anchor</a></sup>
<!-- endSnippet -->

<!-- snippet: sample_testing_if_match -->
<a id='snippet-sample_testing_if_match'></a>
```cs
[Fact]
public async Task a_matching_if_match_lets_the_write_through_and_returns_the_new_etag()
{
    var note = await storeNoteAsync();

    await Scenario(x =>
    {
        x.Put.Json(new EditNote("second")).ToUrl("/conditional/notes/" + note.Id);
        x.WithRequestHeader("If-Match", "\"3\"");
        x.StatusCodeShouldBeOk();
        x.Header("ETag").SingleValueShouldEqual("\"4\"");
    });
}

[Fact]
public async Task a_stale_if_match_is_a_412()
{
    var note = await storeNoteAsync();

    var result = await Scenario(x =>
    {
        x.Put.Json(new EditNote("second")).ToUrl("/conditional/notes/" + note.Id);
        x.WithRequestHeader("If-Match", "\"2\"");
        x.StatusCodeShouldBe(412);
        x.ContentTypeShouldBe("application/problem+json");
    });

    // Nothing was written
    await using var session = Store.QuerySession();
    (await session.LoadAsync<VersionedNote>(note.Id, TestContext.Current.CancellationToken))!.Text.ShouldBe("first");
}
```
<sup><a href='https://github.com/JasperFx/wolverine/blob/main/src/Http/Wolverine.Http.Tests/conditional_requests_6273.cs#L114-L146' title='Snippet source file'>snippet source</a> | <a href='#snippet-sample_testing_if_match' title='Start of snippet'>anchor</a></sup>
<!-- endSnippet -->

A request without `If-Match` is not checked at all. To insist on one, use `RequireIfMatch`, which answers a request
without it with `428 Precondition Required`:

```cs
[ConditionalRequest(RequireIfMatch = true)]
```

Aggregates work the same way:

<!-- snippet: sample_conditional_request_on_an_aggregate -->
<a id='snippet-sample_conditional_request_on_an_aggregate'></a>
```cs
// Marten keeps Order.Version, so the aggregate's version is its ETag
[ConditionalRequest]
[WolverineGet("/conditional/orders/{id}")]
public static Order Get(Guid id, [ReadAggregate] Order order) => order;

[ConditionalRequest]
[EmptyResponse]
[WolverinePost("/conditional/orders/{id}/ship")]
public static OrderShipped Ship(Guid id, [WriteAggregate] Order order) => new();
```
<sup><a href='https://github.com/JasperFx/wolverine/blob/main/src/Http/WolverineWebApi/ConditionalRequestEndpoints.cs#L61-L71' title='Snippet source file'>snippet source</a> | <a href='#snippet-sample_conditional_request_on_an_aggregate' title='Start of snippet'>anchor</a></sup>
<!-- endSnippet -->

::: tip
The `If-Match` check happens before the endpoint runs and is not atomic with the write. Keep the store's own optimistic
concurrency (Marten's `[WriteAggregate]` version checks, numeric revisions, EF Core concurrency tokens) for the race
between two requests that both pass the check.
:::

## Turning it on everywhere

<!-- Jeremy to review -->

`[ConditionalRequest]` goes on an endpoint method or class. To turn conditional requests on for every endpoint whose
resource, entity or aggregate has a version member, without an attribute:

<!-- snippet: sample_conditional_requests_on_all_endpoints -->
<a id='snippet-sample_conditional_requests_on_all_endpoints'></a>
```cs
// Every endpoint whose resource, entity or aggregate has a version member
opts.ConditionalRequestsOnAllEndpoints = true;
```
<sup><a href='https://github.com/JasperFx/wolverine/blob/main/src/Http/Wolverine.Http.Tests/conditional_requests_6273.cs#L276-L279' title='Snippet source file'>snippet source</a> | <a href='#snippet-sample_conditional_requests_on_all_endpoints' title='Start of snippet'>anchor</a></sup>
<!-- endSnippet -->

Endpoints without a version member are left alone. An explicit `[ConditionalRequest]` on an endpoint without one
fails at startup instead.

## OpenAPI

<!-- Jeremy to review -->

A read documents its `304` response and the `If-None-Match` request header. A write that loads a versioned entity
documents the `412` (and `428` with `RequireIfMatch`) `ProblemDetails` responses and the `If-Match` request header,
which is required with `RequireIfMatch`. The `ETag` response header itself is not described, because ASP.NET Core's API
description has no place for response headers.
