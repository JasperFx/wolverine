using MQTTnet.Extensions.ManagedClient;
using Wolverine.Transports;

namespace Wolverine.MQTT.Internals;

internal class MqttHealthCheck : WolverineTransportHealthCheck
{
    private readonly MqttTransport _transport;

    public MqttHealthCheck(MqttTransport transport) => _transport = transport;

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
            else if (client is ManagedMqttClient { RefusedSubscriptions.Count: > 0 } managed)
            {
                // #6756: connected, but nothing arrives from a topic the broker refused
                var refused = managed.RefusedSubscriptions.Select(x => $"{x.Key} ({x.Value})").ToArray();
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
            DateTimeOffset.UtcNow, data));
    }
}
