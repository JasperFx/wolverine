using JasperFx.Descriptors;
using Microsoft.Extensions.Logging;
using RabbitMQ.Client;
using RabbitMQ.Client.Exceptions;
using Wolverine.Configuration;
using Wolverine.Runtime;
using Wolverine.Transports;
using Wolverine.Transports.Sending;

namespace Wolverine.RabbitMQ.Internal;

public enum QueueType
{
    /// <summary>
    /// "Classic" mode. See https://www.rabbitmq.com/docs/classic-queues
    /// </summary>
    classic,
    
    /// <summary>
    /// Declares this queue in Rabbit MQ as a quorum queue. See https://www.rabbitmq.com/docs/quorum-queues
    /// </summary>
    quorum,
    
    /// <summary>
    /// Declare this queue as a Rabbit MQ stream. See https://www.rabbitmq.com/docs/streams
    /// </summary>
    stream
}

public partial class RabbitMqQueue : RabbitMqEndpoint, IBrokerQueue, IRabbitMqQueue
{
    private readonly RabbitMqTransport _parent;

    private bool _initialized;

    private ushort? _preFetchCount;

    internal RabbitMqQueue(string queueName, RabbitMqTransport parent, EndpointRole role = EndpointRole.Application) :
        base(new Uri($"{parent.Protocol}://{QueueSegment}/{queueName}"), role, parent)
    {
        _parent = parent;
        QueueName = EndpointName = queueName;
        Mode = EndpointMode.Inline;
        BrokerRole = "queue";

        if (Role == EndpointRole.Application && QueueName != _parent.DeadLetterQueue.QueueName)
        {
            DeadLetterQueue = _parent.DeadLetterQueue.Clone();
        }
    }

    /// <summary>
    /// GH-6688. A raw message is read through this queue's envelope mapper (<c>DefaultIncomingMessage&lt;T&gt;()</c>,
    /// an interop mapper or a custom one), as its listener reads one
    /// </summary>
    public override bool SupportsRawMessageReading => true;

    /// <summary>
    /// GH-6688. The envelope this queue's listener builds for a delivery with this body and these headers. A
    /// <c>content-type</c> header is the delivery's <c>content_type</c> property too
    /// </summary>
    protected internal override Envelope mapRawMessage(IWolverineRuntime runtime, byte[] payload,
        IReadOnlyDictionary<string, string?> headers)
    {
        var properties = new BasicProperties { Headers = new Dictionary<string, object?>() };
        foreach (var pair in headers)
        {
            properties.Headers[pair.Key] = pair.Value == null ? null : System.Text.Encoding.UTF8.GetBytes(pair.Value);
            if (pair.Key == EnvelopeConstants.ContentTypeKey) properties.ContentType = pair.Value;
        }

        var envelope = new Envelope { Data = payload };
        BuildMapper(runtime).MapIncomingToEnvelope(envelope, properties);
        return envelope;
    }

    /// <summary>
    /// Governs the declaration of the Rabbit MQ queue if Wolverine is building the queues
    /// Has no impact on Wolverine or your code. Default is classic
    /// </summary>
    public QueueType QueueType { get; set; } = QueueType.classic;

    internal bool HasDeclared { get; private set; }

    /// <summary>
    /// GH-5123. The <c>x-delivery-limit</c> to declare this queue with when it is a quorum queue. Null, the
    /// default, declares no limit and leaves the broker's default in place (20 on RabbitMQ 4), unless
    /// <see cref="RabbitMqTransport.DurableQuorumQueueDeliveryLimit"/> applies. -1 means no limit on
    /// RabbitMQ 4. Ignored for classic queues and streams, and only used when Wolverine declares the queue.
    /// </summary>
    public int? DeliveryLimit { get; set; }

