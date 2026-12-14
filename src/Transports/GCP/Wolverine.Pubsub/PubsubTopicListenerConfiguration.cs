using Google.Cloud.PubSub.V1;
using Wolverine.Configuration;
using Wolverine.ErrorHandling;
using Wolverine.Pubsub.Internal;

namespace Wolverine.Pubsub;

public class PubsubTopicListenerConfiguration : InteroperableListenerConfiguration<PubsubTopicListenerConfiguration, PubsubEndpoint, IPubsubEnvelopeMapper, PubsubEnvelopeMapper>
{
    public PubsubTopicListenerConfiguration(PubsubEndpoint endpoint) : base(endpoint)
    {
    }

    /// <summary>
    ///     Add circuit breaker exception handling to this listener
    /// </summary>
    /// <param name="configure"></param>
    /// <returns></returns>
    public PubsubTopicListenerConfiguration CircuitBreaker(Action<CircuitBreakerOptions>? configure = null)
    {
        add(e =>
        {
            e.CircuitBreakerOptions = new CircuitBreakerOptions();

            configure?.Invoke(e.CircuitBreakerOptions);
        });

        return this;
    }

    /// <summary>
    ///     Configure the underlying Google Cloud Platform Pub/Sub topic. This is only applicable when
    ///     Wolverine is creating the topic.
    /// </summary>
    /// <param name="configure"></param>
    /// <returns></returns>
    public PubsubTopicListenerConfiguration ConfigurePubsubTopic(Action<CreateTopicOptions> configure)
    {
        add(e => configure(e.Server.Topic.Options));

        return this;
    }

    /// <summary>
    ///     Configure the underlying Google Cloud Platform Pub/Sub subscription. This is only applicable when
    ///     Wolverine is creating the subscription.
    /// </summary>
    /// <param name="configure"></param>
    /// <returns></returns>
    public PubsubTopicListenerConfiguration ConfigurePubsubSubscription(Action<CreateSubscriptionOptions> configure)
    {
        add(e => configure(e.Server.Subscription.Options));

        return this;
    }

    /// <summary>
    ///     Opt into a separate Google Cloud Platform Pub/Sub subscription for every node, named
    ///     "{subscription}.{node}". Pub/Sub delivers a copy of every message to every subscription, so
    ///     <b>every node receives and handles every message</b>. Only use this for deliberate per-node
    ///     broadcast, like cache invalidation. By default, all nodes share one subscription and each
    ///     message is handled once across the cluster. Ignored for leader-pinned or exclusive listeners.
    /// </summary>
    /// <returns></returns>
    public PubsubTopicListenerConfiguration SubscriptionPerNode()
    {
        add(e => e.IsSubscriptionPerNode = true);

        return this;
    }

    /// <summary>
    ///     GH-5822. Only for <c>ListenToPubsubSubscription()</c>: the topic the existing subscription is attached to,
    ///     which is where a requeue copy of a message received on it is published. Without this, Wolverine reads the
    ///     topic from the subscription at startup, which takes the <c>pubsub.subscriptions.get</c> permission. When
    ///     neither works, a requeue nacks the delivery (Inline) or requeues it in memory (buffered) instead.
    ///     The <see cref="PubsubTransport.IdentifierPrefix" /> is not applied to this name.
    /// </summary>
    /// <param name="topicName">
    ///     The topic id in this broker's project, or a full topic resource name
    ///     (<c>projects/{project}/topics/{topic}</c>) for a topic in another project
    /// </param>
    /// <returns></returns>
    public PubsubTopicListenerConfiguration FromTopic(string topicName)
    {
        ArgumentException.ThrowIfNullOrWhiteSpace(topicName);

        add(e =>
        {
            if (!e.IsExistingSubscription)
            {
                throw new InvalidOperationException(
                    $"FromTopic() only applies to a listener on an existing subscription (ListenToPubsubSubscription()), but {e.Uri} listens to topic '{e.Server.Topic.Name.TopicId}'.");
            }

            e.ExplicitSubscriptionTopic = PubsubEndpoint.ParseTopicName(topicName, e.Transport.ProjectId);
            e.Server.Topic.Name = e.ExplicitSubscriptionTopic;
        });

        return this;
    }

    /// <summary>
    ///     Configure the underlying Google Cloud Platform Pub/Sub subscriber.
    /// </summary>
    /// <param name="configure"></param>
    /// <returns></returns>
    public PubsubTopicListenerConfiguration ConfigureListener(Action<PubsubClientOptions> configure)
    {
        add(e => configure(e.Client));

        return this;
    }

    /// <summary>
    ///     Completely disable all Google Cloud Platform Pub/Sub dead lettering for just this endpoint
    /// </summary>
    /// <returns></returns>
    public PubsubTopicListenerConfiguration DisableDeadLettering()
    {
        add(e =>
        {
            e.DeadLetterName = null;
            e.Server.Subscription.Options.DeadLetterPolicy = null;
        });

        return this;
    }

