using System.Net.ServerSentEvents;
using System.Runtime.CompilerServices;

namespace Wolverine.Http.Compat.Tests;

// ─── GH-6293: how a [StreamResponse] is described in OpenAPI 3.1 and 3.2 ───

public record StreamedThing(string Name);

public static class StreamedThingEndpoints
{
    [StreamResponse]
    [WolverineGet("/compat/stream/ndjson")]
    public static async IAsyncEnumerable<StreamedThing> NdJson(
        [EnumeratorCancellation] CancellationToken cancellation = default)
    {
        await Task.Yield();
        yield return new StreamedThing("one");
    }

    [StreamResponse(StreamFormat.JsonArray)]
    [WolverineGet("/compat/stream/array")]
    public static IAsyncEnumerable<StreamedThing> JsonArray() => NdJson();

    [StreamResponse]
    [WolverineGet("/compat/stream/sse")]
    public static async IAsyncEnumerable<SseItem<StreamedThing>> Events(
        [EnumeratorCancellation] CancellationToken cancellation = default)
    {
        await Task.Yield();
        yield return new SseItem<StreamedThing>(new StreamedThing("one"), "thing");
    }

    [StreamResponse(StreamFormat.ServerSentEvents)]
    [WolverineGet("/compat/stream/sse-plain")]
    public static IAsyncEnumerable<StreamedThing> PlainEvents() => NdJson();
}
