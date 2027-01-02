using System.Text;
using JasperFx.Core;
using Dekaf.Admin;
using Dekaf.Consumer;
using Dekaf.Serialization;
using Dekaf.Errors;
using Dekaf.Protocol;
using JasperFx.Descriptors;
using Microsoft.Extensions.Logging;
using Wolverine.Configuration;
using Wolverine.Kafka.Internals;
using Wolverine.Runtime;
using Wolverine.Transports;
using Wolverine.Transports.Sending;
using Wolverine.Util;

namespace Wolverine.Kafka;

public class KafkaTopic : Endpoint<IKafkaEnvelopeMapper, KafkaEnvelopeMapper>, IBrokerEndpoint
{
    // Strictly an identifier for the endpoint
    public const string WolverineTopicsName = "wolverine.topics";

    // GH-6682: a record's key is the envelope's group id when it has one, else its partition key (KafkaEnvelopeMapper)
    internal override bool KeysSendsByGroupId => true;

    // GH-6682 (jasperfx#1442): every CommitMode commits or stores only the offsets of finished records, so the consumer
    // group reads anything unfinished again after a crash. Not a hot-tail listener, whose throwaway group never replays,
    // nor one whose consumer options turn on Kafka's own auto-commit with automatic offset storage
    // GH-7122. A partition is read in order. A topic with several partitions is only in order within each of them, so a
    // message that came back through one says nothing about the others. -1 is the broker's default, one partition unless
    // the broker was set up otherwise
    internal override bool DeliversInOrderToOneConsumer => Specification.NumPartitions is -1 or 1 && !IsHotTail;

    internal override bool RedeliversUnacknowledged
    {
        get
        {
            if (IsHotTail) return false;

            try
            {
                var config = GetListenerConsumerConfig();
                return !(config.OffsetCommitMode == Dekaf.Consumer.OffsetCommitMode.Auto &&
                         config.EnableAutoOffsetStore != false);
            }
            catch (Exception)
            {
                return true;
            }
        }
    }

    // GH-6715: a buffered KafkaListener settles each record once its message is handled (ISettlesAfterHandlingListener),
    // so the committed offset never passes a record still in the buffer and a crash leaves it with the group. Whether
    // the group reads it again is RedeliversUnacknowledged's question
    internal override bool BufferedListenerSettlesAfterHandling => true;

    [IgnoreDescription]
    public KafkaTransport Parent { get; }

    // GH-6128. Rebuilds of this topic's listener since a consumer last worked. Kept here, not on the listener,
    // because every rebuild replaces the listener. GH-6227: counted per cluster, so under broker-per-tenant a healthy
    // cluster's consumer no longer resets the back-off of a failing tenant's
    private readonly Dictionary<KafkaTransport, int> _consumerRebuilds = new();

    internal static readonly TimeSpan FirstConsumerRebuildDelay = TimeSpan.FromSeconds(5);
    internal static readonly TimeSpan MaximumConsumerRebuildDelay = TimeSpan.FromMinutes(2);

    /// <summary>
    /// The first rebuild delay, <see cref="FirstConsumerRebuildDelay"/>. A test seam
    /// </summary>
    internal TimeSpan ConsumerRebuildBaseDelay { get; set; } = FirstConsumerRebuildDelay;

    /// <summary>
    /// GH-6128. How long to wait before rebuilding this topic's listener after its consumer stopped for good: 5
    /// seconds, doubling with each rebuild that did not help, up to 2 minutes. A credential rotation or an ACL
    /// change is usually over within the first few, and a lasting outage costs one error line every 2 minutes.
    /// </summary>
    internal TimeSpan NextConsumerRebuildDelay() => NextConsumerRebuildDelay(Parent);

    /// <summary>
    /// GH-6227. <see cref="NextConsumerRebuildDelay()"/> for the listener on one cluster: the topic's own, or a
    /// tenant's under broker-per-tenant
    /// </summary>
    internal TimeSpan NextConsumerRebuildDelay(KafkaTransport cluster)
    {
        int rebuilds;
        lock (_consumerRebuilds)
        {
            _consumerRebuilds.TryGetValue(cluster, out rebuilds);
            _consumerRebuilds[cluster] = ++rebuilds;
        }

        var delay = ConsumerRebuildBaseDelay * Math.Pow(2, Math.Min(rebuilds - 1, 10));
        return delay < MaximumConsumerRebuildDelay ? delay : MaximumConsumerRebuildDelay;
    }

