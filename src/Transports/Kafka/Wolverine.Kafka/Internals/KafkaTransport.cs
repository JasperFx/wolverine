using System.Collections.Concurrent;
using Dekaf;
using Dekaf.Admin;
using Dekaf.Compression;
using Dekaf.Compression.Lz4;
using Dekaf.Compression.Snappy;
using Dekaf.Compression.Zstd;
using Dekaf.Consumer;
using Dekaf.Producer;
using Dekaf.Protocol.Records;
using JasperFx.Core;
using JasperFx.Descriptors;
using Microsoft.Extensions.Logging;
using Wolverine.Configuration;
using Wolverine.Runtime;
using Wolverine.Runtime.Handlers;
using Wolverine.Runtime.Routing;
using Wolverine.Transports;
using DekafClient = Dekaf.Kafka;
using IsolationLevel = Dekaf.Protocol.Messages.IsolationLevel;

namespace Wolverine.Kafka.Internals;

public enum KafkaUsage
{
    ProduceAndConsume,
    ProduceOnly,
    ConsumeOnly
}

public class KafkaTransport : BrokerTransport<KafkaTopic>, IAsyncDisposable, IDescribeReplyEndpointSetup
{
    /// <summary>
    ///     GH-6792. What gives this transport a reply endpoint, for the error request/reply throws without one
    /// </summary>
    public string DescribeHowToEnableReplies()
    {
        return "Kafka has no reply topic of its own. Listen to a topic and mark it with UseForReplies(); with more than one node, use a topic or consumer group that only this node reads, or every node of the group competes for the replies";
    }

    // The producers and consumers running against this cluster, which the health check reads
    private readonly ConcurrentDictionary<IKafkaClientHealthSource, byte> _clients = new();

    [IgnoreDescription]
    public Cache<string, KafkaTopic> Topics { get; }

    internal List<KafkaTopicGroup> TopicGroups { get; } = new();

    /// <summary>
    /// Broker-per-tenant registrations (GH-3303). Each tenant owns a child transport pointed at its own Kafka
    /// cluster; outbound is routed by <see cref="Envelope.TenantId"/> and inbound listeners stamp the tenant id.
    /// </summary>
    [IgnoreDescription]
    internal LightweightCache<string, KafkaTenant> Tenants { get; } = new();

    // GH-3269: the client options carry SaslUsername/SaslPassword, so reflecting them into the diagnostic
    // tree would leak those secrets to monitoring consumers. The sanitized bootstrap-servers target is
    // surfaced via DescribeEndpoint() instead.
    [IgnoreDescription]
    public KafkaProducerOptions ProducerConfig { get; internal set; } = new();
    [IgnoreDescription]
    public Action<ProducerBuilder<string, byte[]>> ConfigureProducerBuilders { get; internal set; } = _ => {};

    // GH-6098. Dekaf reads uncommitted records unless told otherwise, where 6.x's librdkafka read committed ones,
    // so consumers would see records of aborted and still open transactions. A topic's own consumer options
    // inherit this unless they set an isolation level themselves.
    [IgnoreDescription]
    public KafkaConsumerOptions ConsumerConfig { get; internal set; } = new() { IsolationLevel = IsolationLevel.ReadCommitted };
    [IgnoreDescription]
    public Action<ConsumerBuilder<string, byte[]>> ConfigureConsumerBuilders { get; internal set; } = _ => {};

    [IgnoreDescription]
    public KafkaAdminClientOptions AdminClientConfig { get; internal set; } = new();
    [IgnoreDescription]
    public Action<AdminClientBuilder> ConfigureAdminClientBuilders { get; internal set; } = _ => {};

    /// <summary>
    /// The host's logger factory, handed to every Dekaf producer, consumer and admin client before the
    /// <c>Configure*Builders</c> callbacks run, so the client's own diagnostics (connections, rebalances,
    /// retries, authentication failures) reach the application's logging (GH-6001). Captured when the transport
    /// starts; a callback can still replace it with <c>WithLoggerFactory(...)</c>.
    /// </summary>
    [IgnoreDescription]
    internal ILoggerFactory? LoggerFactory { get; set; }

