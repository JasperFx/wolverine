using System.Text;
using Microsoft.AspNetCore.Http;
using Microsoft.Net.Http.Headers;

namespace Wolverine.Http;

public abstract partial class HttpHandler
{
    /// <summary>
    ///     GH-6274. Reads the whole request body as bytes for a <see cref="RawBodyAttribute" /> parameter. With
    ///     <paramref name="rewind" />, the request is buffered first and rewound afterwards, so a JSON body read
    ///     later in the same endpoint still sees every byte.
    /// </summary>
    public static async ValueTask<byte[]> ReadRawBodyBytesAsync(HttpContext context, bool rewind)
    {
        var request = context.Request;
        if (rewind)
        {
            request.EnableBuffering();
        }

        using var buffer = request.ContentLength is > 0 and <= int.MaxValue
            ? new MemoryStream((int)request.ContentLength.Value)
            : new MemoryStream();

        await request.Body.CopyToAsync(buffer, context.RequestAborted).ConfigureAwait(false);

        if (rewind && request.Body.CanSeek)
        {
            request.Body.Position = 0;
        }

        return buffer.ToArray();
    }

    /// <summary>
    ///     GH-6274. Reads the whole request body as a <see cref="ReadOnlyMemory{T}" /> for a
    ///     <see cref="RawBodyAttribute" /> parameter.
    /// </summary>
    public static async ValueTask<ReadOnlyMemory<byte>> ReadRawBodyMemoryAsync(HttpContext context, bool rewind)
    {
        return await ReadRawBodyBytesAsync(context, rewind).ConfigureAwait(false);
    }

    /// <summary>
    ///     GH-6274. Reads the whole request body as text for a <see cref="RawBodyAttribute" /> string parameter,
    ///     decoded with the charset of the request's <c>Content-Type</c>, or UTF-8 when it names none.
    /// </summary>
    public static async ValueTask<string> ReadRawBodyTextAsync(HttpContext context, bool rewind)
    {
        var bytes = await ReadRawBodyBytesAsync(context, rewind).ConfigureAwait(false);
        return RawBodyEncoding(context.Request).GetString(bytes);
    }

    internal static Encoding RawBodyEncoding(HttpRequest request)
    {
        if (MediaTypeHeaderValue.TryParse(request.ContentType, out var mediaType))
        {
            try
            {
                if (mediaType.Encoding is { } encoding) return encoding;
            }
            catch (ArgumentException)
            {
                // An unknown charset. Fall back to UTF-8 rather than fail the request
            }
        }

        return Encoding.UTF8;
    }
}
