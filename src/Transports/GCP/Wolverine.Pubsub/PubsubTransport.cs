using System.Text.RegularExpressions;
using Google.Api.Gax;
using Google.Cloud.PubSub.V1;
using JasperFx.Core;
using JasperFx.Descriptors;
using Wolverine.Configuration;
using Wolverine.Pubsub.Internal;
using Wolverine.Runtime;
using Wolverine.Transports;
using Wolverine.Util;

namespace Wolverine.Pubsub;

public class PubsubTransport : BrokerTransport<PubsubEndpoint>, IAsyncDisposable, IDescribeReplyEndpointSetup
{
    /// <summary>
    ///     GH-6792. What gives this transport a reply endpoint, for the error request/reply throws without one
    /// </summary>
    public string DescribeHowToEnableReplies()
    {
        return "Google Cloud Pub/Sub gives each node a response topic only with EnableSystemEndpoints() (ScopeResponseTopicToApplication() keeps applications that share a project apart), and never in the serverless modes. Or mark a Pub/Sub listener with UseForReplies()";
    }

    public const string ProtocolName = "pubsub";
    public const string ResponseName = "wlvrn.responses";
    public const string DeadLetterName = "wlvrn.dead-letter";
    internal static Regex NameRegex = new("^(?!goog)[A-Za-z][A-Za-z0-9\\-_.~+%]{2,254}$");

    public readonly LightweightCache<string, PubsubEndpoint> Topics;

    /// <summary>
    /// GH-4526. Listener endpoints on their own subscription to a topic in <see cref="Topics"/>, one per
    /// handler type of a message type with several handler types. Keyed by Uri, since several share a topic
    /// </summary>
    public IList<PubsubEndpoint> Subscriptions => _subscriptions;

    // GH-6528. Copy-on-write: findEndpointByUri adds subscriptions at runtime while ExplicitRouting reads every
    // endpoint through AllEndpoints()
    private readonly CopyOnWriteList<PubsubEndpoint> _subscriptions = new();

    // GH-6884. The per-node response topic from the first pass of tryBuildSystemEndpoints
    private PubsubEndpoint? _responseTopic;

    /// <summary>
    /// GH-4526. Find or create the endpoint that listens on <paramref name="subscriptionName"/> to the topic
    /// <paramref name="topicName"/>, distinct from the topic endpoint that publishes to it
    /// </summary>
    public PubsubEndpoint SubscriptionFor(string topicName, string subscriptionName)
    {
        // GH-6528. One atomic find-or-add, so two threads never add two endpoints for one subscription
        return _subscriptions.GetOrAdd(
            x => x.Server.Topic.Name.TopicId == topicName && x.Server.Subscription.Name.SubscriptionId == subscriptionName,
            () => new PubsubEndpoint(topicName, subscriptionName, this));
    }

    internal int AssignedNodeNumber;

    // Every Solo node is node 1 (#3188), so a Solo node keys on its always-unique UniqueNodeId instead, the same
    // way the per-node response endpoint does (#3189)
    internal string? SoloNodeId;

    /// <summary>
    ///     Suffix for an opted-in per-node subscription (GH-4615)
    /// </summary>
    internal string NodeIdentifier => SoloNodeId ?? Math.Abs(AssignedNodeNumber).ToString();
    public PubsubDeadLetterOptions DeadLetter = new();
    public EmulatorDetection EmulatorDetection = EmulatorDetection.None;

    public string ProjectId = string.Empty;

    /// <summary>
    ///     The emulator endpoint (<c>host:port</c>) applied from a named connection string by
    ///     <c>UsePubsubUsingNamedConnection</c> / <c>AddNamedPubsubBrokerUsingNamedConnection</c> (GH-5126), if any
    /// </summary>
    internal string? EmulatorEndpoint { get; set; }
    internal PublisherServiceApiClient? PublisherApiClient;
    internal SubscriberServiceApiClient? SubscriberApiClient;

