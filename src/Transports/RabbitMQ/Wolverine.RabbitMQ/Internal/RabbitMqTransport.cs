using System.Diagnostics;
using JasperFx.Core;
using JasperFx.Descriptors;
using Microsoft.Extensions.DependencyInjection;
using Microsoft.Extensions.Logging;
using Microsoft.Extensions.Logging.Abstractions;
using RabbitMQ.Client;
using RabbitMQ.Client.Exceptions;
using Spectre.Console;
using Wolverine.Configuration;
using Wolverine.Runtime;
using Wolverine.Transports;
using Wolverine.Transports.Sending;

namespace Wolverine.RabbitMQ.Internal;

public partial class RabbitMqTransport : BrokerTransport<RabbitMqEndpoint>, IAsyncDisposable, IDescribeReplyEndpointSetup
{
    /// <summary>
    ///     GH-6792. What gives this transport a reply endpoint, for the error request/reply throws without one
    /// </summary>
    public string DescribeHowToEnableReplies()
    {
        return "Rabbit MQ declares a reply queue for each node unless DisableSystemRequestReplyQueueDeclaration() turned it off, and never in the serverless modes. Remove that call (SystemQueuePrefix() names the queue to fit a configure permission), or mark a Rabbit MQ queue that only this node consumes with UseForReplies()";
    }

    public const string ProtocolName = "rabbitmq";
    public const string ResponseEndpointName = "RabbitMqResponses";

    /// <summary>
    /// GH-5201. <see cref="WolverineOptions.V6DefaultsRestored" /> as this transport read it when it started, for
    /// the queue defaults 7.0 flipped
    /// </summary>
    internal bool V6DefaultsRestoredAtStartup => V6DefaultsRestored;
    public const string DeadLetterQueueName = DeadLetterQueueConstants.DefaultQueueName;
    public const string DeadLetterQueueHeader = "x-dead-letter-exchange";
    public const string QueueTypeHeader = "x-queue-type";

    /// <summary>
    /// The quorum queue argument that caps how many times RabbitMQ returns a message to the queue before it is
    /// dead lettered, or dropped when the queue has no dead letter exchange. See GH-5123.
    /// </summary>
    public const string DeliveryLimitHeader = "x-delivery-limit";

    /// <summary>
    /// GH-6992. The queue argument that makes RabbitMQ deliver to one consumer of the queue at a time. Any other
    /// consumer waits as a standby and takes over when the active one goes away.
    /// </summary>
    public const string SingleActiveConsumerHeader = "x-single-active-consumer";

    private ConnectionMonitor? _listenerConnection;
    private ConnectionMonitor? _sendingConnection;
    private RabbitMqQueue? _replyQueue;

    public RabbitMqTransport(string protocol) : base(protocol, "Rabbit MQ", ["rabbitmq"])
    {
        Queues = new LightweightCache<string, RabbitMqQueue>(name => new RabbitMqQueue(name, this));
        Exchanges = new LightweightCache<string, RabbitMqExchange>(name => new RabbitMqExchange(name, this));

        Topics = new LightweightCache<Uri, RabbitMqTopicEndpoint>(uri =>
        {
            if (uri.Host != RabbitMqEndpoint.TopicSegment)
            {
                throw new ArgumentOutOfRangeException(nameof(uri),
                    $"Rabbit MQ topic Uris must use the format '{protocol}://{RabbitMqEndpoint.TopicSegment}/{{exchangeName}}/{{topicName}}': {uri}");
            }

            var exchangeName = uri.Segments[1].TrimEnd('/');
            var exchange = Exchanges[exchangeName];
            exchange.ExchangeType = ExchangeType.Topic;
            return new RabbitMqTopicEndpoint(uri.Segments.Last(), exchange, this);
        });
    }

    public RabbitMqTransport() : this(ProtocolName)
    {
        
    }

    public override Uri ResourceUri
    {
        get
        {
            if (ConnectionFactory == null) return new Uri("rabbitmq://");

            var resourceUri = new Uri($"rabbitmq://{ConnectionFactory.HostName}");

            if (ConnectionFactory.VirtualHost.IsNotEmpty())
            {
                resourceUri = new Uri(resourceUri, ConnectionFactory.VirtualHost);
            }
            
            return resourceUri;
        }
    }