    public override string? DescribeEndpoint()
    {
        // BootstrapServers is a CSV of host:port (e.g. "broker1:9092, broker2:9092"); it carries no credentials.
        var bootstrap = ProducerConfig.BootstrapServers
                        ?? ConsumerConfig.BootstrapServers
                        ?? AdminClientConfig.BootstrapServers;
        return string.IsNullOrWhiteSpace(bootstrap) ? null : bootstrap;
    }

    public KafkaTransport() : this("kafka")
    {

    }

    public KafkaTransport(string protocol) : base(protocol, "Kafka Topics", ["kafka"])
    {
        Topics = new Cache<string, KafkaTopic>(topicName => new KafkaTopic(this, topicName, EndpointRole.Application));
        Producers = new KafkaProducerPool(this);
    }

    /// <summary>
    /// The Kafka topic name used for native dead letter queue messages.
    /// Default is "wolverine-dead-letter-queue".
    /// </summary>
    public string DeadLetterQueueTopicName { get; set; } = DeadLetterQueueConstants.DefaultQueueName;

    public KafkaUsage Usage { get; set; } = KafkaUsage.ProduceAndConsume;

    /// <summary>
    /// True when static group membership was requested at the transport level (GH-3139). Used to emit a
    /// startup diagnostic about the resolved group.instance.id.
    /// </summary>
    internal bool StaticMembershipRequested { get; set; }

    public override Uri ResourceUri
    {
        get
        {
            var uri = new Uri($"{Protocol}://");

            var bootstrap = ConsumerConfig.BootstrapServers ??
                            ProducerConfig.BootstrapServers ?? AdminClientConfig.BootstrapServers;
            if (bootstrap.IsNotEmpty())
            {
                uri = new Uri(uri, bootstrap);
            }

            return uri;
        }
    }

    protected override IEnumerable<KafkaTopic> endpoints()
    {
        foreach (var topic in Topics) yield return topic;
        foreach (var group in TopicGroups) yield return group;
    }

    protected override KafkaTopic findEndpointByUri(Uri uri)
    {
        var topicName = KafkaTopic.TopicNameForUri(uri);
        return Topics[topicName];
    }

    protected override void tryBuildSystemEndpoints(IWolverineRuntime runtime)
    {
        LoggerFactory ??= runtime.LoggerFactory;
        ConsumerConfig.GroupId ??= runtime.Options.ServiceName;
        ProducerConfig.ClientId ??= runtime.Options.ServiceName;

        var topics = Topics[KafkaTopic.WolverineTopicsName];
        topics.RoutingType = RoutingMode.ByTopic;

        // GH-6885. This runs once per pass, and there are two when resource setup runs before the host starts, so
        // the rule that sends each message to its resolved topic name is added only once
        if (!topics.OutgoingRules.OfType<TopicRoutingRule>().Any())
        {
            topics.OutgoingRules.Add(new TopicRoutingRule());
        }

        // GH-6169. Here and not only where the tiers are registered, in ConnectAsync: a configuration that can never
        // work would otherwise be retried until WolverineOptions.BrokerInitializationTimeout ran out
        var delays = retryTierDelays(runtime);
        if (delays.Count > 0)
        {
            foreach (var source in RetryTierSourceTopics(delays))
            {
                retryTierSourceBinding(runtime, source, delays.First());
            }
        }
    }

    /// <summary>
    /// GH-6099. Dekaf itself only decompresses gzip, and a listener that fetches an LZ4, Zstd or Snappy batch
    /// fails on it and fetches it again forever. 6.x read every codec through librdkafka, so the transport
    /// registers the other three in the process-wide registry Dekaf's clients use. A codec that is already
    /// registered is left alone, so this is idempotent and an application's own registration (with its own
    /// compression level) wins.
    /// </summary>
    private static void registerCompressionCodecs()
    {
        var registry = CompressionCodecRegistry.Default;
        if (!registry.IsSupported(CompressionType.Lz4)) registry.AddLz4();
        if (!registry.IsSupported(CompressionType.Zstd)) registry.AddZstd();
        if (!registry.IsSupported(CompressionType.Snappy)) registry.AddSnappy();
    }