    internal void ConsumerProvedHealthy() => ConsumerProvedHealthy(Parent);

    /// <summary>
    /// GH-6227. The consumer on this cluster delivered a record, or went a while without the error, so its next
    /// rebuild starts from the shortest delay again. Other clusters' back-off is left alone
    /// </summary>
    internal void ConsumerProvedHealthy(KafkaTransport cluster)
    {
        lock (_consumerRebuilds)
        {
            _consumerRebuilds.Remove(cluster);
        }
    }

    public KafkaTopic(KafkaTransport parent, string topicName, EndpointRole role) : base(new Uri($"{parent.Protocol}://topic/" + topicName), role)
    {
        Parent = parent;
        EndpointName = topicName;
        TopicName = topicName;
        BrokerRole = "topic";

        Specification.Name = topicName;
    }

    protected override KafkaEnvelopeMapper buildMapper(IWolverineRuntime runtime)
    {
        return new KafkaEnvelopeMapper(this);
    }

    public override bool AutoStartSendingAgent()
    {
        return true;
    }

    // GH-6225. A retry tier is bound to its source listener's sticky handler chains (GH-6169) so that it runs them,
    // but it is not a place to publish to: MoveToKafkaRetryTopicContinuation produces into it with the cluster's
    // producer. As a send target, local routing sent a sticky handler's message type to every tier as well as to the
    // source topic, and each tier ran the handler again
    protected internal override bool supportsSending => RetryTierDelay == null;

    [ChildDescription]
    public KafkaTopicSpecification Specification { get; } = new();

    public string TopicName { get; }

    /// <summary>
    /// Override for this specific Kafka Topic
    /// </summary>
    [ChildDescription]
    public KafkaConsumerOptions? ConsumerConfig { get; internal set; }

    /// <summary>
    /// Override for this specific Kafka Topic
    /// </summary>
    [ChildDescription]
    public KafkaProducerOptions? ProducerConfig { get; internal set; }

    /// <summary>
    /// How this listener commits consumer offsets back to Kafka. Defaults to
    /// <see cref="Kafka.CommitMode.StoreThenAutoFlush"/> — the non-blocking, idiomatic high-throughput
    /// model. See GH-3150. Inherited by <see cref="KafkaTopicGroup"/>.
    /// </summary>
    public CommitMode CommitMode { get; set; } = CommitMode.StoreThenAutoFlush;

    /// <summary>
    /// The offset store for <see cref="Kafka.CommitMode.Database"/> listeners (GH-3478). Set through
    /// <c>CommitOffsetsToDatabase(store)</c>, or left null to resolve an <see cref="IKafkaOffsetStore"/>
    /// from the service collection when the listener is built. Inherited by <see cref="KafkaTopicGroup"/>.
    /// </summary>
    [IgnoreDescription]
    public IKafkaOffsetStore? OffsetStore { get; set; }

    /// <summary>
    /// For durable (inbox-backed) listeners, the maximum number of already-fetched records the
    /// consume loop will drain in one pass so the inbox can persist them with one batched
    /// insert instead of one insert per record. 1 reverts to strict record-at-a-time consumption.
    /// Ignored for Buffered/Inline endpoints and retry-tier topics. Default 100. See GH-3490.
    /// </summary>
    public int MaximumMessagesToReceive { get; set; } = 100;

    /// <summary>
    /// Number of completed messages between commits when <see cref="CommitMode"/> is
    /// <see cref="Kafka.CommitMode.BatchCount"/>. Default 100.
    /// </summary>
    public int CommitBatchCount { get; set; } = 100;

    /// <summary>
    /// Minimum elapsed time between commits when <see cref="CommitMode"/> is
    /// <see cref="Kafka.CommitMode.BatchInterval"/>. Default 5 seconds.
    /// </summary>
    public TimeSpan CommitBatchInterval { get; set; } = TimeSpan.FromSeconds(5);

    /// <summary>
    /// True when static group membership was requested for this specific listener (GH-3139).
    /// Inherited by <see cref="KafkaTopicGroup"/>.
    /// </summary>
    internal bool StaticMembershipRequested { get; set; }