    /// <summary>
    /// GH-6992. Declare this queue with <c>x-single-active-consumer: true</c>, so RabbitMQ delivers to only one
    /// consumer at a time and any other consumer waits as a standby. Only used when Wolverine declares the queue, and
    /// only for classic and quorum queues. RabbitMQ can't add the argument to a queue that already exists, so an
    /// existing queue has to be deleted and declared again; every node that declares the queue, publishers included,
    /// needs the same setting.
    /// <para>
    /// GH-7057 (7.5). Off by default, except for the slot queue of an actor topology, which is on unless this is set to
    /// false. An actor slot queue that already exists without the argument is used as it is, with a warning, rather
    /// than refused.
    /// </para>
    /// </summary>
    public bool SingleActiveConsumer
    {
        get => _singleActiveConsumer ?? IsActorSlot;
        set => _singleActiveConsumer = value;
    }

    private bool? _singleActiveConsumer;

    /// <summary>GH-7057. A single active consumer only because this queue backs an actor slot, not because it was asked for</summary>
    internal bool SingleActiveConsumerByDefault => !_singleActiveConsumer.HasValue && IsActorSlot;

    private bool _checkedForAnExistingQueueWithoutSingleActiveConsumer;

    private bool _warnedAboutDeliveryLimit;

    /// <summary>
    /// For durable (inbox-backed) listeners, the maximum number of prefetched deliveries the
    /// consumer will coalesce into one batched inbox insert (with a 5ms max accumulation age).
    /// 1 reverts to strict message-at-a-time persistence. Ignored for Buffered/Inline
    /// endpoints. Default 100. See GH-3492.
    /// </summary>
    public int MaximumMessagesToReceive { get; set; } = 100;

    /// <summary>
    /// Overrides the transport-wide consumer dispatch concurrency for just this queue's listening
    /// channels. This is the RabbitMQ client's own limit on how many deliveries it hands to a
    /// consumer at once, and with the default of 1 an Inline listener consumes strictly one
    /// message at a time no matter what MaxDegreeOfParallelism says. Null uses the transport-wide
    /// value set through ConfigureChannelCreation(). See GH-3492.
    /// </summary>
    public ushort? ConsumerDispatchConcurrency { get; set; }

    /// <summary>
    /// GH-3708. RabbitMQ is the first transport to accept <see cref="EndpointMode.NativeAck"/>. It qualifies on
    /// both counts the mode requires: deliveries are settled individually -- GH-3706 made every ack
    /// <c>multiple: false</c>, which matters because under <c>multiple: true</c> an out-of-order completion
    /// would silently ack every lower delivery tag still in flight -- and GH-3687's <c>DeliveredOn</c> /
    /// <c>CanSettle</c> plumbing already makes a completion-time ack safe when it arrives from an arbitrary
    /// worker thread rather than the consumer callback.
    ///
    /// <para>
    /// Only queues, not exchanges or topics: native acks are a listening concept, and RabbitMQ listens on queues.
    /// </para>
    /// </summary>
    protected override bool supportsNativeAck => true;

    // GH-6682 (jasperfx#1442): Wolverine consumes with manual acks, and RabbitMQ requeues whatever a closed channel left
    // unacknowledged. Not a stream, whose consumer resumes from its offset argument rather than from what it acked
    internal override bool RedeliversUnacknowledged => QueueType != QueueType.stream;

    // GH-7122. A queue hands its messages to its consumer in order
    internal override bool DeliversInOrderToOneConsumer => true;

    /// <summary>
    /// GH-4199. On RabbitMQ the prefetch window IS the ceiling on unacknowledged deliveries -- it is applied
    /// with <c>BasicQosAsync</c> and the broker stops delivering once it is reached -- so it is the number a
    /// monitoring consumer should read <see cref="Wolverine.Configuration.EndpointHealthSnapshot.QueueCount"/>
    /// against on the modes that build no BackPressureAgent.
    /// </summary>
    public override int? InFlightLimit => PreFetchCount;

