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
    ///     GH-6548. <see cref="WriteServerSentEventsAsync{T}(HttpContext,IAsyncEnumerable{SseItem{T}})" />, writing a
    ///     <c>: keep-alive</c> comment whenever no event has been written for <paramref name="keepAlive" />, so proxies and
    ///     <c>EventSource</c> clients do not drop an idle stream. The comments stop when the client goes away. Public only
    ///     because generated code calls it.
    /// </summary>
    public static Task WriteServerSentEventsAsync<T>(HttpContext context, IAsyncEnumerable<SseItem<T>>? stream,
        TimeSpan keepAlive)
    {
        if (stream == null || keepAlive <= TimeSpan.Zero) return WriteServerSentEventsAsync(context, stream);

        return WriteServerSentEventsAsync(context, withKeepAlive(stream, context.Response, keepAlive));
    }

    /// <summary>
    ///     GH-6272. Write a stream of plain items as Server-Sent Events, each item the JSON data of one event. A null
    ///     stream is a 404. Public only because generated code calls it.
    /// </summary>
    public static Task WriteItemsAsServerSentEventsAsync<T>(HttpContext context, IAsyncEnumerable<T>? stream)
    {
        return WriteServerSentEventsAsync(context, stream == null ? null : asSseItems(stream));
    }

    /// <summary>
    ///     GH-6548. <see cref="WriteItemsAsServerSentEventsAsync{T}(HttpContext,IAsyncEnumerable{T})" /> with a
    ///     <c>: keep-alive</c> comment whenever the stream has been idle for <paramref name="keepAlive" />. Public only
    ///     because generated code calls it.
    /// </summary>
    public static Task WriteItemsAsServerSentEventsAsync<T>(HttpContext context, IAsyncEnumerable<T>? stream,
        TimeSpan keepAlive)
    {
        return WriteServerSentEventsAsync(context, stream == null ? null : asSseItems(stream), keepAlive);
    }

    /// <summary>
    ///     The comment line a keep-alive writes. A line starting with a colon is ignored by every Server-Sent Events
    ///     client, and the blank line after it dispatches nothing
    /// </summary>
    internal static readonly byte[] KeepAliveComment = ": keep-alive\n\n"u8.ToArray();

    /// <summary>
    ///     GH-6548. Hand the items through unchanged, writing <see cref="KeepAliveComment" /> straight to the response
    ///     while waiting longer than <paramref name="interval" /> for the next one.
    /// </summary>
    /// <remarks>
    ///     Writing outside ASP.NET Core's formatter is safe because it only ever happens <i>inside</i> the formatter's wait
    ///     for the next item: the formatter has finished writing the previous event and does not write again until this
    ///     enumerator hands it one, so a comment can never land in the middle of an event. The formatter enumerates with
    ///     <c>HttpContext.RequestAborted</c>, which is the token here: once the client goes away no further comment is
    ///     written, and the source, which was given the same token, is disposed as soon as its pending read finishes.
    /// </remarks>
    private static async IAsyncEnumerable<SseItem<T>> withKeepAlive<T>(IAsyncEnumerable<SseItem<T>> source,
        HttpResponse response, TimeSpan interval, [EnumeratorCancellation] CancellationToken token = default)
    {
        var enumerator = source.GetAsyncEnumerator(token);
        Task<bool>? pending = null;

        try
        {
            while (true)
            {
                var move = enumerator.MoveNextAsync();
                bool hasNext;
                if (move.IsCompleted)
                {
                    hasNext = await move.ConfigureAwait(false);
                }
                else
                {
                    pending = move.AsTask();
                    while (true)
                    {
                        try
                        {
                            hasNext = await pending.WaitAsync(interval, token).ConfigureAwait(false);
                            break;
                        }
                        catch (TimeoutException)
                        {
                            await response.Body.WriteAsync(KeepAliveComment, token).ConfigureAwait(false);
                            await response.Body.FlushAsync(token).ConfigureAwait(false);
                        }
                    }

                    pending = null;
                }

                if (!hasNext) yield break;

                yield return enumerator.Current;
            }
        }
        finally
        {
            if (pending is { IsCompleted: false })
            {
                // An async iterator cannot be disposed while a read is in flight. Leave it to finish, which a source that
                // honours the request's token does at once, and dispose it then without holding up the response
                _ = pending.ContinueWith(static (read, state) =>
                    {
                        // Observe the read's own cancellation so it is not reported as an unobserved task exception
                        _ = read.Exception;
                        return ((IAsyncEnumerator<SseItem<T>>)state!).DisposeAsync().AsTask();
                    },
                    enumerator, CancellationToken.None, TaskContinuationOptions.ExecuteSynchronously, TaskScheduler.Default).Unwrap();
            }
            else
            {
                await enumerator.DisposeAsync().ConfigureAwait(false);
            }
        }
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
