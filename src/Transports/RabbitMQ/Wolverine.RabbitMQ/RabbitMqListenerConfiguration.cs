using Wolverine.Configuration;
using Wolverine.ErrorHandling;
using Wolverine.RabbitMQ.Internal;
using Wolverine.Runtime.Interop.MassTransit;
using Wolverine.Util;

namespace Wolverine.RabbitMQ;

public sealed class RabbitMqConventionalListenerConfiguration : RabbitMqListenerConfiguration
{
    private readonly Func<Type, string?> _senderConvention;

    public RabbitMqConventionalListenerConfiguration(RabbitMqQueue endpoint, RabbitMqTransport transport, Func<Type, string?> senderConvention) : base(endpoint, transport)
    {
        _senderConvention = senderConvention;
    }
    
    /// <summary>
    /// Binds to an exchange with provided name & type
    /// </summary>
    /// <param name="bindingKey"></param>
    /// <param name="arguments"></param>
    /// <returns></returns>
    public RabbitMqListenerConfiguration BindToExchange(
        ExchangeType exchangeType,
        string exchangeName, 
        string? bindingKey = null,
        Dictionary<string, object>? arguments = null)
    {
        var exchange = Transport.Exchanges[exchangeName];
        exchange.ExchangeType = exchangeType;
        if (exchangeType is ExchangeType.Direct)
            exchange.DirectRoutingKey = bindingKey;
        
        add(e=> e.BindExchange(exchangeName, exchangeType == ExchangeType.Headers ? string.Empty : bindingKey, arguments));

        return this;
    }
    
    /// <summary>
    /// Binds to an exchange named with the message type name. 
    /// </summary>
    /// <param name="bindingKey"></param>
    /// <param name="arguments"></param>
    /// <typeparam name="TMessage"></typeparam>
    /// <returns></returns>
    public RabbitMqListenerConfiguration BindToExchange<TMessage>(
        ExchangeType exchangeType,
        string? bindingKey = null,
        Dictionary<string, object>? arguments = null)
    {
        var convention = _senderConvention(typeof(TMessage))!;
        var name = Transport.MaybeCorrectName(convention);
        return BindToExchange(exchangeType, name, bindingKey ?? name, arguments);
    }
}

public class RabbitMqListenerConfiguration : InteroperableListenerConfiguration<RabbitMqListenerConfiguration, RabbitMqQueue, IRabbitMqEnvelopeMapper, RabbitMqEnvelopeMapper>
{
    protected readonly RabbitMqQueue Queue;
    protected readonly RabbitMqTransport Transport;

    public RabbitMqListenerConfiguration(RabbitMqQueue endpoint, RabbitMqTransport transport) : base(endpoint)
    {
        Queue = endpoint;
        Transport = transport;
    }

    public string QueueName => Queue.QueueName;

    /// <summary>
    /// Override the queue declaration to opt into using a quorum queue
    /// or declaring as a stream. Default is a classic queue
    /// </summary>
    /// <param name="queueType"></param>
    /// <returns></returns>
    public RabbitMqListenerConfiguration QueueType(QueueType queueType)
    {
        add(e =>
        {
            e.QueueType = queueType;
        });

        return this;
    }

    /// <summary>
    /// GH-5123. Declare this queue with an <c>x-delivery-limit</c>. Only applies when the queue is a quorum queue
    /// and Wolverine declares it. RabbitMQ 4 drops a quorum queue message on its 21st return to the queue by
    /// default, and every listener restart or reconnect returns the deliveries still in flight, so a durable
    /// listener is usually better off with a higher limit, or -1 for no limit on RabbitMQ 4.
    /// <para>
    /// RabbitMQ refuses to redeclare an existing queue with different arguments, so for a queue that already
    /// exists either delete it first or set the limit with a RabbitMQ policy instead.
    /// </para>
    /// </summary>
    /// <param name="limit">The delivery limit, or -1 for no limit on RabbitMQ 4</param>
    public RabbitMqListenerConfiguration DeliveryLimit(int limit)
    {
        add(e => e.DeliveryLimit = limit);
        return this;
    }