    internal LightweightCache<string, RabbitMqTenant> Tenants { get; } = new();

    private void configureDefaults(ConnectionFactory factory)
    {
        factory.AutomaticRecoveryEnabled = true;
        factory.ClientProvidedName ??= "Wolverine";
        excludeSystemQueuesFromClientTopologyRecovery(factory);
    }

    /// <summary>
    /// GH-6802. Measured against a real broker: when a recovered connection's topology recovery re-declared the
    /// system reply queue and the broker refused it (403 ACCESS_REFUSED after the user's configure permission was
    /// narrowed), the client's recovery of that connection never completed and never reported an error, so every
    /// listener on the listening connection stayed dead, not only the reply queue's. Wolverine declares its own
    /// system queues and their consumers itself when it rebuilds each listener after a recovery, so the client is
    /// told to leave them out; a refusal then fails that one listener's rebuild (on a back-off, reported
    /// Disconnected) and nothing else. A filter the application set is kept for every other queue and consumer
    /// </summary>
    private void excludeSystemQueuesFromClientTopologyRecovery(ConnectionFactory factory)
    {
        var existing = factory.TopologyRecoveryFilter ?? new TopologyRecoveryFilter();
        if (existing is WolverineTopologyRecoveryFilter) return;

        var queueFilter = existing.QueueFilter;
        var consumerFilter = existing.ConsumerFilter;

        factory.TopologyRecoveryFilter = new WolverineTopologyRecoveryFilter
        {
            ExchangeFilter = existing.ExchangeFilter,
            BindingFilter = existing.BindingFilter,
            QueueFilter = queue => !IsSystemQueue(queue.Name) && (queueFilter?.Invoke(queue) ?? true),
            ConsumerFilter = consumer => !IsSystemQueue(consumer.Queue) && (consumerFilter?.Invoke(consumer) ?? true)
        };
    }

    private sealed class WolverineTopologyRecoveryFilter : TopologyRecoveryFilter;

    /// <summary>
    /// GH-6802. A queue Wolverine declares for itself: the per-node reply queue, the control queues
    /// </summary>
    internal bool IsSystemQueue(string queueName)
    {
        return Queues.TryFind(queueName, out var queue) && queue.Role == EndpointRole.System;
    }

    public DeadLetterQueue DeadLetterQueue { get; } = new(DeadLetterQueueName);

    /// <summary>
    /// When true, a background listener recovers messages from the RabbitMQ dead letter queue
    /// into Wolverine's persistent dead letter storage (database).
    /// </summary>
    public bool EnableDeadLetterQueueRecovery { get; set; }

    /// <summary>
    /// This broker's dead letter queue recovery settings: which dead letter queues are read over this broker's
    /// connection when <see cref="EnableDeadLetterQueueRecovery"/> is on. With no queue names, the recovery
    /// reads this broker's <see cref="DeadLetterQueue"/>
    /// </summary>
    public DeadLetterQueueRecoverySettings DeadLetterQueueRecovery { get; } = new();

    internal RabbitMqChannelCallback? Callback { get; private set; }

    internal ConnectionMonitor ListeningConnection => _listenerConnection ?? throw new InvalidOperationException(NotInitializedMessage(ConnectionRole.Listening));
    internal ConnectionMonitor SendingConnection => _sendingConnection ?? throw new InvalidOperationException(NotInitializedMessage(ConnectionRole.Sending));

    /// <summary>
    /// GH-4517: a missing Rabbit MQ connection has three causes a user can act on -- no UseRabbitMq() call at all,
    /// a host that has not been started, or that side of the connection being deliberately switched off. Name all
    /// three rather than the bare "has not been created yet or is disabled".
    /// </summary>
    internal static string NotInitializedMessage(ConnectionRole role)
    {
        var (side, disabledBy) = role == ConnectionRole.Listening
            ? ("listening", nameof(RabbitMqTransportExpression.UseSenderConnectionOnly))
            : ("sending", nameof(RabbitMqTransportExpression.UseListenerConnectionOnly));

        return
            $"The Rabbit MQ {side} connection has not been created. Either UseRabbitMq() was never called on WolverineOptions, the Wolverine host has not been started yet (connections are opened during host startup), or the {side} side is disabled by {disabledBy}().";
    }

