using Wolverine.Configuration;
using Wolverine.Runtime;
using Wolverine.Transports;

namespace Wolverine.Pubsub.Internal;

/// <summary>
/// GH-6800. The Pub/Sub transport had no health check at all. Pub/Sub has no long-lived connection to watch, so this
/// reports whether the API clients exist and whether any listener has given up: a listener that failed
/// <see cref="PubsubOptions.MaxRetryCount" /> times in a row marks itself <see cref="TransportConnectionState.Disconnected" />
/// and stays dead, and one that is still retrying reads <see cref="TransportConnectionState.Reconnecting" />
/// </summary>
internal class PubsubHealthCheck : WolverineTransportHealthCheck
{
    private readonly PubsubTransport _transport;
    private readonly IWolverineRuntime _runtime;

    public PubsubHealthCheck(PubsubTransport transport, IWolverineRuntime runtime)
    {
        _transport = transport;
        _runtime = runtime;
    }

    public override string TransportName => "Google Cloud Platform Pub/Sub";
    public override string Protocol => _transport.Protocol;

    public override Task<TransportHealthResult> CheckHealthAsync(CancellationToken cancellationToken = default)
    {
        var data = new Dictionary<string, object>
        {
            ["ProjectId"] = _transport.ProjectId
        };

        if (_transport.PublisherApiClient == null || _transport.SubscriberApiClient == null)
        {
            return result(TransportHealthStatus.Unhealthy, "The Pub/Sub API clients have not been built; the transport is not connected", data);
        }

        var tenantsNotConnected = _transport.Tenants
            .Where(x => x.Clients?.PublisherApiClient == null || x.Clients.SubscriberApiClient == null)
            .Select(x => x.TenantId)
            .ToArray();
        if (tenantsNotConnected.Length > 0)
        {
            data["TenantsNotConnected"] = tenantsNotConnected;
            return result(TransportHealthStatus.Degraded,
                $"The Pub/Sub clients of tenant(s) {string.Join(", ", tenantsNotConnected)} have not been built", data);
        }

        IReadOnlyList<EndpointHealthSnapshot> snapshots;
        try
        {
            snapshots = _runtime.Endpoints.CollectEndpointHealth();
        }
        catch (Exception)
        {
            return result(TransportHealthStatus.Healthy, null, data);
        }

        var listeners = snapshots
            .Where(x => x.Direction == EndpointDirection.Listening && x.Uri.Scheme == _transport.Protocol)
            .Where(x => x.Status != nameof(ListeningStatus.Stopped))
            .ToArray();

        var gaveUp = listeners.Where(x => x.ConnectionState == TransportConnectionState.Disconnected)
            .Select(x => x.Uri.ToString()).ToArray();
        var retrying = listeners.Where(x => x.ConnectionState == TransportConnectionState.Reconnecting)
            .Select(x => x.Uri.ToString()).ToArray();

        data["Listeners"] = listeners.Length;

        if (gaveUp.Length > 0)
        {
            data["ListenersDisconnected"] = gaveUp;
            return result(TransportHealthStatus.Degraded,
                $"{gaveUp.Length} Pub/Sub listener(s) gave up after repeated failures and are not receiving: {string.Join(", ", gaveUp)}",
                data);
        }

        if (retrying.Length > 0)
        {
            data["ListenersReconnecting"] = retrying;
            return result(TransportHealthStatus.Degraded,
                $"{retrying.Length} Pub/Sub listener(s) are retrying after a failure: {string.Join(", ", retrying)}",
                data);
        }

        return result(TransportHealthStatus.Healthy, null, data);
    }

    private Task<TransportHealthResult> result(TransportHealthStatus status, string? message,
        Dictionary<string, object> data)
    {
        return Task.FromResult(new TransportHealthResult(TransportName, Protocol, status, message,
            (_runtime.DurabilitySettings?.Clock ?? TimeProvider.System).GetUtcNow(), data));
    }
}
