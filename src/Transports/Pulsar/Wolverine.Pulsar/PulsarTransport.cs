using DotPulsar;
using DotPulsar.Abstractions;
using DotPulsar.Extensions;
using JasperFx.Core;
using JasperFx.Descriptors;
using Microsoft.Extensions.Logging;
using Wolverine.Configuration;
using Wolverine.Pulsar.Internal;
using Wolverine.Runtime;
using Wolverine.Transports;
using Wolverine.Transports.Sending;

namespace Wolverine.Pulsar;

public class PulsarTransport : TransportBase<PulsarEndpoint>, IAsyncDisposable, IDescribeReplyEndpointSetup
{
    /// <summary>
    ///     GH-6792. What gives this transport a reply endpoint, for the error request/reply throws without one
    /// </summary>
    public string DescribeHowToEnableReplies()
    {
        return "Pulsar has no reply topic of its own. Listen to a topic and mark it with UseForReplies(); with more than one node, use a topic or subscription that only this node reads";
    }

    public const string ProtocolName = "pulsar";

    /// <summary>
    ///     GH-4149. How long listener startup waits for a consumer to actually subscribe at the broker
    ///     before giving up and starting anyway. Generous enough to cover topic auto-creation on a cold
    ///     broker, bounded so an unreachable broker cannot stop the host from coming up.
    /// </summary>
    internal static readonly TimeSpan SubscriptionEstablishmentTimeout = TimeSpan.FromSeconds(10);

    private readonly LightweightCache<Uri, PulsarEndpoint> _endpoints;

    public PulsarTransport() : this(ProtocolName)
    {
    }

    /// <summary>
    /// Constructor used when connecting to more than one Pulsar broker from a single application. The
    /// <paramref name="protocol"/> doubles as the additional broker's URI scheme so its endpoints do not
    /// collide with the default <c>pulsar://</c> broker. Reached through
    /// <see cref="TransportCollection.GetOrCreate{T}"/> when a <see cref="BrokerName"/> is supplied via
    /// <see cref="PulsarTransportExtensions.AddNamedPulsarBroker"/>.
    /// </summary>
    public PulsarTransport(string protocol) : base(protocol, "Pulsar", [protocol])
    {
        Builder = PulsarClient.Builder();

        _endpoints =
            new LightweightCache<Uri, PulsarEndpoint>(uri => new PulsarEndpoint(uri, this));
    }

    // GH-3740: an indexer is still a public property as far as reflection is concerned, and reading one
    // without index arguments throws TargetParameterCountException -- which used to abort the whole
    // ServiceCapabilities snapshot for any application using Pulsar
    [IgnoreDescription]
    public PulsarEndpoint this[Uri uri] => _endpoints[uri];

    [IgnoreDescription]
    public IPulsarClientBuilder Builder { get; }

    internal IPulsarClient? Client { get; set; }

    /// <summary>
    /// Broker-per-tenant registrations (GH-3308). Each tenant owns a child <see cref="PulsarTransport"/>
    /// pointed at its own dedicated Pulsar cluster (service URL + auth via <see cref="IPulsarClientBuilder"/>);
    /// outbound is routed by <see cref="Envelope.TenantId"/> and inbound listeners stamp the tenant id.
    ///
    /// IMPORTANT: this Wolverine "tenant" is orthogonal to Pulsar's own native tenant segment in the
    /// <c>persistent://{tenant}/{namespace}/{topic}</c> topic hierarchy. The per-tenant differentiator here is a
    /// distinct <em>cluster connection</em>, never the native tenant segment (which is unchanged and shared).
    /// </summary>
    [IgnoreDescription]
    internal LightweightCache<string, PulsarTenant> Tenants { get; } = new();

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
    /// Transport-wide default dead letter topic applied to every Pulsar endpoint that does not set
    /// its own <see cref="PulsarEndpoint.DeadLetterTopic"/>. Resolution is per-endpoint-override-wins:
    /// an endpoint reads its effective value through <see cref="PulsarEndpoint.EffectiveDeadLetterTopic"/>
    /// (per-endpoint override, else this default). Mirrors the Kafka transport default + per-endpoint
    /// override shape. Set via <c>UsePulsar(...).DeadLetterQueueing(...)</c>.
    /// </summary>
    public DeadLetterTopic? DeadLetterTopic { get; internal set; }

    /// <summary>
    /// Transport-wide default retry letter topic, resolved per-endpoint-override-wins through
    /// <see cref="PulsarEndpoint.EffectiveRetryLetterTopic"/>. Set via
    /// <c>UsePulsar(...).RetryLetterQueueing(...)</c>.
    /// </summary>
    public RetryLetterTopic? RetryLetterTopic { get; internal set; }