    public override async ValueTask ConnectAsync(IWolverineRuntime runtime)
    {
        LoggerFactory ??= runtime.LoggerFactory;

        registerCompressionCodecs();

        // GH-5201. Idempotent producers are the 7.0 default (Dekaf's own as well, but Wolverine owns it). 6.x ran on
        // Confluent.Kafka, whose producers were not, so RestoreV6Defaults() turns idempotence off wherever it was
        // left unset. An explicit EnableIdempotence wins either way. Before the acks check, so a restored
        // application keeps 6.x's Acks.Leader/Acks.None configurations working. Read from the options, not the
        // transport's copy: resource setup can connect before InitializeAsync captures it.
        var idempotentByDefault = !runtime.Options.V6DefaultsRestored;
        ProducerConfig.EnableIdempotence ??= idempotentByDefault;
        foreach (var topic in Topics)
        {
            if (topic.ProducerConfig != null) topic.ProducerConfig.EnableIdempotence ??= idempotentByDefault;
        }

        // GH-6000. Dekaf's default partitioner hashes keys with murmur2 (as the Java client does), where 6.x's
        // librdkafka used consistent_random (CRC32), so most keys land on a different partition after the upgrade.
        // RestoreV6Defaults() puts librdkafka's partitioner back wherever none was chosen.
        if (runtime.Options.V6DefaultsRestored)
        {
            ProducerConfig.Partitioner ??= PartitionerType.ConsistentRandom;
            foreach (var topic in Topics)
            {
                if (topic.ProducerConfig != null) topic.ProducerConfig.Partitioner ??= PartitionerType.ConsistentRandom;
            }
        }

        ProducerConfig.AssertAcksAllowed("the Kafka transport");
        ProducerConfig.AssertSaslSupported("the Kafka transport");
        ConsumerConfig.AssertSaslSupported("the Kafka transport");
        AdminClientConfig.AssertSaslSupported("the Kafka transport");
        foreach (var topic in Topics)
        {
            topic.ProducerConfig?.AssertAcksAllowed(topic.Uri.ToString());
            topic.ProducerConfig?.AssertSaslSupported(topic.Uri.ToString());
            topic.ConsumerConfig?.AssertSaslSupported(topic.Uri.ToString());
        }

        var needsDlqTopic = false;
        foreach (var endpoint in Topics)
        {
            endpoint.Compile(runtime);
            if (endpoint.NativeDeadLetterQueueEnabled) needsDlqTopic = true;
        }

        foreach (var group in TopicGroups)
        {
            group.Compile(runtime);
            if (group.NativeDeadLetterQueueEnabled) needsDlqTopic = true;
        }

        // Ensure the DLQ topic is registered and compiled so it gets auto-provisioned
        if (needsDlqTopic)
        {
            var dlqTopic = Topics[DeadLetterQueueTopicName];
            dlqTopic.Compile(runtime);
        }

        warnOnStaticMembership(runtime);
        registerRetryTopicListeners(runtime);

        // Broker-per-tenant (GH-3303): clone the (now fully resolved) parent config onto each tenant's child
        // transport, re-pointing it at the tenant's own cluster. Producers/consumers/admin clients are lazy,
        // so there is no live connection to open here — but when AutoProvision is on we must create the shared
        // topic topology (including the DLQ topic) on every tenant cluster, since each is a separate broker.
        foreach (var tenant in Tenants)
        {
            tenant.Compile(this, runtime.Options);
        }

        // GH-6109: once the retry tiers and the tenants' options exist, so every consumer the listeners build is counted
        WarnOnSharedGroupInstanceIds(runtime.LoggerFactory.CreateLogger<KafkaTransport>());

        if (Tenants.Any() && AutoProvision)
        {
            await provisionTenantTopicsAsync(runtime);
        }
    }