    /// <summary>
    /// True for an ephemeral "hot-tail" listener (GH-3146): a unique per-process consumer group +
    /// AutoOffsetReset.Latest so every node tails live and receives all messages, never committing or
    /// replaying. Inherited by <see cref="KafkaTopicGroup"/>.
    /// </summary>
    internal bool IsHotTail { get; set; }

    /// <summary>
    /// True when intra-partition by-key concurrency is enabled (GH-3140): the incoming Kafka message key
    /// is stamped as the envelope's grouping key so same-key messages process sequentially and different
    /// keys process concurrently across the sharded execution slots. Inherited by <see cref="KafkaTopicGroup"/>.
    /// </summary>
    internal bool GroupByMessageKey { get; set; }

    /// <summary>
    /// When set, this is a non-blocking retry-tier topic (GH-3148): the listener waits this fixed delay
    /// (relative to each record's produced timestamp) before reprocessing the record through the normal
    /// handler pipeline. A re-failure escalates to the next tier; the last tier exhausts to the DLQ.
    /// </summary>
    internal TimeSpan? RetryTierDelay { get; set; }

    /// <summary>
    /// Enable native dead letter queue support for this endpoint.
    /// When enabled, failed messages will be produced to the Kafka DLQ topic
    /// instead of being moved to database-backed dead letter storage.
    /// Default is false (opt-in).
    /// </summary>
    public bool NativeDeadLetterQueueEnabled { get; set; }

    // Inherited by KafkaTopicGroup, which shares the same NativeDeadLetterQueueEnabled flag.
    public override DeadLetterStorageMode DeadLetterStorage => NativeDeadLetterQueueEnabled
        ? DeadLetterStorageMode.Native
        : DeadLetterStorageMode.Durable;

    /// <summary>
    /// When true, the Kafka consumer group ID will be stamped onto the incoming
    /// envelope's GroupId property. Useful when you want the consumer group name
    /// to be available as envelope metadata for routing or correlation purposes.
    /// Default is true.
    /// </summary>
    public bool StampConsumerGroupIdOnEnvelope { get; set; } = true;

    /// <summary>
    /// When true, Wolverine will not attempt to create or delete this topic
    /// during transport startup or resource teardown, even when AutoProvision
    /// is enabled on the parent transport. Use this for topics owned by an
    /// external system where the calling identity lacks CreateTopics or
    /// DeleteTopics ACLs. Default is false.
    /// </summary>
    public bool IsExternallyOwned { get; set; }

    public static string TopicNameForUri(Uri uri)
    {
        return uri.Segments.Last().Trim('/');
    }

    /// <summary>
    /// Gets the effective consumer options for this topic, inheriting the parent's connection settings, GroupId,
    /// IsolationLevel and MaxPollInterval where the topic does not set them
    /// </summary>
    internal KafkaConsumerOptions GetEffectiveConsumerConfig()
    {
        if (ConsumerConfig != null)
        {
            // Not GroupInstanceId: every consumer in a group needs an instance id of its own, so a second consumer
            // with the node's id would be refused by the broker
            ConsumerConfig.InheritClientDefaultsFrom(Parent.ConsumerConfig);
            ConsumerConfig.GroupId ??= Parent.ConsumerConfig.GroupId;
            ConsumerConfig.IsolationLevel ??= Parent.ConsumerConfig.IsolationLevel;

            // GH-6101: a retry tier, or a topic set up with BeginAtEarliest(), runs handlers as long as the node's
            // other listeners do
            ConsumerConfig.MaxPollInterval ??= Parent.ConsumerConfig.MaxPollInterval;
        }

        return ConsumerConfig ?? Parent.ConsumerConfig;
    }

    /// <summary>
    /// GH-6109. The consumer options this topic's listener builds its consumer from on the default cluster. As
    /// <see cref="GetEffectiveConsumerConfig" />, except that a listener without consumer options of its own, which
    /// shares the transport's group, gets a <c>group.instance.id</c> of its own derived from the node-wide one (see
    /// <see cref="ListenerGroupInstanceId" />). Every consumer in a group needs its own id: with the node-wide id on
    /// every listener the broker refused all but one of them with UNRELEASED_INSTANCE_ID.
    /// </summary>
    internal KafkaConsumerOptions GetListenerConsumerConfig()
    {
        var config = GetEffectiveConsumerConfig();
        if (ConsumerConfig != null || config.GroupInstanceId.IsEmpty()) return config;

        // A copy, so the transport's own options keep the node-wide id for the next listener to derive from
        config = config.Clone();
        config.GroupInstanceId = ListenerGroupInstanceId(config.GroupInstanceId!);
        return config;
    }

