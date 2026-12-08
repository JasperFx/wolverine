# Streaming and Server-Sent Events (SSE)

Wolverine.HTTP endpoints can return ASP.NET Core's `IResult` type, which means you can take full advantage of the built-in `Results.Stream()` method for streaming responses and Server-Sent Events (SSE). No special Wolverine infrastructure is needed -- this is standard ASP.NET Core functionality that works seamlessly with Wolverine's endpoint model.

## Server-Sent Events (SSE)

[Server-Sent Events](https://developer.mozilla.org/en-US/docs/Web/API/Server-sent_events) allow a server to push real-time updates to the client over a single HTTP connection. To create an SSE endpoint, return `Results.Stream()` with the `text/event-stream` content type:

<!-- snippet: sample_sse_endpoint -->
<a id='snippet-sample_sse_endpoint'></a>
```cs
[WolverineGet("/api/sse/events")]
public static IResult GetSseEvents()
{
    return Results.Stream(async stream =>
    {
        await using var writer = new StreamWriter(stream);
        for (var i = 0; i < 3; i++)
        {
            await writer.WriteAsync($"data: Event {i}\n\n");
            await writer.FlushAsync();
        }
    }, contentType: "text/event-stream");
}
```
<sup><a href='https://github.com/JasperFx/wolverine/blob/main/src/Http/WolverineWebApi/Streaming/StreamingEndpoints.cs#L7-L22' title='Snippet source file'>snippet source</a> | <a href='#snippet-sample_sse_endpoint' title='Start of snippet'>anchor</a></sup>
<!-- endSnippet -->

SSE messages follow the [EventSource format](https://html.spec.whatwg.org/multipage/server-sent-events.html), where each event is prefixed with `data: ` and terminated by two newline characters (`\n\n`).

## Plain Streaming Responses

For streaming plain text or other content types without the SSE protocol, you can use the same `Results.Stream()` approach with a different content type:

<!-- snippet: sample_streaming_endpoint -->
<a id='snippet-sample_streaming_endpoint'></a>
```cs
[WolverineGet("/api/stream/data")]
public static IResult GetStreamData()
{
    return Results.Stream(async stream =>
    {
        await using var writer = new StreamWriter(stream);
        for (var i = 0; i < 5; i++)
        {
            await writer.WriteLineAsync($"line {i}");
            await writer.FlushAsync();
        }
    }, contentType: "text/plain");
}
```
<sup><a href='https://github.com/JasperFx/wolverine/blob/main/src/Http/WolverineWebApi/Streaming/StreamingEndpoints.cs#L24-L39' title='Snippet source file'>snippet source</a> | <a href='#snippet-sample_streaming_endpoint' title='Start of snippet'>anchor</a></sup>
<!-- endSnippet -->

## Integration with Wolverine Services

Since Wolverine HTTP endpoints support dependency injection, you can combine streaming with other Wolverine capabilities. For example, you could stream events from a Wolverine message handler or publish messages during a streaming session:

```cs
[WolverineGet("/api/sse/orders")]
public static IResult StreamOrderUpdates(IMessageBus bus)
{
    return Results.Stream(async stream =>
    {
        var writer = new StreamWriter(stream);

        // Your streaming logic here, potentially using
        // Wolverine's IMessageBus for publishing side effects
        await writer.WriteAsync("data: connected\n\n");
        await writer.FlushAsync();
    }, contentType: "text/event-stream");
}
```

## Key Points

- Wolverine endpoints that return `IResult` work with `Results.Stream()` out of the box
- No special Wolverine middleware or configuration is required for streaming
- SSE endpoints should use the `text/event-stream` content type
- Each SSE event must be formatted as `data: <payload>\n\n`
- Always call `FlushAsync()` after writing each event to ensure timely delivery to the client
- The `Results.Stream()` API is part of ASP.NET Core and is available in .NET 8+

## Streaming an IAsyncEnumerable <Badge type="tip" text="7.0" />

<!-- Jeremy to review -->

Rather than framing a stream by hand inside `Results.Stream()`, an endpoint can return `IAsyncEnumerable<T>` and mark
itself with `[StreamResponse]`. Wolverine writes each item as soon as it is produced, as newline delimited JSON
(`application/x-ndjson`) by default:

<!-- snippet: sample_stream_ndjson -->
<a id='snippet-sample_stream_ndjson'></a>
```cs
// Each tick is written as one line of JSON (application/x-ndjson) and
// flushed as soon as it is produced
[StreamResponse]
[WolverineGet("/stream/ticks")]
public static async IAsyncEnumerable<PriceTick> Ticks(
    int count,
    [EnumeratorCancellation] CancellationToken cancellation = default)
{
    for (var i = 0; i < count; i++)
    {
        await Task.Delay(5, cancellation);
        yield return new PriceTick("CRTR", 100 + i);
    }
}
```
<sup><a href='https://github.com/JasperFx/wolverine/blob/main/src/Http/WolverineWebApi/Streaming/AsyncEnumerableEndpoints.cs#L14-L29' title='Snippet source file'>snippet source</a> | <a href='#snippet-sample_stream_ndjson' title='Start of snippet'>anchor</a></sup>
<!-- endSnippet -->

`StreamFormat.JsonArray` writes one JSON array instead, item by item:

<!-- snippet: sample_stream_json_array -->
<a id='snippet-sample_stream_json_array'></a>
```cs
// The same stream as one JSON array, written as the items arrive
[StreamResponse(StreamFormat.JsonArray)]
[WolverineGet("/stream/ticks/array")]
public static IAsyncEnumerable<PriceTick> TicksAsArray(int count) => Ticks(count);
```
<sup><a href='https://github.com/JasperFx/wolverine/blob/main/src/Http/WolverineWebApi/Streaming/AsyncEnumerableEndpoints.cs#L31-L36' title='Snippet source file'>snippet source</a> | <a href='#snippet-sample_stream_json_array' title='Start of snippet'>anchor</a></sup>
<!-- endSnippet -->

When the item type is `System.Net.ServerSentEvents.SseItem<T>`, the response is Server-Sent Events
(`text/event-stream`) written by ASP.NET Core's own `TypedResults.ServerSentEvents()`, keeping each item's event type,
id and retry. `StreamFormat.ServerSentEvents` does the same for any other item type, each item being the JSON data of
one event:

<!-- snippet: sample_stream_server_sent_events -->
<a id='snippet-sample_stream_server_sent_events'></a>
```cs
// SseItem<T> items are written as Server-Sent Events (text/event-stream),
// keeping their event type and id
[StreamResponse]
[WolverineGet("/stream/ticks/sse")]
public static async IAsyncEnumerable<SseItem<PriceTick>> TicksAsEvents(int count)
{
    await foreach (var tick in Ticks(count))
    {
        yield return new SseItem<PriceTick>(tick, "tick") { EventId = tick.Price.ToString() };
    }
}

// Any other item becomes the JSON data of one event
[StreamResponse(StreamFormat.ServerSentEvents)]
[WolverineGet("/stream/ticks/sse-plain")]
public static IAsyncEnumerable<PriceTick> TicksAsPlainEvents(int count) => Ticks(count);
```
<sup><a href='https://github.com/JasperFx/wolverine/blob/main/src/Http/WolverineWebApi/Streaming/AsyncEnumerableEndpoints.cs#L38-L55' title='Snippet source file'>snippet source</a> | <a href='#snippet-sample_stream_server_sent_events' title='Start of snippet'>anchor</a></sup>
<!-- endSnippet -->

Testing a stream with Alba reads the whole response once the stream has ended:

<!-- snippet: sample_testing_an_ndjson_stream -->
<a id='snippet-sample_testing_an_ndjson_stream'></a>
```cs
[Fact]
public async Task stream_newline_delimited_json()
{
    var result = await Scenario(x =>
    {
        x.Get.Url("/stream/ticks?count=3");
        x.ContentTypeShouldBe("application/x-ndjson");
    });

    var lines = (await result.ReadAsTextAsync())
        .Split('\n', StringSplitOptions.RemoveEmptyEntries);

    lines.Select(x => JsonSerializer.Deserialize<PriceTick>(x, Web)!.Price)
        .ShouldBe([100m, 101m, 102m]);
}
```
<sup><a href='https://github.com/JasperFx/wolverine/blob/main/src/Http/Wolverine.Http.Tests/Streaming/async_enumerable_responses_6272.cs#L18-L34' title='Snippet source file'>snippet source</a> | <a href='#snippet-sample_testing_an_ndjson_stream' title='Start of snippet'>anchor</a></sup>
<!-- endSnippet -->

<!-- Jeremy to review -->

The rules:

* `[StreamResponse]` is required. Without it, Wolverine treats an `IAsyncEnumerable` return value as it always has:
  as cascading messages, not as the response.
* The request's `CancellationToken` stops the enumeration when the client goes away. Pass it to your iterator with
  `[EnumeratorCancellation]`, as above, and the client going away ends the response quietly.
* Everything the endpoint method does before it returns the stream is done -- and, with transactional middleware,
  committed -- before the first item is written:

<!-- snippet: sample_stream_after_the_transaction -->
<a id='snippet-sample_stream_after_the_transaction'></a>
```cs
// The session is committed when this method returns, before the first item
// is written. The enumeration itself runs after that commit
[StreamResponse]
[WolverinePost("/stream/after-commit/{id}")]
public static IAsyncEnumerable<string> StoreThenStream(string id, IDocumentSession session, IDocumentStore store)
{
    session.Store(new StreamedDocument { Id = id });
    return readBack(id, store);
}
```
<sup><a href='https://github.com/JasperFx/wolverine/blob/main/src/Http/WolverineWebApi/Streaming/AsyncEnumerableEndpoints.cs#L70-L80' title='Snippet source file'>snippet source</a> | <a href='#snippet-sample_stream_after_the_transaction' title='Start of snippet'>anchor</a></sup>
<!-- endSnippet -->

* Work done *while the stream is enumerated* runs after that commit and outside the transaction, so open your own
  session for it. Messages the endpoint publishes go out when the stream has ended.
* Once the first item is written the 200 has been sent, so an exception in the middle of the stream aborts the response
  rather than becoming an error status or a `ProblemDetails`.
* A `null` stream is a 404.
* NDJSON and the JSON array use the endpoint's JSON options (never indented, for NDJSON); Server-Sent Events use
  ASP.NET Core's `JsonOptions`, as `TypedResults.ServerSentEvents()` does.
* The OpenAPI description documents the item type with the streamed content type (an array of items for
  `JsonArray`). <Badge type="tip" text="7.0" /> <!-- Jeremy to review --> In an OpenAPI 3.2 document, ASP.NET Core 11's
  default, an NDJSON or Server-Sent Events stream is described with `itemSchema` rather than `schema`, so the document
  says each line or event is one item rather than that the whole body is: the item itself for NDJSON, and for
  Server-Sent Events an event whose `data` is the item, as ASP.NET Core describes `TypedResults.ServerSentEvents()`.
  A 3.0 or 3.1 document, which has no way to say it, keeps `schema`.