    /// <summary>
    /// Null-safe access to the listening connection for health checks.
    /// </summary>
    internal ConnectionMonitor? TryGetListeningConnection() => _listenerConnection;

    /// <summary>
    /// Null-safe access to the sending connection for health checks.
    /// </summary>
    internal ConnectionMonitor? TryGetSendingConnection() => _sendingConnection;

    /// <summary>
    /// Specifies a customizable action for configuring channel creation options in RabbitMQ.
    /// Allows users to modify properties and behaviors of channels used in RabbitMQ communication
    /// by providing a delegate to apply specific settings.
    /// </summary>
    [ChildDescription]
    public Action<WolverineRabbitMqChannelOptions>? ChannelCreationOptions { get; set; }

    [IgnoreDescription]
    public ConnectionFactory? ConnectionFactory { get; private set; }

    /// <summary>
    /// GH-6395. How Wolverine refreshes expiring credentials (OAuth2 or IAM tokens) from the
    /// <see cref="RabbitMQ.Client.ConnectionFactory.CredentialsProvider"/> on its open connections
    /// </summary>
    [IgnoreDescription]
    public RabbitMqCredentialRefreshOptions CredentialRefresh { get; } = new();

    /// <summary>
    /// GH-6395. A credentials provider given through
    /// <see cref="RabbitMqTransportExpression.UseCredentialsProvider(ICredentialsProvider)"/>. Applied to the
    /// connection factory when the transport connects, so it also reaches a factory resolved from the container
    /// </summary>
    internal ICredentialsProvider? ConfiguredCredentialsProvider { get; set; }

    internal RabbitMqCredentialRefresher? BuildCredentialRefresher(ConnectionRole role)
    {
        var provider = ConnectionFactory?.CredentialsProvider;
        if (provider is null || !CredentialRefresh.Enabled) return null;

        return new RabbitMqCredentialRefresher(provider, CredentialRefresh, Logger, role);
    }

    /// <summary>
    ///     GH-5016. Under <see cref="DurabilityMode.ServerlessWithOutbox" /> an outbox row is deleted as soon as its
    ///     publish returns, so every channel is created with publisher confirms and confirmation tracking, and a
    ///     publish to a queue is mandatory, whatever <see cref="ChannelCreationOptions" /> says
    /// </summary>
    internal bool RequirePublisherConfirms { get; private set; }

    /// <summary>
    /// Secret-safe summary of <see cref="ConnectionFactory"/> for diagnostic
    /// rendering. Exposes host / port / vhost / user / SSL / heartbeat and
    /// omits the password.
    /// </summary>
    [ChildDescription]
    public RabbitMqConnectionDescription? ConnectionDescription =>
        ConnectionFactory == null
            ? null
            : new RabbitMqConnectionDescription(ConnectionFactory, AmqpTcpEndpoints.ToList());

    public override string? DescribeEndpoint()
    {
        var factory = ConnectionFactory;
        if (factory == null)
        {
            // Explicit endpoint list configured without a single resolved factory host.
            return AmqpTcpEndpoints.Count > 0
                ? string.Join(", ", AmqpTcpEndpoints.Select(e => $"{e.HostName}:{e.Port}"))
                : null;
        }

        var vhost = string.IsNullOrEmpty(factory.VirtualHost) ? "/" : factory.VirtualHost;
        return $"{factory.HostName}:{factory.Port} (vhost: {vhost})";
    }

    internal void ConfigureFactory(Action<ConnectionFactory> configure)
    {
        var factory = new ConnectionFactory
        {
            ClientProvidedName = "Wolverine"
        };
        
        configure(factory);
        
        configureDefaults(factory);

        ConnectionFactory = factory;
    }

    [IgnoreDescription]
    public IList<AmqpTcpEndpoint> AmqpTcpEndpoints { get; } = new List<AmqpTcpEndpoint>();

    [IgnoreDescription]
    public LightweightCache<Uri, RabbitMqTopicEndpoint> Topics { get; }
    [IgnoreDescription]
    public LightweightCache<string, RabbitMqExchange> Exchanges { get; }

    [IgnoreDescription]
    public LightweightCache<string, RabbitMqQueue> Queues { get; }

    internal bool DeclareRequestReplySystemQueue { get; set; } = true;