    /// <summary>
    ///     The number of unacknowledged messages that can be processed concurrently
    /// </summary>
    public ushort PreFetchCount
    {
        get
        {
            if (_preFetchCount.HasValue)
            {
                return _preFetchCount.Value;
            }

            switch (Mode)
            {
                case EndpointMode.BufferedInMemory:
                case EndpointMode.Durable:
                    return (ushort)(MaxDegreeOfParallelism * 2);

                case EndpointMode.NativeAck:
                    // GH-3708. Prefetch IS the back pressure for this mode -- nothing is acked until the handler
                    // succeeds, so the unacked window is what bounds the in-memory execution block. It has to cover
                    // every lane that can be busy at once, which is the partition slot count when the endpoint is
                    // group-partitioned and MaxDegreeOfParallelism otherwise, doubled so a lane is never starved
                    // waiting on the next delivery.
                    var lanes = GroupShardingSlotNumber.HasValue
                        ? Math.Max((int)GroupShardingSlotNumber.Value, MaxDegreeOfParallelism)
                        : MaxDegreeOfParallelism;
                    return (ushort)(lanes * 2);
            }

            return 100;
        }
        set => _preFetchCount = value;
    }

    /// <summary>
    /// When true, listener shutdown waits for prefetched messages in the RabbitMQ client's dispatch
    /// buffer to reach the consumer before closing the channel, preventing silent redeliveries of
    /// messages that were prefetched but not yet handled. Default is true since Wolverine 7.0 (GH-5201), false
    /// in 6.x and after <see cref="WolverineOptions.RestoreV6Defaults" />; a value set here wins over both. The wait
    /// is bounded by <c>DurabilitySettings.DrainTimeout</c>.
    ///
    /// Only a hard guarantee at <c>ConsumerDispatchConcurrency</c> of 1 (the default). At higher
    /// concurrency the client handles deliveries and cancel-ok in parallel, so it degrades to
    /// best-effort -- some messages may still be redelivered, but fewer than without waiting.
    /// </summary>
    public bool DrainWaitForPrefetch
    {
        // GH-5201. Resolved through the transport's flag, which it reads when it starts, so RestoreV6Defaults()
        // may come after UseRabbitMq()
        get => _drainWaitForPrefetch ?? !_parent.V6DefaultsRestoredAtStartup;
        set => _drainWaitForPrefetch = value;
    }

    private bool? _drainWaitForPrefetch;

    /// <summary>
    ///     Use to override the dead letter queue for this queue
    /// </summary>
    public DeadLetterQueue? DeadLetterQueue { get; set; }

    /// <summary>
    ///     The unique id for listener that is actively listening to this queue.
    /// </summary>
    public string? CustomListenerId { get; set; }

    public override async ValueTask<bool> CheckAsync()
    {
        if (isSystemQueue())
        {
            return true;
        }

        try
        {
            await _parent.WithAdminChannelAsync(channel => channel.QueueDeclarePassiveAsync(QueueName));
            return true;
        }
        catch (Exception)
        {
            return false;
        }
    }

    public override async ValueTask TeardownAsync(ILogger logger)
    {
        // This is a reply uri owned by another node, so get out of here. Externally-owned queues
        // belong to another system and must not be deleted (nor their bindings torn down). GH-3064.
        if (isSystemQueue() || AutoDelete || IsExternallyOwned)
        {
            return;
        }

        await _parent.WithAdminChannelAsync(async channel =>
        {
            foreach (var binding in _bindings)
            {
                logger.LogInformation("Removing binding {Key} from exchange {Exchange} to queue {Queue}",
                    binding.BindingKey, binding.ExchangeName, binding.Queue);
                await binding.TeardownAsync(channel);
            }

            await channel.QueueDeleteAsync(QueueName, false, false, true);
        });
    }

    public override async ValueTask SetupAsync(ILogger logger)
    {
        // Externally-owned queues are declared/managed by another system; don't try to create them. GH-3064.
        if (isSystemQueue() || IsExternallyOwned)
        {
            return;
        }

        await _parent.WithAdminChannelAsync(channel => DeclareAsync(channel, logger));
    }

