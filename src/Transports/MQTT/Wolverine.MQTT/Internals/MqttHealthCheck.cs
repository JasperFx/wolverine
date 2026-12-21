using MQTTnet.Extensions.ManagedClient;
using Wolverine.Transports;

namespace Wolverine.MQTT.Internals;

internal class MqttHealthCheck : WolverineTransportHealthCheck
{
    private readonly MqttTransport _transport;
    private readonly TimeProvider _clock;

    // GH-6821. Each result is stamped on the application's clock
    public MqttHealthCheck(MqttTransport transport, TimeProvider? clock = null)
    {
        _transport = transport;
        _clock = clock ?? TimeProvider.System;
    }

    public override string TransportName => "MQTT";
    public override string Protocol => _transport.Protocol;

    public override Task<TransportHealthResult> CheckHealthAsync(CancellationToken cancellationToken = default)
    {
        var status = TransportHealthStatus.Healthy;
        string? message = null;
        var data = new Dictionary<string, object>();

        try
        {
            var client = _transport.Client;
            data["IsConnected"] = client.IsConnected;

            if (!client.IsConnected)
            {
                status = TransportHealthStatus.Unhealthy;
                message = "MQTT client is not connected";
            }
            else if (refusedSubscriptions() is { Length: > 0 } refused)
            {
                // #6756: connected, but nothing arrives from a topic the broker refused
                status = TransportHealthStatus.Degraded;
                message = "The MQTT broker refused the subscription to " + string.Join(", ", refused);
                data["RefusedSubscriptions"] = refused;
            }
        }
        catch
        {
            status = TransportHealthStatus.Degraded;
            message = "MQTT transport not yet initialized";
        }

        // MQTT is pub/sub — no broker-side queue depth concept
        return Task.FromResult(new TransportHealthResult(TransportName, Protocol, status, message,
            _clock.GetUtcNow(), data));
    }

    private string[] refusedSubscriptions()
    {
        var tenants = _transport.Tenants.SelectMany(tenant =>
            refusedBy(tenant.Client).Select(refused => $"{refused} for tenant {tenant.TenantId}"));

        return refusedBy(_transport.Client).Concat(tenants).ToArray();
    }

    private static IEnumerable<string> refusedBy(IManagedMqttClient? client)
    {
        return client is ManagedMqttClient managed
            ? managed.RefusedSubscriptions.Select(x => $"{x.Key} ({x.Value})")
            : [];
    }
}
