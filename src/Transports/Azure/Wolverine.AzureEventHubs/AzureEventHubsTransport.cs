using System.Collections.Concurrent;
using Azure;
using Azure.Core;
using Azure.Messaging.EventHubs;
using Azure.Messaging.EventHubs.Consumer;
using Azure.Messaging.EventHubs.Primitives;
using Azure.Messaging.EventHubs.Producer;
using Azure.Storage.Blobs;
using JasperFx.Core;
using JasperFx.Descriptors;
using Wolverine.AzureEventHubs.Internal;
using Wolverine.Configuration;
using Wolverine.Runtime;
using Wolverine.Transports;

namespace Wolverine.AzureEventHubs;

public class AzureEventHubsTransport : BrokerTransport<AzureEventHub>, IAsyncDisposable
{
    public const string ProtocolName = "eventhubs";
    internal const string HubHost = "hub";
    internal static readonly TimeSpan IdleReportInterval = 30.Seconds();

    // One producer per hub, shared by every sender to it. Each holds an AMQP connection of its own
    private readonly ConcurrentDictionary<string, Lazy<EventHubProducerClient>> _producers = new();

    public AzureEventHubsTransport() : this(ProtocolName)
    {
    }

    public AzureEventHubsTransport(string protocol) : base(protocol, "Azure Event Hubs", ["azure", "azureeventhubs"])
    {
        Hubs = new LightweightCache<string, AzureEventHub>(name => new AzureEventHub(this, name));
    }

    [IgnoreDescription]
    internal LightweightCache<string, AzureEventHub> Hubs { get; }

    // Contains the shared access key, so diagnostics get ConnectionSummary instead
    [IgnoreDescription]
    internal string? ConnectionString { get; set; }

    /// <summary>
    /// The configured connection string with its secrets masked. Safe to render in diagnostic output.
    /// </summary>
    public string? ConnectionSummary => ConnectionString == null
        ? null
        : ConnectionStringRedactor.Redact(ConnectionString, "SharedAccessKey", "SharedAccessSignature");

    public string? FullyQualifiedNamespace { get; set; }

    [IgnoreDescription]
    internal TokenCredential? TokenCredential { get; set; }

    [IgnoreDescription]
    internal AzureNamedKeyCredential? NamedKeyCredential { get; set; }

    [IgnoreDescription]
    internal AzureSasCredential? SasCredential { get; set; }

    /// <summary>
    /// Options for every producer this transport creates, such as the transport type, proxy and retries
    /// </summary>
    [IgnoreDescription]
    internal EventHubProducerClientOptions ProducerOptions { get; } = new();

    /// <summary>
    /// The consumer group of every listener that does not name its own. The default is <c>$Default</c>
    /// </summary>
    public string ConsumerGroup { get; set; } = EventHubConsumerClient.DefaultConsumerGroupName;

    /// <summary>
    /// Where listeners keep their checkpoints and agree on who reads which partition. Not needed for sending
    /// </summary>
    [IgnoreDescription]
    internal CheckpointStore? CheckpointStore { get; set; }

    /// <summary>
    /// The container behind <see cref="CheckpointStore" /> when Wolverine may create it
    /// </summary>
    [IgnoreDescription]
    internal BlobContainerClient? CheckpointContainer { get; set; }

    /// <summary>
    /// The hub for messages that fail for good on a listener with a native dead letter queue
    /// </summary>
    public string DeadLetterHubName { get; set; } = DeadLetterQueueConstants.DefaultQueueName;

    internal AzureEventHub DeadLetterHub => Hubs[MaybeCorrectName(DeadLetterHubName)];

    // Known from the start, so that AutoProvision and the resource checks find out when it is missing
    protected override void tryBuildSystemEndpoints(IWolverineRuntime runtime)
    {
        if (Hubs.Any(x => x is { IsListener: true, NativeDeadLetterQueueEnabled: true })) DeadLetterHub.Compile(runtime);
    }

    internal List<Action<EventProcessorOptions>> ProcessorConfigurations { get; } = [];

    internal ConsumerGroupVerifier? ConsumerGroupVerifier { get; set; }