    /// <summary>
    /// GH-6802. Put in front of the names of the queues Wolverine declares for itself, the per-node reply queue and the
    /// control queues, as <c>{prefix}.wolverine.response.{guid}</c>, so that a virtual host user whose configure
    /// permission only allows the application's own names may declare them. Null, the default, keeps the names as
    /// they were
    /// </summary>
    internal string? SystemQueuePrefix { get; set; }

    /// <summary>
    /// The control queue of EnableWolverineControlQueues(), if any
    /// </summary>
    internal RabbitMqQueue? ControlQueue { get; set; }

    /// <summary>
    /// GH-6802. <paramref name="name"/> under <see cref="SystemQueuePrefix"/>, if there is one
    /// </summary>
    internal string PrefixSystemQueueName(string name)
    {
        return SystemQueuePrefix.IsEmpty() ? name : $"{SystemQueuePrefix}.{name}";
    }
    internal bool UseSenderConnectionOnly { get; set; }
    internal bool UseListenerConnectionOnly { get; set; }

    public async ValueTask DisposeAsync()
    {
        try
        {
            if(_listenerConnection is not null)
                await _listenerConnection.DisposeAsync();
        }
        catch (ObjectDisposedException)
        {

        }

        try
        {
            if(_sendingConnection is not null)
                await _sendingConnection.DisposeAsync();
        }
        catch (ObjectDisposedException)
        {

        }

        Callback?.SafeDispose();

        foreach (var queue in Queues)
        {
            await queue.DisposeAsync();
        }

        foreach (var tenant in Tenants)
        {
            await tenant.Transport.DisposeAsync();
        }
    }

    public override WolverineTransportHealthCheck BuildHealthCheck(IWolverineRuntime runtime)
    {
        return new RabbitMqHealthCheck(this, runtime.LoggerFactory.CreateLogger<RabbitMqHealthCheck>(),
            runtime.DurabilitySettings.Clock);
    }

    public override async ValueTask ConnectAsync(IWolverineRuntime runtime)
    {
        Logger = runtime.LoggerFactory.CreateLogger<RabbitMqTransport>();
        Clock = runtime.DurabilitySettings.Clock;
        RequirePublisherConfirms = runtime.Options.Durability.Mode == DurabilityMode.ServerlessWithOutbox;
        Callback = new RabbitMqChannelCallback(Logger, runtime.DurabilitySettings.Cancellation,
            runtime.DurabilitySettings.MaximumAckAttempts);

        ConnectionFactory ??= runtime.Services.GetService<IConnectionFactory>() as ConnectionFactory ??
                              new ConnectionFactory { HostName = "localhost" };
        
        configureDefaults(ConnectionFactory);

        if (ConfiguredCredentialsProvider is not null)
        {
            ConnectionFactory.CredentialsProvider = ConfiguredCredentialsProvider;
        }

        try
        {
            if (_listenerConnection == null && !UseSenderConnectionOnly)
            {
                _listenerConnection = BuildConnection(ConnectionRole.Listening);
                await _listenerConnection.ConnectAsync();
            }

            if (_sendingConnection == null && !UseListenerConnectionOnly)
            {
                _sendingConnection = BuildConnection(ConnectionRole.Sending);
                await _sendingConnection.ConnectAsync();
            }
        }
        catch (Exception)
        {
            _listenerConnection = null;
            _sendingConnection = null;
            throw;
        }

        foreach (var tenant in Tenants)
        {
            await tenant.ConnectAsync(this, runtime);
        }
    }

    internal async Task<IConnection> CreateConnectionAsync()
    {
        // TODO -- consider adding retries on this?
        if (ConnectionFactory == null)
            throw new InvalidOperationException(
                "The Rabbit MQ transport has no ConnectionFactory. UseRabbitMq() was never called on WolverineOptions, or it was called without a connection (host/uri/connection string).");
        
        using var activity = WolverineTracing.ActivitySource.StartActivity("rabbitmq connect", ActivityKind.Client);
        
        activity?.AddTag("server.address", ConnectionFactory.HostName);
        activity?.AddTag("server.port", ConnectionFactory.Port);
        activity?.AddTag("messaging.system", "rabbitmq");
        activity?.AddTag("messaging.operation", "connect");
        
        var connection = AmqpTcpEndpoints.Any()
            ? await ConnectionFactory.CreateConnectionAsync(AmqpTcpEndpoints)
            : await ConnectionFactory.CreateConnectionAsync();

        return connection;
    }

