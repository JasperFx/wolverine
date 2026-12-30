using Google.Api.Gax;
using Google.Api.Gax.Grpc;
using Google.Cloud.PubSub.V1;
using Grpc.Core;
using JasperFx.Core;
using Microsoft.Extensions.Logging;
using Wolverine.Configuration;
using Wolverine.Pubsub.Internal;
using Wolverine.Runtime;
using Wolverine.Transports;
using Wolverine.Transports.Sending;

namespace Wolverine.Pubsub;

public class PubsubEndpoint : Endpoint<IPubsubEnvelopeMapper, PubsubEnvelopeMapper>, IBrokerQueue
{
    private readonly PubsubTransport _transport;

    private bool _hasInitialized;
    public PubsubClientOptions Client = new();
    internal bool IsExistingSubscription { get; private set; }

    /// <summary>
    ///     Make this endpoint a listener on the existing subscription <paramref name="subscriptionId" />, which
    ///     Wolverine neither provisions nor renames. GH-5842: the constructor applies the transport's
    ///     <see cref="PubsubTransport.IdentifierPrefix" /> to the subscription name,
    ///     so put the exact name back.
    /// </summary>
    internal void MarkAsExistingSubscription(string subscriptionId)
    {
        IsExistingSubscription = true;
        IsListener = true;
        Server.Subscription.Name = new SubscriptionName(_transport.ProjectId, subscriptionId);
    }

    /// <summary>
    ///     GH-5822. The topic an existing subscription (<see cref="IsExistingSubscription" />) is attached to, when it
    ///     was configured with <see cref="PubsubTopicListenerConfiguration.FromTopic" />. It wins over the topic read
    ///     from the subscription itself at startup.
    /// </summary>
    internal TopicName? ExplicitSubscriptionTopic;

    private bool _subscriptionTopicResolved;

    /// <summary>
    ///     GH-5822. False only for a listener on an existing subscription whose topic is not known: neither configured
    ///     with <see cref="PubsubTopicListenerConfiguration.FromTopic" /> nor readable from the subscription at
    ///     startup. Such an endpoint has nowhere to publish to, so a requeue from it cannot publish a copy.
    /// </summary>
    internal bool KnowsItsTopic => !IsExistingSubscription || ExplicitSubscriptionTopic is not null || _subscriptionTopicResolved;

    /// <summary>
    ///     GH-5822. A topic id in <paramref name="projectId" />, or a full <c>projects/{project}/topics/{topic}</c>
    ///     resource name.
    /// </summary>
    internal static TopicName ParseTopicName(string topicName, string projectId)
    {
        if (TopicName.TryParse(topicName, out var parsed) && parsed.Type == TopicName.ResourceNameType.ProjectTopic)
        {
            return parsed;
        }

        if (!PubsubTransport.NameRegex.IsMatch(topicName))
        {
            throw new WolverinePubsubInvalidEndpointNameException(topicName);
        }

        return new TopicName(projectId, topicName);
    }

    protected override PubsubEnvelopeMapper buildMapper(IWolverineRuntime runtime)
    {
        return new PubsubEnvelopeMapper(this);
    }

    /// <summary>
    ///     Name of the dead letter for this Google Cloud Platform Pub/Sub subcription where failed messages will be moved
    /// </summary>
    public string? DeadLetterName;

    internal bool IsDeadLetter;

    /// <summary>
    ///     GH-6563. Set by <see cref="PubsubTopicListenerConfiguration.ReceivedByPush" />: Pub/Sub pushes this endpoint's
    ///     messages to the application over HTTP, so Wolverine provisions a push subscription for it and never a listener
    /// </summary>
    internal PubsubPushSubscription? Push { get; set; }

    /// <summary>
    ///     GH-6563. Pub/Sub pushes this endpoint's messages to the application, see <see cref="Push" />
    /// </summary>
    internal bool IsPushReceived => Push != null;

    /// <summary>
    ///     GH-4615. When true, a competing-consumers listener provisions its own subscription per node, so every
    ///     node receives a copy of every message. False by default: all nodes share one subscription.
    /// </summary>
    internal bool IsSubscriptionPerNode;

