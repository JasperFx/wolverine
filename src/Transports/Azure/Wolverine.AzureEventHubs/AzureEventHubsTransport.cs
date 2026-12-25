using System.Collections.Concurrent;
using Azure;
using Azure.Core;
using Azure.Messaging.EventHubs;
using Azure.Messaging.EventHubs.Producer;
using JasperFx.Core;
using JasperFx.Descriptors;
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

        if (ConnectionString.IsEmpty())
        {
            throw new InvalidOperationException(
                $"No connection is configured for Azure Event Hubs, needed by {Protocol}://{HubHost}/{hubName}. Call UseAzureEventHubs() with a connection string, or with a namespace and a credential");
        }

        return new EventHubProducerClient(ConnectionString, hubName, options);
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
