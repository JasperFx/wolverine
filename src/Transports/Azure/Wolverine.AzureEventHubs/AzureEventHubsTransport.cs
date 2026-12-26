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
    public LightweightCache<string, AzureEventHub> Hubs { get; }

    // Contains the shared access key, so diagnostics get ConnectionSummary instead
    [IgnoreDescription]
    public string? ConnectionString { get; set; }

    /// <summary>
    /// The configured connection string with its secrets masked. Safe to render in diagnostic output.
    /// </summary>
    public string? ConnectionSummary => ConnectionString == null
        ? null
        : ConnectionStringRedactor.Redact(ConnectionString, "SharedAccessKey", "SharedAccessSignature");

    public string? FullyQualifiedNamespace { get; set; }

    [IgnoreDescription]
    public TokenCredential? TokenCredential { get; set; }

    [IgnoreDescription]
    public AzureNamedKeyCredential? NamedKeyCredential { get; set; }

    [IgnoreDescription]
    public AzureSasCredential? SasCredential { get; set; }

    /// <summary>
    /// Options for every producer this transport creates, such as the transport type, proxy and retries
    /// </summary>
    [IgnoreDescription]
    public EventHubProducerClientOptions ProducerOptions { get; } = new();

    /// <summary>
    /// The consumer group of every listener that does not name its own. The default is <c>$Default</c>
    /// </summary>
    public string ConsumerGroup { get; set; } = EventHubConsumerClient.DefaultConsumerGroupName;

    /// <summary>
    /// Where listeners keep their checkpoints and agree on who reads which partition. Not needed for sending
    /// </summary>
    [IgnoreDescription]
    public CheckpointStore? CheckpointStore { get; set; }

    /// <summary>
    /// The container behind <see cref="CheckpointStore" /> when Wolverine may create it
    /// </summary>
    [IgnoreDescription]
    internal BlobContainerClient? CheckpointContainer { get; set; }

    internal List<Action<EventProcessorOptions>> ProcessorConfigurations { get; } = [];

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

    internal EventHubProcessor CreateProcessor(AzureEventHub hub, CheckpointStore store)
    {
        var options = new EventProcessorOptions();
        foreach (var configure in ProcessorConfigurations) configure(options);

        // For Latest, the listener has saved a checkpoint for every partition it found. One without a checkpoint was
        // added to the hub since, so all of its events are new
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
