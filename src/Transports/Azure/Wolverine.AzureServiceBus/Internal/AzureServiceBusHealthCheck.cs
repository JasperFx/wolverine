using Microsoft.Extensions.Logging;
using Microsoft.Extensions.Logging.Abstractions;
using Wolverine.Transports;

namespace Wolverine.AzureServiceBus.Internal;

internal class AzureServiceBusHealthCheck : WolverineTransportHealthCheck
{
    private readonly AzureServiceBusTransport _transport;
    private readonly ILogger _logger;
    private readonly TimeProvider _clock;

    // GH-6821. Each result is stamped on the application's clock
    public AzureServiceBusHealthCheck(AzureServiceBusTransport transport, ILogger<AzureServiceBusHealthCheck>? logger = null, TimeProvider? clock = null)
    {
        _transport = transport;
        _logger = logger ?? NullLogger<AzureServiceBusHealthCheck>.Instance;
        _clock = clock ?? TimeProvider.System;
    }

    public override string TransportName => "Azure Service Bus";

    // GH-6445. A named broker's transport has its own scheme, which is what its endpoint URIs carry
    public override string Protocol => _transport.Protocol;

    public override async Task<TransportHealthResult> CheckHealthAsync(CancellationToken cancellationToken = default)
    {
        var status = TransportHealthStatus.Healthy;
        string? message = null;
        var data = new Dictionary<string, object>();

        try
        {
            var managementClient = _transport.ManagementClient;
            data["HasManagementClient"] = true;

            // Lightweight probe: check namespace properties
            var nsProperties = await managementClient.GetNamespacePropertiesAsync(cancellationToken);
            data["Namespace"] = nsProperties?.Value?.Name ?? "unknown";
        }
        catch (Exception ex)
        {
            status = TransportHealthStatus.Unhealthy;
            message = $"Azure Service Bus connectivity check failed: {ex.Message}";
            data["HasManagementClient"] = false;
        }

        return new TransportHealthResult(TransportName, Protocol, status, message,
            _clock.GetUtcNow(), data);
    }

    public override async Task<long?> GetBrokerQueueDepthAsync(Uri endpointUri,
        CancellationToken cancellationToken = default)
    {
        // GH-6445. This transport's own scheme, so an endpoint on a named broker is answered by that broker's health check
        if (!endpointUri.Scheme.Equals(_transport.Protocol, StringComparison.OrdinalIgnoreCase)) return null;

        // Only a queue has a depth to read. Topics and subscriptions are asb://topic/...
        if (!endpointUri.Host.Equals("queue", StringComparison.OrdinalIgnoreCase)) return null;

        var queueName = endpointUri.Segments.LastOrDefault()?.TrimEnd('/');
        if (string.IsNullOrEmpty(queueName)) return null;
        queueName = Uri.UnescapeDataString(queueName);

        try
        {
            var managementClient = _transport.ManagementClient;
            var runtimeProps = await managementClient.GetQueueRuntimePropertiesAsync(queueName, cancellationToken);
            return runtimeProps.Value.ActiveMessageCount;
        }
        catch (Exception e)
        {
            _logger.LogWarning(e, "Unable to read the broker queue depth for {Uri} from Azure Service Bus", endpointUri);
            return null;
        }
    }
}