    // Create the shared application topics (and the DLQ topic) on each tenant's own cluster. Mirrors the specs
    // the parent would provision via KafkaTopic.SetupAsync, but runs against the tenant admin client.
    private async Task provisionTenantTopicsAsync(IWolverineRuntime runtime)
    {
        var logger = runtime.LoggerFactory.CreateLogger<KafkaTransport>();

        var singleTopics = Topics
            .Where(t => t.TopicName != KafkaTopic.WolverineTopicsName && !t.IsExternallyOwned)
            .ToArray();

        foreach (var tenant in Tenants)
        {
            await using var adminClient = tenant.Transport.CreateAdminClient();

            foreach (var topic in singleTopics)
            {
                await topic.SetupOnAsync(adminClient, logger);
            }

            foreach (var group in TopicGroups.Where(g => !g.IsExternallyOwned))
            {
                await group.SetupOnAsync(adminClient, logger);
            }
        }
    }

    // GH-3148: discover the non-blocking retry-topic policy (MoveToKafkaRetryTopic) in the global failure
    // rules and auto-register a delayed listener per source topic × tier, plus a startup validation warning
    // if the policy could apply to non-Kafka endpoints (where it degrades to an inline retry).
    private void registerRetryTopicListeners(IWolverineRuntime runtime)
    {
        var delays = retryTierDelays(runtime);

        if (delays.Count == 0)
        {
            return;
        }

        var logger = runtime.LoggerFactory.CreateLogger<KafkaTransport>();

        // Validation: this policy only routes Kafka messages (the continuation self-guards), so warn if
        // any non-Kafka listener exists where it will silently degrade to an inline retry.
        var hasNonKafkaListener = runtime.Options.Transports
            .Where(t => t is not KafkaTransport)
            .SelectMany(t => t.Endpoints())
            .Any(e => e.IsListener);
        if (hasNonKafkaListener)
        {
            logger.LogWarning(
                "MoveToKafkaRetryTopic is configured but non-Kafka listeners are present. The Kafka retry topics only apply to messages received over Kafka; failures on other transports will fall back to an inline retry.");
        }

        var sources = RetryTierSourceTopics(delays);

        foreach (var source in sources)
        {
            foreach (var delay in delays)
            {
                var tierTopic = Topics[KafkaRetryNaming.RetryTopicName(source, delay)];
                tierTopic.IsListener = true;
                tierTopic.RetryTierDelay = delay;
                tierTopic.Mode = EndpointMode.Inline;

                // The LAST tier's exhaustion path is MoveToDeadLetterQueueAsync, and that decision is made
                // against the TIER listener's endpoint — not the source topic the message originally
                // arrived on. Without inheriting the source's native-DLQ enablement, an exhausted message
                // never reached the Kafka dead letter topic at all: on a durable host it fell back to the
                // database DLQ, and on a storeless host it was simply dropped. The test covering this
                // passed vacuously for months by consuming another suite's residue off the shared default
                // DLQ topic.
                tierTopic.NativeDeadLetterQueueEnabled = retryTierSourceListener(source).NativeDeadLetterQueueEnabled;
                // Stable group + earliest so a tier consumer never misses a just-produced retry record
                // (a Latest consumer races the producer). Reads + commits its own retry-topic offsets.
                tierTopic.ConsumerConfig = new KafkaConsumerOptions
                {
                    GroupId = $"{runtime.Options.ServiceName}-retry",
                    AutoOffsetReset = AutoOffsetReset.Earliest
                };

                // GH-6169: before Compile(), which registers the tier's sticky message handlers with the handler graph
                var binding = retryTierSourceBinding(runtime, source, delay);
                foreach (var chain in binding.Chains)
                {
                    chain.RegisterEndpoint(tierTopic);
                }

                foreach (var pair in binding.StickyMessageHandlers)
                {
                    tierTopic.RegisterStickyMessageHandler(pair.Key, pair.Value);
                }

                tierTopic.Compile(runtime);

                logger.LogInformation("Registered Kafka retry-tier listener {Topic} (delay {Delay})",
                    tierTopic.TopicName, delay);
            }
        }
    }

