using ImTools;
using JasperFx.Core;
using JasperFx.Descriptors;
using Microsoft.Extensions.DependencyInjection;
using Microsoft.Extensions.Hosting;
using Microsoft.Extensions.Logging;
using MQTTnet;
using MQTTnet.Extensions.ManagedClient;
using MQTTnet.Formatter;
using MQTTnet.Protocol;
using System.Net;
using Wolverine.Configuration;
using Wolverine.Runtime;
using Wolverine.Runtime.Routing;
using Wolverine.Transports;
using Wolverine.Transports.Sending;

namespace Wolverine.MQTT.Internals;

public partial class MqttTransport : TransportBase<MqttTopic>, IAsyncDisposable, IDescribeReplyEndpointSetup
{
    /// <summary>
    ///     GH-6792. What gives this transport a reply endpoint, for the error request/reply throws without one
    /// </summary>
    public string DescribeHowToEnableReplies()
    {
        return "MQTT subscribes each node to a reply topic of its own unless DisableSystemRequestReplyTopicDeclaration() turned it off, and never in the serverless modes. Remove that call (ReplyTopicPrefix() moves the topic inside a namespace the broker allows, and ScopeReplyTopicToApplication() keeps two applications on one broker apart), or mark a listener on a topic only this node subscribes to with UseForReplies()";
    }

    public const string ResponseEndpointName = "MqttResponses";

    [IgnoreDescription]
    public LightweightCache<string, MqttTopic> Topics { get; } = new();

    // Named broker + broker-per-tenant (GH-3307): listener bookkeeping is per-managed-client rather than
    // transport-global, because each tenant runs on its own IManagedMqttClient and messages received on a
    // tenant connection must resolve to that tenant's (tenant-id stamping) listener, not the default one.
    // GH-6527. Copy-on-write: startup inserts a group per client while the receive threads of tenant clients that are
    // already connected look theirs up (and insert it, the first time)
    private ImHashMap<IManagedMqttClient, ClientListenerGroup> _clientGroups =
        ImHashMap<IManagedMqttClient, ClientListenerGroup>.Empty;

    private readonly object _clientGroupsLock = new();
    private ILogger<MqttTransport> _logger = null!;

    // GH-6396: refreshes the default connection's JWT, both on the period and before every reconnect
    private MqttJwtRefresher? _jwtRefresher;

    // GH-4802: a persistent session (CleanSession = false) means the broker still holds this client's
    // subscriptions, so it starts flushing their backlog the moment the connection comes up -- which is
    // before Wolverine has registered any listener. Volatile because it is written from the host's
    // ApplicationStarted callback and read on MQTTnet's receive thread.
    private volatile bool _listenersAreUp;

    // Broker-per-tenant (GH-3307): each tenant client's JWT refresher, so they can be stopped on shutdown.
    private readonly List<MqttJwtRefresher> _tenantJwtRefreshers = new();

    public static string TopicForUri(Uri uri)
    {
        if (uri == null) return string.Empty;
        return uri.LocalPath.Trim('/');
    }

    public MqttTransport() : this("mqtt")
    {
    }

    /// <summary>
    /// Constructor used when connecting to more than one MQTT broker from a single application. The
    /// <paramref name="protocol"/> doubles as the additional broker's URI scheme so its endpoints don't
    /// collide with the default <c>mqtt://</c> broker. Reached through
    /// <see cref="TransportCollection.GetOrCreate{T}"/> when a <see cref="BrokerName"/> is supplied.
    /// </summary>
    public MqttTransport(string protocol) : base(protocol, "MQTT Transport", [protocol])
    {
        Topics.OnMissing = topicName => new MqttTopic(topicName, this, EndpointRole.Application);
    }

    /// <summary>
    /// Broker-per-tenant registrations (GH-3307). Each tenant owns its own dedicated <see cref="IManagedMqttClient"/>
    /// pointed at its own broker while sharing the topic topology declared on the parent transport; outbound is
    /// routed by <see cref="Envelope.TenantId"/> and inbound listeners stamp the tenant id.
    /// </summary>
    [IgnoreDescription]
    internal LightweightCache<string, MqttTenant> Tenants { get; } = new(name => new MqttTenant(name));

    private TenantedIdBehavior? _tenantedIdBehavior;
    private bool _v6DefaultsRestored;