    /// <summary>
    /// Registered tenants for the broker-per-tenant model (GH-3306). Each tenant is served by its own dedicated
    /// GCP project/connection while sharing the endpoint topology. Keyed by tenant id.
    /// </summary>
    [IgnoreDescription]
    public LightweightCache<string, PubsubTenant> Tenants { get; } = new();

    /// <summary>
    ///     Is this transport connection allowed to build and use response topic and subscription
    ///     for just this node?
    /// </summary>
    public bool SystemEndpointsEnabled = false;

    /// <summary>
    ///     GH-6798. Put the service name in the per-node response topic, <c>wlvrn.responses.{service}.{node}</c>, and
    ///     apply <see cref="BrokerTransport{TEndpoint}.IdentifierPrefix" /> to the topic as well as to its subscription.
    ///     Off by default, because it renames the topic. Without it, node 1 of every application in a project uses
    ///     <c>wlvrn.responses.1</c>, topic and subscription alike, and the applications compete for each other's
    ///     replies. Set by <see cref="PubsubConfiguration.ScopeResponseTopicToApplication" />
    /// </summary>
    public bool ResponseTopicIsScopedToApplication { get; set; }

    /// <summary>
    /// GH-5810. Refuse to start, rather than only log a warning, when a listener outside NativeAck would requeue by
    /// publishing a copy to its topic. Set by <see cref="PubsubConfiguration.AssertRequeuesDoNotFanOut"/>.
    /// </summary>
    internal bool AssertsRequeuesDoNotFanOut { get; set; }

    /// <summary>
    ///     Optional async callback to configure the <see cref="PublisherServiceApiClientBuilder" /> before it is built.
    ///     Applied after <see cref="EmulatorDetection" /> is set, so it may override any transport-level defaults.
    ///     Multiple calls compose in order. Use the async signature when credential construction requires I/O
    ///     (e.g. fetching a token from Azure Key Vault or Azure IMDS).
    /// </summary>
    [IgnoreDescription]
    public Func<PublisherServiceApiClientBuilder, ValueTask>? ConfigurePublisherApiBuilder { get; set; }

    /// <summary>
    ///     Optional async callback to configure the <see cref="SubscriberServiceApiClientBuilder" /> before it is built.
    ///     Applied after <see cref="EmulatorDetection" /> is set, so it may override any transport-level defaults.
    ///     Multiple calls compose in order. Use the async signature when credential construction requires I/O.
    /// </summary>
    [IgnoreDescription]
    public Func<SubscriberServiceApiClientBuilder, ValueTask>? ConfigureSubscriberApiBuilder { get; set; }

    /// <summary>
    ///     Optional async callback to configure the <see cref="SubscriberClientBuilder" /> before it is built.
    ///     Applied after <see cref="EmulatorDetection" /> is set, so it may override any transport-level defaults.
    ///     Multiple calls compose in order. Use the async signature when credential construction requires I/O.
    /// </summary>
    [IgnoreDescription]
    public Func<SubscriberClientBuilder, ValueTask>? ConfigureSubscriberClientBuilder { get; set; }

    /// <summary>
    /// Build the Google Cloud Platform Pub/Sub transport. The single-string constructor sets the transport
    /// <b>protocol</b> (broker name / URI scheme), NOT the project id — this is required so that
    /// <see cref="Wolverine.Transports.TransportCollection.GetOrCreate{T}(Wolverine.BrokerName)" /> can spin up
    /// named brokers via <c>Activator.CreateInstance(typeof(PubsubTransport), name.Name)</c>. Set the
    /// <see cref="ProjectId" /> separately via <c>UsePubsub</c>/<c>AddNamedPubsubBroker</c>.
    /// </summary>
    public PubsubTransport(string protocol) : base(protocol, "Google Cloud Platform Pub/Sub", ["gcp", protocol])
    {
        IdentifierDelimiter = ".";
        Topics = new LightweightCache<string, PubsubEndpoint>(name => new PubsubEndpoint(name, this));
    }

    public PubsubTransport() : this(ProtocolName)
    {
    }

    public override Uri ResourceUri => new Uri($"{Protocol}://" + ProjectId);