    public PubsubServerOptions Server = new();

    internal PubsubTransport Transport => _transport;

    /// <summary>
    /// The topic name for this endpoint under the given project id. For the default project this is the endpoint's
    /// own <see cref="PubsubServerOptions.Topic" /> name; for a tenant project (broker-per-tenant) it is the same
    /// topic id under the tenant's project, yielding a physically distinct GCP topic.
    /// </summary>
    internal TopicName TopicNameFor(string projectId)
    {
        return projectId == _transport.ProjectId
            ? Server.Topic.Name
            : new TopicName(projectId, Server.Topic.Name.TopicId);
    }

    /// <summary>
    /// The subscription name for this endpoint under the given project id. Preserves the (possibly per-node)
    /// subscription id computed during <see cref="SetupAsync" />, just under the tenant's project.
    /// </summary>
    internal SubscriptionName SubscriptionNameFor(string projectId)
    {
        return projectId == _transport.ProjectId
            ? Server.Subscription.Name
            : new SubscriptionName(projectId, Server.Subscription.Name.SubscriptionId);
    }

    /// <summary>
    /// GH-4526. A listener on its OWN subscription to a topic another endpoint publishes to -- the shape
    /// a message type with several handler types needs, one subscription per handler type on the message type's topic.
    /// Its Uri is <c>pubsub://{projectId}/{topicName}/{subscriptionName}</c>, so it is distinct from the topic
    /// endpoint that shares the topic, and it never publishes: the topic endpoint is the sender.
    /// </summary>
    internal PubsubEndpoint(string topicName, string subscriptionName, PubsubTransport transport)
        : base(new Uri($"{transport.Protocol}://{transport.ProjectId}/{topicName}/{subscriptionName}"), EndpointRole.Application)
    {
        if (!PubsubTransport.NameRegex.IsMatch(topicName))
        {
            throw new WolverinePubsubInvalidEndpointNameException(topicName);
        }

        if (!PubsubTransport.NameRegex.IsMatch(subscriptionName))
        {
            throw new WolverinePubsubInvalidEndpointNameException(subscriptionName);
        }

        _transport = transport;
        IsSubscriptionOnly = true;

        Server.Topic.Name = new TopicName(transport.ProjectId, topicName);
        Server.Subscription.Name = new SubscriptionName(transport.ProjectId, subscriptionName);
        EndpointName = subscriptionName;
        BrokerRole = "pubsub";

        if (transport.DeadLetter.Enabled)
        {
            DeadLetterName = PubsubTransport.DeadLetterName;
        }
    }

    /// <summary>
    /// GH-4526. True for an endpoint built by the per-handler subscription constructor: it shares its topic with
    /// the topic endpoint of the same name and only ever listens
    /// </summary>
    internal bool IsSubscriptionOnly { get; }

    public PubsubEndpoint(
        string topicName,
        PubsubTransport transport,
        EndpointRole role = EndpointRole.Application
    ) : base(new Uri($"{transport.Protocol}://{transport.ProjectId}/{topicName}"), role)
    {
        if (!PubsubTransport.NameRegex.IsMatch(topicName))
        {
            throw new WolverinePubsubInvalidEndpointNameException(topicName);
        }

        _transport = transport;

        Server.Topic.Name = new TopicName(transport.ProjectId, topicName);
        Server.Subscription.Name = new SubscriptionName(
            transport.ProjectId,
            _transport.IdentifierPrefix.IsNotEmpty() && !topicName.StartsWith($"{_transport.IdentifierPrefix}.")
                ? _transport.MaybeCorrectName(topicName)
                : topicName
        );
        EndpointName = topicName;
        BrokerRole = "pubsub";

        if (transport.DeadLetter.Enabled)
        {
            DeadLetterName = PubsubTransport.DeadLetterName;
        }
    }