    public async ValueTask PurgeAsync(ILogger logger)
    {
        // It's invalid to purge a stream
        if (isSystemQueue() || QueueType == QueueType.stream)
        {
            return;
        }
        
        try
        {
            await _parent.WithAdminChannelAsync(channel => channel.QueuePurgeAsync(QueueName));
        }
        catch (Exception e)
        {
            if (e.Message.Contains("NOT_FOUND - no queue"))
            {
                return;
            }

            throw;
        }

        return;
    }

    public async ValueTask<Dictionary<string, string>> GetAttributesAsync()
    {
        long messageCount = 0;
        await _parent.WithAdminChannelAsync(async channel =>
        {
            var result = await channel.QueueDeclarePassiveAsync(QueueName);
            messageCount += result.MessageCount;
        });

        var dict = new Dictionary<string, string>
            { { "name", QueueName }, { "count", messageCount.ToString() } };

        return dict;
    }

    public string QueueName { get; }

    /// <summary>
    ///     If true, this queue will be deleted when the connection is closed. This is mostly useful
    ///     for temporary, response queues
    /// </summary>
    public bool AutoDelete { get; set; }

    /// <summary>
    ///     If true, this queue can only be used by a single connection
    /// </summary>
    public bool IsExclusive { get; set; }

    /// <summary>
    ///     The default is true. Governs whether queue messages
    /// </summary>
    public bool IsDurable { get; set; } = true;

    /// <summary>
    ///     Arguments for Rabbit MQ queue declarations. See the Rabbit MQ .NET client documentation at
    ///     https://www.rabbitmq.com/dotnet.html
    /// </summary>
    [IgnoreDescription]
    public IDictionary<string, object?> Arguments { get; } = new Dictionary<string, object?>();

    /// <summary>
    ///     Arguments for Rabbit MQ channel consume operations
    /// </summary>
    [IgnoreDescription]
    public IDictionary<string, object?> ConsumerArguments { get; } = new Dictionary<string, object?>();

    /// <summary>
    ///     Create a "time to live" limit for messages in this queue. Sets the Rabbit MQ x-message-ttl argument on a queue
    /// </summary>
    /// <param name="limit"></param>
    public void TimeToLive(TimeSpan limit)
    {
        Arguments["x-message-ttl"] = Convert.ToInt32(limit.TotalMilliseconds);
    }

    /// <summary>
    ///     Declare that Wolverine should purge the existing queue
    ///     of all existing messages on startup
    /// </summary>
    public bool PurgeOnStartup { get; set; }

    /// <summary>
    ///     Mostly for testing
    /// </summary>
    /// <returns></returns>
    public async Task<long> QueuedCountAsync()
    {
        long messageCount = 0;
        await _parent.WithAdminChannelAsync(async channel =>
        {
            var result = await channel.QueueDeclarePassiveAsync(QueueName);
            messageCount += result.MessageCount;
        });

        return messageCount;
    }

    public override async ValueTask InitializeAsync(ILogger logger)
    {
        if (_initialized)
        {
            return;
        }

        try
        {
            await _parent.WithAdminChannelAsync(channel => InitializeAsync(channel, logger).AsTask());
        }
        finally
        {
            _initialized = true;
        }
    }

    internal async ValueTask InitializeAsync(IChannel channel, ILogger logger)
    {
        // This is a reply uri owned by another node, so get out of here
        if (isSystemQueue())
        {
            return;
        }

        if (_parent.AutoProvision || _parent.AutoPurgeAllQueues || PurgeOnStartup)
        {
            // Externally-owned queues (and their bindings) are managed by another system; skip the
            // declare even when AutoProvision is on so startup doesn't fail without configure ACLs. GH-3064.
            if (_parent.AutoProvision && !IsExternallyOwned)
            {
                await DeclareAsync(channel, logger);
            }

            if (!IsDurable || IsExclusive || AutoDelete)
            {
                return;
            }

            if (PurgeOnStartup || _parent.AutoPurgeAllQueues)
            {
                await channel.QueuePurgeAsync(QueueName);
            }
        }

        return;
    }

