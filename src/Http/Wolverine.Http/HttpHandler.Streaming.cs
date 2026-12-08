using System.Net.ServerSentEvents;
using System.Runtime.CompilerServices;
using System.Text.Json;
using Microsoft.AspNetCore.Http;

namespace Wolverine.Http;

public abstract partial class HttpHandler
{
    private static readonly byte[] NewLine = "\n"u8.ToArray();

    private JsonSerializerOptions? _ndjsonOptions;

    // One JSON document per line, whatever the application's indentation
    private JsonSerializerOptions ndjsonOptions()
    {
        return _ndjsonOptions ??= _jsonOptions.WriteIndented
            ? new JsonSerializerOptions(_jsonOptions) { WriteIndented = false }
            : _jsonOptions;
    }

    /// <summary>
    ///     GH-6272. Write each item of the stream as one line of JSON (<c>application/x-ndjson</c>), flushing after each,
    ///     until the stream ends or the client goes away. A null stream is a 404. Public only because generated code
    ///     calls it.
    /// </summary>
    public async Task WriteNdJsonStreamAsync<T>(HttpContext context, IAsyncEnumerable<T>? stream)
    {
        if (stream == null)
        {
            context.Response.StatusCode = 404;
            return;
        }

        var token = context.RequestAborted;
        context.Response.ContentType = "application/x-ndjson";

        try
        {
            await context.Response.StartAsync(token).ConfigureAwait(false);

            await foreach (var item in stream.WithCancellation(token).ConfigureAwait(false))
            {
                await JsonSerializer.SerializeAsync(context.Response.Body, item, ndjsonOptions(), token).ConfigureAwait(false);
                await context.Response.Body.WriteAsync(NewLine, token).ConfigureAwait(false);
                await context.Response.Body.FlushAsync(token).ConfigureAwait(false);
            }
        }
        catch (OperationCanceledException) when (token.IsCancellationRequested)
        {
            // The client went away, which is the end of a stream rather than a failure
        }
    }

    /// <summary>
    ///     GH-6272. Write the stream as one JSON array, item by item, until the stream ends or the client goes away. A
    ///     null stream is a 404. Public only because generated code calls it.
    /// </summary>
    public async Task WriteJsonArrayStreamAsync<T>(HttpContext context, IAsyncEnumerable<T>? stream)
    {
        if (stream == null)
        {
            context.Response.StatusCode = 404;
            return;
        }

        var token = context.RequestAborted;

        try
        {
            await context.Response.WriteAsJsonAsync(stream, _jsonOptions, token).ConfigureAwait(false);
        }
        catch (OperationCanceledException) when (token.IsCancellationRequested)
        {
        }
    }

    /// <summary>
    ///     GH-6272. Write a stream of <see cref="SseItem{T}" /> as Server-Sent Events through ASP.NET Core's
    ///     <c>TypedResults.ServerSentEvents()</c>. A null stream is a 404. Public only because generated code calls it.
    /// </summary>
    public static async Task WriteServerSentEventsAsync<T>(HttpContext context, IAsyncEnumerable<SseItem<T>>? stream)
    {
        if (stream == null)
        {
            context.Response.StatusCode = 404;
            return;
        }

        try
        {
            // The result enumerates with HttpContext.RequestAborted, so the stream stops when the client goes away
            await TypedResults.ServerSentEvents(stream)
                .ExecuteAsync(context).ConfigureAwait(false);
        }
        catch (OperationCanceledException) when (context.RequestAborted.IsCancellationRequested)
        {
        }
    }

    /// <summary>
    ///     GH-6272. Write a stream of plain items as Server-Sent Events, each item the JSON data of one event. A null
    ///     stream is a 404. Public only because generated code calls it.
    /// </summary>
    public static Task WriteItemsAsServerSentEventsAsync<T>(HttpContext context, IAsyncEnumerable<T>? stream)
    {
        return WriteServerSentEventsAsync(context, stream == null ? null : asSseItems(stream));
    }

    private static async IAsyncEnumerable<SseItem<T>> asSseItems<T>(IAsyncEnumerable<T> stream,
        [EnumeratorCancellation] CancellationToken token = default)
    {
        await foreach (var item in stream.WithCancellation(token).ConfigureAwait(false))
        {
            yield return new SseItem<T>(item);
        }
    }
}