    /// <summary>
    /// GH-6992. Declare this queue with <c>x-single-active-consumer: true</c>, so RabbitMQ delivers its messages to one
    /// consumer at a time. A second node that listens to the queue waits as a standby and takes over only when the
    /// active consumer goes away. Use it on a queue that should only ever have one reader, like an exclusive listener.
    /// Only applies to classic and quorum queues that Wolverine declares.
    /// <para>
    /// RabbitMQ can't add the argument to a queue that already exists, and startup fails with a message that says so.
    /// To migrate an existing queue, stop every node that uses it, let it drain, delete it, and start the nodes with
    /// this option. Any node that only publishes to the queue and declares it needs the same setting.
    /// </para>
    /// </summary>
    public RabbitMqListenerConfiguration SingleActiveConsumer()
    {
        add(e => e.SingleActiveConsumer = true);
        return this;
    }

    /// <summary>
    ///     Add circuit breaker exception handling to this listener
    /// </summary>
    /// <param name="configure"></param>
    /// <returns></returns>
    public RabbitMqListenerConfiguration CircuitBreaker(Action<CircuitBreakerOptions>? configure = null)
    {
        add(e =>
        {
            e.CircuitBreakerOptions = new CircuitBreakerOptions();
            configure?.Invoke(e.CircuitBreakerOptions);
        });

        return this;
    }

    /// <summary>
    ///     Override the Rabbit MQ PreFetchCount value for just this endpoint for how many
    ///     messages can be pre-fetched into memory before being handled
    /// </summary>
    /// <param name="count"></param>
    /// <returns></returns>
    public RabbitMqListenerConfiguration PreFetchCount(ushort count)
    {
        add(e => e.PreFetchCount = count);
        return this;
    }

    /// <summary>
    ///     Override the RabbitMQ client's consumer dispatch concurrency for just this endpoint's
    ///     listening channels. This governs how many deliveries the client hands to the consumer
    ///     at once: at the default of 1, an <c>Inline</c> listener runs strictly one message at a
    ///     time through the handler no matter how MaxDegreeOfParallelism is set. Raising it is the
    ///     per-endpoint alternative to the transport-wide
    ///     <c>ConfigureChannelCreation(o =&gt; o.ConsumerDispatchConcurrency = n)</c>. See GH-3492.
    /// </summary>
    public RabbitMqListenerConfiguration ConsumerDispatchConcurrency(ushort concurrency)
    {
        if (concurrency < 1)
        {
            throw new ArgumentOutOfRangeException(nameof(concurrency), "Must be at least 1");
        }

        add(e => e.ConsumerDispatchConcurrency = concurrency);
        return this;
    }

    /// <summary>
    /// When enabled, listener shutdown waits for prefetched messages in the RabbitMQ client's dispatch
    /// buffer to be delivered before closing the channel, preventing silent redeliveries of
    /// prefetched-but-unprocessed messages. On by default since Wolverine 7.0 (GH-5201), so this only
    /// matters after <see cref="WolverineOptions.RestoreV6Defaults" />.
    ///
    /// Only a hard guarantee at <c>ConsumerDispatchConcurrency</c> of 1 (the default); at higher
    /// concurrency it degrades to best-effort as deliveries and cancel-ok are handled in parallel.
    /// </summary>
    public RabbitMqListenerConfiguration DrainWaitForPrefetch()
    {
        add(e => e.DrainWaitForPrefetch = true);
        return this;
    }

    /// <summary>
    /// GH-5201. Turn off the shutdown wait for prefetched messages that is on by default since Wolverine 7.0, the
    /// 6.x behaviour: the listener cancels its consumer without waiting, and the messages still sitting in the
    /// client's prefetch buffer are redelivered by the broker after the channel closes. Stops faster, at the cost
    /// of those redeliveries.
    /// </summary>
    public RabbitMqListenerConfiguration DoNotDrainWaitForPrefetch()
    {
        add(e => e.DrainWaitForPrefetch = false);
        return this;
    }