    private bool isSystemQueue()
    {
        return QueueName.StartsWith("wolverine.") && Role == EndpointRole.Application;
    }

    internal override string RoutingKey()
    {
        return QueueName;
    }

    internal async Task DeclareAsync(IChannel channel, ILogger logger)
    {
        if (QueueType != QueueType.classic)
        {
            Arguments[RabbitMqTransport.QueueTypeHeader] = QueueType.ToString();
        }

        applyDeliveryLimit();
        applySingleActiveConsumer(logger);

        if (DeadLetterQueue is { Mode: DeadLetterQueueMode.Native } && QueueType != QueueType.stream)
        {
            Arguments[RabbitMqTransport.DeadLetterQueueHeader] = DeadLetterQueue.ExchangeName;
        }
        else
        {
            Arguments.Remove(RabbitMqTransport.DeadLetterQueueHeader);
        }

        await keepAnExistingActorSlotQueueAsItIsAsync(logger);

        try
        {
            await channel.QueueDeclareAsync(QueueName, IsDurable, IsExclusive, AutoDelete, Arguments);
            logger.LogInformation(
                "Declared Rabbit MQ queue '{Name}' as IsDurable={IsDurable}, IsExclusive={IsExclusive}, AutoDelete={AutoDelete}",
                QueueName, IsDurable, IsExclusive, AutoDelete);
            
            if (_bindings.Count > 0)
            {
                foreach (var binding in _bindings)
                {
                    await binding.DeclareAsync(channel, logger);
                }
            }
        }
        catch (OperationInterruptedException e)
        {
            if (e.Message.Contains("inequivalent arg"))
            {
                // GH-3871 logged this and returned as if the declaration had succeeded. But Rabbit MQ answers a
                // mismatched declaration with a channel-level 406, which closes the channel -- so the very next
                // operation on it (BasicQosAsync, when a listener starts) threw ObjectDisposedException, and the
                // user-visible error became "Unable to open a Rabbit MQ channel for listener ... The underlying
                // failure was logged by the channel agent." Cause and symptom were one hop apart, and the symptom
                // said "go read the log". GH-4520: fail here instead, with the broker's own complaint -- which
                // names the specific mismatched argument -- and the three things that actually fix it.
                logger.LogError(e,
                    "Rabbit MQ rejected the declaration of queue '{Queue}' because it already exists with a different configuration",
                    QueueName);

                throw new InvalidOperationException(InequivalentArgumentMessage(QueueName, this, e.Message), e);
            }

            throw;
        }

        HasDeclared = true;
    }

    /// <summary>
    /// GH-7057. An actor slot queue gets a single active consumer by default since 7.5, but RabbitMQ refuses to redeclare
    /// a queue that already exists without the argument, and refusing would stop every existing actor application on
    /// RabbitMQ from starting after the upgrade. So once, before the first declaration, try the declaration on a channel
    /// of its own: if the broker objects to exactly that argument, declare the queue as it is and warn. Only for the
    /// default: a queue whose application asked for SingleActiveConsumer() is still refused, with the migration steps
    /// </summary>
    private async Task keepAnExistingActorSlotQueueAsItIsAsync(ILogger logger)
    {
        if (!SingleActiveConsumerByDefault || _checkedForAnExistingQueueWithoutSingleActiveConsumer) return;
        if (!Arguments.ContainsKey(RabbitMqTransport.SingleActiveConsumerHeader)) return;

        _checkedForAnExistingQueueWithoutSingleActiveConsumer = true;
        if (!await _parent.ExistsWithoutSingleActiveConsumerAsync(this)) return;

        _singleActiveConsumer = false;
        Arguments.Remove(RabbitMqTransport.SingleActiveConsumerHeader);

        logger.LogWarning(
            "Rabbit MQ queue '{Queue}' backs an actor slot, which Wolverine declares with {Argument} since 7.5 so the broker keeps a second node off the slot, but the queue already exists without it, and Rabbit MQ cannot add it to an existing queue. The queue is used as it is: only the leader's assignment keeps a node that hangs and wakes up off the slot, and the actors need a rule such as opts.Policies.OnException<ConcurrencyException>().RetryTimes(3) for the conflicts that causes. To get the single active consumer, stop every node that reads or publishes to the queue, let it drain, delete it, and start the nodes again. To keep the queue as it is without this warning, declare the slots with UseShardedRabbitQueues(..., queues => queues.WithoutSingleActiveConsumer())",
            QueueName, RabbitMqTransport.SingleActiveConsumerHeader);
    }