    /// <summary>
    /// The application listener topics that get retry tiers: every listener except the DLQ, the system topic and
    /// Wolverine's own retry-tier topics. GH-5772: a tier topic is recognized by the RetryTierDelay it is
    /// registered with, or by being exactly <c>{source}.retry.{delay}</c> of another listener for one of the
    /// configured delays, never by merely containing ".retry.", which skipped user topics like billing.retry.requests
    /// </summary>
    internal IReadOnlyList<string> RetryTierSourceTopics(IReadOnlyCollection<TimeSpan> delays)
    {
        // GH-6127: the topics of a ListenToKafkaTopics(...) group are listened to as well, and the retry continuation
        // moves their failures to {topic}.retry.{delay} the same way
        var listened = Topics
            .Where(t => t.IsListener && t.RetryTierDelay == null)
            .Select(t => t.TopicName)
            .Concat(TopicGroups.Where(g => g.IsListener).SelectMany(g => g.TopicNames))
            .Where(name => name != DeadLetterQueueTopicName && name != KafkaTopic.WolverineTopicsName)
            .Distinct()
            .ToList();

        var tierNames = listened
            .SelectMany(name => delays.Select(delay => KafkaRetryNaming.RetryTopicName(name, delay)))
            .ToHashSet();

        return listened.Where(name => !tierNames.Contains(name)).ToList();
    }

    // The listener a retry tier's source topic is read by: its own topic, or else the topic group that subscribes to
    // it. Looked up without the Topics indexer, which would register a topic for every group member.
    private KafkaTopic retryTierSourceListener(string topicName)
    {
        return retryTierSourceListeners(topicName).First();
    }

    // Every listener that reads a retry tier's source topic: its own topic first, then each topic group subscribing to it
    private IEnumerable<KafkaTopic> retryTierSourceListeners(string topicName)
    {
        if (Topics.TryFind(topicName, out var topic) && topic.IsListener)
        {
            yield return topic;
        }

        foreach (var group in TopicGroups.Where(g => g.IsListener && g.TopicNames.Contains(topicName)))
        {
            yield return group;
        }
    }

    // GH-6169: a retry tier is an endpoint of its own, registered here, after HandlerGraph.Compile() bound each handler
    // chain to the endpoints its handler is sticky to. Without the source listener's bindings, a message moved to the
    // tier found no chain for the tier: when every handler type of the message is sticky it was dead lettered on the
    // first tier, and next to an unsticky handler type it was relayed to that type's local queue instead of retrying
    // the handler that failed. The tier now runs exactly what its source listener runs.
    //
    // Tiers are Inline, so the ancillary store mapping of the durable inbox, built before the transports connect,
    // does not need to know about them.
    private RetryTierSourceBinding retryTierSourceBinding(IWolverineRuntime runtime, string source, TimeSpan delay)
    {
        var chains = runtime.Options.HandlerGraph.Chains;

        var bindings = retryTierSourceListeners(source)
            .Select(listener => new RetryTierSourceBinding(
                listener,
                chains.Where(c => c.Endpoints.Contains(listener)).ToArray(),
                listener.AllStickyMessageHandlers().ToArray()))
            .ToArray();

        // A topic read by several listeners shares one set of tiers, and a tier cannot tell which listener a message
        // was received by. That only works when they all run the same handlers
        var first = bindings[0];
        var different = bindings.Skip(1).FirstOrDefault(x => !x.RunsTheSameHandlersAs(first));
        if (different != null)
        {
            throw new InvalidOperationException(
                $"Kafka topic '{source}' is read by listeners {first.Listener.Uri} and {different.Listener.Uri}, which " +
                "run different sticky handlers, and MoveToKafkaRetryTopic() moves failures on both to the same retry " +
                $"topics ({KafkaRetryNaming.RetryTopicName(source, delay)} and its siblings). A retry " +
                "topic cannot tell which listener a message came from, so it cannot run the right handler. Read the topic " +
                "with one listener, or make the same handlers sticky to every listener that reads it.");
        }

        return first;
    }

