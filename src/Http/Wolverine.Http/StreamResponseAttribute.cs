namespace Wolverine.Http;

/// <summary>
///     GH-6272. How a streamed <c>IAsyncEnumerable&lt;T&gt;</c> response is written
/// </summary>
public enum StreamFormat
{
    /// <summary>
    ///     Server-Sent Events when the item type is <c>System.Net.ServerSentEvents.SseItem&lt;T&gt;</c>, otherwise
    ///     newline delimited JSON
    /// </summary>
    Auto,

    /// <summary>
    ///     Newline delimited JSON (<c>application/x-ndjson</c>): one JSON document per line, flushed as each item is
    ///     written
    /// </summary>
    NdJson,

    /// <summary>
    ///     One JSON array (<c>application/json</c>), written as the items arrive
    /// </summary>
    JsonArray,

    /// <summary>
    ///     Server-Sent Events (<c>text/event-stream</c>) through ASP.NET Core's <c>TypedResults.ServerSentEvents()</c>.
    ///     <c>SseItem&lt;T&gt;</c> items keep their event type, id and retry; any other item is written as the JSON
    ///     data of an event
    /// </summary>
    ServerSentEvents
}

/// <summary>
///     GH-6272. Write the <c>IAsyncEnumerable&lt;T&gt;</c> an endpoint returns as a streamed response -- newline
///     delimited JSON, a JSON array or Server-Sent Events -- rather than treating it as cascading messages, which is
///     what Wolverine does with an <c>IAsyncEnumerable</c> return value without this attribute. The enumeration stops
///     when the client goes away.
/// </summary>
/// <remarks>
///     Everything the endpoint method does before it returns the stream, including a transactional commit, is done
///     before the first item is written. Work done while the stream is enumerated runs after that commit, outside the
///     transaction, and messages it publishes go out when the stream ends. Once the first item is written the status
///     code is sent, so a failure in the middle of the stream aborts the response instead of turning into an error
///     status.
/// </remarks>
[AttributeUsage(AttributeTargets.Method)]
public sealed class StreamResponseAttribute : Attribute
{
    public StreamResponseAttribute()
    {
    }

    public StreamResponseAttribute(StreamFormat format)
    {
        Format = format;
    }

    public StreamFormat Format { get; } = StreamFormat.Auto;

    /// <summary>
    ///     GH-6548. Server-Sent Events only: write a <c>: keep-alive</c> comment line whenever no event has been written
    ///     for this many seconds, so proxies, load balancers and <c>EventSource</c> clients do not drop an idle stream.
    ///     Zero, the default, sends none. Comments stop when the client goes away. Comments are not events, so this
    ///     changes neither the status codes nor the content type the endpoint is described with.
    /// </summary>
    public int KeepAliveSeconds { get; set; }
}
