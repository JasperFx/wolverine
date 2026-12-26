using Azure;
using Azure.Core;
using Azure.Identity;
using JasperFx.Core;
using JasperFx.Core.Reflection;
using Wolverine.Configuration;

namespace Wolverine.AzureEventHubs;

public static class AzureEventHubsTransportExtensions
{
    internal static AzureEventHubsTransport AzureEventHubsTransport(this WolverineOptions options, BrokerName? name = null)
    {
        return options.Transports.GetOrCreate<AzureEventHubsTransport>(name);
    }

    /// <summary>
    /// Connect to Azure Event Hubs with a connection string
    /// </summary>
    /// <param name="options"></param>
    /// <param name="connectionString">The connection string of the namespace, or of its only event hub in use</param>
    /// <returns></returns>
    public static AzureEventHubsConfiguration UseAzureEventHubs(this WolverineOptions options, string connectionString)
    {
        return useConnectionString(options, null, connectionString);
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
        return useNamespace(options, null, fullyQualifiedNamespace, x => x.TokenCredential = tokenCredential);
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
        return useNamespace(options, null, fullyQualifiedNamespace, x => x.NamedKeyCredential = namedKeyCredential);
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
        return useNamespace(options, null, fullyQualifiedNamespace, x => x.SasCredential = sasCredential);
    }

    /// <summary>
    /// Connect to Azure Event Hubs with the named connection string from IConfiguration, such as the one a .NET Aspire
    /// AppHost supplies for <c>builder.AddAzureEventHubs("name")</c>. The value is read when the application starts, and
    /// is either a full connection string, or just the namespace, with or without <c>Endpoint=</c>, for which
    /// <paramref name="tokenCredential" /> is used. The event hub and consumer group Aspire adds for a single resource
    /// are ignored: name them where you listen and publish
    /// </summary>
    /// <param name="options"></param>
    /// <param name="connectionStringName">Key of the expected connection string from IConfiguration</param>
    /// <param name="tokenCredential">The credential for a namespace. The default is a <c>DefaultAzureCredential</c></param>
    /// <returns></returns>
    public static AzureEventHubsConfiguration UseAzureEventHubsUsingNamedConnection(this WolverineOptions options,
        string connectionStringName, TokenCredential? tokenCredential = null)
    {
        return useNamedConnection(options, null, connectionStringName, tokenCredential);
    }

    /// <summary>
    /// Connect to an additional Azure Event Hubs namespace with a connection string
    /// </summary>
    /// <param name="options"></param>
    /// <param name="brokerName"></param>
    /// <param name="connectionString">The connection string of the namespace, or of its only event hub in use</param>
    /// <returns></returns>
    public static AzureEventHubsConfiguration AddNamedAzureEventHubsBroker(this WolverineOptions options,
        BrokerName brokerName, string connectionString)
    {
        ArgumentNullException.ThrowIfNull(brokerName);
        return useConnectionString(options, brokerName, connectionString);
    }

    /// <summary>
    /// Connect to an additional Azure Event Hubs namespace with a TokenCredential, such as a managed identity
    /// </summary>
    /// <param name="options"></param>
    /// <param name="brokerName"></param>
    /// <param name="fullyQualifiedNamespace">For example <c>mynamespace.servicebus.windows.net</c></param>
    /// <param name="tokenCredential"></param>
    /// <returns></returns>
    public static AzureEventHubsConfiguration AddNamedAzureEventHubsBroker(this WolverineOptions options,
        BrokerName brokerName, string fullyQualifiedNamespace, TokenCredential tokenCredential)
    {
        ArgumentNullException.ThrowIfNull(brokerName);
        ArgumentNullException.ThrowIfNull(tokenCredential);
        return useNamespace(options, brokerName, fullyQualifiedNamespace, x => x.TokenCredential = tokenCredential);
    }