    /// <summary>
    /// The resolved API client set for the default/shared connection. Senders and listeners that are not bound to a
    /// specific tenant use this.
    /// </summary>
    internal PubsubClientSet DefaultClients => new()
    {
        ProjectId = ProjectId,
        EmulatorDetection = EmulatorDetection,
        PublisherApiClient = PublisherApiClient,
        SubscriberApiClient = SubscriberApiClient,
        ConfigureSubscriberClientBuilder = ConfigureSubscriberClientBuilder
    };

    /// <summary>
    /// Resolve the API client set for a tenant (broker-per-tenant). Built during <see cref="ConnectAsync" />.
    /// </summary>
    internal PubsubClientSet GetTenantClients(PubsubTenant tenant)
    {
        return tenant.Clients ?? throw new WolverinePubsubTransportNotConnectedException();
    }

    public override string? DescribeEndpoint()
    {
        if (string.IsNullOrWhiteSpace(ProjectId)) return null;
        if (EmulatorEndpoint != null) return $"project: {ProjectId} (emulator: {EmulatorEndpoint})";
        return EmulatorDetection == EmulatorDetection.None
            ? $"project: {ProjectId}"
            : $"project: {ProjectId} (emulator)";
    }

    public ValueTask DisposeAsync()
    {
        return ValueTask.CompletedTask;
    }

    public override async ValueTask ConnectAsync(IWolverineRuntime runtime)
    {
        if (string.IsNullOrWhiteSpace(ProjectId))
        {
            throw new InvalidOperationException(
                "Google Cloud Platform Pub/Sub project id must be set before connecting");
        }

        var pubBuilder = new PublisherServiceApiClientBuilder
        {
            EmulatorDetection = EmulatorDetection
        };
        if (ConfigurePublisherApiBuilder != null)
            await ConfigurePublisherApiBuilder(pubBuilder);

        var subApiBuilder = new SubscriberServiceApiClientBuilder
        {
            EmulatorDetection = EmulatorDetection
        };
        if (ConfigureSubscriberApiBuilder != null)
            await ConfigureSubscriberApiBuilder(subApiBuilder);

        AssignedNodeNumber = runtime.DurabilitySettings.AssignedNodeNumber;
        SoloNodeId = runtime.Options.Durability.Mode == DurabilityMode.Solo
            ? runtime.Options.UniqueNodeId.ToString("N")
            : null;
        PublisherApiClient = await pubBuilder.BuildAsync();
        SubscriberApiClient = await subApiBuilder.BuildAsync();

        // Broker-per-tenant (GH-3306): every registered tenant builds its own dedicated client pair against its own
        // GCP project. Credential/emulator hooks are seeded from the parent transport when the tenant did not set
        // its own, so a tenant only re-points the axes it actually overrides.
        foreach (var tenant in Tenants)
        {
            tenant.EmulatorDetection = tenant.EmulatorDetection == EmulatorDetection.None
                ? EmulatorDetection
                : tenant.EmulatorDetection;
            tenant.ConfigurePublisherApiBuilder ??= ConfigurePublisherApiBuilder;
            tenant.ConfigureSubscriberApiBuilder ??= ConfigureSubscriberApiBuilder;
            tenant.ConfigureSubscriberClientBuilder ??= ConfigureSubscriberClientBuilder;

            await tenant.ConnectAsync();
        }
    }

    public override Endpoint? ReplyEndpoint()
    {
        var endpoint = base.ReplyEndpoint();

        if (endpoint is PubsubEndpoint)
        {
            return endpoint;
        }

        return null;
    }

    /// <summary>
    ///     GH-6800. Reports whether the API clients are built and whether any Pub/Sub listener gave up
    /// </summary>
    public override WolverineTransportHealthCheck BuildHealthCheck(IWolverineRuntime runtime)
    {
        return new PubsubHealthCheck(this, runtime);
    }

    public override IEnumerable<PropertyColumn> DiagnosticColumns()
    {
        yield break;
    }

    protected override IEnumerable<Endpoint> explicitEndpoints()
    {
        return Topics.Concat(Subscriptions);
    }