    /// <summary>
    /// GH-5123. Both ways in are opt-in: with neither set, the declared arguments are exactly what they were, which
    /// matters because RabbitMQ refuses to redeclare an existing queue with different arguments.
    /// </summary>
    private void applyDeliveryLimit()
    {
        if (QueueType != QueueType.quorum) return;

        if (DeliveryLimit.HasValue)
        {
            Arguments[RabbitMqTransport.DeliveryLimitHeader] = DeliveryLimit.Value;
            return;
        }

        if (isDurableListener() && _parent.DurableQuorumQueueDeliveryLimit is { } limit &&
            !Arguments.ContainsKey(RabbitMqTransport.DeliveryLimitHeader))
        {
            Arguments[RabbitMqTransport.DeliveryLimitHeader] = limit;
        }
    }

    /// <summary>
    /// GH-6992. Opt-in, apart from actor slot queues (GH-7057): with it off, the declared arguments are exactly what they
    /// were, because RabbitMQ refuses to redeclare an existing queue with different arguments.
    /// </summary>
    private void applySingleActiveConsumer(ILogger logger)
    {
        if (!SingleActiveConsumer) return;

        if (QueueType == QueueType.stream)
        {
            // A stream's single active consumer is chosen per consumer name at consume time, not by a queue argument
            logger.LogWarning(
                "Queue '{Queue}' is a stream, so SingleActiveConsumer() does not apply and it was declared without {Argument}",
                QueueName, RabbitMqTransport.SingleActiveConsumerHeader);
            return;
        }

        Arguments[RabbitMqTransport.SingleActiveConsumerHeader] = true;
    }

    private bool isDurableListener() => IsListener && Mode == EndpointMode.Durable;

    internal const string MissingDeliveryLimitWarning =
        "The durable listener at {Uri} uses the quorum queue '{Queue}', which Wolverine declared without an x-delivery-limit. " +
        "RabbitMQ 4 drops a quorum queue message (or dead letters it, if the queue has a dead letter exchange) on its 21st return to the queue, " +
        "and every listener restart, reconnect or shutdown returns the messages still in flight. The durable inbox already protects these messages, " +
        "so consider DeliveryLimit(-1) on this listener or DeliveryLimitForDurableQuorumQueues(-1) on the transport. " +
        "See the Rabbit MQ quorum queue section of the Wolverine documentation";

    /// <summary>
    /// GH-5123. Warn, once, when Wolverine itself declared a quorum queue for a durable listener and left the broker's
    /// delivery limit in place. A queue Wolverine did not declare may well have a limit set by a policy, which this
    /// cannot see, so it stays quiet about those.
    /// </summary>
    internal void WarnIfDurableQuorumQueueHasNoDeliveryLimit(ILogger logger)
    {
        if (_warnedAboutDeliveryLimit || !HasDeclared || QueueType != QueueType.quorum || !isDurableListener())
        {
            return;
        }

        if (Arguments.ContainsKey(RabbitMqTransport.DeliveryLimitHeader)) return;

        _warnedAboutDeliveryLimit = true;
        logger.LogWarning(MissingDeliveryLimitWarning, Uri, QueueName);
    }