    // The ones that are running, for the health check
    private readonly ConcurrentDictionary<EventHubListener, bool> _listeners = new();
    internal ICollection<EventHubListener> Listeners => _listeners.Keys;
    internal void Register(EventHubListener listener) => _listeners[listener] = true;
    internal void Unregister(EventHubListener listener) => _listeners.TryRemove(listener, out _);

    public override WolverineTransportHealthCheck BuildHealthCheck(IWolverineRuntime runtime)
    {
        return new AzureEventHubsHealthCheck(this, runtime.DurabilitySettings.Clock);
    }

    public override Uri ResourceUri
    {
        get
        {
            var host = DescribeEndpoint();
            return host.IsEmpty() ? new Uri($"{Protocol}://") : new Uri($"{Protocol}://{host}");
        }
    }

    public override string? DescribeEndpoint()
    {
        if (FullyQualifiedNamespace.IsNotEmpty()) return FullyQualifiedNamespace;
        if (ConnectionString.IsEmpty()) return null;

        try
        {
            return EventHubsConnectionStringProperties.Parse(ConnectionString).Endpoint?.Host;
        }
        catch (FormatException)
        {
            // Only a description. Connecting reports a malformed connection string
            return null;
        }
    }

    /// <summary>
    /// Event hub names allow letters, numbers, periods, hyphens and underscores. Anything else becomes an underscore
    /// </summary>
    public override string SanitizeIdentifier(string identifier)
    {
        return string.Create(identifier.Length, identifier, static (span, source) =>
        {
            for (var i = 0; i < source.Length; i++)
            {
                var c = source[i];
                span[i] = char.IsAsciiLetterOrDigit(c) || c is '.' or '-' or '_' ? c : '_';
            }
        });
    }

    protected override IEnumerable<AzureEventHub> endpoints() => Hubs;

    protected override AzureEventHub findEndpointByUri(Uri uri)
    {
        if (uri.Host != HubHost || uri.Segments.Length != 2)
        {
            throw new ArgumentOutOfRangeException(nameof(uri),
                $"Azure Event Hubs Uris must use the format '{Protocol}://{HubHost}/{{eventHubName}}': {uri}");
        }

        return Hubs[Uri.UnescapeDataString(uri.Segments[1].TrimEnd('/'))];
    }

    // Each client connects on first use
    public override ValueTask ConnectAsync(IWolverineRuntime runtime) => ValueTask.CompletedTask;

    public override IEnumerable<PropertyColumn> DiagnosticColumns()
    {
        yield return new PropertyColumn("Event Hub", nameof(AzureEventHub.HubName));
    }

    internal EventHubProducerClient ProducerFor(string hubName)
    {
        return _producers
            .GetOrAdd(hubName, name => new Lazy<EventHubProducerClient>(() => CreateProducer(name, ProducerOptions)))
            .Value;
    }

    /// <summary>
    /// A producer the caller owns and must dispose
    /// </summary>
    internal EventHubProducerClient CreateProducer(string hubName, EventHubProducerClientOptions options)
    {
        if (FullyQualifiedNamespace.IsNotEmpty())
        {
            if (TokenCredential != null)
            {
                return new EventHubProducerClient(FullyQualifiedNamespace, hubName, TokenCredential, options);
            }

            if (NamedKeyCredential != null)
            {
                return new EventHubProducerClient(FullyQualifiedNamespace, hubName, NamedKeyCredential, options);
            }

            if (SasCredential != null)
            {
                return new EventHubProducerClient(FullyQualifiedNamespace, hubName, SasCredential, options);
            }
        }

        return new EventHubProducerClient(requireConnectionString(hubName), hubName, options);
    }