    public async ValueTask SetupAsync(ILogger logger)
    {
        if (_transport.PublisherApiClient is null)
        {
            throw new WolverinePubsubTransportNotConnectedException();
        }

        if (IsExistingSubscription)
        {
            if (!IsListener && !IsDeadLetter)
            {
                return;
            }

            if (_transport.SubscriberApiClient is null)
            {
                throw new WolverinePubsubTransportNotConnectedException();
            }

            try
            {
                await _transport.SubscriberApiClient.GetSubscriptionAsync(Server.Subscription.Name);
            }
            catch (Exception ex)
            {
                logger.LogError(ex, "{Uri}: Error trying to verify Google Cloud Platform Pub/Sub subscription \"{Subscription}\"",
                    Uri, Server.Subscription.Name);

                throw;
            }

            return;
        }

        // GH-4615: by default every node reads from ONE shared subscription. Pub/Sub load balances a subscription
        // across all of its subscribers, which is exactly competing consumers. A subscription per node makes
        // Pub/Sub deliver a copy of every message to every node instead, so that is strictly opt in, and never
        // for a leader-pinned or exclusive listener, which must stay single-consumer.
        //
        // Applied once here (before per-connection provisioning) so the mutated subscription id is shared by the
        // default project and every tenant project.
        if (IsListener && !IsDeadLetter && IsSubscriptionPerNode && ListenerScope == ListenerScope.CompetingConsumers)
        {
            Server.Subscription.Name = subscriptionNameForThisNode();
        }

        // Provision on the default/shared connection...
        await provisionAsync(logger, _transport.DefaultClients);

        // ...and on each tenant's own project (broker-per-tenant, GH-3306). Each tenant is an independent GCP
        // project, so the same logical topic/subscription must be created there too using the tenant's client.
        if (isTenantAware())
        {
            foreach (var tenant in _transport.Tenants)
            {
                await provisionAsync(logger, _transport.GetTenantClients(tenant));
            }
        }
    }

    private SubscriptionName subscriptionNameForThisNode()
    {
        var subscriptionId = Server.Subscription.Name.SubscriptionId;
        var suffix = $".{_transport.NodeIdentifier}";

        return subscriptionId.EndsWith(suffix)
            ? Server.Subscription.Name
            : new SubscriptionName(Server.Subscription.Name.ProjectId, subscriptionId + suffix);
    }

    private async Task provisionAsync(ILogger logger, PubsubClientSet clients)
    {
        if (clients.PublisherApiClient is null)
        {
            throw new WolverinePubsubTransportNotConnectedException();
        }

        var topicName = TopicNameFor(clients.ProjectId);

        await createTopicAsync(logger, clients, topicName, Server.Topic.Options.MessageRetentionDuration);

        if (!IsListener && !IsDeadLetter && !IsPushReceived)
        {
            return;
        }

        if (clients.SubscriberApiClient is null)
        {
            throw new WolverinePubsubTransportNotConnectedException();
        }

        var subscriptionName = SubscriptionNameFor(clients.ProjectId);

        // GH-6563. The dead-letter topic of a push subscription has to exist before the subscription can name it
        var pushDeadLetterTopic = Push?.DeadLetterTopic is { } deadLetterTopic
            ? ParseTopicName(deadLetterTopic, clients.ProjectId)
            : null;
        if (pushDeadLetterTopic != null)
        {
            await createTopicAsync(logger, clients, pushDeadLetterTopic, null);
        }

        try
        {
            var request = new Subscription
            {
                SubscriptionName = subscriptionName,
                TopicAsTopicName = topicName,
                AckDeadlineSeconds = Server.Subscription.Options.AckDeadlineSeconds,
                EnableExactlyOnceDelivery = Server.Subscription.Options.EnableExactlyOnceDelivery,
                EnableMessageOrdering = Server.Subscription.Options.EnableMessageOrdering,
                MessageRetentionDuration = Server.Subscription.Options.MessageRetentionDuration,
                RetainAckedMessages = Server.Subscription.Options.RetainAckedMessages,
                RetryPolicy = Server.Subscription.Options.RetryPolicy
            };

            if (Server.Subscription.Options.DeadLetterPolicy is not null)
            {
                request.DeadLetterPolicy = Server.Subscription.Options.DeadLetterPolicy;
            }

            if (Server.Subscription.Options.ExpirationPolicy is not null)
            {
                request.ExpirationPolicy = Server.Subscription.Options.ExpirationPolicy;
            }

            if (Server.Subscription.Options.Filter is not null)
            {
                request.Filter = Server.Subscription.Options.Filter;
            }

            // GH-6563. A push subscription instead of a pull subscription, with its dead-letter policy
            if (Push != null)
            {
                request.PushConfig = Push.BuildPushConfig();

                if (pushDeadLetterTopic != null)
                {
                    request.DeadLetterPolicy = new DeadLetterPolicy
                    {
                        DeadLetterTopic = pushDeadLetterTopic.ToString(),
                        MaxDeliveryAttempts = Push.MaxDeliveryAttempts
                    };
                }
            }

            await clients.SubscriberApiClient.CreateSubscriptionAsync(request);
        }
        catch (RpcException ex) when (ex.StatusCode == StatusCode.AlreadyExists)
        {
            logger.LogInformation("{Uri}: Google Cloud Platform Pub/Sub subscription \"{Subscription}\" already exists",
                Uri, subscriptionName);
        }
        catch (Exception ex)
        {
            logger.LogError(ex,
                "{Uri}: Error trying to initialize Google Cloud Platform Pub/Sub subscription \"{Subscription}\" to topic \"{Topic}\"",
                Uri, subscriptionName, topicName);

            throw;
        }
    }

