using Wolverine;
using Wolverine.Http;

namespace WolverineWebApi.Streaming;

public static class StreamingEndpoints
{
    #region sample_sse_endpoint
    [WolverineGet("/api/sse/events")]
    public static IResult GetSseEvents(CancellationToken cancellation)
    {
        return Results.Stream(async stream =>
        {
            // Disposed with the response, and every write stops when the client goes away
            await using var writer = new StreamWriter(stream);
            for (var i = 0; i < 3; i++)
            {
                await writer.WriteAsync($"data: Event {i}\n\n".AsMemory(), cancellation);
                await writer.FlushAsync(cancellation);
            }
        }, contentType: "text/event-stream");
    }

    #endregion

    #region sample_streaming_endpoint
    [WolverineGet("/api/stream/data")]
    public static IResult GetStreamData(CancellationToken cancellation)
    {
        return Results.Stream(async stream =>
        {
            await using var writer = new StreamWriter(stream);
            for (var i = 0; i < 5; i++)
            {
                await writer.WriteLineAsync($"line {i}".AsMemory(), cancellation);
                await writer.FlushAsync(cancellation);
            }
        }, contentType: "text/plain");
    }

    #endregion

    #region sample_sse_with_wolverine_services
    [WolverineGet("/api/sse/orders")]
    public static IResult StreamOrderUpdates(IMessageBus bus, CancellationToken cancellation)
    {
        return Results.Stream(async stream =>
        {
            await using var writer = new StreamWriter(stream);

            // Your streaming logic here, potentially using
            // Wolverine's IMessageBus for publishing side effects
            await writer.WriteAsync("data: connected\n\n".AsMemory(), cancellation);
            await writer.FlushAsync(cancellation);
        }, contentType: "text/event-stream");
    }

    #endregion
}