    // The delays of every MoveToKafkaRetryTopic() policy in the global failure rules, one set of tiers per delay
    private static HashSet<TimeSpan> retryTierDelays(IWolverineRuntime runtime)
    {
        var delays = new HashSet<TimeSpan>();
        foreach (var rule in runtime.Options.HandlerGraph.Failures)
        {
            if (rule.InfiniteSource is MoveToKafkaRetryTopicContinuation continuation)
            {
                foreach (var delay in continuation.Delays)
                {
                    delays.Add(delay);
                }
            }
        }

        return delays;
    }

    private sealed record RetryTierSourceBinding(
        KafkaTopic Listener,
        HandlerChain[] Chains,
        KeyValuePair<Type, IMessageHandler>[] StickyMessageHandlers)
    {
        public bool RunsTheSameHandlersAs(RetryTierSourceBinding other)
        {
            return Chains.ToHashSet().SetEquals(other.Chains) &&
                   StickyMessageHandlers.Length == other.StickyMessageHandlers.Length &&
                   StickyMessageHandlers.All(pair =>
                       other.StickyMessageHandlers.Any(x => x.Key == pair.Key && ReferenceEquals(x.Value, pair.Value)));
        }
    }

    // GH-3139: surface the resolved group.instance.id so operators can verify it, and warn loudly if static
    // membership was requested but no stable id could be resolved.
    private void warnOnStaticMembership(IWolverineRuntime runtime)
    {
        var logger = runtime.LoggerFactory.CreateLogger<KafkaTransport>();

        void Check(bool requested, string? instanceId, string scope)
        {
            if (!requested) return;

            if (string.IsNullOrWhiteSpace(instanceId))
            {
                logger.LogWarning(
                    "Kafka static membership was requested ({Scope}) but no stable group.instance.id could be resolved (checked the supplied source, POD_NAME, HOSTNAME, and machine name). Static membership will not take effect and rolling restarts may trigger partition rebalancing. Provide an explicit id via UseStaticMembership(...).",
                    scope);
            }
            else
            {
                logger.LogInformation(
                    "Kafka static membership enabled ({Scope}) with group.instance.id '{InstanceId}'. Ensure this value is unique per consumer in its group and stable across restarts of the same node.",
                    scope, instanceId);
            }
        }

        // GH-6109: the node-wide id is not used verbatim by any listener; each plain listener derives its own from it
        Check(StaticMembershipRequested, ConsumerConfig.GroupInstanceId,
            "transport, node-wide: each listener without consumer options of its own uses '{id}-{endpoint name}'");

        foreach (var topic in Topics.Where(x => x.StaticMembershipRequested))
        {
            Check(true, topic.GetEffectiveConsumerConfig().GroupInstanceId, $"topic '{topic.TopicName}'");
        }
    }

    // GH-6109: every consumer in a group needs a group.instance.id of its own, and each listener runs its own
    // consumer. The broker refuses all but one of the consumers that share an id with UNRELEASED_INSTANCE_ID,
    // and Dekaf only logs that at Debug, so say it here. A listener without consumer options of its own derives an id
    // of its own from a node-wide one (KafkaTopic.ListenerGroupInstanceId), so what is left to warn about is the same
    // explicit id given to two listeners in one group. A listener can point ConfigureConsumer(...) at a cluster of its own, and each tenant has one, where the same
    // group and id are another group, so the cluster is part of the key.
    internal void WarnOnSharedGroupInstanceIds(ILogger logger)
    {
        var shared = endpoints()
            .Where(x => x.IsListener && !x.IsHotTail)
            .SelectMany(consumersOf)
            .Where(x => x.Config.GroupInstanceId.IsNotEmpty())
            .GroupBy(x => (x.Config.BootstrapServers, x.Config.GroupId, x.Config.GroupInstanceId))
            .Where(x => x.Count() > 1);

        foreach (var group in shared)
        {
            logger.LogWarning(
                "Kafka listeners {Listeners} would all join consumer group '{GroupId}' with group.instance.id '{InstanceId}'. Every consumer in a group needs a group.instance.id of its own, so the broker refuses all but one of them with UNRELEASED_INSTANCE_ID and the others never receive messages. Give each listener its own id with ListenToKafkaTopic(...).UseStaticMembership(...), or use static membership for one listener per group. See GH-6109.",
                string.Join(", ", group.Select(x => x.Listener)), group.Key.GroupId, group.Key.GroupInstanceId);
        }
    }