    /// <summary>
    /// Connect to an additional Azure Event Hubs namespace with a shared access key
    /// </summary>
    /// <param name="options"></param>
    /// <param name="brokerName"></param>
    /// <param name="fullyQualifiedNamespace">For example <c>mynamespace.servicebus.windows.net</c></param>
    /// <param name="namedKeyCredential"></param>
    /// <returns></returns>
    public static AzureEventHubsConfiguration AddNamedAzureEventHubsBroker(this WolverineOptions options,
        BrokerName brokerName, string fullyQualifiedNamespace, AzureNamedKeyCredential namedKeyCredential)
    {
        ArgumentNullException.ThrowIfNull(brokerName);
        ArgumentNullException.ThrowIfNull(namedKeyCredential);
        return useNamespace(options, brokerName, fullyQualifiedNamespace, x => x.NamedKeyCredential = namedKeyCredential);
    }

    /// <summary>
    /// Connect to an additional Azure Event Hubs namespace with a shared access signature
    /// </summary>
    /// <param name="options"></param>
    /// <param name="brokerName"></param>
    /// <param name="fullyQualifiedNamespace">For example <c>mynamespace.servicebus.windows.net</c></param>
    /// <param name="sasCredential"></param>
    /// <returns></returns>
    public static AzureEventHubsConfiguration AddNamedAzureEventHubsBroker(this WolverineOptions options,
        BrokerName brokerName, string fullyQualifiedNamespace, AzureSasCredential sasCredential)
    {
        ArgumentNullException.ThrowIfNull(brokerName);
        ArgumentNullException.ThrowIfNull(sasCredential);
        return useNamespace(options, brokerName, fullyQualifiedNamespace, x => x.SasCredential = sasCredential);
    }

    /// <summary>
    /// Connect to an additional Azure Event Hubs namespace with the named connection string from IConfiguration, read
    /// as in <see cref="UseAzureEventHubsUsingNamedConnection" />
    /// </summary>
    /// <param name="options"></param>
    /// <param name="brokerName"></param>
    /// <param name="connectionStringName">Key of the expected connection string from IConfiguration</param>
    /// <param name="tokenCredential">The credential for a namespace. The default is a <c>DefaultAzureCredential</c></param>
    /// <returns></returns>
    public static AzureEventHubsConfiguration AddNamedAzureEventHubsBrokerUsingNamedConnection(
        this WolverineOptions options, BrokerName brokerName, string connectionStringName,
        TokenCredential? tokenCredential = null)
    {
        ArgumentNullException.ThrowIfNull(brokerName);
        return useNamedConnection(options, brokerName, connectionStringName, tokenCredential);
    }

    private static AzureEventHubsConfiguration useConnectionString(WolverineOptions options, BrokerName? brokerName,
        string connectionString)
    {
        ArgumentException.ThrowIfNullOrWhiteSpace(connectionString);

        var transport = options.AzureEventHubsTransport(brokerName);
        transport.ConnectionString = connectionString;

        return new AzureEventHubsConfiguration(transport, options);
    }

    private static AzureEventHubsConfiguration useNamespace(WolverineOptions options, BrokerName? brokerName,
        string fullyQualifiedNamespace, Action<AzureEventHubsTransport> applyCredential)
    {
        ArgumentException.ThrowIfNullOrWhiteSpace(fullyQualifiedNamespace);

        var transport = options.AzureEventHubsTransport(brokerName);
        transport.FullyQualifiedNamespace = fullyQualifiedNamespace;
        applyCredential(transport);

        return new AzureEventHubsConfiguration(transport, options);
    }

    private static AzureEventHubsConfiguration useNamedConnection(WolverineOptions options, BrokerName? brokerName,
        string connectionStringName, TokenCredential? tokenCredential)
    {
        ArgumentException.ThrowIfNullOrWhiteSpace(connectionStringName);

        var transport = options.AzureEventHubsTransport(brokerName);
        options.ApplyNamedConnectionString("Azure Event Hubs", connectionStringName, "AddAzureEventHubs",
            value => ApplyNamedConnection(transport, value, tokenCredential));

        return new AzureEventHubsConfiguration(transport, options);
    }

