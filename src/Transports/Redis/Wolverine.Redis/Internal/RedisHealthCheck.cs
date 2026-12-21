using Wolverine.Transports;

namespace Wolverine.Redis.Internal;

internal class RedisHealthCheck : WolverineTransportHealthCheck
{
    private readonly RedisTransport _transport;
    private readonly TimeProvider _clock;

    // GH-6821. Each result is stamped on the application's clock
    public RedisHealthCheck(RedisTransport transport, TimeProvider? clock = null)
    {
        _transport = transport;
        _clock = clock ?? TimeProvider.System;
    }

    public override string TransportName => "Redis";
    public override string Protocol => _transport.Protocol;

    public override Task<TransportHealthResult> CheckHealthAsync(CancellationToken cancellationToken = default)
    {
        var status = TransportHealthStatus.Healthy;
        string? message = null;
        var data = new Dictionary<string, object>();

        try
        {
            var connection = _transport.GetConnection();
            data["IsConnected"] = connection.IsConnected;

            if (!connection.IsConnected)
            {
                status = TransportHealthStatus.Unhealthy;
                message = "Redis connection is not connected";
            }
        }
        catch
        {
            status = TransportHealthStatus.Degraded;
            message = "Redis transport not yet initialized";
        }

        return Task.FromResult(new TransportHealthResult(TransportName, Protocol, status, message,
            _clock.GetUtcNow(), data));
    }

    public override async Task<long?> GetBrokerQueueDepthAsync(Uri endpointUri,
        CancellationToken cancellationToken = default)
    {
        if (endpointUri.Scheme != _transport.Protocol) return null;

        var streamKey = endpointUri.Segments.LastOrDefault()?.TrimEnd('/');
        if (string.IsNullOrEmpty(streamKey)) return null;

        try
        {
            var connection = _transport.GetConnection();
            if (!connection.IsConnected) return null;

            var db = connection.GetDatabase();
            return await db.StreamLengthAsync(streamKey);
        }
        catch
        {
            return null;
        }
    }
}
