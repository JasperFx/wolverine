using Microsoft.AspNetCore.Builder;
using Microsoft.AspNetCore.Http;
using Microsoft.Extensions.DependencyInjection;
using Microsoft.Extensions.Hosting;
using Microsoft.Extensions.Logging;
using Wolverine.Http;

namespace AspireWithPubsub;

public record Ping(Guid Id);

public record PingSent(Guid Id);

public record PingCount(int Handled);

/// <summary>
/// How many pings this service has handled, which GET /pings reports
/// </summary>
public class PingTally
{
    private int _count;

    public int Count => _count;

    public void Increment() => Interlocked.Increment(ref _count);
}

public static class PingEndpoints
{
    // The first item of the tuple is the response body, and the Ping is a cascading message that
    // Wolverine publishes to the Pub/Sub topic once the request is handled
    [WolverinePost("/pings")]
    public static (PingSent, Ping) Post()
    {
        var ping = new Ping(Guid.NewGuid());
        return (new PingSent(ping.Id), ping);
    }

    [WolverineGet("/pings")]
    public static PingCount Get(PingTally tally) => new(tally.Count);
}

public static class PingHandler
{
    public static void Handle(Ping ping, PingTally tally, ILogger logger)
    {
        tally.Increment();
        logger.LogInformation("Received ping {Id} through GCP Pub/Sub", ping.Id);
    }
}