    /// <summary>
    /// GH-4520: in practice this is the single most common Rabbit MQ startup failure against an existing broker --
    /// a queue created by an older version of the app, by another team's app, or by hand in the management UI.
    /// The broker's own reply text names the specific mismatched argument, so quote it verbatim rather than
    /// guessing, and spell out all three remedies since which one is right is a judgement call about ownership.
    /// </summary>
    internal static string InequivalentArgumentMessage(string queueName, RabbitMqQueue queue, string brokerReply)
    {
        var declared = new List<string>
        {
            $"IsDurable={queue.IsDurable}",
            $"IsExclusive={queue.IsExclusive}",
            $"AutoDelete={queue.AutoDelete}"
        };

        declared.AddRange(queue.Arguments.Select(pair => $"{pair.Key}={pair.Value}"));

        var message =
            $"Rabbit MQ rejected Wolverine's declaration of queue '{queueName}' because the queue already exists with a different configuration, and the broker closed the channel. " +
            $"Wolverine tried to declare it as {string.Join(", ", declared)}. " +
            $"The broker's reply names the argument it objected to: {brokerReply} " +
            "Fix this in one of three ways: (1) align the endpoint's configuration with the existing queue, " +
            $"for example ListenToRabbitQueue(\"{queueName}\", q => {{ q.QueueType = ...; q.DeadLetterQueue = ...; }}); " +
            "(2) delete the existing queue and let Wolverine recreate it; or " +
            $"(3) mark the queue as ExternallyOwned() so Wolverine stops declaring it at all.";

        // GH-6992. The one mismatch an upgrade walks into on purpose: opting an existing queue into a single active
        // consumer. Spell out the migration, because the obvious fix (turn the option off again) gives up the fencing
        if (queue.SingleActiveConsumer && brokerReply.Contains(RabbitMqTransport.SingleActiveConsumerHeader))
        {
            message +=
                $" This queue opts into SingleActiveConsumer(), and Rabbit MQ cannot add {RabbitMqTransport.SingleActiveConsumerHeader} to a queue that already exists. " +
                "To migrate, stop every node that reads or publishes to the queue, let it drain, delete the queue, then start the nodes with the option so Wolverine declares the queue again. " +
                "Every node that declares the queue, publishers included, needs the same setting.";
        }

        return message;
    }

    public override IDictionary<string, object> DescribeProperties()
    {
        var dict = base.DescribeProperties();

        dict.Add(nameof(QueueName), QueueName);

        if (DeadLetterQueue != null)
        {
            dict.Add("Dead Letter Queue", DeadLetterQueue.QueueName);
        }

        if (ListenerCount > 0 && IsListener)
        {
            dict.Add(nameof(ListenerCount), ListenerCount);
        }

        return dict;
    }

    public override string ToString()
    {
        return $"RabbitMqQueue: {QueueName}";
    }

    public override async ValueTask<IListener> BuildListenerAsync(IWolverineRuntime runtime, IReceiver receiver)
    {
        await InitializeAsync(runtime.LoggerFactory.CreateLogger<RabbitMqQueue>());

        return await _parent.BuildListenerAsync(runtime, receiver, this);
    }

    public override bool TryBuildDeadLetterSender(IWolverineRuntime runtime, out ISender? deadLetterSender)
    {
        if (DeadLetterQueue is { Mode: DeadLetterQueueMode.Native })
        {
            var dlq = _parent.Queues[DeadLetterQueue?.QueueName ?? _parent.DeadLetterQueue.QueueName];
            deadLetterSender = dlq.CreateSender(runtime);
            return true;
        }

        deadLetterSender = default;
        return false;
    }

    // Native and InteropFriendly modes route to a native RabbitMQ dead letter queue; WolverineStorage
    // (and no DLQ) uses Wolverine's durable storage. EnableDeadLetterQueueRecovery() bridges the
    // native queue back into durable storage.
    public override DeadLetterStorageMode DeadLetterStorage
    {
        get
        {
            if (DeadLetterQueue is null || DeadLetterQueue.Mode == DeadLetterQueueMode.WolverineStorage)
            {
                return DeadLetterStorageMode.Durable;
            }

            return _parent.EnableDeadLetterQueueRecovery
                ? DeadLetterStorageMode.NativeWithRecovery
                : DeadLetterStorageMode.Native;
        }
    }
}