    internal static void ApplyNamedConnection(AzureEventHubsTransport transport, string value,
        TokenCredential? tokenCredential)
    {
        // Aspire adds EntityPath and ConsumerGroup when a project references one hub or group. The SDK refuses a client
        // for any other hub than the one in EntityPath
        var kept = value.Split(';', StringSplitOptions.RemoveEmptyEntries | StringSplitOptions.TrimEntries)
            .Where(x => !hasKey(x, "EntityPath") && !hasKey(x, "ConsumerGroup")).ToArray();

        if (kept.Length > 1)
        {
            transport.ConnectionString = kept.Join(";");
            return;
        }

        // Only an address, which is what Aspire supplies for a namespace in Azure
        var address = kept.Length == 0 ? string.Empty : kept[0];
        if (hasKey(address, "Endpoint")) address = address.Split('=', 2)[1].Trim();

        // "https://name.servicebus.windows.net:443/", "sb://name.servicebus.windows.net/" or only the host name
        transport.FullyQualifiedNamespace = Uri.TryCreate(address, UriKind.Absolute, out var uri) && uri.Host.IsNotEmpty()
            ? uri.Host
            : address.TrimEnd('/');
        transport.TokenCredential = tokenCredential ?? new DefaultAzureCredential();

        static bool hasKey(string segment, string key)
        {
            return segment.Split('=', 2) is [var name, _] && name.Trim().EqualsIgnoreCase(key);
        }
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
        return listenTo(options.AzureEventHubsTransport(), eventHubName);
    }

    /// <summary>
    /// Listen to an event hub of a namespace added with one of the AddNamedAzureEventHubsBroker() methods, which needs
    /// a checkpoint store of its own
    /// </summary>
    /// <param name="options"></param>
    /// <param name="brokerName"></param>
    /// <param name="eventHubName"></param>
    /// <returns></returns>
    public static AzureEventHubListenerConfiguration ListenToAzureEventHubOnNamedBroker(this WolverineOptions options,
        BrokerName brokerName, string eventHubName)
    {
        ArgumentNullException.ThrowIfNull(brokerName);
        return listenTo(options.AzureEventHubsTransport(brokerName), eventHubName);
    }

    private static AzureEventHubListenerConfiguration listenTo(AzureEventHubsTransport transport, string eventHubName)
    {
        var hub = hubFor(transport, eventHubName);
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
        return publishTo(publishing, null, eventHubName);
    }

    /// <summary>
    /// Publish messages to an event hub of a namespace added with one of the AddNamedAzureEventHubsBroker() methods
    /// </summary>
    /// <param name="publishing"></param>
    /// <param name="brokerName"></param>
    /// <param name="eventHubName"></param>
    /// <returns></returns>
    public static AzureEventHubSubscriberConfiguration ToAzureEventHubOnNamedBroker(this IPublishToExpression publishing,
        BrokerName brokerName, string eventHubName)
    {
        ArgumentNullException.ThrowIfNull(brokerName);
        return publishTo(publishing, brokerName, eventHubName);
    }

    private static AzureEventHubSubscriberConfiguration publishTo(IPublishToExpression publishing,
        BrokerName? brokerName, string eventHubName)
    {
        var hub = hubFor(publishing.As<PublishingExpression>().Parent.AzureEventHubsTransport(brokerName), eventHubName);

        // This is necessary unfortunately to hook up the subscription rules
        publishing.To(hub.Uri);

        return new AzureEventHubSubscriberConfiguration(hub);
    }

    private static AzureEventHub hubFor(AzureEventHubsTransport transport, string eventHubName)
    {
        ArgumentException.ThrowIfNullOrWhiteSpace(eventHubName);

        var hub = transport.Hubs[transport.MaybeCorrectName(eventHubName)];
        hub.EndpointName = eventHubName;
        return hub;
    }
}