    protected override IEnumerable<RabbitMqEndpoint> endpoints()
    {
        foreach (var exchange in Exchanges)
        {
            yield return exchange;

            foreach (var topic in exchange.Topics) yield return topic;

            foreach (var routing in exchange.Routings)
            {
                yield return routing;
            }
        }

        foreach (var queue in Queues) yield return queue;
        
        
    }

    protected override RabbitMqEndpoint findEndpointByUri(Uri uri)
    {
        var type = uri.Host;

        var name = uri.Segments[1].TrimEnd('/');
        switch (type)
        {
            case RabbitMqEndpoint.QueueSegment:
                return Queues[name];

            case RabbitMqEndpoint.ExchangeSegment:
                var exchange = Exchanges[name];

                if (uri.Segments.Any(x => x.EqualsIgnoreCase("routing/")))
                {
                    return exchange.Routings[uri.Segments.Last()];
                }

                return exchange;

            case RabbitMqEndpoint.TopicSegment:
                return Topics[uri];

            default:
                throw new ArgumentOutOfRangeException(nameof(uri), $"Invalid Rabbit MQ object type '{type}'");
        }
    }

    /// <summary>
    /// GH-6927. The control queue of <see cref="RabbitMqTransportExpression.EnableWolverineControlQueues"/> is an
    /// auto-delete queue of Wolverine's own, which its listener declares whether or not AutoProvision() is on. Declare it
    /// the same way, on this broker, before the node row that names it is written: Rabbit MQ silently drops a message
    /// published to a queue that does not exist yet
    /// </summary>
    protected override async ValueTask provisionNodeControlEndpointAsync(RabbitMqEndpoint endpoint,
        IWolverineRuntime runtime)
    {
        if (endpoint is not RabbitMqQueue { IsExternallyOwned: false } queue)
        {
            await base.provisionNodeControlEndpointAsync(endpoint, runtime);
            return;
        }

        await using var channel = await createAdminChannelAsync();
        await queue.DeclareAsync(channel, runtime.Logger);
        await channel.CloseAsync();
    }

    protected override void tryBuildSystemEndpoints(IWolverineRuntime runtime)
    {
        // GH-5053. The serverless modes listen for no replies, so a system reply queue would be one more queue
        // per cold start that nobody consumes, and every outgoing envelope's reply-uri would point replies and
        // acks at it. The same as DisableSystemRequestReplyQueueDeclaration(), applied automatically
        var isServerless = !SystemReplyEndpoint.ShouldBuild(runtime);

        // GH-5452. Resource discovery (IHost.ResetResourceState(), the resources commands) runs this again, so the
        // reply queue is built once and kept, as AzureServiceBusTransport keeps its _responseNode. A new one on every
        // call was never listened to, yet every later reset declared and purged it, and ReplyEndpoint() could pick it
        if (DeclareRequestReplySystemQueue && !isServerless && _replyQueue == null)
        {
            // We switched back to using a Guid to disambiguate Wolverine nodes
            // that might be connecting to the same broker but within different apps
            var queueName = PrefixSystemQueueName($"wolverine.response.{Guid.NewGuid()}");

            var queue = new RabbitMqQueue(queueName, this, EndpointRole.System)
            {
                AutoDelete = true,
                IsDurable = true, // This was changed for https://github.com/JasperFx/wolverine/issues/1871
                IsListener = true,
                IsUsedForReplies = true,
                ListenerCount = 1,
                EndpointName = ResponseEndpointName,
                QueueType = QueueType.classic // This is important, quorum queues cannot be auto-delete
            };

            queue.Arguments["x-expires"] = 1800000; // 30 minute expiry

            Queues[queueName] = queue;
            _replyQueue = queue;
        }

        // Have to do this early to get everything together for the dead letter queues
        foreach (var rabbitMqQueue in Queues)
        {
            rabbitMqQueue.Compile(runtime);
        }

        foreach (var deadLetterQueue in enabledDeadLetterQueues().Distinct().ToArray())
        {
            var dlq = Queues[deadLetterQueue.QueueName];
            deadLetterQueue.ConfigureQueue?.Invoke(dlq);

            var dlqExchange = Exchanges[deadLetterQueue.ExchangeName];
            deadLetterQueue.ConfigureExchange?.Invoke(dlqExchange);

            dlq.BindExchange(dlqExchange.Name, deadLetterQueue.BindingName);

            // These two were created after the caller's Compile() loop had already run, so they are
            // the only endpoints in the transport that would otherwise never have the endpoint
            // policies applied to them. Resource setup declares whatever it finds here without
            // compiling anything, so leaving them uncompiled means UseQuorumQueues() (which targets
            // every Application role queue, and the lazily created DLQ is one) does not reach the
            // dead letter queue until start up redeclares it -- and Rabbit MQ rejects a second
            // declaration that changes a queue's type. See GH-3871.
            dlq.Compile(runtime);
            dlqExchange.Compile(runtime);
        }
    }

