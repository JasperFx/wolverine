using System.Net.ServerSentEvents;
using System.Reflection;
using JasperFx.CodeGeneration;
using JasperFx.CodeGeneration.Frames;
using JasperFx.CodeGeneration.Model;
using JasperFx.Core.Reflection;

namespace Wolverine.Http.Resources;

/// <summary>
///     GH-6272. Writes the <c>IAsyncEnumerable&lt;T&gt;</c> of an endpoint marked <see cref="StreamResponseAttribute" />
///     as a streamed response
/// </summary>
internal class StreamedResponseWriterPolicy : IResourceWriterPolicy
{
    public bool TryApply(HttpChain chain)
    {
        if (chain.StreamedResponse is not { } streamed) return false;

        var resource = chain.ResourceVariable ?? chain.Method.Creates.First();
        chain.Postprocessors.Add(new WriteStreamedResponseFrame(resource, streamed));
        return true;
    }
}

/// <summary>
///     GH-6272. What <see cref="StreamResponseAttribute" /> resolved to for one endpoint
/// </summary>
internal sealed record StreamedResponse(Type ItemType, StreamFormat Format)
{
    /// <summary>
    ///     GH-6548. How long a Server-Sent Events stream may sit idle before a keep-alive comment is written; null for none
    /// </summary>
    public TimeSpan? KeepAlive { get; init; }

    public string ContentType => Format switch
    {
        StreamFormat.NdJson => "application/x-ndjson",
        StreamFormat.JsonArray => "application/json",
        _ => "text/event-stream"
    };

    /// <summary>
    ///     The type an item is described as in OpenAPI: the data of an <c>SseItem&lt;T&gt;</c>, otherwise the item itself
    /// </summary>
    public Type DescribedItemType => TryReadSseItem(ItemType, out var data) ? data : ItemType;

    /// <summary>
    ///     An array of the items for a JSON array, otherwise one item: one line of NDJSON or the data of one event
    /// </summary>
    public Type DescribedResponseType => Format == StreamFormat.JsonArray ? arrayOf(DescribedItemType) : DescribedItemType;

    [System.Diagnostics.CodeAnalysis.UnconditionalSuppressMessage("AOT", "IL3050",
        Justification = "Only describes the OpenAPI response; the item type is rooted by the endpoint's own signature.")]
    private static Type arrayOf(Type itemType) => itemType.MakeArrayType();

    internal static bool TryReadSseItem(Type itemType, out Type data)
    {
        if (itemType.IsGenericType && itemType.GetGenericTypeDefinition() == typeof(SseItem<>))
        {
            data = itemType.GetGenericArguments()[0];
            return true;
        }

        data = itemType;
        return false;
    }

    /// <summary>
    ///     Read <see cref="StreamResponseAttribute" /> off the endpoint method; the return type must be an
    ///     <c>IAsyncEnumerable&lt;T&gt;</c>
    /// </summary>
    internal static StreamedResponse? TryRead(MethodInfo method, Type returnType)
    {
        if (!method.TryGetAttribute<StreamResponseAttribute>(out var att)) return null;

        if (!returnType.IsGenericType || returnType.GetGenericTypeDefinition() != typeof(IAsyncEnumerable<>))
        {
            throw new InvalidHttpEndpointException(
                $"HTTP endpoint {method.DeclaringType?.FullNameInCode()}.{method.Name} is marked [StreamResponse], but " +
                $"returns {returnType.FullNameInCode()}. [StreamResponse] writes an IAsyncEnumerable<T> response.");
        }

        var itemType = returnType.GetGenericArguments()[0];
        var isSse = TryReadSseItem(itemType, out _);

        var format = att.Format switch
        {
            StreamFormat.Auto => isSse ? StreamFormat.ServerSentEvents : StreamFormat.NdJson,
            _ => att.Format
        };

        if (isSse && format != StreamFormat.ServerSentEvents)
        {
            throw new InvalidHttpEndpointException(
                $"HTTP endpoint {method.DeclaringType?.FullNameInCode()}.{method.Name} streams SseItem<T>, which is only " +
                $"written as Server-Sent Events, but [StreamResponse] asks for {format}.");
        }

        if (att.KeepAliveSeconds < 0)
        {
            throw new InvalidHttpEndpointException(
                $"HTTP endpoint {method.DeclaringType?.FullNameInCode()}.{method.Name} has a negative " +
                $"[StreamResponse(KeepAliveSeconds = {att.KeepAliveSeconds})].");
        }

        if (att.KeepAliveSeconds > 0 && format != StreamFormat.ServerSentEvents)
        {
            throw new InvalidHttpEndpointException(
                $"HTTP endpoint {method.DeclaringType?.FullNameInCode()}.{method.Name} asks for a keep-alive, but streams " +
                $"{format}. [StreamResponse(KeepAliveSeconds = ...)] writes Server-Sent Events comments, which only a " +
                "Server-Sent Events stream can carry.");
        }

        return new StreamedResponse(itemType, format)
        {
            KeepAlive = att.KeepAliveSeconds > 0 ? TimeSpan.FromSeconds(att.KeepAliveSeconds) : null
        };
    }
}