    private async Task createTopicAsync(ILogger logger, PubsubClientSet clients, TopicName topicName,
        Google.Protobuf.WellKnownTypes.Duration? messageRetentionDuration)
    {
        try
        {
            await clients.PublisherApiClient!.CreateTopicAsync(new Topic
            {
                TopicName = topicName,
                MessageRetentionDuration = messageRetentionDuration
            });
        }
        catch (RpcException ex) when (ex.StatusCode == StatusCode.AlreadyExists)
        {
            logger.LogInformation("{Uri}: Google Cloud Platform Pub/Sub topic \"{Topic}\" already exists", Uri,
                topicName);
        }
        catch (Exception ex)
        {
            logger.LogError(ex, "{Uri}: Error trying to initialize Google Cloud Platform Pub/Sub topic \"{Topic}\"",
                Uri, topicName);

            throw;
        }
    }

    private bool isTenantAware()
    {
        return _transport.Tenants.Any() && TenancyBehavior == TenancyBehavior.TenantAware;
    }

    public async ValueTask<bool> CheckAsync()
    {
        if (
            _transport.PublisherApiClient is null ||
            _transport.SubscriberApiClient is null
        )
        {
            return false;
        }

        try
        {
            if (!IsExistingSubscription)
            {
                await _transport.PublisherApiClient.GetTopicAsync(Server.Topic.Name);
            }

            if (IsListener || IsDeadLetter || IsPushReceived)
            {
                await _transport.SubscriberApiClient.GetSubscriptionAsync(Server.Subscription.Name);
            }

            return true;
        }
        catch
        {
            return false;
        }
    }

    public ValueTask<Dictionary<string, string>> GetAttributesAsync()
    {
        return ValueTask.FromResult(new Dictionary<string, string>());
    }

    public async ValueTask PurgeAsync(ILogger logger)
    {
        if (_transport.SubscriberApiClient is null || !IsListener)
        {
            return;
        }

        try
        {
            var response = await _transport.SubscriberApiClient.PullAsync(
                Server.Subscription.Name,
                50,
                CallSettings.FromExpiration(Expiration.FromTimeout(TimeSpan.FromSeconds(2)))
            );

            if (!response.ReceivedMessages.Any())
            {
                return;
            }

            await _transport.SubscriberApiClient.AcknowledgeAsync(
                Server.Subscription.Name,
                response.ReceivedMessages.Select(x => x.AckId)
            );
        }
        catch (Exception ex)
        {
            logger.LogDebug(
                ex,
                "{Uri}: Error trying to purge Google Cloud Platform Pub/Sub subscription {Subscription}",
                Uri,
                Server.Subscription.Name
            );
        }
    }

