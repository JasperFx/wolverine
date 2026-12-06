namespace AspireTestApps.Pinger;

public record Ping(Guid Id);

public record Pong(Guid Id);

/// <summary>
/// How many pongs this service has handled, which GET /pings reports
/// </summary>
public class PongTally
{
    private int _count;

    public int Count => _count;

    public void Increment() => Interlocked.Increment(ref _count);
}

public static class PingHandler
{
    // The pong goes back out through the same broker
    public static Pong Handle(Ping ping, ILogger logger)
    {
        logger.LogInformation("Received ping {Id}", ping.Id);
        return new Pong(ping.Id);
    }
}

public static class PongHandler
{
    public static void Handle(Pong pong, PongTally tally, ILogger logger)
    {
        tally.Increment();
        logger.LogInformation("Received pong {Id}", pong.Id);
    }
}