    /// <summary>
    /// GH-6109. The <c>group.instance.id</c> a listener without consumer options of its own uses under a node-wide
    /// <c>UseStaticMembership(...)</c>: the node's id and the endpoint name, as <c>{node}-{endpoint}</c>. Stable
    /// across restarts of the node, because both parts are, and distinct for each listener on it, because endpoint
    /// names are. Kafka accepts only letters, digits, '.', '_' and '-', up to 249 characters, so anything else
    /// becomes '_' and a longer id keeps its first characters and ends in a hash of the whole.
    /// </summary>
    internal string ListenerGroupInstanceId(string nodeInstanceId)
    {
        var id = System.Text.RegularExpressions.Regex.Replace($"{nodeInstanceId}-{EndpointName}",
            @"[^a-zA-Z0-9._\-]", "_");
        if (id.Length <= MaximumGroupInstanceIdLength) return id;

        var hash = Convert.ToHexString(System.Security.Cryptography.SHA256.HashData(System.Text.Encoding.UTF8.GetBytes(id)))
            [..16].ToLowerInvariant();
        return id[..(MaximumGroupInstanceIdLength - hash.Length - 1)] + "-" + hash;
    }

    internal const int MaximumGroupInstanceIdLength = 249;

    /// <summary>
    /// Gets the effective producer options for this topic, inheriting the parent's connection settings where
    /// the topic does not set them
    /// </summary>
    internal KafkaProducerOptions GetEffectiveProducerConfig()
    {
        ProducerConfig?.InheritClientDefaultsFrom(Parent.ProducerConfig);

        return ProducerConfig ?? Parent.ProducerConfig;
    }

    /// <summary>
    /// Ensure the envelope mapper has been built (e.g. for a one-shot replay of a topic that isn't a
    /// configured live listener). See GH-3147.
    /// </summary>
    internal IKafkaEnvelopeMapper EnsureEnvelopeMapper(IWolverineRuntime runtime)
    {
        return EnvelopeMapper ??= BuildMapper(runtime);
    }

    /// <summary>
    /// GH-6688. A raw record is read through this topic's envelope mapper (<c>ReceiveRawJson&lt;T&gt;()</c>, the
    /// default Wolverine mapper or a custom one) and the listener's own envelope building
    /// </summary>
    public override bool SupportsRawMessageReading => true;

    /// <summary>
    /// GH-6688. The envelope this topic's listener builds for a record with this value and these headers, received
    /// now on partition 0 with no key
    /// </summary>
    protected internal override Envelope mapRawMessage(IWolverineRuntime runtime, byte[] payload,
        IReadOnlyDictionary<string, string?> headers)
    {
        var mapper = EnsureEnvelopeMapper(runtime);
        var record = new ConsumeResult<string, byte[]>(
            TopicName, 0, 0,
            ReadOnlyMemory<byte>.Empty, true,
            payload, false,
            headers.Select(pair => pair.Value == null
                ? new Header(pair.Key, ReadOnlyMemory<byte>.Empty, true)
                : new Header(pair.Key, Encoding.UTF8.GetBytes(pair.Value))).ToList(),
            // GH-6821. A synthetic record "received now", never produced to a broker: its timestamp becomes SentAt
            (runtime?.DurabilitySettings?.Clock ?? TimeProvider.System).GetUtcNow().ToUnixTimeMilliseconds(),
            TimestampType.CreateTime,
            null,
            Serializers.String, Serializers.ByteArray,
            false);

        return KafkaListener.BuildEnvelope(this, mapper, record, null, MessageType?.ToMessageTypeName(),
            GetListenerConsumerConfig().GroupId);
    }

    /// <summary>
    /// The Kafka topics this endpoint's listener subscribes to
    /// </summary>
    protected virtual string[] listenedTopicNames => [TopicName];