    public async ValueTask TeardownAsync(ILogger logger)
    {
        if (IsExistingSubscription) { return; }

        if (_transport.SubscriberApiClient is not null && (IsListener || IsPushReceived))
        {
            await _transport.SubscriberApiClient.DeleteSubscriptionAsync(Server.Subscription.Name);
        }

        if (_transport.PublisherApiClient is not null)
        {
            await _transport.PublisherApiClient.DeleteTopicAsync(Server.Topic.Name);
        }
    }

    public override async ValueTask InitializeAsync(ILogger logger)
    {
        if (_hasInitialized)
        {
            return;
        }

        if (IsExistingSubscription)
        {
            // Nothing to provision: the subscription is not Wolverine's. But its topic is where a requeue copy (and
            // anything else sent through this endpoint) has to go, and that is not the subscription's name
            await ResolveSubscriptionTopicAsync(logger);
            _hasInitialized = true;
            return;
        }

        try
        {
            if (_transport.AutoProvision)
            {
                await SetupAsync(logger);
            }

            if (_transport.AutoPurgeAllQueues)
            {
                await PurgeAsync(logger);
            }
        }
        catch (Exception ex)
        {
            throw new WolverinePubsubTransportException(
                $"{Uri}: Error trying to initialize Google Cloud Platform Pub/Sub endpoint", ex);
        }

        _hasInitialized = true;
    }

    /// <summary>
    ///     GH-5822. A listener on an existing subscription used to take the subscription's NAME as its topic, so a
    ///     requeue copy was published to a topic that normally does not exist. Point <see cref="PubsubServerOptions.Topic" />
    ///     at the topic the subscription really belongs to: the one configured with
    ///     <see cref="PubsubTopicListenerConfiguration.FromTopic" />, or else the one the broker reports for the
    ///     subscription. When neither is available, warn and leave <see cref="KnowsItsTopic" /> false, so a requeue
    ///     falls back to something that cannot lose the message.
    /// </summary>
    internal async Task ResolveSubscriptionTopicAsync(ILogger logger)
    {
        if (ExplicitSubscriptionTopic is not null)
        {
            Server.Topic.Name = ExplicitSubscriptionTopic;
            _subscriptionTopicResolved = true;
            return;
        }

        if (!IsListener || _subscriptionTopicResolved)
        {
            return;
        }

        if (_transport.SubscriberApiClient is null)
        {
            warnTopicUnknown(logger, null, "the transport is not connected");
            return;
        }

        try
        {
            var subscription = await _transport.SubscriberApiClient.GetSubscriptionAsync(Server.Subscription.Name);

            // A subscription whose topic was deleted reports "_deleted-topic_", which is no topic name at all
            if (subscription.Topic.IsNotEmpty() && TopicName.TryParse(subscription.Topic, out var topic) &&
                topic.Type == TopicName.ResourceNameType.ProjectTopic)
            {
                Server.Topic.Name = topic;
                _subscriptionTopicResolved = true;

                logger.LogInformation(
                    "{Uri}: Google Cloud Platform Pub/Sub subscription \"{Subscription}\" belongs to topic \"{Topic}\"",
                    Uri, Server.Subscription.Name, topic);

                return;
            }

            warnTopicUnknown(logger, null, $"the subscription reports topic '{subscription.Topic}'");
        }
        catch (Exception e)
        {
            warnTopicUnknown(logger, e, "reading the subscription failed");
        }
    }

    private void warnTopicUnknown(ILogger logger, Exception? exception, string reason)
    {
        logger.LogWarning(exception,
            "{Uri}: Could not determine the topic of the existing Google Cloud Platform Pub/Sub subscription \"{Subscription}\" ({Reason}; reading it takes the pubsub.subscriptions.get permission). " +
            "Listening is unaffected, but a requeue from this listener cannot publish a copy of the message: an Inline listener nacks the delivery so that Pub/Sub redelivers it, " +
            "and a buffered listener requeues it in memory instead. Configure the topic with ListenToPubsubSubscription(...).FromTopic(\"topic\") to requeue through the topic.",
            Uri, Server.Subscription.Name, reason);
    }