    /// <summary>
    /// Controls how an outbound message whose tenant id is null or unregistered is routed when broker-per-tenant
    /// multi-tenancy is in effect. A message with no tenant id always goes to the default broker. Defaults to
    /// <see cref="Wolverine.Transports.Sending.TenantedIdBehavior.DeadLetterUnknownTenants"/> since Wolverine 7.0
    /// (GH-5196): a message for an unregistered tenant id is dead lettered, never sent to the default broker.
    /// <see cref="WolverineOptions.RestoreV6Defaults"/> restores the 6.x default,
    /// <see cref="Wolverine.Transports.Sending.TenantedIdBehavior.FallbackToDefault"/>. A value set here wins over both.
    /// </summary>
    public TenantedIdBehavior TenantedIdBehavior
    {
        get => _tenantedIdBehavior ?? (_v6DefaultsRestored
            ? TenantedIdBehavior.FallbackToDefault
            : TenantedIdBehavior.DeadLetterUnknownTenants);
        set => _tenantedIdBehavior = value;
    }

    /// <summary>
    /// The managed client that a tenant's traffic should flow over, falling back to the default/shared client for
    /// tenants that were never registered (or the untenanted path).
    /// </summary>
    internal IManagedMqttClient GetTenantClient(MqttTenant tenant) => tenant.Client ?? Client;

    private sealed class ClientListenerGroup
    {
        // Copy-on-write: read on MQTTnet's receive thread while a restarting listener replaces an entry
        public MqttListener[] Listeners = [];
        public ImHashMap<string, MqttListener> TopicListeners = ImHashMap<string, MqttListener>.Empty;
        public bool Subscribed;

        // GH-5790. Messages that arrived on this connection before their listener registered, still
        // unacknowledged. Guarded by HeldLock, which also covers listener registration so that a message is
        // either found by its listener's lookup or held for it, never neither.
        public readonly object HeldLock = new();
        public List<MqttApplicationMessageReceivedEventArgs> Held = new();
    }

    /// <summary>
    ///     GH-5790. The most messages one connection holds for listeners that have not registered yet. Past this,
    ///     a message that arrives before its listener is left unacknowledged and not held, so it stays in flight
    ///     on this connection until the session resumes on a new one (the GH-4802 behaviour). The broker's own
    ///     in-flight window normally keeps the count far lower.
    /// </summary>
    internal int MaximumHeldBeforeListeners { get; set; } = 1000;

    private ClientListenerGroup groupFor(IManagedMqttClient client)
    {
        if (_clientGroups.TryFind(client, out var group)) return group;

        lock (_clientGroupsLock)
        {
            if (_clientGroups.TryFind(client, out group)) return group;

            group = new ClientListenerGroup();
            _clientGroups = _clientGroups.AddOrUpdate(client, group);
            return group;
        }
    }

    protected override IEnumerable<MqttTopic> endpoints()
    {
        return Topics;
    }

    protected override MqttTopic findEndpointByUri(Uri uri)
    {
        var topicName = TopicForUri(uri);
        return Topics[topicName];
    }

    private MqttTopic? _replyTopic;

    /// <summary>
    /// The topic replies to this node's messages come back on, sent as the MQTT response topic of every outgoing
    /// message: the per-node system reply topic, or without it the listener <see cref="ReplyEndpoint"/> falls back to.
    /// Null when there is neither
    /// </summary>
    public string? ResponseTopic { get; private set; } = "wolverine/response";

    internal bool DeclareRequestReplySystemTopic { get; set; } = true;

    /// <summary>
    /// #6756. Prepended to the system reply topic, so that it can live inside a topic namespace the broker allows
    /// </summary>
    internal string? ReplyTopicPrefix { get; set; }

    /// <summary>
    /// #6793. Puts the service name in the system reply topic, <c>wolverine/response/{service}/{node}</c>, so that
    /// node 1 of two applications on one broker no longer share a reply topic. Opt in, because it moves the topic
    /// </summary>
    internal bool IncludeServiceNameInReplyTopic { get; set; }

    /// <summary>
    /// GH-7120. Subscribe to the per-node system reply topic at quality of service 0, so that replies don't count
    /// towards the broker's limit on unacknowledged messages of the connection. Opt in: a reply can get lost then
    /// </summary>
    internal bool ReplyTopicAtMostOnce { get; set; }

