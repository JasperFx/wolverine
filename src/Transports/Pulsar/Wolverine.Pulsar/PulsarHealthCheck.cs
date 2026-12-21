using Wolverine.Transports;

namespace Wolverine.Pulsar;

internal class PulsarHealthCheck : WolverineTransportHealthCheck
{
    private readonly PulsarTransport _transport;
    private readonly TimeProvider _clock;

    // GH-6821. Each result is stamped on the application's clock
    public PulsarHealthCheck(PulsarTransport transport, TimeProvider? clock = null)
    {
        _transport = transport;
        _clock = clock ?? TimeProvider.System;
    }

    public override string TransportName => "Pulsar";
    public override string Protocol => _transport.Protocol;

    public override Task<TransportHealthResult> CheckHealthAsync(CancellationToken cancellationToken = default)
    {
        var status = TransportHealthStatus.Healthy;
        string? message = null;
        var data = new Dictionary<string, object>();

        var client = _transport.Client;
        data["HasClient"] = client != null;

        if (client == null)
        {
            status = TransportHealthStatus.Degraded;
            message = "Pulsar client not yet initialized";
        }

        return Task.FromResult(new TransportHealthResult(TransportName, Protocol, status, message,
            _clock.GetUtcNow(), data));
    }
}