    public override ValueTask<IListener> BuildListenerAsync(IWolverineRuntime runtime, IReceiver receiver)
    {
        EnvelopeMapper ??= BuildMapper(runtime);

        if (!isTenantAware())
        {
            return ValueTask.FromResult(buildListener(runtime, receiver, _transport.DefaultClients));
        }

        // Broker-per-tenant (GH-3306): the default listener consumes the shared project, and each tenant is
        // consumed over its own project via a dedicated listener that stamps the tenant id onto inbound envelopes
        // (mirrors the NATS / RabbitMQ / Azure Service Bus CompoundListener pattern). Pub/Sub acknowledges inline
        // in the streaming callback, so per-envelope completion never routes back through CompoundListener.
        // GH-5196: dead letter a received message for a tenant id no registered tenant matches
        UnknownBrokerTenantGuard.Install(this, _transport.TenantedIdBehavior, _transport.Tenants.Select(x => x.TenantId));

        var compound = new CompoundListener(Uri);
        compound.Inner.Add(buildListener(runtime, receiver, _transport.DefaultClients));

        foreach (var tenant in _transport.Tenants)
        {
            var tenantReceiver = new ReceiverWithRules(receiver, [new TenantIdRule(tenant.TenantId)]);
            compound.Inner.Add(buildListener(runtime, tenantReceiver, _transport.GetTenantClients(tenant)));
        }

        return ValueTask.FromResult<IListener>(compound);
    }

    private IListener buildListener(IWolverineRuntime runtime, IReceiver receiver, PubsubClientSet clients)
    {
        if (Mode == EndpointMode.Inline)
        {
            return new InlinePubsubListener(this, _transport, receiver, runtime, clients);
        }

        return new BatchedPubsubListener(this, _transport, receiver, runtime, clients);
    }

    public override DeadLetterStorageMode DeadLetterStorage => DeadLetterName.IsNotEmpty()
        ? DeadLetterStorageMode.Native
        : DeadLetterStorageMode.Durable;

    public override bool TryBuildDeadLetterSender(IWolverineRuntime runtime, out ISender? deadLetterSender)
    {
        EnvelopeMapper ??= BuildMapper(runtime);

        if (DeadLetterName.IsNotEmpty())
        {
            var initialized = _transport.Topics.Contains(DeadLetterName);
            var dl = _transport.Topics[DeadLetterName];

            if (!initialized)
            {
                dl.Server.Topic.Options = _transport.DeadLetter.Topic;
                dl.Server.Subscription.Options = _transport.DeadLetter.Subscription;
            }

            dl.DeadLetterName = null;
            dl.Server.Subscription.Options.DeadLetterPolicy = null;
            dl.IsDeadLetter = true;

            deadLetterSender = new InlinePubsubSender(dl, runtime);

            return true;
        }

        deadLetterSender = default;

        return false;
    }

    /// <param name="orderingKeyFallback">
    ///     GH-5771. The ordering key to use when nothing else determines one: a requeue copy of a message received
    ///     with a native ordering key but no <see cref="Envelope.GroupId" />.
    /// </param>
    internal async Task SendMessageAsync(Envelope envelope, ILogger logger, PubsubClientSet? clients = null,
        string? orderingKeyFallback = null)
    {
        clients ??= _transport.DefaultClients;

        if (clients.PublisherApiClient is null)
        {
            throw new WolverinePubsubTransportNotConnectedException();
        }

        if (!_hasInitialized)
        {
            await InitializeAsync(logger);
        }

        AssertKnowsItsTopic();

        var message = new PubsubMessage();
        var orderBy = Server.Topic.OrderBy(envelope);

        EnvelopeMapper ??= new PubsubEnvelopeMapper(this);
        EnvelopeMapper.MapEnvelopeToOutgoing(envelope, message);

        // GH-4087: ordering key precedence. An explicit GroupId on the envelope wins, then the per-topic
        // function supplied to PubsubTopicSubscriberConfiguration.OrderMessagesBy(), and finally whatever a
        // custom IPubsubEnvelopeMapper already stamped onto the message itself.
        message.OrderingKey = envelope.GroupId ?? orderBy ?? message.OrderingKey;

        if (message.OrderingKey.IsEmpty() && orderingKeyFallback.IsNotEmpty())
        {
            message.OrderingKey = orderingKeyFallback;
        }

        await clients.PublisherApiClient.PublishAsync(new PublishRequest
        {
            TopicAsTopicName = TopicNameFor(clients.ProjectId),
            Messages = { message }
        });
    }

