using Azure;
using Azure.Core;
using JasperFx.Core.Reflection;
using Wolverine.Configuration;

namespace Wolverine.AzureEventHubs;

public static class AzureEventHubsTransportExtensions
{
    internal static AzureEventHubsTransport AzureEventHubsTransport(this WolverineOptions options)
    {
        return options.Transports.GetOrCreate<AzureEventHubsTransport>();
    }

    /// <summary>
    /// Connect to Azure Event Hubs with a connection string
    /// </summary>
    /// <param name="options"></param>
    /// <param name="connectionString">The connection string of the namespace, or of its only event hub in use</param>
    /// <returns></returns>
    public static AzureEventHubsConfiguration UseAzureEventHubs(this WolverineOptions options, string connectionString)
    {
        ArgumentException.ThrowIfNullOrWhiteSpace(connectionString);

        var transport = options.AzureEventHubsTransport();
        transport.ConnectionString = connectionString;

        return new AzureEventHubsConfiguration(transport, options);
    }

    /// <summary>
    /// Connect to an Azure Event Hubs namespace with a TokenCredential, such as a managed identity
    /// </summary>
    /// <param name="options"></param>
    /// <param name="fullyQualifiedNamespace">For example <c>mynamespace.servicebus.windows.net</c></param>
    /// <param name="tokenCredential"></param>
    /// <returns></returns>
    public static AzureEventHubsConfiguration UseAzureEventHubs(this WolverineOptions options,
        string fullyQualifiedNamespace, TokenCredential tokenCredential)
    {
        ArgumentNullException.ThrowIfNull(tokenCredential);

        return useNamespace(options, fullyQualifiedNamespace, x => x.TokenCredential = tokenCredential);
    }

    /// <summary>
    /// Connect to an Azure Event Hubs namespace with a shared access key
    /// </summary>
    /// <param name="options"></param>
    /// <param name="fullyQualifiedNamespace">For example <c>mynamespace.servicebus.windows.net</c></param>
    /// <param name="namedKeyCredential"></param>
    /// <returns></returns>
    public static AzureEventHubsConfiguration UseAzureEventHubs(this WolverineOptions options,
        string fullyQualifiedNamespace, AzureNamedKeyCredential namedKeyCredential)
    {
        ArgumentNullException.ThrowIfNull(namedKeyCredential);

        return useNamespace(options, fullyQualifiedNamespace, x => x.NamedKeyCredential = namedKeyCredential);
    }

    /// <summary>
    /// Connect to an Azure Event Hubs namespace with a shared access signature
    /// </summary>
    /// <param name="options"></param>
    /// <param name="fullyQualifiedNamespace">For example <c>mynamespace.servicebus.windows.net</c></param>
    /// <param name="sasCredential"></param>
    /// <returns></returns>
    public static AzureEventHubsConfiguration UseAzureEventHubs(this WolverineOptions options,
        string fullyQualifiedNamespace, AzureSasCredential sasCredential)
    {
        ArgumentNullException.ThrowIfNull(sasCredential);

        return useNamespace(options, fullyQualifiedNamespace, x => x.SasCredential = sasCredential);
    }

    private static AzureEventHubsConfiguration useNamespace(WolverineOptions options, string fullyQualifiedNamespace,
        Action<AzureEventHubsTransport> applyCredential)
    {
        ArgumentException.ThrowIfNullOrWhiteSpace(fullyQualifiedNamespace);

        var transport = options.AzureEventHubsTransport();
        transport.FullyQualifiedNamespace = fullyQualifiedNamespace;
        applyCredential(transport);

        return new AzureEventHubsConfiguration(transport, options);
    }

    /// <summary>
    /// Listen to an event hub, which must already exist. Needs a checkpoint store: see
    /// <see cref="AzureEventHubsConfiguration.CheckpointToBlobStorage" />. Each partition is read in order, and different
    /// partitions at the same time, inline processing included
    /// </summary>
    /// <param name="options"></param>
    /// <param name="eventHubName"></param>
    /// <returns></returns>
    public static AzureEventHubListenerConfiguration ListenToAzureEventHub(this WolverineOptions options,
        string eventHubName)
    {
        ArgumentException.ThrowIfNullOrWhiteSpace(eventHubName);

        var transport = options.AzureEventHubsTransport();
        var hub = transport.Hubs[transport.MaybeCorrectName(eventHubName)];
        hub.EndpointName = eventHubName;
        hub.IsListener = true;

        return new AzureEventHubListenerConfiguration(hub);
    }

    /// <summary>
    /// Publish messages to an event hub. The hub must already exist. A message's group id, or else its partition key,
    /// picks the partition; without either, the service spreads messages over the partitions
    /// </summary>
    /// <param name="publishing"></param>
    /// <param name="eventHubName"></param>
    /// <returns></returns>
    public static AzureEventHubSubscriberConfiguration ToAzureEventHub(this IPublishToExpression publishing,
        string eventHubName)
    {
        ArgumentException.ThrowIfNullOrWhiteSpace(eventHubName);

        var transport = publishing.As<PublishingExpression>().Parent.AzureEventHubsTransport();
        var hub = transport.Hubs[transport.MaybeCorrectName(eventHubName)];
        hub.EndpointName = eventHubName;

        // This is necessary unfortunately to hook up the subscription rules
        publishing.To(hub.Uri);

        return new AzureEventHubSubscriberConfiguration(hub);
    }
}
