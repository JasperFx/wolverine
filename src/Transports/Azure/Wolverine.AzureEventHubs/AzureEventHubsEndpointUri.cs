namespace Wolverine.AzureEventHubs;

/// <summary>
/// Builds canonical Wolverine endpoint <see cref="Uri"/> values for Azure Event Hubs transport endpoints.
/// </summary>
public static class AzureEventHubsEndpointUri
{
    /// <summary>
    /// Builds a URI referencing an event hub endpoint in the canonical form <c>eventhubs://hub/{eventHubName}</c>.
    /// </summary>
    /// <param name="eventHubName">The event hub name.</param>
    /// <returns>A <see cref="Uri"/> of the form <c>eventhubs://hub/{eventHubName}</c>.</returns>
    /// <example><c>AzureEventHubsEndpointUri.Hub("orders")</c> returns <c>eventhubs://hub/orders</c>.</example>
    /// <exception cref="ArgumentException">Thrown when <paramref name="eventHubName"/> is null, empty, or whitespace.</exception>
    public static Uri Hub(string eventHubName)
    {
        ArgumentException.ThrowIfNullOrWhiteSpace(eventHubName);
        return new Uri($"{AzureEventHubsTransport.ProtocolName}://{AzureEventHubsTransport.HubHost}/{eventHubName}");
    }
}