    // The consumers a listening endpoint builds: one on the default cluster, and one on each tenant's cluster when it
    // is tenant aware (KafkaTopic.BuildListenerAsync)
    private IEnumerable<(string Listener, KafkaConsumerOptions Config)> consumersOf(KafkaTopic endpoint)
    {
        yield return (endpoint.Uri.ToString(), endpoint.GetListenerConsumerConfig());

        if (endpoint.TenancyBehavior != TenancyBehavior.TenantAware) yield break;

        foreach (var tenant in Tenants)
        {
            yield return ($"{endpoint.Uri} (tenant '{tenant.TenantId}')", endpoint.GetTenantConsumerConfig(tenant));
        }
    }

    public override WolverineTransportHealthCheck BuildHealthCheck(IWolverineRuntime runtime)
    {
        return new KafkaHealthCheck(this, runtime.DurabilitySettings.Clock);
    }

    public override IEnumerable<PropertyColumn> DiagnosticColumns()
    {
        yield break;
    }

    internal async ValueTask<IKafkaProducer<string, byte[]>> CreateProducerAsync(KafkaProducerOptions? config)
    {
        var producerBuilder = DekafClient.CreateProducer<string, byte[]>()
            .ApplyOptions(config ?? ProducerConfig);
        // Before the user's callbacks, so they can still replace it (GH-6001)
        if (LoggerFactory != null) producerBuilder.WithLoggerFactory(LoggerFactory);
        ConfigureProducerBuilders(producerBuilder);
        return await producerBuilder.BuildAsync(CancellationToken.None);
    }

    /// <summary>
    /// Builds the consumer WITHOUT connecting. Listeners initialize it from their receive loop with
    /// retries so a host still starts (and keeps retrying) when the broker is unreachable; one-shot
    /// consumers (replay) call InitializeAsync themselves.
    /// </summary>
    internal IKafkaConsumer<string, byte[]> CreateConsumer(KafkaConsumerOptions? config,
        IRebalanceListener? rebalanceListener = null)
    {
        // GH-6126. Not only in ConnectAsync: a consumer built before the transport connects (a replay on a host
        // that never ran ConnectAsync, say) must read compressed batches too. Idempotent.
        registerCompressionCodecs();

        var consumerBuilder = DekafClient.CreateConsumer<string, byte[]>()
            .ApplyOptions(config ?? ConsumerConfig);
        if (LoggerFactory != null) consumerBuilder.WithLoggerFactory(LoggerFactory);
        ConfigureConsumerBuilders(consumerBuilder);

        if (rebalanceListener is KafkaRebalanceRelay { ConsumerAware: true } relay)
        {
            // GH-3478: a database-mode listener needs the callback-scoped consumer to pause, seek and
            // resume on assignment, which Dekaf only hands its primary listener. Additional listeners
            // from ConfigureConsumerBuilders still run after it.
            consumerBuilder.WithRebalanceListener((IConsumerAwareRebalanceListener)relay);
        }
        else if (rebalanceListener != null)
        {
            // Added rather than set, so a listener from ConfigureConsumerBuilders keeps working
            consumerBuilder.AddRebalanceListener(rebalanceListener);
        }

        return consumerBuilder.Build();
    }

    internal IAdminClient CreateAdminClient()
    {
        var adminClientBuilder = DekafClient.CreateAdminClient()
            .ApplyOptions(AdminClientConfig);
        if (LoggerFactory != null) adminClientBuilder.WithLoggerFactory(LoggerFactory);
        ConfigureAdminClientBuilders(adminClientBuilder);
        return adminClientBuilder.Build();
    }

    private static readonly TimeSpan _topicCheckTimeout = TimeSpan.FromSeconds(10);