    /// <summary>
    /// GH-6609. A Kafka topic is consumed where a listener on the same cluster subscribes to it, alone or in a topic
    /// group, and nowhere else. So a tracked session completes a send to a topic no tracked host listens to as soon as
    /// it is sent, even when the application listens to other topics
    /// </summary>
    protected internal override bool couldBeReceivedAt(Endpoint listener, Envelope envelope)
    {
        if (listener.Uri == Uri) return true;
        if (listener is not KafkaTopic topic || !topic.Uri.Scheme.EqualsIgnoreCase(Uri.Scheme)) return false;

        // A send can name its topic on the envelope (DeliveryOptions.TopicName)
        var listened = topic.listenedTopicNames;
        return listened.Contains(TopicName) || (envelope.TopicName != null && listened.Contains(envelope.TopicName));
    }

    public override ValueTask<IListener> BuildListenerAsync(IWolverineRuntime runtime, IReceiver receiver)
    {
        EnvelopeMapper ??= BuildMapper(runtime);

        // GH-3478: a database-mode listener without an explicit store resolves one from DI. The
        // committer fails the build with a clear message if there is none either way.
        if (CommitMode == CommitMode.Database)
        {
            OffsetStore ??= runtime.Services.GetService(typeof(IKafkaOffsetStore)) as IKafkaOffsetStore;
        }

        var config = GetListenerConsumerConfig();

        ApplyHotTailConfig(config, runtime);

        // Wire the Kafka client for the configured commit strategy (GH-3150). The default
        // StoreThenAutoFlush mode relies on the client's background committer flushing manually
        // stored offsets.
        KafkaOffsetCommitter.ApplyTo(config, CommitMode);

        var topicNames = listenedTopicNames;
        var listener = buildDefaultClusterListener(runtime, receiver, config, topicNames);

        // Broker-per-tenant (GH-3303): the shared listener consumes the default cluster. Each tenant runs its
        // own listener on its own cluster, stamping the tenant id onto inbound envelopes via TenantIdRule.
        // Per-envelope completion routes back over the receiving connection through Envelope.Listener — mirrors
        // the RabbitMQ / NATS CompoundListener multi-tenancy pattern.
        if (Parent.Tenants.Any() && TenancyBehavior == TenancyBehavior.TenantAware)
        {
            // GH-5196: dead letter a received message for a tenant id no registered tenant matches
            UnknownBrokerTenantGuard.Install(this, Parent.TenantedIdBehavior, Parent.Tenants.Select(x => x.TenantId));

            var compound = new CompoundListener(Uri);
            compound.Inner.Add(listener);

            // GH-6227. A cluster's listener whose consumer stopped for good is rebuilt inside the compound, so a
            // failing tenant no longer restarts the default cluster's consumer and every other tenant's with it
            listener.RebuildsWithin(compound, () =>
            {
                var rebuiltConfig = GetListenerConsumerConfig();
                ApplyHotTailConfig(rebuiltConfig, runtime);
                KafkaOffsetCommitter.ApplyTo(rebuiltConfig, CommitMode);
                return buildDefaultClusterListener(runtime, receiver, rebuiltConfig, topicNames);
            });

            foreach (var tenant in Parent.Tenants)
            {
                var tenantReceiver = new ReceiverWithRules(receiver, [new TenantIdRule(tenant.TenantId)]);
                var tenantListener = buildTenantListener(runtime, tenant, tenantReceiver, topicNames);
                tenantListener.RebuildsWithin(compound,
                    () => buildTenantListener(runtime, tenant, tenantReceiver, topicNames));
                compound.Inner.Add(tenantListener);
            }

            return ValueTask.FromResult<IListener>(compound);
        }

        return ValueTask.FromResult<IListener>(listener);
    }

    private KafkaListener buildDefaultClusterListener(IWolverineRuntime runtime, IReceiver receiver,
        KafkaConsumerOptions config, string[] topicNames)
    {
        var rebalance = new KafkaRebalanceRelay(CommitMode == CommitMode.Database);
        return new KafkaListener(this, config,
            Parent.CreateConsumer(config, rebalance), topicNames, receiver,
            runtime.LoggerFactory.CreateLogger<KafkaListener>(),
            runtime.DurabilitySettings.DrainTimeout, null, rebalance);
    }