    public override async ValueTask InitializeAsync(IWolverineRuntime runtime)
    {
        // GH-5196. Read when the transport starts, never at registration
        _v6DefaultsRestored = runtime.Options.V6DefaultsRestored;

        // #6756. The serverless modes listen for no replies, so a system reply topic would be one more subscription
        // nobody consumes, and every outgoing message would point replies at it. The same as
        // DisableSystemRequestReplyTopicDeclaration(), applied automatically, as Rabbit MQ does for its reply queue
        var isServerless = !SystemReplyEndpoint.ShouldBuild(runtime);

        if (DeclareRequestReplySystemTopic && !isServerless && _replyTopic == null)
        {
            var topicName = buildResponseTopic(runtime);
            _replyTopic = new MqttTopic(topicName, this, EndpointRole.System)
            {
                IsListener = true,
                IsUsedForReplies = true,
                EndpointName = ResponseEndpointName
            };

            // GH-7120. Only the subscription: what the broker delivers is the lower of the two levels, so the replies
            // arrive at quality of service 0 whatever the replying node publishes them with
            if (ReplyTopicAtMostOnce) _replyTopic.QualityOfServiceLevel = MqttQualityOfServiceLevel.AtMostOnce;

            Topics[topicName] = _replyTopic;
        }

        var topics = Topics[MqttTopic.WolverineTopicsName];
        topics.RoutingType = RoutingMode.ByTopic;

        // This will make any messages use the auto resolved topic name. GH-6885: added only once, so that a second
        // initialization leaves no duplicate rule in the routing configuration
        if (!topics.OutgoingRules.OfType<TopicRoutingRule>().Any())
        {
            topics.OutgoingRules.Add(new TopicRoutingRule());
        }

        _logger = runtime.LoggerFactory.CreateLogger<MqttTransport>();

        var mqttFactory = new MqttClientFactory();

        Client = createManagedClient(runtime, mqttFactory);

        Options.ClientOptions.ProtocolVersion = MqttProtocolVersion.V500;
        if (JwtAuthenticationOptions is not null)
        {
            // A failure to get the first token still fails startup
            await jwtRefresher()!.ApplyStartupTokenAsync();
        }

        Client.ConnectedAsync += onClientConnected;
        Client.DisconnectedAsync += onClientDisconnected;

        // GH-4802: attach the receive handler BEFORE the connection is started. It used to be attached
        // by the first SubscribeToTopicAsync call, which does not happen until
        // Endpoints.StartListenersAsync() -- so a persistent session's backlog could arrive while
        // ApplicationMessageReceivedAsync had no handler at all. MQTTnet's AutoAcknowledge defaults to
        // true and only MqttListener.ReceiveAsync ever turns it off, so those messages were acknowledged
        // to the broker and dropped with no exception, no dead letter, and not even a log line.
        startSubscribing(Client);
        trackListenerStartup(runtime);

        applyReceiveMaximum(Options.ClientOptions);
        await Client.StartAsync(Options);

        // Broker-per-tenant (GH-3307): each tenant gets its own dedicated managed client, connected to the
        // tenant's own broker. MQTT brokers forcibly disconnect a second connection that shares a ClientId, so
        // each tenant client is given a UNIQUE ClientId derived from the tenant id (see buildTenantClientAsync).
        foreach (var tenant in Tenants)
        {
            tenant.Client = await buildTenantClientAsync(runtime, mqttFactory, tenant);
        }

        foreach (var endpoint in Topics)
        {
            endpoint.Compile(runtime);
        }

        // After Compile(), which applies UseForReplies() to the listeners the fallback looks at
        ResponseTopic = (ReplyEndpoint() as MqttTopic)?.TopicName;
    }

    private string buildResponseTopic(IWolverineRuntime runtime)
    {
        // The per-node reply topic must be unique to this running node. In Solo mode the assigned
        // node number is always 1 (#3188), so several Solo services on one broker would collide on
        // the same topic and cross-deliver each other's replies — use the always unique
        // UniqueNodeId instead. Balanced nodes get a unique AssignedNodeNumber via election, so they
        // keep the existing, more readable topic. See #3189.
        // #6793. A Balanced node number is unique within one application only
        var responseNode = IncludeServiceNameInReplyTopic
            ? SystemReplyEndpoint.ApplicationNodeIdentity(runtime, "/")
            : SystemReplyEndpoint.NodeIdentity(runtime);

        var topic = "wolverine/response/" + responseNode;
        return ReplyTopicPrefix.IsEmpty() ? topic : ReplyTopicPrefix + "/" + topic;
    }