    /// <summary>
    /// GH-6132. Whether every one of these topics exists, read from the cluster's metadata through the admin client.
    /// This is what <c>resources check</c> asks. It used to produce a "ping" record into each topic, which wrote a
    /// record no consumer could read into every application topic on every check, and, under
    /// <c>auto.create.topics.enable</c> (Kafka's default), created a missing topic with the broker's defaults rather
    /// than its <see cref="KafkaTopic.Specification"/>. Auto-creation is turned off for the metadata request too.
    /// </summary>
    internal async ValueTask<bool> TopicsExistAsync(IReadOnlyCollection<string> topicNames)
    {
        if (topicNames.Count == 0) return true;

        try
        {
            await using var admin = CreateAdminClient();
            using var timeout = new CancellationTokenSource(_topicCheckTimeout);
            var described = await admin.DescribeTopicsAsync(topicNames,
                new DescribeTopicsOptions { AllowAutoTopicCreation = false }, timeout.Token);

            return topicNames.All(name =>
                described.TryGetValue(name, out var description) && description.ErrorCode == Dekaf.Protocol.ErrorCode.None);
        }
        catch (Exception)
        {
            return false;
        }
    }

    /// <summary>
    /// GH-6229. The resume probe of a latched Kafka sender: whether this cluster answers a metadata request for the
    /// topic, with auto-creation off. The probe used to produce a "ping" record into the topic, which every consumer
    /// that is not Wolverine's received as a record it cannot read, and the batched sender reported "resumed" whether
    /// or not the broker took it. A missing topic still counts as reached, as before, so the next send decides; an
    /// error such as a refused authorization does not.
    /// </summary>
    internal async Task<bool> ProbeTopicAsync(string topicName)
    {
        try
        {
            await using var admin = CreateAdminClient();
            using var timeout = new CancellationTokenSource(_topicCheckTimeout);
            var described = await admin.DescribeTopicsAsync([topicName],
                new DescribeTopicsOptions { AllowAutoTopicCreation = false }, timeout.Token);

            return !described.TryGetValue(topicName, out var description) ||
                   description.ErrorCode is Dekaf.Protocol.ErrorCode.None
                       or Dekaf.Protocol.ErrorCode.UnknownTopicOrPartition;
        }
        catch (Exception)
        {
            return false;
        }
    }

    internal ICollection<IKafkaClientHealthSource> Clients => _clients.Keys;

    // GH-6227. Listeners on this cluster whose consumer stopped for good and that wait for their rebuild
    private readonly ConcurrentDictionary<KafkaListener, byte> _awaitingRebuild = new();

    internal void ListenerAwaitsRebuild(KafkaListener listener) => _awaitingRebuild.TryAdd(listener, 0);

    internal void ListenerRebuilt(KafkaListener listener) => _awaitingRebuild.TryRemove(listener, out _);

    /// <summary>
    /// GH-6227. How many listeners on this cluster wait for their rebuild. The health check reports Degraded while
    /// any does: an authorization failure leaves the client's broker connections live, so they alone read healthy
    /// </summary>
    internal int ListenersAwaitingRebuild => _awaitingRebuild.Count;

    internal void TrackClient(IKafkaClientHealthSource client) => _clients.TryAdd(client, 0);

    internal void ForgetClient(IKafkaClientHealthSource client) => _clients.TryRemove(client, out _);

    /// <summary>
    /// The shared producer for <paramref name="topic" /> on this cluster. On the topic's own transport it honors the
    /// topic-level producer overrides; a tenant's transport (GH-3303) uses that cluster's options.
    /// </summary>
    internal LazyKafkaProducer ProducerFor(KafkaTopic topic)
    {
        var options = ReferenceEquals(this, topic.Parent) ? topic.GetEffectiveProducerConfig() : ProducerConfig;
        return Producers.For(options);
    }

    /// <summary>
    /// The producers for this cluster, owned and disposed by this transport
    /// </summary>
    internal KafkaProducerPool Producers { get; }

    public async ValueTask DisposeAsync()
    {
        // Tenant transports are not registered with the runtime, so the parent disposes their producers too
        await Task.WhenAll(Tenants.Select(x => x.Transport.DisposeAsync().AsTask()).Append(Producers.DisposeAsync().AsTask()));
    }
}