    private KafkaListener buildTenantListener(IWolverineRuntime runtime, KafkaTenant tenant, IReceiver tenantReceiver,
        string[] topicNames)
    {
        var tenantConfig = GetTenantConsumerConfig(tenant);
        ApplyHotTailConfig(tenantConfig, runtime);
        KafkaOffsetCommitter.ApplyTo(tenantConfig, CommitMode);

        var tenantRebalance = new KafkaRebalanceRelay(CommitMode == CommitMode.Database);
        return new KafkaListener(this, tenantConfig,
            tenant.Transport.CreateConsumer(tenantConfig, tenantRebalance), topicNames, tenantReceiver,
            runtime.LoggerFactory.CreateLogger<KafkaListener>(), runtime.DurabilitySettings.DrainTimeout,
            tenant.Transport, tenantRebalance);
    }

    /// <summary>
    /// The consumer options for this topic's listener on a tenant's own cluster (GH-3303): the tenant's bootstrap
    /// servers, TLS and credentials, and this topic's other consumer overrides on top of the tenant's consumer
    /// options, just as the tenant's producers use the tenant's options (GH-6100). The GroupId is not suffixed —
    /// each tenant is a separate cluster, so offsets are isolated.
    /// </summary>
    internal KafkaConsumerOptions GetTenantConsumerConfig(KafkaTenant tenant)
    {
        var config = ConsumerConfig?.Clone() ?? new KafkaConsumerOptions();

        // GetEffectiveConsumerConfig() fills the topic's unset group and client ids in from the default cluster. Those
        // are the default cluster's identities rather than the topic's own, so the tenant's take their place
        if (config.GroupId == Parent.ConsumerConfig.GroupId) config.GroupId = null;
        if (config.ClientId == Parent.ConsumerConfig.ClientId) config.ClientId = null;

        config.ConnectLike(tenant.Transport.ConsumerConfig);
        config.InheritDefaultsFrom(tenant.Transport.ConsumerConfig);

        // GH-6109: as on the default cluster, a topic with consumer options of its own, a retry tier included, keeps
        // only its own group.instance.id. The node's is the one plain listener's, and every consumer in a group needs
        // one of its own
        if (ConsumerConfig != null) config.GroupInstanceId = ConsumerConfig.GroupInstanceId;

        // GH-6109: and a plain listener derives an id of its own from the node's, exactly as on the default cluster
        else if (config.GroupInstanceId.IsNotEmpty()) config.GroupInstanceId = ListenerGroupInstanceId(config.GroupInstanceId!);

        return config;
    }

    /// <summary>
    /// For an ephemeral hot-tail listener (GH-3146), assign a unique per-process consumer group so every
    /// node receives all messages and never replays, and disable Wolverine-managed commits (the
    /// position is throwaway). Setting OffsetCommitMode.Auto makes the commit strategy hands-off.
    /// </summary>
    private protected void ApplyHotTailConfig(KafkaConsumerOptions config, IWolverineRuntime runtime)
    {
        if (!IsHotTail)
        {
            return;
        }

        config.GroupId = $"{runtime.Options.ServiceName}-hot-tail-{Guid.NewGuid():N}";
        config.OffsetCommitMode = Dekaf.Consumer.OffsetCommitMode.Auto;
    }

    protected override ISender CreateSender(IWolverineRuntime runtime)
    {
        EnvelopeMapper ??= BuildMapper(runtime);

        // Broker-per-tenant (GH-3303): route by Envelope.TenantId to a per-tenant sender bound to that tenant's
        // own cluster, falling back to the shared cluster for the default/untenanted path.
        //
        // Both the tenant senders AND the default sender they fall back to must be simple fire-and-forget
        // ISenders here: TenantedSender intentionally does NOT implement ISenderRequiresCallback (GH-2361), and
        // it does not forward RegisterCallback to the senders beneath it. A BatchedSender registered under it
        // would therefore never receive its ISenderCallback and would silently drop every message. InlineKafka-
        // Sender produces + flushes directly and needs no callback — the same fire-and-forget model the RabbitMQ
        // and NATS broker-per-tenant senders use.
        if (Parent.Tenants.Any() && TenancyBehavior == TenancyBehavior.TenantAware)
        {
            var tenantedSender = new TenantedSender(Uri, Parent.TenantedIdBehavior, new InlineKafkaSender(this, Parent));
            foreach (var tenant in Parent.Tenants)
            {
                tenantedSender.RegisterSender(tenant.TenantId, new InlineKafkaSender(this, tenant.Transport));
            }

            return tenantedSender;
        }

        return SendsInline
            ? new InlineKafkaSender(this)
            : new BatchedSender(this,
                new KafkaSenderProtocol(this) { Logger = runtime.LoggerFactory.CreateLogger<KafkaSenderProtocol>() },
                runtime.Cancellation, runtime.LoggerFactory.CreateLogger<KafkaSenderProtocol>());
    }

