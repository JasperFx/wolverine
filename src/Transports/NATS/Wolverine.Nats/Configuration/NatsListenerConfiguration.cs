using System.Text.Json;
using NATS.Client.JetStream.Models;
using Wolverine.Configuration;
using Wolverine.Nats.Internal;
using Wolverine.Runtime.Serialization;

namespace Wolverine.Nats.Configuration;

public class NatsListenerConfiguration
    : InteroperableListenerConfiguration<NatsListenerConfiguration, NatsEndpoint, INatsEnvelopeMapper, NatsEnvelopeMapper>
{
    public NatsListenerConfiguration(NatsEndpoint endpoint)
        : base(endpoint) { }

    /// <summary>
    /// Configure this endpoint to receive messages of type T from plain JSON message bodies with no Wolverine
    /// headers, the way a publisher that is not Wolverine usually writes them. Works for core NATS and JetStream.
    /// </summary>
    /// <param name="options">
    /// When supplied, becomes this endpoint's default JSON serialization settings. When omitted, Wolverine's
    /// default System.Text.Json settings apply.
    /// </param>
    /// <typeparam name="T"></typeparam>
    /// <returns></returns>
    public NatsListenerConfiguration ReceiveRawJson<T>(JsonSerializerOptions? options = null)
    {
        return ReceiveRawJson(typeof(T), options);
    }

    /// <summary>
    /// Configure this endpoint to receive messages of the message type from plain JSON message bodies with no
    /// Wolverine headers, the way a publisher that is not Wolverine usually writes them. Works for core NATS and
    /// JetStream.
    /// </summary>
    /// <param name="messageType"></param>
    /// <param name="options">
    /// When supplied, becomes this endpoint's default JSON serialization settings. When omitted, Wolverine's
    /// default System.Text.Json settings apply.
    /// </param>
    /// <returns></returns>
    public NatsListenerConfiguration ReceiveRawJson(Type messageType, JsonSerializerOptions? options = null)
    {
        DefaultIncomingMessage(messageType);

        if (options != null)
        {
            add(e => e.DefaultSerializer = new SystemTextJsonSerializer(options));
        }

        // The parameter order matters: (e, _) would bind to the Action<TEndpoint, TConcreteMapper> customization
        // overload of UseInterop and leave the built in mapper in place. See GH-3407.
        return UseInterop((_, e) => new JsonOnlyMapper(e));
    }

    /// <summary>
    /// GH-6302. Answer requests from clients that are not Wolverine (<c>nats req</c>, nats.ws, NATS.Net's
    /// <c>RequestAsync</c>) with the message of type <typeparamref name="T"/> the handler returns. Such a request
    /// carries a NATS reply subject, but not the <c>reply-requested</c> header naming the response type that
    /// Wolverine needs to send a reply; on this listener, a message with a reply subject and no such header is
    /// handled as if it named <typeparamref name="T"/>. A request that has the header works as it always did.
    /// </summary>
    /// <typeparam name="T">The response message type</typeparam>
    /// <returns></returns>
    public NatsListenerConfiguration RepliesWith<T>()
    {
        return RepliesWith(typeof(T));
    }

    /// <summary>
    /// GH-6302. Answer requests from clients that are not Wolverine (<c>nats req</c>, nats.ws, NATS.Net's
    /// <c>RequestAsync</c>) with the message of the <paramref name="responseType"/> the handler returns. Such a
    /// request carries a NATS reply subject, but not the <c>reply-requested</c> header naming the response type that
    /// Wolverine needs to send a reply; on this listener, a message with a reply subject and no such header is
    /// handled as if it named <paramref name="responseType"/>. A request that has the header works as it always did.
    /// </summary>
    /// <param name="responseType">The response message type</param>
    /// <returns></returns>
    public NatsListenerConfiguration RepliesWith(Type responseType)
    {
        ArgumentNullException.ThrowIfNull(responseType);
        add(e => e.ReplyMessageType = responseType);
        return this;
    }

    /// <summary>
    /// For a Durable JetStream listener: the most consumed messages the subscriber coalesces (for at
    /// most 5ms) into one batched inbox insert instead of one insert per message -- the same knob the
    /// RabbitMQ and Kafka listeners have. 1 reverts to strict message-at-a-time persistence. Ignored
    /// for Buffered/Inline endpoints and for core NATS. Default 100. See GH-4026.
    /// </summary>
    public NatsListenerConfiguration MaximumMessagesToReceive(int maximum)
    {
        if (maximum < 1)
        {
            throw new ArgumentOutOfRangeException(nameof(maximum), "Must be at least 1");
        }

        add(e => e.MaximumMessagesToReceive = maximum);
        return this;
    }

    /// <summary>
    /// Use JetStream for durable messaging
    /// </summary>
    public NatsListenerConfiguration UseJetStream(
        string? streamName = null,
        string? consumerName = null
    )
    {
        // Right away as well, not only with the rest of the endpoint's configuration: endpoint policies such as
        // UseDurableInboxOnAllListeners() run first and ask whether the endpoint supports durable mode, which a
        // NATS endpoint only does with JetStream
        if (_endpoint != null)
        {
            applyJetStream(_endpoint, streamName, consumerName);
        }

        add(endpoint => applyJetStream(endpoint, streamName, consumerName));

        return this;
    }

    private static void applyJetStream(NatsEndpoint endpoint, string? streamName, string? consumerName)
    {
        endpoint.UseJetStream = true;
        endpoint.StreamName = streamName ?? endpoint.Subject.Replace(".", "_").ToUpperInvariant();
        endpoint.ConsumerName = consumerName;
    }

    /// <summary>
    /// GH-4053. Override the JetStream consumer's <c>AckWait</c> for this listener -- how long the server waits
    /// for an unacknowledged delivery before redelivering it. Defaults to the transport-wide
    /// <c>JetStreamDefaults.AckWait</c> (30 seconds).
    ///
    /// <para>
    /// Under <c>ProcessInParallelWithNativeAcks()</c> this is the lease Wolverine renews with <c>AckProgress</c>
    /// for as long as an envelope sits in an execution lane, and the renewal tick is half of it. Shortening it
    /// makes a genuinely dead node's messages come back faster, at the cost of more renewal round trips.
    /// </para>
    /// </summary>
    public NatsListenerConfiguration AckWait(TimeSpan ackWait)
    {
        if (ackWait <= TimeSpan.Zero)
        {
            throw new ArgumentOutOfRangeException(nameof(ackWait), "Must be greater than zero");
        }

        add(e => e.AckWait = ackWait);
        return this;
    }

    /// <summary>
    /// GH-4053. The longest a single delivery may be kept alive by <c>AckProgress</c> renewals under
    /// <c>ProcessInParallelWithNativeAcks()</c>, measured from its receipt. Past this Wolverine stops renewing and
    /// lets JetStream redeliver, so one wedged handler cannot pin a <c>MaxAckPending</c> slot forever.
    /// Default 12 hours.
    /// </summary>
    public NatsListenerConfiguration MaximumAckExtension(TimeSpan maximum)
    {
        add(e => e.MaximumAckExtension = maximum);
        return this;
    }

    /// <summary>
    /// GH-4053. Override the JetStream consumer's <c>MaxAckPending</c> -- the number of deliveries the server
    /// leaves unacknowledged before it stops delivering. This is JetStream's prefetch equivalent.
    ///
    /// <para>
    /// Under <c>ProcessInParallelWithNativeAcks()</c> it defaults to twice the number of lanes that can be busy at
    /// once (the <c>PartitionProcessingByGroupId()</c> slot count, otherwise <c>MaximumParallelMessages()</c>), and
    /// it must cover every one of them: sized lower, the consumer stops delivering while lanes sit idle. Every
    /// other mode leaves the NATS server default of 1,000 alone.
    /// </para>
    /// </summary>
    public NatsListenerConfiguration MaxAckPending(int maximum)
    {
        if (maximum < 1)
        {
            throw new ArgumentOutOfRangeException(nameof(maximum), "Must be at least 1");
        }

        add(e => e.MaxAckPending = maximum);
        return this;
    }

    /// <summary>
    /// Use a queue group for load balancing (Core NATS only)
    /// </summary>
    public NatsListenerConfiguration UseQueueGroup(string queueGroup)
    {
        add(endpoint =>
        {
            endpoint.QueueGroup = queueGroup;
        });

        return this;
    }

    /// <summary>
    /// Configure dead letter queue settings for this NATS listener
    /// </summary>
    public NatsListenerConfiguration ConfigureDeadLetterQueue(
        int maxDeliveryAttempts,
        string? deadLetterSubject = null
    )
    {
        add(endpoint =>
        {
            endpoint.DeadLetterQueueEnabled = true;
            endpoint.DeadLetterSubject = deadLetterSubject;
            endpoint.MaxDeliveryAttempts = maxDeliveryAttempts;
        });

        return this;
    }

    /// <summary>
    /// Disable dead letter queue handling for this listener
    /// </summary>
    public NatsListenerConfiguration DisableDeadLetterQueueing()
    {
        add(endpoint =>
        {
            endpoint.DeadLetterQueueEnabled = false;
        });

        return this;
    }

    /// <summary>
    /// Configure the dead letter subject for failed messages
    /// </summary>
    public NatsListenerConfiguration DeadLetterTo(string deadLetterSubject)
    {
        add(endpoint =>
        {
            endpoint.DeadLetterSubject = deadLetterSubject;
        });

        return this;
    }

    /// <summary>
    /// Override the JetStream consumer's <c>DeliverPolicy</c> for this listener
    /// only — wins over any transport-wide default set via
    /// <c>UseJetStream(d =&gt; d.DeliverPolicy = ...)</c>.
    ///
    /// Use <see cref="ConsumerConfigDeliverPolicy.New"/> to start an
    /// auto-provisioned consumer at "only messages that arrive after this
    /// consumer is created" — the typical answer when standing up a new
    /// listener against an existing stream you don't want to replay from the
    /// beginning. Other useful values include
    /// <see cref="ConsumerConfigDeliverPolicy.Last"/> ("only the latest
    /// message"), <see cref="ConsumerConfigDeliverPolicy.LastPerSubject"/>
    /// (compaction-style: latest per subject filter), and the explicit
    /// <see cref="ConsumerConfigDeliverPolicy.All"/> (the NATS-server default
    /// when nothing is configured — replay every message currently in the
    /// stream). For <see cref="ConsumerConfigDeliverPolicy.ByStartSequence"/>
    /// or <see cref="ConsumerConfigDeliverPolicy.ByStartTime"/> you must
    /// pre-create the consumer outside Wolverine and reference it by name in
    /// <c>UseJetStream(...)</c> — the supplemental
    /// <c>OptStartSeq</c> / <c>OptStartTime</c> properties have no
    /// listener-configuration surface here.
    ///
    /// Only applies to consumers Wolverine itself auto-provisions; if you
    /// reference a pre-created consumer by name via
    /// <c>UseJetStream(streamName, consumerName)</c>, Wolverine keeps that
    /// consumer's existing <c>DeliverPolicy</c> and ignores this override, as
    /// JetStream does not allow changing it on an existing consumer.
    ///
    /// A stream with work-queue retention refuses any consumer that does not
    /// deliver all, so on such a stream only <c>All</c> works.
    /// </summary>
    public NatsListenerConfiguration DeliverFrom(ConsumerConfigDeliverPolicy deliverPolicy)
    {
        add(endpoint =>
        {
            endpoint.DeliverPolicy = deliverPolicy;
        });

        return this;
    }
}