    /// <summary>
    /// Reads a partition without taking it from the consumer that owns it. For checks only
    /// </summary>
    internal PartitionReceiver CreateReceiver(AzureEventHub hub, EventHubsRetryOptions retries)
    {
        // Connects the way the listener does, a proxy included
        var options = new PartitionReceiverOptions
        {
            ConnectionOptions = buildProcessorOptions().ConnectionOptions,
            RetryOptions = retries
        };

        // Every hub has a partition 0
        const string partitionId = "0";
        var group = hub.EffectiveConsumerGroup;
        var position = EventPosition.Latest;

        if (FullyQualifiedNamespace.IsNotEmpty())
        {
            if (TokenCredential != null)
            {
                return new PartitionReceiver(group, partitionId, position, FullyQualifiedNamespace, hub.HubName,
                    TokenCredential, options);
            }

            if (NamedKeyCredential != null)
            {
                return new PartitionReceiver(group, partitionId, position, FullyQualifiedNamespace, hub.HubName,
                    NamedKeyCredential, options);
            }

            if (SasCredential != null)
            {
                return new PartitionReceiver(group, partitionId, position, FullyQualifiedNamespace, hub.HubName,
                    SasCredential, options);
            }
        }

        return new PartitionReceiver(group, partitionId, position, requireConnectionString(hub.HubName), hub.HubName,
            options);
    }

    private string requireConnectionString(string hubName)
    {
        return ConnectionString.IsNotEmpty()
            ? ConnectionString
            : throw new InvalidOperationException(
                $"No connection is configured for Azure Event Hubs, needed by {Protocol}://{HubHost}/{hubName}. Call UseAzureEventHubs() with a connection string, or with a namespace and a credential");
    }

    internal CheckpointStore RequireCheckpointStore(Uri listener)
    {
        return CheckpointStore ?? throw new InvalidOperationException(
            $"Listening to {listener} needs somewhere to keep checkpoints, because Event Hubs does not remember what a consumer has read. Call CheckpointToBlobStorage() or CheckpointTo() after UseAzureEventHubs()");
    }

    private EventProcessorOptions buildProcessorOptions()
    {
        var options = new EventProcessorOptions();
        foreach (var configure in ProcessorConfigurations) configure(options);
        return options;
    }

    /// <summary>
    /// For a client that asks about a hub on a listener's behalf. It connects the way the listener does, a proxy
    /// included: an application that only listens may have configured nothing for its producers
    /// </summary>
    internal EventHubProducerClientOptions ListenerClientOptions()
    {
        var processor = buildProcessorOptions();
        return new EventHubProducerClientOptions
        {
            ConnectionOptions = processor.ConnectionOptions,
            RetryOptions = processor.RetryOptions
        };
    }

    internal EventHubProcessor CreateProcessor(AzureEventHub hub, CheckpointStore store)
    {
        var options = buildProcessorOptions();

        // Has the SDK report in on a quiet partition too, which is how a listener learns that a problem is over. It
        // does not hold back events: whatever has arrived is delivered at once
        options.MaximumWaitTime ??= IdleReportInterval;

        // For Latest, the listener saves where a partition ended at startup as its first checkpoint, before the
        // processor looks one up. A partition that still has none was added to the hub since, so all of its events are
        // new
        options.DefaultStartingPosition =
            hub.StartingPosition == EventPosition.Latest ? EventPosition.Earliest : hub.StartingPosition;

        var batchSize = hub.MaximumMessagesToReceive;
        var group = hub.EffectiveConsumerGroup;

        if (FullyQualifiedNamespace.IsNotEmpty())
        {
            if (TokenCredential != null)
            {
                return new EventHubProcessor(store, batchSize, group, FullyQualifiedNamespace, hub.HubName,
                    TokenCredential, options);
            }

            if (NamedKeyCredential != null)
            {
                return new EventHubProcessor(store, batchSize, group, FullyQualifiedNamespace, hub.HubName,
                    NamedKeyCredential, options);
            }

            if (SasCredential != null)
            {
                return new EventHubProcessor(store, batchSize, group, FullyQualifiedNamespace, hub.HubName,
                    SasCredential, options);
            }
        }

        return new EventHubProcessor(store, batchSize, group, requireConnectionString(hub.HubName), hub.HubName, options);
    }

    public async ValueTask DisposeAsync()
    {
        foreach (var hubName in _producers.Keys)
        {
            if (_producers.TryRemove(hubName, out var producer) && producer.IsValueCreated)
            {
                await producer.Value.DisposeAsync();
            }
        }
    }
}