    protected override IEnumerable<PubsubEndpoint> endpoints()
    {
        var dlNames = Topics.Concat(Subscriptions).Select(x => x.DeadLetterName).Where(x => x.IsNotEmpty()).Distinct().ToArray();

        foreach (var dlName in dlNames)
        {
            if (dlName.IsEmpty())
            {
                continue;
            }

            var dl = Topics[dlName];

            dl.DeadLetterName = null;
            dl.Server.Subscription.Options.DeadLetterPolicy = null;
            dl.IsDeadLetter = true;
            dl.Server.Topic.Options = DeadLetter.Topic;
            dl.Server.Subscription.Options = DeadLetter.Subscription;
        }

        return Topics.Concat(Subscriptions);
    }

    protected override PubsubEndpoint findEndpointByUri(Uri uri)
    {
        if (uri.Scheme != Protocol)
        {
            throw new ArgumentOutOfRangeException(nameof(uri),
                $"Google Cloud Pub/Sub Uris must use the format '{Protocol}://{{projectId}}/{{topicName}}' or '{Protocol}://{{projectId}}/{{topicName}}/{{subscriptionName}}': {uri}");
        }

        // GH-4526: a per-handler subscription endpoint shares its topic with a topic endpoint, so a lookup that
        // fell back to the topic name alone would hand back the wrong one
        var exact = Topics.FirstOrDefault(x => x.Uri.OriginalString == uri.OriginalString)
                    ?? Subscriptions.FirstOrDefault(x => x.Uri.OriginalString == uri.OriginalString);
        if (exact != null)
        {
            return exact;
        }

        var topicName = uri.Segments[1].TrimEnd('/');
        if (uri.Segments.Length > 2)
        {
            return SubscriptionFor(topicName, uri.Segments[2].TrimEnd('/'));
        }

        return Topics[topicName];
    }

    /// <summary>
    ///     The name of this node's response topic: <c>wlvrn.responses.{node}</c>, or with
    ///     <see cref="ResponseTopicIsScopedToApplication" /> <c>{prefix}.wlvrn.responses.{service}.{node}</c> (GH-6798)
    /// </summary>
    internal string ResponseTopicNameFor(IWolverineRuntime runtime)
    {
        if (!ResponseTopicIsScopedToApplication)
        {
            return $"{ResponseName}.{SystemReplyEndpoint.NodeIdentity(runtime, absolute: true)}";
        }

        return MaybeCorrectName(
            $"{ResponseName}.{SystemReplyEndpoint.ApplicationNodeIdentity(runtime, ".", absolute: true)}");
    }

    protected override void tryBuildSystemEndpoints(IWolverineRuntime runtime)
    {
        if (!SystemEndpointsEnabled)
        {
            return;
        }

        // GH-6795. The serverless modes listen for nothing, so each cold start created a response topic and
        // subscription nobody consumed, and stamped a reply-uri that pointed at them
        if (!SystemReplyEndpoint.ShouldBuild(runtime))
        {
            return;
        }

        // GH-6884. Resource setup run before the host starts makes a first pass here, and AssignedNodeNumber can
        // change before the second pass at start up. The response topic is built once and kept, as Rabbit MQ keeps
        // its reply queue (GH-5452), so the runtime listens to the topic setup provisioned rather than a fresh one
        if (_responseTopic != null)
        {
            return;
        }

        // The per-node response endpoint must be unique to this running node. In Solo mode the
        // assigned node number is always 1 (#3188), so several Solo services sharing a project would
        // collide on the same response subscription and cross-deliver each other's replies — use the
        // always unique UniqueNodeId instead. Balanced nodes get a unique AssignedNodeNumber via
        // election, so they keep the existing node-number name. See #3189.
        var responseName = ResponseTopicNameFor(runtime);
        var responseTopic = new PubsubEndpoint(responseName, this, EndpointRole.System);

        responseTopic.IsListener = responseTopic.IsUsedForReplies = true;

        Topics[responseName] = responseTopic;
        _responseTopic = responseTopic;
    }
}