using Microsoft.AspNetCore.Builder;
using Microsoft.AspNetCore.Http;
using Microsoft.Extensions.DependencyInjection;
using Microsoft.Extensions.Hosting;
using Microsoft.Extensions.Logging;
using Wolverine.Http;

namespace AspireWithLocalStack;

/// <summary>
/// Sent to an SQS queue
/// </summary>
public record Ping(Guid Id);

/// <summary>
/// Published to an SNS topic, which delivers it to an SQS queue this service listens to
/// </summary>
public record Pong(Guid Id);

public record PingSent(Guid Id);

public record PongCount(int Received);

/// <summary>
/// How many pongs this service has handled, which GET /pings reports
/// </summary>
public class PongTally
{
    private int _count;

    public int Count => _count;

    public void Increment() => Interlocked.Increment(ref _count);
}

public static class PingEndpoints
{
    // The first item of the tuple is the response body, and the Ping is a cascading message that
    // Wolverine sends to the SQS queue once the request is handled
    [WolverinePost("/pings")]
    public static (PingSent, Ping) Post()
    {
        var ping = new Ping(Guid.NewGuid());
        return (new PingSent(ping.Id), ping);
    }

    [WolverineGet("/pings")]
    public static PongCount Get(PongTally tally) => new(tally.Count);
}

public static class PingHandler
{
    // The Pong cascades out through SNS
    public static Pong Handle(Ping ping, ILogger logger)
    {
        logger.LogInformation("Received ping {Id} through SQS", ping.Id);
        return new Pong(ping.Id);
    }
}

public static class PongHandler
{
    public static void Handle(Pong pong, PongTally tally, ILogger logger)
    {
        tally.Increment();
        logger.LogInformation("Received pong {Id} through SNS", pong.Id);
    }
}