    private IEnumerable<DeadLetterQueue> enabledDeadLetterQueues()
    {
        if (DeadLetterQueue.Mode != DeadLetterQueueMode.WolverineStorage)
        {
            yield return DeadLetterQueue;
        }

        foreach (var queue in Queues)
        {
            if (queue.IsDurable && queue.Role == EndpointRole.Application && queue.DeadLetterQueue != null && queue.DeadLetterQueue.Mode != DeadLetterQueueMode.WolverineStorage)
            {
                yield return queue.DeadLetterQueue;
            }
        }
    }

    internal ConnectionMonitor BuildConnection(ConnectionRole role)
    {
        return new ConnectionMonitor(this, role);
    }

    [IgnoreDescription]
    public ILogger<RabbitMqTransport> Logger { get; private set; } = NullLogger<RabbitMqTransport>.Instance;
    
    /// <summary>
    /// When true, Wolverine will publish failed messages to the dead letter queue
    /// with exception metadata headers instead of using RabbitMQ's native NACK-based
    /// dead lettering. This enables richer error information at the cost of not using
    /// native RabbitMQ dead letter exchange mechanisms.
    /// </summary>
    public bool UseEnhancedDeadLettering { get; set; }

    /// <summary>
    /// GH-5123. When set, every quorum queue that Wolverine declares for a durable (inbox-backed) listener is
    /// declared with this <c>x-delivery-limit</c>, unless the queue sets its own
    /// <see cref="RabbitMqQueue.DeliveryLimit"/> or already has the argument. Null, the default, declares no
    /// limit at all and leaves the broker's own default in place.
    /// </summary>
    public int? DurableQuorumQueueDeliveryLimit { get; set; }

    /// <summary>
    /// Opt into making Wolverine "auto ping" new listeners by trying to send a fake Wolverine "ping" message
    /// This *might* assist in Wolverine auto-starting rabbit mq connections that have failed on the Rabbit MQ side
    /// </summary>
    public bool AutoPingListeners { get; set; } = false;

    public RabbitMqQueue EndpointForQueue(string queueName)
    {
        return Queues[queueName];
    }

    public RabbitMqExchange EndpointForExchange(string exchangeName)
    {
        return Exchanges[exchangeName];
    }

    public IEnumerable<RabbitMqBinding> Bindings()
    {
        return Queues.SelectMany(x => x.Bindings());
    }

    public override IEnumerable<PropertyColumn> DiagnosticColumns()
    {
        yield return new PropertyColumn("Queue Name", "name");
        yield return new PropertyColumn("Message Count", "count", Justify.Right);
    }

    private Task<IChannel> createAdminChannelAsync()
    {
        if (_listenerConnection != null) return _listenerConnection.CreateChannelAsync();
        if (_sendingConnection != null) return _sendingConnection.CreateChannelAsync();
        throw new InvalidOperationException(
            "The Rabbit MQ transport has neither a listening nor a sending connection, so no administrative channel can be opened. Either UseRabbitMq() was never called on WolverineOptions, or the Wolverine host has not been started yet -- connections are opened during host startup.");
    }

