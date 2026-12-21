using Wolverine.Transports;

namespace Wolverine.Nats.Internal;

internal class NatsHealthCheck : WolverineTransportHealthCheck
{
    private readonly NatsTransport _transport;
    private readonly TimeProvider _clock;

    // GH-6821. Each result is stamped on the application's clock
    public NatsHealthCheck(NatsTransport transport, TimeProvider? clock = null)
    {
        _transport = transport;
        _clock = clock ?? TimeProvider.System;
    }

    public override string TransportName => "NATS";
    public override string Protocol => _transport.Protocol;

    public override Task<TransportHealthResult> CheckHealthAsync(CancellationToken cancellationToken = default)
    {
        var status = TransportHealthStatus.Healthy;
        string? message = null;
        var data = new Dictionary<string, object>();

        try
        {
            var connection = _transport.Connection;
            var serverInfo = connection.ServerInfo;
            data["HasConnection"] = true;
            data["ServerVersion"] = serverInfo?.Version ?? "unknown";

            if (serverInfo == null)
            {
                status = TransportHealthStatus.Degraded;
                message = "NATS connected but no server info available";
            }
        }
        catch
        {
            status = TransportHealthStatus.Degraded;
            message = "NATS transport not yet initialized";
            data["HasConnection"] = false;
        }

        // GH-6796. The server refused a SUB: the connection stays open and the listener reports itself started,
        // but nothing arrives on that subject
        var refused = _transport.RefusedSubscriptions;
        if (refused.Count > 0)
        {
            status = TransportHealthStatus.Degraded;
            message = "The NATS server refused subscriptions to " + string.Join(", ", refused.Keys);
            data["RefusedSubscriptions"] = refused.Keys.ToArray();
        }

        // A listener started after the host -- an exclusive listener, a shard -- that failed to start is down
        // without anything else saying so
        var failedListeners = _transport.FailedListenerStarts();
        if (failedListeners.Length > 0)
        {
            status = TransportHealthStatus.Unhealthy;
            message = "NATS listeners failed to start: " +
                      string.Join("; ", failedListeners.Select(x => $"{x.Key} ({x.Value})"));
            data["FailedListeners"] = failedListeners.Select(x => x.Key.ToString()).ToArray();
        }

        return Task.FromResult(new TransportHealthResult(TransportName, Protocol, status, message,
            _clock.GetUtcNow(), data));
    }
}