    private static IManagedMqttClient createManagedClient(IWolverineRuntime runtime, MqttClientFactory mqttFactory)
    {
        var logger = new MqttNetLogger(runtime.LoggerFactory.CreateLogger<MqttClient>());
        var client = mqttFactory.CreateManagedMqttClient(logger);

        // #6756: refused subscriptions and reconnect back-off are reported through the host's logging
        if (client is ManagedMqttClient managed)
        {
            managed.Logger = runtime.LoggerFactory.CreateLogger<ManagedMqttClient>();
        }

        return client;
    }

    private async Task<IManagedMqttClient> buildTenantClientAsync(IWolverineRuntime runtime, MqttClientFactory mqttFactory,
        MqttTenant tenant)
    {
        var client = createManagedClient(runtime, mqttFactory);

        var options = tenant.Options;
        options.ClientOptions.ProtocolVersion = MqttProtocolVersion.V500;

        // Enforce a unique ClientId for the tenant connection even if the user pre-set one on the tenant options.
        // Two managed clients sharing a ClientId make the broker kick one of them, so tenant traffic would drop.
        var baseClientId = options.ClientOptions.ClientId;
        options.ClientOptions.ClientId =
            (string.IsNullOrEmpty(baseClientId) ? Guid.NewGuid().ToString("N") : baseClientId)
            + "-tenant-" + tenant.TenantId;

        if (tenant.Jwt is not null)
        {
            var refresher = buildJwtRefresher(client, options.ClientOptions, tenant.Jwt, "tenant " + tenant.TenantId);
            lock (_tenantJwtRefreshers)
            {
                _tenantJwtRefreshers.Add(refresher);
            }

            await refresher.ApplyStartupTokenAsync();

            client.ConnectedAsync += arg =>
            {
                if (arg.ConnectResult.ResultCode == MqttClientConnectResultCode.Success)
                {
                    refresher.Start();
                }

                return Task.CompletedTask;
            };

            client.DisconnectedAsync += _ =>
            {
                refresher.Stop();
                return Task.CompletedTask;
            };
        }

        // GH-4802: as for the default connection, the receive handler has to be attached before the
        // tenant's own connection is started.
        startSubscribing(client);

        applyReceiveMaximum(options.ClientOptions);
        await client.StartAsync(options);

        return client;
    }

    /// <summary>
    /// GH-7119. How many QoS 1 and 2 messages the broker may have sent on one connection without an acknowledgement, if
    /// the application names no Receive Maximum of its own. MQTT would allow 65,535, and they all stay in memory
    /// </summary>
    internal const ushort DefaultReceiveMaximum = 10_000;

    private static void applyReceiveMaximum(MqttClientOptions options)
    {
        // 0 is "not set". The protocol does not allow it as a value
        if (options.ReceiveMaximum == 0) options.ReceiveMaximum = DefaultReceiveMaximum;
    }

    // GH-3588: the authentication method name is broker specific. It defaults to "OAUTH2-JWT", but brokers like
    // Azure Event Grid expect their own name ("CUSTOM-JWT") for the very same token exchange, so it is configurable
    // on MqttJwtAuthenticationOptions. Applied identically to the default connection and to each tenant connection.
    internal static async Task ApplyJwtAuthenticationAsync(MqttClientOptions clientOptions,
        MqttJwtAuthenticationOptions jwt)
    {
        clientOptions.AuthenticationMethod = jwt.AuthenticationMethod;
        clientOptions.AuthenticationData = await jwt.GetTokenCallBack();
    }

    // GH-6396: one refresher per connection. It re-authenticates on the period with retries, and the managed client
    // asks it for a new token before every connection attempt, so a reconnect never presents the startup token.
    private MqttJwtRefresher buildJwtRefresher(IManagedMqttClient client, MqttClientOptions clientOptions,
        MqttJwtAuthenticationOptions jwt, string connectionName)
    {
        var refresher = new MqttJwtRefresher(jwt, clientOptions, new ManagedClientReauthenticationTarget(client),
            _logger ?? (ILogger)Microsoft.Extensions.Logging.Abstractions.NullLogger.Instance, connectionName);

        if (client is ManagedMqttClient managed)
        {
            managed.BeforeConnectAsync = refresher.PrepareConnectAsync;
        }

        return refresher;
    }