    /// <summary>
    ///     Customize the dead lettering for just this endpoint
    /// </summary>
    /// <param name="deadLetterName"></param>
    /// <param name="configure">Optionally configure properties of the dead letter itself</param>
    /// <returns></returns>
    /// <exception cref="ArgumentNullException"></exception>
    public PubsubTopicListenerConfiguration ConfigureDeadLettering(
        string deadLetterName,
        Action<PubsubEndpoint>? configure = null
    )
    {
        add(e =>
        {
            e.DeadLetterName = deadLetterName;

            if (configure is not null)
            {
                e.ConfigureDeadLetter(configure);
            }
        });

        return this;
    }
    /// <summary>
    ///     GH-6563. Messages from this topic are pushed to the application over HTTP by a Pub/Sub push subscription, read
    ///     by Wolverine.HTTP's push receiver (<c>MapPubsubPushReceiver()</c> in WolverineFx.Pubsub.Http), rather than
    ///     pulled by a listener. Wolverine starts no listener for this endpoint, in any durability mode, and when it
    ///     provisions the endpoint -- <c>AutoProvision()</c> or <c>resources setup</c> -- it creates the push subscription
    ///     instead of a pull subscription: pushing to <paramref name="pushEndpoint" />, with a dead-letter policy when
    ///     <paramref name="deadLetterTopic" /> is given. The subscription keeps the name a listener would use, so the push
    ///     receiver finds this endpoint by it
    /// </summary>
    /// <param name="pushEndpoint">
    ///     The absolute, public URL Pub/Sub pushes to, the push receiver's route on your deployed application, like
    ///     <c>https://orders-abc123-uc.a.run.app/pubsub/push</c>. Wolverine cannot work it out from the route mapping,
    ///     because only the deployment knows the public host name
    /// </param>
    /// <param name="deadLetterTopic">
    ///     Optional. The topic Pub/Sub moves a message to after <paramref name="maxDeliveryAttempts" /> failed deliveries.
    ///     Wolverine creates the topic too. A dead-letter policy is also what makes Pub/Sub tell the push receiver which
    ///     delivery attempt a message is, so set one whenever Wolverine's error policies count attempts. Pub/Sub's own
    ///     service account needs permission to publish to this topic and to subscribe to this subscription, which
    ///     Wolverine does not grant
    /// </param>
    /// <param name="maxDeliveryAttempts">
    ///     With <paramref name="deadLetterTopic" />, how many deliveries Pub/Sub makes before it dead-letters a message,
    ///     between 5 and 100. Make it larger than the attempts your Wolverine error policies use
    /// </param>
    /// <param name="configure">
    ///     Optional. Configure the rest of the push configuration, like the OIDC token Pub/Sub attaches for your
    ///     authorization policy to validate (<see cref="PushConfig.OidcToken" />)
    /// </param>
    public PubsubTopicListenerConfiguration ReceivedByPush(string pushEndpoint, string? deadLetterTopic = null,
        int maxDeliveryAttempts = 5, Action<PushConfig>? configure = null)
    {
        ArgumentException.ThrowIfNullOrWhiteSpace(pushEndpoint);

        if (!Uri.TryCreate(pushEndpoint, UriKind.Absolute, out var url) ||
            (url.Scheme != Uri.UriSchemeHttps && url.Scheme != Uri.UriSchemeHttp))
        {
            throw new ArgumentOutOfRangeException(nameof(pushEndpoint), pushEndpoint,
                "The push endpoint has to be the absolute http or https URL that Pub/Sub pushes to");
        }

        if (deadLetterTopic != null && maxDeliveryAttempts is < 5 or > 100)
        {
            throw new ArgumentOutOfRangeException(nameof(maxDeliveryAttempts), maxDeliveryAttempts,
                "Pub/Sub only accepts between 5 and 100 delivery attempts for a dead-letter policy");
        }

        var endpoint = _endpoint ?? throw new InvalidOperationException("There is no endpoint to configure");
        if (endpoint.IsExistingSubscription)
        {
            throw new InvalidOperationException(
                $"ReceivedByPush() declares the push subscription Wolverine provisions for topic '{endpoint.Server.Topic.Name.TopicId}', so it does not apply to an existing subscription ({endpoint.Uri}).");
        }

        if (deadLetterTopic != null && !PubsubTransport.NameRegex.IsMatch(deadLetterTopic) &&
            !(TopicName.TryParse(deadLetterTopic, out var parsed) && parsed.Type == TopicName.ResourceNameType.ProjectTopic))
        {
            throw new WolverinePubsubInvalidEndpointNameException(deadLetterTopic);
        }

        // Right away, for whatever reads the endpoint before it compiles, and again when it compiles, after the
        // listener configuration's own delayed IsListener = true
        endpoint.Push = new PubsubPushSubscription(pushEndpoint, deadLetterTopic, maxDeliveryAttempts, configure);
        endpoint.IsListener = false;
        add(e => e.IsListener = false);

        return this;
    }
}