    /// <summary>
    /// GH-3470: when true (the default), scheduled/delayed sends are honored by the Pulsar broker itself —
    /// Wolverine stamps DotPulsar's deliver-at message metadata from <see cref="Envelope.ScheduledTime"/>,
    /// so the broker holds the message until it is due (Pulsar delayed message delivery, available and
    /// enabled by default since Pulsar 2.4). Set to false via
    /// <see cref="PulsarConfiguration.DisableNativeScheduledSend"/> for brokers configured with
    /// <c>delayedDeliveryEnabled=false</c>; Wolverine then falls back to its durable scheduled-message
    /// scheduler for this transport's endpoints.
    ///
    /// Note the broker only honors deliver-at for Shared / KeyShared subscriptions on the consuming side;
    /// Exclusive / Failover consumers receive delayed messages immediately, and Wolverine listeners then
    /// fall back to holding the envelope locally until its scheduled time.
    /// </summary>
    public bool NativeScheduledSendEnabled { get; internal set; } = true;

    /// <summary>
    /// GH-5847. Appended to the producer name of every deduplicating producer when set, through
    /// <see cref="PulsarConfiguration.ProducerNamePerInstance" />. Null (the default) keeps one shared producer
    /// name per topic for every instance of the service.
    /// </summary>
    public string? ProducerNameInstanceId { get; internal set; }

    /// <summary>
    /// GH-5847. How long the broker may keep refusing a named producer because the name is already connected
    /// (ProducerBusy) before Wolverine stops retrying and fails that producer with
    /// <see cref="PulsarProducerNameInUseException" />. Long enough to ride out the broker clearing the producer of a
    /// process that just died.
    /// </summary>
    internal TimeSpan ProducerNameConflictTimeout { get; set; } = TimeSpan.FromSeconds(30);

    /// <summary>
    /// GH-5847. Watches this transport's client for a named producer the broker keeps refusing (ProducerBusy).
    /// </summary>
    internal PulsarProducerNameGuard ProducerNames { get; } = new();

    private void guardProducerNames(IWolverineRuntime runtime, TimeSpan timeout)
    {
        ProducerNames.Timeout = timeout;
        ProducerNames.Logger = runtime.LoggerFactory.CreateLogger<PulsarProducerNameGuard>();
        Builder.ExceptionHandler(ProducerNames.OnException);
    }


    //private IEnumerable<DeadLetterTopic> enabledDeadLetterTopics()
    //{
    //    if (DeadLetterTopic.Mode != DeadLetterTopicMode.WolverineStorage)
    //    {
    //        yield return DeadLetterTopic;
    //    }

    //    foreach (var queue in endpoints())
    //    {
    //        if (queue.IsPersistent && queue.Role == EndpointRole.Application && queue.DeadLetterTopic != null &&
    //            queue.DeadLetterTopic.Mode != DeadLetterTopicMode.WolverineStorage)
    //        {
    //            yield return queue.DeadLetterTopic;
    //        }
    //    }
    //}

    //public IEnumerable<RetryLetterTopic> enabledRetryLetterTopics()
    //{
    //    if (RetryLetterTopic != null)
    //    {
    //        yield return RetryLetterTopic;
    //    }
    //    foreach (var queue in endpoints())
    //    {
    //        if (queue.IsPersistent && queue.Role == EndpointRole.Application && queue.RetryLetterTopic != null)
    //        {
    //            yield return queue.RetryLetterTopic;
    //        }
    //    }
    //}

    private readonly Dictionary<(PulsarEndpoint, string?), PulsarSender> _requeueSenders = new();

    /// <summary>
    ///     GH-7147. The producer that puts messages of a listener back into a topic, null for the endpoint's own. A handler
    ///     can outlast the listener that received its message, and the messages behind it come back only then, so the
    ///     producer lives as long as this transport. The next listener of the endpoint uses it as well: with producer
    ///     deduplication Pulsar refuses a second producer of the same name.
    /// </summary>
    internal PulsarSender RequeueSenderFor(IWolverineRuntime runtime, PulsarEndpoint endpoint, string? topic,
        CancellationToken cancellation)
    {
        lock (_requeueSenders)
        {
            if (_requeueSenders.TryGetValue((endpoint, topic), out var existing))
            {
                if (!existing.IsFinished) return existing;

                _ = existing.DisposeAsync().AsTask();
            }

            var sender = new PulsarSender(runtime, endpoint, this, cancellation, topic, forRequeue: true);
            _requeueSenders[(endpoint, topic)] = sender;
            return sender;
        }
    }