    // The default connection's refresher, built on first use
    private MqttJwtRefresher? jwtRefresher()
    {
        if (JwtAuthenticationOptions is null) return null;

        return _jwtRefresher ??= buildJwtRefresher(Client, Options.ClientOptions, JwtAuthenticationOptions, "default");
    }

    /// <summary>
    /// GH-6396. The default connection's JWT refresher, or null without JWT authentication. For tests
    /// </summary>
    internal MqttJwtRefresher? JwtRefresher => _jwtRefresher;

    public override WolverineTransportHealthCheck BuildHealthCheck(IWolverineRuntime runtime)
    {
        return new MqttHealthCheck(this, runtime.DurabilitySettings.Clock);
    }

    /// <summary>
    /// GH-4802. ApplicationStarted fires only once every hosted service has started, and WolverineRuntime
    /// is one of them -- so by the time it runs, Endpoints.StartListenersAsync() has completed and every
    /// SubscribeToTopicAsync call this process is going to make has been made. That is the moment "no
    /// listener for this topic" stops meaning "not yet" and starts meaning "not ever".
    /// </summary>
    private void trackListenerStartup(IWolverineRuntime runtime)
    {
        var lifetime = runtime.Services.GetService<IHostApplicationLifetime>();
        if (lifetime == null)
        {
            // Nothing to hang the latch off, so never defer. Holding a message unacknowledged forever
            // would be a worse failure than the drop it replaces -- see ReceiveFromClientAsync.
            _listenersAreUp = true;
            return;
        }

        lifetime.ApplicationStarted.Register(MarkListenersAreUp);
    }

    /// <summary>
    ///     Every listener this process will register has registered. Hands anything still held to a listener
    ///     that can take it now, and discards the rest the way a message for a topic nothing listens to is
    ///     discarded after startup.
    /// </summary>
    internal void MarkListenersAreUp()
    {
        _listenersAreUp = true;

        // Every group was created while connecting and subscribing, all of which is finished by now
        var clients = _clientGroups.Enumerate().Select(x => x.Key).ToArray();

        foreach (var client in clients)
        {
            var group = groupFor(client);
            List<MqttApplicationMessageReceivedEventArgs> held;
            lock (group.HeldLock)
            {
                held = group.Held;
                group.Held = new List<MqttApplicationMessageReceivedEventArgs>();
            }

            foreach (var arg in held)
            {
                if (tryFindListener(client, arg.ApplicationMessage.Topic, out var listener))
                {
                    listener.ReceiveHeldMessages([arg]);
                }
                else
                {
                    _ = discardHeldAsync(arg);
                }
            }
        }
    }

    private async Task discardHeldAsync(MqttApplicationMessageReceivedEventArgs arg)
    {
        _logger?.LogWarning(
            "Wolverine has finished starting and no listener is attached for MQTT topic {TopicName}, so a message held for it since the connection came up is being discarded. The broker is most likely still holding a subscription from an earlier session for a topic this process does not listen to",
            arg.ApplicationMessage.Topic);

        try
        {
            // Held unacknowledged, so the broker still counts it in flight until this
            await arg.AcknowledgeAsync(CancellationToken.None);
        }
        catch (Exception e)
        {
            _logger?.LogError(e, "Failed to acknowledge a discarded MQTT message for topic {TopicName}",
                arg.ApplicationMessage.Topic);
        }
    }

    private void startSubscribing(IManagedMqttClient client)
    {
        var group = groupFor(client);
        if (group.Subscribed) return;

        client.ApplicationMessageReceivedAsync += arg => ReceiveFromClientAsync(client, arg);

        // GH-5790. A held message can only be acknowledged on the connection it arrived on. Once that is gone
        // the broker resends it when the session resumes, so the held copy would only be a duplicate.
        client.DisconnectedAsync += _ =>
        {
            lock (group.HeldLock)
            {
                group.Held = new List<MqttApplicationMessageReceivedEventArgs>();
            }

            return Task.CompletedTask;
        };

        group.Subscribed = true;
    }