    public override bool TryBuildDeadLetterSender(IWolverineRuntime runtime, out ISender? deadLetterSender)
    {
        if (NativeDeadLetterQueueEnabled)
        {
            var dlqTopic = Parent.Topics[Parent.DeadLetterQueueTopicName];
            dlqTopic.EnvelopeMapper ??= dlqTopic.BuildMapper(runtime);
            deadLetterSender = new InlineKafkaSender(dlqTopic, fixedDestination: true);
            return true;
        }

        deadLetterSender = default;
        return false;
    }

    public async ValueTask<bool> CheckAsync()
    {
        if (TopicName == WolverineTopicsName) return true; // don't care, this is just a marker

        // GH-6132. Reads the topic's metadata rather than producing a "ping" record into it, so a check writes
        // nothing and never creates a missing topic. That also makes it meaningful for a consume-only application,
        // which it used to skip because it could not produce
        return await Parent.TopicsExistAsync([TopicName]);
    }

    public async ValueTask TeardownAsync(ILogger logger)
    {
        if (TopicName == WolverineTopicsName) return; // don't care, this is just a marker

        if (IsExternallyOwned) return;

        await using var adminClient = Parent.CreateAdminClient();
        await adminClient.DeleteTopicsAsync([TopicName], new DeleteTopicsOptions(), CancellationToken.None);
    }

    public async ValueTask SetupAsync(ILogger logger)
    {
        if (TopicName == WolverineTopicsName) return; // don't care, this is just a marker

        if (IsExternallyOwned) return;

        await using var adminClient = Parent.CreateAdminClient();
        await SetupOnAsync(adminClient, logger);
    }

    /// <summary>
    /// Create this topic on the supplied admin client. Split out from <see cref="SetupAsync"/> so the same
    /// spec/creation logic can be applied against a tenant cluster's admin client (broker-per-tenant, GH-3303).
    /// </summary>
    internal async ValueTask SetupOnAsync(IAdminClient adminClient, ILogger logger)
    {
        if (TopicName == WolverineTopicsName) return; // don't care, this is just a marker

        if (IsExternallyOwned) return;

        Specification.Name = TopicName;

        try
        {
            await CreateTopicFunc(adminClient, this);

            logger.LogInformation("Created Kafka topic {Topic}", TopicName);
        }
        catch (KafkaException e) when (e.ErrorCode == ErrorCode.TopicAlreadyExists)
        {
        }
    }

    /// <summary>
    /// Called during transport startup. When AutoProvision is on for the parent
    /// transport, ensure the Kafka topic exists on the broker before listeners or
    /// senders try to use it. Topics marked <see cref="IsExternallyOwned"/> are
    /// skipped so externally-managed topics don't fail startup when the calling
    /// identity lacks CreateTopics ACLs.
    /// See https://github.com/JasperFx/wolverine/issues/2537.
    /// </summary>
    public override async ValueTask InitializeAsync(ILogger logger)
    {
        if (Parent.AutoProvision && !IsExternallyOwned)
        {
            await SetupAsync(logger);
        }
    }

    /// <summary>
    /// Override how this Kafka topic is created
    /// </summary>
    [IgnoreDescription]
    public Func<IAdminClient, KafkaTopic, Task> CreateTopicFunc { get; internal set; } = (c, t) =>
        c.CreateTopicsAsync([t.Specification.ToNewTopic()], new CreateTopicsOptions(), CancellationToken.None).AsTask();
}

public enum QualityOfService
{
    /// <summary>
    /// "At least once" delivery guarantee by auto-ack'ing incoming messages
    /// </summary>
    AtLeastOnce,

    /// <summary>
    /// "At most once" delivery guarantee by trying to ack received messages before processing
    /// </summary>
    AtMostOnce
}