    /// <summary>
    /// GH-7057. Whether this queue already exists on the broker without the single active consumer its declaration now
    /// asks for: the declaration is tried on a channel of its own, since the broker closes a channel it refuses one on.
    /// Anything else that goes wrong is left to the real declaration to report
    /// </summary>
    internal async Task<bool> ExistsWithoutSingleActiveConsumerAsync(RabbitMqQueue queue)
    {
        IChannel? channel = null;
        try
        {
            channel = await createAdminChannelAsync();
            await channel.QueueDeclareAsync(queue.QueueName, queue.IsDurable, queue.IsExclusive, queue.AutoDelete,
                queue.Arguments);
            return false;
        }
        catch (OperationInterruptedException e) when (e.Message.Contains("inequivalent arg") &&
                                                       e.Message.Contains(SingleActiveConsumerHeader))
        {
            return true;
        }
        catch (Exception)
        {
            return false;
        }
        finally
        {
            if (channel != null)
            {
                try
                {
                    if (channel.IsOpen) await channel.CloseAsync();
                    await channel.DisposeAsync();
                }
                catch (Exception)
                {
                    // Closed by the broker already
                }
            }
        }
    }

    public async Task WithAdminChannelAsync(Func<IChannel, Task> operation)
    {
        await using var channel = await createAdminChannelAsync();
        await operation(channel);
        await channel.CloseAsync();

        foreach (var tenant in Tenants)
        {
            await tenant.Transport.WithAdminChannelAsync(operation);
        }
    }

    public ISender BuildSender(RabbitMqEndpoint endpoint, RoutingMode routingType, IWolverineRuntime runtime)
    {
        return buildSender(endpoint, routingType, runtime, false);
    }

    /// <summary>
    /// GH-5781. A sender whose every publish is confirmed by the broker (and mandatory for a queue), on channels of its
    /// own. Requeue copies go through it so the original delivery is never acked ahead of a copy the broker dropped.
    /// </summary>
    internal ISender BuildConfirmedSender(RabbitMqEndpoint endpoint, RoutingMode routingType, IWolverineRuntime runtime)
    {
        return buildSender(endpoint, routingType, runtime, true);
    }

    private ISender buildSender(RabbitMqEndpoint endpoint, RoutingMode routingType, IWolverineRuntime runtime,
        bool confirmEveryPublish)
    {
        var rabbitMqSender = new RabbitMqSender(endpoint, this, routingType, runtime, confirmEveryPublish);
        
        if (Tenants.Any() && endpoint.TenancyBehavior == TenancyBehavior.TenantAware)
        {
            var tenantedSender = new TenantedSender(endpoint.Uri, TenantedIdBehavior, rabbitMqSender);
            foreach (var tenant in Tenants)
            {
                var sender = new RabbitMqSender(endpoint, tenant.Transport, routingType, runtime, confirmEveryPublish);
                tenantedSender.RegisterSender(tenant.TenantId, sender);
            }

            return tenantedSender;
        }
        
        return rabbitMqSender;
    }

    public async ValueTask<IListener> BuildListenerAsync(IWolverineRuntime runtime, IReceiver receiver, RabbitMqQueue queue)
    {
        var listener = await buildListener(runtime, receiver, queue);

        if (queue.CustomListenerId != null && listener is ISupportMultipleConsumers multipleConsumersOnSameQueueListener)
        {
            multipleConsumersOnSameQueueListener.ConsumerId = queue.CustomListenerId;
        }

        if (Tenants.Any() && queue.TenancyBehavior == TenancyBehavior.TenantAware)
        {
            // GH-5196: dead letter a received message for a tenant id no registered tenant matches
            UnknownBrokerTenantGuard.Install(queue, TenantedIdBehavior, Tenants.Select(x => x.TenantId));

            var compound = new CompoundListener(queue.Uri);
            compound.Inner.Add(listener);

            foreach (var tenant in Tenants)
            {
                var rule = new TenantIdRule(tenant.TenantId);
                var wrapped = new ReceiverWithRules(receiver, [rule]);
                var tenantListener = await tenant.Transport.buildListener(runtime, wrapped, queue);
                compound.Inner.Add(tenantListener);
            }

            return compound;
        }

        return listener;
    }

    private async Task<IListener> buildListener(IWolverineRuntime runtime, IReceiver receiver, RabbitMqQueue queue)
    {
        var singleListener = new RabbitMqListener(runtime, queue, this, receiver);
        await singleListener.CreateAsync();
        return singleListener;
    }
}