    internal Task ReceiveFromClientAsync(IManagedMqttClient client, MqttApplicationMessageReceivedEventArgs arg)
    {
        var topicName = arg.ApplicationMessage.Topic;
        if (tryFindListener(client, topicName, out var listener))
        {
            return listener.ReceiveAsync(arg);
        }

        if (!_listenersAreUp)
        {
            // GH-4802: the host is still starting, so this is a persistent session's backlog racing
            // listener registration rather than a topic nothing will ever listen to. Decline the
            // acknowledgement.
            arg.AutoAcknowledge = false;

            // GH-5790: and hold it for the listener. GH-4802 left it to the broker to redeliver, but a broker
            // resends an unacknowledged message only when the session resumes on a NEW connection, so the
            // message sat in flight, holding one of this client's in-flight slots, until the next reconnect.
            var group = groupFor(client);
            lock (group.HeldLock)
            {
                // The listener may have registered since the lookup above
                if (tryFindListener(client, topicName, out listener))
                {
                    listener.ReceiveHeldMessages([arg]);
                    return Task.CompletedTask;
                }

                if (!_listenersAreUp)
                {
                    if (group.Held.Count < MaximumHeldBeforeListeners)
                    {
                        group.Held.Add(arg);

                        _logger?.LogInformation(
                            "Received an MQTT message for topic {TopicName} before its listener was registered. Holding it unacknowledged until the listener registers",
                            topicName);
                    }
                    else
                    {
                        _logger?.LogWarning(
                            "Received an MQTT message for topic {TopicName} before its listener was registered, and this connection already holds {Count} such messages. Leaving it unacknowledged and not held: the broker will resend it only when the session resumes on a new connection",
                            topicName, group.Held.Count);
                    }

                    return Task.CompletedTask;
                }
            }
        }

        // Deliberately bounded to startup. An unacknowledged message occupies a slot in the broker's
        // in-flight window, so holding one indefinitely would eventually stall delivery for every topic
        // on this connection -- a worse failure than the drop it would replace. After startup the only
        // way to get here is a subscription the broker is holding from an earlier session for a topic
        // this process does not listen to, and that will never resolve.
        _logger?.LogWarning(
            "Received an MQTT message for topic {TopicName} that has no listener attached, and Wolverine has finished starting, so the message is being discarded. The broker is most likely still holding a subscription from an earlier session for a topic this process does not listen to",
            topicName);

        return Task.CompletedTask;
    }

    private Task onClientConnected(MqttClientConnectedEventArgs arg)
    {
        if (arg.ConnectResult.ResultCode != MqttClientConnectResultCode.Success)
        {
            return Task.CompletedTask;
        }

        jwtRefresher()?.Start();
        return Task.CompletedTask;
    }

    private Task onClientDisconnected(MqttClientDisconnectedEventArgs arg)
    {
        _jwtRefresher?.Stop();
        return Task.CompletedTask;
    }

    internal bool tryFindListener(IManagedMqttClient client, string topicName, out MqttListener listener)
    {
        var group = groupFor(client);
        if (group.TopicListeners.TryFind(topicName, out listener))
        {
            return listener is not null;
        }

        // GH-6527: the listeners this lookup saw, so the memo is only written if they are still the current ones
        var listeners = Volatile.Read(ref group.Listeners);
        listener = (listeners.FirstOrDefault(x => x.TopicName == topicName) ?? listeners.FirstOrDefault(x =>
            MqttTopicFilterComparer.Compare(topicName, x.TopicName) == MqttTopicFilterCompareResult.IsMatch))!;

        // GH-4802: only a HIT is memoized. Caching the miss meant that one message arriving in the
        // startup window -- before SubscribeToTopicAsync had registered that topic's listener -- poisoned
        // the topic permanently: every later message for it resolved to the cached null and was discarded
        // for the life of the process. That turned a timing race into total, silent loss on one topic.
        if (listener is null) return false;

        // GH-6527. Memoized under HeldLock, the lock SubscribeToTopicAsync replaces the listeners and clears the memo
        // under, and only if the listeners did not change since the lookup above. The MQTTnet receive thread could
        // otherwise find a stopped listener in the old array and write it into the memo just after a restarted
        // listener cleared it, memoizing the stopped listener for good (GH-5770 again).
        lock (group.HeldLock)
        {
            if (ReferenceEquals(group.Listeners, listeners))
            {
                group.TopicListeners = group.TopicListeners.AddOrUpdate(topicName, listener);
            }
        }

        return true;
    }

    internal IManagedMqttClient Client { get; set; } = null!;
    internal MqttJwtAuthenticationOptions? JwtAuthenticationOptions { get; set; }

    // GH-3269: ManagedMqttClientOptions.ClientOptions carries Credentials (username/password) and other secrets.
    // Reflecting it into the diagnostic tree would leak them, so it is suppressed; the sanitized host:port target is
    // surfaced via DescribeEndpoint() instead.
    [IgnoreDescription]
    public ManagedMqttClientOptions Options { get; set; } = new ManagedMqttClientOptions
        { ClientOptions = new MqttClientOptions() };