    /// <summary>
    /// For durable (inbox-backed) listeners, the maximum number of prefetched deliveries the
    /// consumer coalesces into one batched inbox insert (5ms max accumulation age). 1 reverts
    /// to strict message-at-a-time persistence. Ignored for Buffered/Inline endpoints.
    /// Default 100. See GH-3492.
    /// </summary>
    public RabbitMqListenerConfiguration MaximumMessagesToReceive(int maximum)
    {
        if (maximum < 1)
        {
            throw new ArgumentOutOfRangeException(nameof(maximum), "Must be at least 1");
        }

        add(e => e.MaximumMessagesToReceive = maximum);
        return this;
    }

    /// <summary>
    /// Mark this queue as owned by an external system. Wolverine will not declare (create) the queue
    /// at startup or delete it during <c>resources teardown</c>, even when <c>AutoProvision()</c> is
    /// enabled, and will not set up or tear down its bindings. Use this when the calling identity lacks
    /// the <c>configure</c>/<c>delete</c> permissions for the queue. See https://github.com/JasperFx/wolverine/issues/3064.
    /// </summary>
    public RabbitMqListenerConfiguration ExternallyOwned()
    {
        add(e => e.IsExternallyOwned = true);
        return this;
    }

    /// <summary>
    /// Use a custom interoperability strategy to map Wolverine messages to an upstream
    /// system's protocol
    /// </summary>
    /// <param name="mapper"></param>
    /// <returns></returns>
    public new RabbitMqListenerConfiguration UseInterop(IRabbitMqEnvelopeMapper mapper)
    {
        add(e => e.EnvelopeMapper = mapper);
        return this;
    }

    /// <summary>
    ///     Add MassTransit interoperability to this Rabbit MQ listening endpoint
    /// </summary>
    /// <param name="configure">Optionally configure the JSON serialization on this endpoint</param>
    /// <returns></returns>
    public RabbitMqListenerConfiguration UseMassTransitInterop(Action<IMassTransitInterop>? configure = null)
    {
        add(e =>
        {
            e.UseMassTransitInterop(configure);
        });
        return this;
    }

    /// <summary>
    ///     Add NServiceBus interoperability to this Rabbit MQ listening endpoint
    /// </summary>
    /// <returns></returns>
    public RabbitMqListenerConfiguration UseNServiceBusInterop()
    {
        add(e => e.UseNServiceBusInterop());
        return this;
    }

    /// <summary>
    ///     Create a "time to live" limit for messages in this queue. Sets the Rabbit MQ x-message-ttl argument on a queue
    /// </summary>
    public RabbitMqListenerConfiguration TimeToLive(TimeSpan time)
    {
        add(e => e.TimeToLive(time));
        return this;
    }

    /// <summary>
    ///     Make any customizations to the underlying Rabbit MQ Queue when Wolverine is building the
    ///     queues
    /// </summary>
    /// <param name="configure"></param>
    /// <returns></returns>
    public RabbitMqListenerConfiguration ConfigureQueue(Action<IRabbitMqQueue> configure)
    {
        add(e => configure(e));
        
        return this;
    }

    /// <summary>
    /// Customize the dead letter queueing for this specific endpoint
    /// </summary>
    /// <param name="configure">Optional configuration</param>
    /// <returns></returns>
    public RabbitMqListenerConfiguration DeadLetterQueueing(DeadLetterQueue dlq)
    {
        add(e =>
        {
            e.DeadLetterQueue = dlq.Clone();
        });

        return this;
    }

    /// <summary>
    /// Remove all dead letter queueing declarations from this queue
    /// </summary>
    /// <returns></returns>
    public RabbitMqListenerConfiguration DisableDeadLetterQueueing()
    {
        add(e =>
        {
            e.DeadLetterQueue = null;
        });

        return this;
    }

    /// <summary>
    /// Override the default listener id for this endpoint. This is useful in case of fanout scenarios where multiple consumers are listening to the same queue like with RMQ streams
    /// </summary>
    /// <param name="customListenerId"></param>
    /// <returns></returns>
    public RabbitMqListenerConfiguration WithCustomListenerId(string? customListenerId = null)
    {
        add(e =>
        {
            e.CustomListenerId = customListenerId ?? Guid.NewGuid().ToString();
        });

        return this;
    }
}