    /// <summary>GH-5822. Throws when this endpoint has no known topic to publish to.</summary>
    internal void AssertKnowsItsTopic()
    {
        if (!KnowsItsTopic)
        {
            throw new WolverinePubsubTransportException(
                $"{Uri}: The topic of the existing Google Cloud Platform Pub/Sub subscription '{Server.Subscription.Name}' is not known, so nothing can be published through this endpoint. Configure it with ListenToPubsubSubscription(...).FromTopic(\"topic\").", null);
        }
    }

    internal void ConfigureDeadLetter(Action<PubsubEndpoint> configure)
    {
        if (DeadLetterName.IsEmpty())
        {
            return;
        }

        var initialized = _transport.Topics.Contains(DeadLetterName);
        var dl = _transport.Topics[DeadLetterName];

        if (!initialized)
        {
            dl.Server.Topic.Options = _transport.DeadLetter.Topic;
            dl.Server.Subscription.Options = _transport.DeadLetter.Subscription;
        }

        configure(dl);

        dl.DeadLetterName = null;
        dl.Server.Subscription.Options.DeadLetterPolicy = null;
        dl.IsDeadLetter = true;
    }

    protected override ISender CreateSender(IWolverineRuntime runtime)
    {
        EnvelopeMapper ??= BuildMapper(runtime);

        if (_transport.PublisherApiClient is null)
        {
            throw new WolverinePubsubTransportNotConnectedException();
        }

        if (isTenantAware())
        {
            // Broker-per-tenant (GH-3306): route outbound sends by Envelope.TenantId. Both the default-fallback
            // sender and every per-tenant sender MUST be the fire-and-forget InlinePubsubSender (not
            // BatchedSender + PubsubSenderProtocol): TenantedSender deliberately does not implement
            // ISenderRequiresCallback, so a BatchedSender underneath it would never have its outbox entries
            // deleted. See GH-2361.
            var defaultSender = new InlinePubsubSender(this, runtime, _transport.DefaultClients);
            var tenantedSender = new TenantedSender(Uri, _transport.TenantedIdBehavior, defaultSender);

            foreach (var tenant in _transport.Tenants)
            {
                var tenantSender = new InlinePubsubSender(this, runtime, _transport.GetTenantClients(tenant));
                tenantedSender.RegisterSender(tenant.TenantId, tenantSender);
            }

            return tenantedSender;
        }

        // GH-4073: SendsInline, not `Mode == EndpointMode.Inline`. EndpointMode.NativeAck also sends through an
        // InlineSendingAgent, which cannot drive a BatchedSender. Inert until this transport sets supportsNativeAck.
        if (SendsInline)
        {
            return new InlinePubsubSender(this, runtime);
        }

        return new BatchedSender(
            this,
            new PubsubSenderProtocol(this, _transport.PublisherApiClient, runtime),
            runtime.DurabilitySettings.Cancellation,
            runtime.LoggerFactory.CreateLogger<PubsubSenderProtocol>()
        );
    }

    // GH-5810. Outside NativeAck, PubsubListener requeues by publishing a copy to the topic, and Pub/Sub cannot
    // publish to a single subscription, so every subscription on the topic receives the copy. Wolverine cannot see
    // other services' subscriptions from its configuration, so it warns for every such listener -- once, at
    // startup -- and AssertRequeuesDoNotFanOut() refuses to start instead. The per-node response topic is exempt:
    // its one subscription is this node's own.
    protected internal override IEnumerable<string> validateModeConfiguration()
    {
        foreach (var message in base.validateModeConfiguration())
        {
            yield return message;
        }

        if (requeuePublishesToTopic() && _transport.AssertsRequeuesDoNotFanOut)
        {
            yield return requeuesFanOutMessage() +
                         " AssertRequeuesDoNotFanOut() was configured, so Wolverine refuses to start.";
        }
    }