    public override string? DescribeEndpoint()
    {
        switch (Options.ClientOptions?.ChannelOptions)
        {
            case MqttClientTcpOptions { RemoteEndpoint: DnsEndPoint dns }:
                return $"{dns.Host}:{dns.Port}";
            case MqttClientTcpOptions { RemoteEndpoint: IPEndPoint ip }:
                return $"{ip.Address}:{ip.Port}";
            case MqttClientWebSocketOptions ws:
                // The websocket URI is the endpoint; credentials ride on Credentials, not the URI.
                return ws.Uri;
            default:
                return null;
        }
    }

    public override Endpoint? ReplyEndpoint()
    {
        if (_replyTopic != null)
        {
            return _replyTopic;
        }

        // #6756. A reply is published to the reply topic, so a wildcard or shared subscription cannot be one
        var listeners = Topics.Where(x => x.IsListener && canBePublishedTo(x.TopicName)).ToArray();
        return listeners.FirstOrDefault(x => x.IsUsedForReplies) ?? listeners.FirstOrDefault();
    }

    private static bool canBePublishedTo(string topicName)
    {
        return !topicName.StartsWith("$share/") && topicName.IndexOfAny(['+', '#']) < 0;
    }

    public async ValueTask DisposeAsync()
    {
        try
        {
            _jwtRefresher?.Stop();

            MqttJwtRefresher[] tenantRefreshers;
            lock (_tenantJwtRefreshers)
            {
                tenantRefreshers = _tenantJwtRefreshers.ToArray();
                _tenantJwtRefreshers.Clear();
            }

            foreach (var refresher in tenantRefreshers)
            {
                refresher.Stop();
            }

            // GH-7119. A listener that is still paused has nobody to take over from it
            foreach (var listener in _clientGroups.Enumerate().SelectMany(x => x.Value.Listeners))
            {
                listener.ReportDroppedMessages();
            }

            if (Client is not null)
                await Client.StopAsync();

            // Broker-per-tenant (GH-3307): each tenant owns its own managed client; stop them too.
            foreach (var tenant in Tenants)
            {
                if (tenant.Client is not null)
                {
                    await tenant.Client.StopAsync();
                }
            }
        }
        catch (ObjectDisposedException)
        {
        }
    }

    internal async ValueTask SubscribeToTopicAsync(string topicName, MqttListener listener, MqttTopic mqttTopic,
        IManagedMqttClient client)
    {
        var group = groupFor(client);

        // GH-5770. A listener that restarts (after a pause, say) is a new MqttListener for the same topic on the
        // same connection. The stopped one used to stay first in line, so every later message for the topic went
        // to a listener whose receiver was latched or gone. Replace it, and take over the deferred messages it
        // handed back: they are still unacknowledged, and the broker will not redeliver them on this connection.
        var replaced = group.Listeners.Where(x => x.IsStopped && x.TopicName == listener.TopicName).ToArray();

        List<MqttApplicationMessageReceivedEventArgs> held;
        lock (group.HeldLock)
        {
            group.Listeners = group.Listeners.Except(replaced).Append(listener).ToArray();
            if (replaced.Length > 0)
            {
                group.TopicListeners = ImHashMap<string, MqttListener>.Empty;
            }

            // GH-5790: the messages that arrived for this listener before it registered
            held = group.Held.Where(x =>
                tryFindListener(client, x.ApplicationMessage.Topic, out var found) &&
                ReferenceEquals(found, listener)).ToList();
            if (held.Count > 0)
            {
                group.Held = group.Held.Except(held).ToList();
            }
        }

        if (held.Count > 0)
        {
            listener.ReceiveHeldMessages(held);
        }

        foreach (var previous in replaced)
        {
            listener.TakeOverHandedBackMessages(previous);
        }

        await client.SubscribeAsync(topicName, mqttTopic.QualityOfServiceLevel);

        startSubscribing(client);
    }

    private int _senderIndex = 0;

    internal MqttTopic NewTopicSender()
    {
        var topicName = MqttTopic.WolverineTopicsName + (++_senderIndex);
        var topic = Topics[topicName];
        topic.RoutingType = RoutingMode.ByTopic;
        return topic;
    }
}