    public async ValueTask DisposeAsync()
    {
        PulsarSender[] requeueSenders;
        lock (_requeueSenders)
        {
            requeueSenders = _requeueSenders.Values.ToArray();
            _requeueSenders.Clear();
        }

        foreach (var sender in requeueSenders)
        {
            await sender.DisposeAsync();
        }

        if (Client != null)
        {
            await Client.DisposeAsync();
        }

        foreach (var tenant in Tenants)
        {
            await tenant.Transport.DisposeAsync();
        }
    }

    protected override IEnumerable<PulsarEndpoint> endpoints()
    {
        return _endpoints;
    }

    protected override PulsarEndpoint findEndpointByUri(Uri uri)
    {
        return _endpoints[uri];
    }

    public override ValueTask InitializeAsync(IWolverineRuntime runtime)
    {
        // GH-5196. Read when the transport starts, never at registration
        _v6DefaultsRestored = runtime.Options.V6DefaultsRestored;

        guardProducerNames(runtime, ProducerNameConflictTimeout);
        Client = Builder.Build();
        configureRetryTopics(runtime);

        // Broker-per-tenant (GH-3308): Pulsar connects here (not in ConnectAsync). Copy the parent defaults
        // onto each tenant's child transport and build its independent IPulsarClient against the tenant's own
        // cluster. The DotPulsar builder isn't cloneable, so each tenant supplies its own fully-specified
        // Builder (service URL + auth) via AddTenant.
        foreach (var tenant in Tenants)
        {
            tenant.Compile(this);
            tenant.Transport.guardProducerNames(runtime, ProducerNameConflictTimeout);
            tenant.Transport.Client = tenant.Transport.Builder.Build();
        }

        return ValueTask.CompletedTask;
    }

    // GH-3182: discover the MoveToPulsarRetryTopic error policy in the global failure rules and wire its
    // per-tier delays onto every Pulsar listener endpoint (provisioning the native retry-letter
    // producer/consumer + DLQ), plus startup validation warnings for non-Pulsar listeners (where the
    // policy degrades to an inline retry) and for unsupported subscription types (where Pulsar message
    // delaying does not work).
    private void configureRetryTopics(IWolverineRuntime runtime)
    {
        var continuation = runtime.Options.HandlerGraph.Failures
            .Select(rule => rule.InfiniteSource)
            .OfType<ErrorHandling.MoveToPulsarRetryTopicContinuation>()
            .FirstOrDefault();

        if (continuation == null)
        {
            return;
        }

        var logger = runtime.LoggerFactory.CreateLogger<PulsarTransport>();

        var hasNonPulsarListener = runtime.Options.Transports
            .Where(t => t is not PulsarTransport)
            .SelectMany(t => t.Endpoints())
            .Any(e => e.IsListener);
        if (hasNonPulsarListener)
        {
            logger.LogWarning(
                "MoveToPulsarRetryTopic is configured but non-Pulsar listeners are present. The Pulsar retry-letter topics only apply to messages received over Pulsar; failures on other transports will fall back to an inline retry.");
        }

        var delays = continuation.Delays.ToList();

        foreach (var endpoint in endpoints().Where(e => e.IsListener))
        {
            // Respect an explicit RetryLetterQueueing(...) / DeadLetterQueueing(...) on the endpoint;
            // otherwise provision the native pipeline from the policy's delays.
            endpoint.RetryLetterTopic ??= new RetryLetterTopic(delays);
            endpoint.DeadLetterTopic ??= DeadLetterTopic.DefaultNative;

            if (!RetryLetterTopic.SupportedSubscriptionTypes.Contains(endpoint.SubscriptionType))
            {
                logger.LogWarning(
                    "MoveToPulsarRetryTopic requires a Shared or KeyShared subscription, but listener {Topic} uses {SubscriptionType}; the tiered retry-letter delays will not apply and failures will fall back to an inline retry.",
                    endpoint.PulsarTopic(), endpoint.SubscriptionType);
            }
        }
    }

    public override WolverineTransportHealthCheck BuildHealthCheck(IWolverineRuntime runtime)
    {
        return new PulsarHealthCheck(this, runtime.DurabilitySettings.Clock);
    }

    public PulsarEndpoint EndpointFor(string topicPath)
    {
        // Build the Wolverine endpoint URI with this transport's Protocol as the scheme. For the default broker
        // that is "pulsar://"; for a named broker (AddNamedPulsarBroker) it is the broker name, so the named
        // broker's endpoints route through ForScheme and never collide with the default broker's endpoints.
        var uri = PulsarEndpointUri.Topic(topicPath, Protocol);
        return this[uri];
    }