    protected internal override IEnumerable<string> listenerConfigurationWarnings()
    {
        foreach (var message in base.listenerConfigurationWarnings())
        {
            yield return message;
        }

        if (requeuePublishesToTopic() && !_transport.AssertsRequeuesDoNotFanOut)
        {
            yield return requeuesFanOutMessage();
        }
    }

    // GH-6560. Under the serverless modes the listener never starts, so nothing requeues through it: a requeue of a
    // pushed message answers the push with the retry status and Pub/Sub redelivers the original to that subscription
    // alone, and a requeue in a durability pass leaves the inbox row. NativeAck could not be applied there anyway,
    // because ServerlessWithOutbox makes the endpoint Durable
    private bool requeuePublishesToTopic()
    {
        return IsListener && !IsDeadLetter && Role != EndpointRole.System && Mode != EndpointMode.NativeAck &&
               !listenersNeverStart;
    }

    private string requeuesFanOutMessage()
    {
        // GH-5822. A listener on an existing subscription whose topic is not known yet must not name the
        // subscription as its topic
        var topic = KnowsItsTopic
            ? $"topic '{Server.Topic.Name.TopicId}'"
            : $"the topic of existing subscription '{Server.Subscription.Name.SubscriptionId}'";
        var perNode = IsSubscriptionPerNode && ListenerScope == ListenerScope.CompetingConsumers
            ? ", and the per-node subscriptions of this service's other nodes (SubscriptionPerNode())"
            : string.Empty;

        return
            $"Google Cloud Platform Pub/Sub listener '{Uri}' on subscription '{Server.Subscription.Name.SubscriptionId}' of " +
            $"{topic} runs in {Mode} mode, so a requeue from it (an error policy's Requeue(), for example) publishes " +
            $"a copy of the message to {topic}. Pub/Sub cannot publish to a single subscription, so every subscription " +
            $"on that topic receives the copy again, including other services' subscriptions{perNode}. Wolverine cannot see " +
            "the topic's other subscriptions, so this is harmless only if this subscription is the topic's only one. Use " +
            "ProcessInParallelWithNativeAcks() (EndpointMode.NativeAck) on this listener, which requeues with a native Nack " +
            "so that Pub/Sub redelivers the original to this subscription alone.";
    }

    // GH-4052. An explicit allow-list rather than a bare `true`. The spike called this out as the worst
    // case of the "supportsMode overrides leak a new enum member" hazard (GH-4011): a blanket true means
    // every future mode is silently claimed the moment it is added to the enum, and for Pub/Sub that would
    // mean acking on receipt in a mode built on NOT doing that.
    protected override bool supportsMode(EndpointMode mode)
    {
        return mode is EndpointMode.Inline or EndpointMode.BufferedInMemory or EndpointMode.Durable
            or EndpointMode.NativeAck;
    }

    /// <summary>
    /// GH-4052. Pub/Sub settles by holding the subscriber callback open until the envelopes it carried
    /// terminate -- it exposes no per-message ack, so the callback's return value is the settlement.
    /// </summary>
    /// <remarks>
    /// The spike measured the load-bearing assumption rather than assuming it: SubscriberClient dispatches
    /// callbacks concurrently while others are held (1000 of 1200 held simultaneously), so holding does not
    /// serialise the subscription. Concurrency is bounded by FlowControlSettings.MaxOutstandingElementCount,
    /// surfaced as PubsubClientOptions.MaxOutstandingMessages, which must be at least lanes x per-lane depth.
    /// </remarks>
    protected override bool supportsNativeAck => true;

    /// <summary>
    /// GH-7118. The most messages the subscriber client leaves unacknowledged; <c>MaxOutstandingByteCount</c> can stop it
    /// earlier. Only for the modes that hold a message until it is handled
    /// </summary>
    public override int? InFlightLimit =>
        Mode is EndpointMode.Inline or EndpointMode.NativeAck && Client.MaxOutstandingMessages is > 0 and <= int.MaxValue
            ? (int)Client.MaxOutstandingMessages
            : null;

    // GH-6682 (jasperfx#1442): Pub/Sub delivers a message again when its ack deadline passes without an ack
    internal override bool RedeliversUnacknowledged => true;
}