internal class WriteStreamedResponseFrame : AsyncFrame
{
    private readonly Variable _stream;
    private readonly StreamedResponse _streamed;

    public WriteStreamedResponseFrame(Variable stream, StreamedResponse streamed)
    {
        _stream = stream;
        _streamed = streamed;
        uses.Add(stream);
    }

    // GH-6548: the same in C# and F#, and absent when the endpoint asked for no keep-alive so its generated code is unchanged
    private string keepAliveArgument() => _streamed.KeepAlive is { } keepAlive
        ? $", System.TimeSpan.FromSeconds({keepAlive.TotalSeconds.ToString("0.0##", System.Globalization.CultureInfo.InvariantCulture)})"
        : "";

    public override void GenerateCode(GeneratedMethod method, ISourceWriter writer)
    {
        var handler = typeof(HttpHandler).FullNameInCode();
        var keepAlive = keepAliveArgument();
        var call = _streamed.Format switch
        {
            StreamFormat.NdJson => $"{nameof(HttpHandler.WriteNdJsonStreamAsync)}(httpContext, {_stream.Usage})",
            StreamFormat.JsonArray => $"{nameof(HttpHandler.WriteJsonArrayStreamAsync)}(httpContext, {_stream.Usage})",
            _ when StreamedResponse.TryReadSseItem(_streamed.ItemType, out _) =>
                $"{handler}.{nameof(HttpHandler.WriteServerSentEventsAsync)}(httpContext, {_stream.Usage}{keepAlive})",
            _ => $"{handler}.{nameof(HttpHandler.WriteItemsAsServerSentEventsAsync)}(httpContext, {_stream.Usage}{keepAlive})"
        };

        writer.WriteComment($"GH-6272: stream the response as {_streamed.ContentType}");
        writer.Write($"await {call}.ConfigureAwait(false);");

        Next?.GenerateCode(method, writer);
    }

    public override void GenerateFSharpCode(GeneratedMethod method, ISourceWriter writer)
    {
        // The NDJSON and array writers are inherited instance methods (qualified with `this`), the SSE ones static
        var handler = typeof(HttpHandler).FSharpName();
        var keepAlive = keepAliveArgument();
        var call = _streamed.Format switch
        {
            StreamFormat.NdJson => $"this.{nameof(HttpHandler.WriteNdJsonStreamAsync)}(httpContext, {_stream.FSharpUsage})",
            StreamFormat.JsonArray => $"this.{nameof(HttpHandler.WriteJsonArrayStreamAsync)}(httpContext, {_stream.FSharpUsage})",
            _ when StreamedResponse.TryReadSseItem(_streamed.ItemType, out _) =>
                $"{handler}.{nameof(HttpHandler.WriteServerSentEventsAsync)}(httpContext, {_stream.FSharpUsage}{keepAlive})",
            _ => $"{handler}.{nameof(HttpHandler.WriteItemsAsServerSentEventsAsync)}(httpContext, {_stream.FSharpUsage}{keepAlive})"
        };

        writer.WriteComment($"GH-6272: stream the response as {_streamed.ContentType}");
        writer.Write(method.AsyncMode == AsyncMode.AsyncTask ? $"do! {call}" : call);

        Next?.GenerateFSharpCode(method, writer);
    }
}