    /// <summary>
    /// Build the outbound sender for a Pulsar endpoint (GH-3308). When broker-per-tenant tenants are registered
    /// and the endpoint is tenant-aware, this wraps the default sender in a <see cref="TenantedSender"/> that
    /// dispatches on <see cref="Envelope.TenantId"/> and registers one <see cref="PulsarSender"/> per tenant
    /// cluster. Modeled on <c>RabbitMqTransport.BuildSender</c>.
    /// </summary>
    internal ISender BuildSender(PulsarEndpoint endpoint, IWolverineRuntime runtime)
    {
        var defaultSender = new PulsarSender(runtime, endpoint, this, runtime.Cancellation);

        if (Tenants.Any() && endpoint.TenancyBehavior == TenancyBehavior.TenantAware)
        {
            // PulsarSender is fire-and-forget (it does NOT implement ISenderRequiresCallback), so it is safe
            // under TenantedSender — no GH-2361 silent-drop concern.
            var tenantedSender = new TenantedSender(endpoint.Uri, TenantedIdBehavior, defaultSender);
            foreach (var tenant in Tenants)
            {
                var sender = new PulsarSender(runtime, endpoint, tenant.Transport, runtime.Cancellation);
                tenantedSender.RegisterSender(tenant.TenantId, sender);
            }

            return tenantedSender;
        }

        return defaultSender;
    }

    /// <summary>
    /// Build the inbound listener for a Pulsar endpoint (GH-3308). When broker-per-tenant tenants are registered
    /// and the endpoint is tenant-aware, this builds a <see cref="CompoundListener"/> that runs the default
    /// listener plus one per-tenant listener; each tenant listener wraps its receiver in a
    /// <see cref="ReceiverWithRules"/> carrying a <see cref="TenantIdRule"/> so inbound envelopes are stamped
    /// with the tenant id they were consumed under. The hot-tail (<see cref="PulsarReaderListener"/>) branch is
    /// preserved with the same per-tenant treatment. Modeled on <c>RabbitMqTransport.BuildListenerAsync</c>.
    /// </summary>
    internal async ValueTask<IListener> BuildListenerAsync(PulsarEndpoint endpoint, IReceiver receiver,
        IWolverineRuntime runtime)
    {
        if (Tenants.Any() && endpoint.TenancyBehavior == TenancyBehavior.TenantAware)
        {
            // GH-5196: dead letter a received message for a tenant id no registered tenant matches
            UnknownBrokerTenantGuard.Install(endpoint, TenantedIdBehavior, Tenants.Select(x => x.TenantId));

            var compound = new CompoundListener(endpoint.Uri);
            compound.Inner.Add(buildSingleListener(endpoint, receiver, this, null, runtime));

            foreach (var tenant in Tenants)
            {
                var wrapped = new ReceiverWithRules(receiver, [new TenantIdRule(tenant.TenantId)]);
                compound.Inner.Add(buildSingleListener(endpoint, wrapped, tenant.Transport, tenant.TenantId,
                    runtime));
            }

            foreach (var inner in compound.Inner)
            {
                await waitForSubscriptionAsync(inner);
            }

            return compound;
        }

        var listener = buildSingleListener(endpoint, receiver, this, null, runtime);
        await waitForSubscriptionAsync(listener);

        return listener;
    }

    /// <summary>
    ///     GH-4149. Do not report a listener started until its subscription actually exists at the broker.
    ///     See <see cref="PulsarListener.WaitForSubscriptionAsync" /> for why this matters: with the default
    ///     Latest initial position, anything published before the subscription is established is silently
    ///     dropped rather than delivered or redelivered.
    /// </summary>
    private static ValueTask waitForSubscriptionAsync(IListener listener)
    {
        return listener is PulsarListener pulsar
            ? new ValueTask(pulsar.WaitForSubscriptionAsync(SubscriptionEstablishmentTimeout))
            : ValueTask.CompletedTask;
    }

    // tenantId is the broker-per-tenant tenant whose cluster this listener consumes, or null for the transport's
    // own cluster
    private static IListener buildSingleListener(PulsarEndpoint endpoint, IReceiver receiver,
        PulsarTransport transport, string? tenantId, IWolverineRuntime runtime)
    {
        // Hot-tail (GH-3184): a non-durable Reader at the tail rather than a durable subscription.
        if (endpoint.IsHotTail)
        {
            return new PulsarReaderListener(runtime, endpoint, receiver, transport, runtime.Cancellation);
        }

        return new PulsarListener(runtime, endpoint, receiver, transport, runtime.Cancellation, tenantId);
    }
}
