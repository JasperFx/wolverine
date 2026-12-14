using System.Net.ServerSentEvents;
using System.Runtime.CompilerServices;
using Marten;
using Wolverine.Http;

namespace WolverineWebApi.Streaming;

// GH-6272: an IAsyncEnumerable<T> response, streamed

public record PriceTick(string Symbol, decimal Price);

public static class AsyncEnumerableEndpoints
{
    #region sample_stream_ndjson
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
    #endregion

    #region sample_stream_json_array
    // The same stream as one JSON array, written as the items arrive
    [StreamResponse(StreamFormat.JsonArray)]
    [WolverineGet("/stream/ticks/array")]
    public static IAsyncEnumerable<PriceTick> TicksAsArray(int count) => Ticks(count);
    #endregion

    #region sample_stream_server_sent_events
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
    #endregion

    #region sample_stream_server_sent_events_keep_alive
    // A quiet feed. Whenever 15 seconds pass without an event, a ": keep-alive"
    // comment is written so proxies and EventSource clients keep the stream open
    [StreamResponse(StreamFormat.ServerSentEvents, KeepAliveSeconds = 15)]
    [WolverineGet("/stream/alerts")]
    public static async IAsyncEnumerable<SseItem<PriceTick>> Alerts(
        [EnumeratorCancellation] CancellationToken cancellation = default)
    {
        while (!cancellation.IsCancellationRequested)
        {
            // Wait for the next price alert, however long that takes
            await Task.Delay(TimeSpan.FromMinutes(1), cancellation);
            yield return new SseItem<PriceTick>(new PriceTick("CRTR", 100), "alert");
        }
    }
    #endregion

    // GH-6548: one event, an idle gap, then another. With a one second keep-alive the gap is filled with comments
    [StreamResponse(KeepAliveSeconds = 1)]
    [WolverineGet("/stream/keep-alive")]
    public static async IAsyncEnumerable<SseItem<PriceTick>> WithAnIdleGap(int gapMilliseconds,
        [EnumeratorCancellation] CancellationToken cancellation = default)
    {
        yield return new SseItem<PriceTick>(new PriceTick("CRTR", 1), "tick");
        await Task.Delay(gapMilliseconds, cancellation);
        yield return new SseItem<PriceTick>(new PriceTick("CRTR", 2), "tick");
    }

    // The same for plain items written as Server-Sent Events
    [StreamResponse(StreamFormat.ServerSentEvents, KeepAliveSeconds = 1)]
    [WolverineGet("/stream/keep-alive/plain")]
    public static async IAsyncEnumerable<PriceTick> PlainWithAnIdleGap(int gapMilliseconds,
        [EnumeratorCancellation] CancellationToken cancellation = default)
    {
        yield return new PriceTick("CRTR", 1);
        await Task.Delay(gapMilliseconds, cancellation);
        yield return new PriceTick("CRTR", 2);
    }

    // Never ends on its own: only the client going away stops it
    [StreamResponse]
    [WolverineGet("/stream/forever")]
    public static async IAsyncEnumerable<PriceTick> Forever([EnumeratorCancellation] CancellationToken cancellation = default)
    {
        var i = 0;
        while (true)
        {
            await Task.Delay(20, cancellation);
            yield return new PriceTick("CRTR", i++);
        }
    }

    #region sample_stream_after_the_transaction
    // The session is committed when this method returns, before the first item
    // is written. The enumeration itself runs after that commit
    [StreamResponse]
    [WolverinePost("/stream/after-commit/{id}")]
    public static IAsyncEnumerable<string> StoreThenStream(string id, IDocumentSession session, IDocumentStore store)
    {
        session.Store(new StreamedDocument { Id = id });
        return readBack(id, store);
    }
    #endregion

    private static async IAsyncEnumerable<string> readBack(string id, IDocumentStore store)
    {
        await using var query = store.QuerySession();
        var document = await query.LoadAsync<StreamedDocument>(id);
        yield return document == null ? "not committed" : "committed";
    }

    [StreamResponse]
    [WolverineGet("/stream/nothing")]
    public static IAsyncEnumerable<PriceTick>? Nothing() => null;
}

public class StreamedDocument
{
    public string Id { get; set; } = null!;
}
