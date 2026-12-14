using Google.Cloud.PubSub.V1;

namespace Wolverine.Pubsub;

/// <summary>
///     GH-6563. The push subscription Wolverine provisions for an endpoint declared with
///     <see cref="PubsubTopicListenerConfiguration.ReceivedByPush" />
/// </summary>
/// <param name="PushEndpoint">The absolute URL Pub/Sub pushes to</param>
/// <param name="DeadLetterTopic">The dead-letter topic of the subscription's dead-letter policy, if any</param>
/// <param name="MaxDeliveryAttempts">The deliveries Pub/Sub makes before it dead-letters a message</param>
/// <param name="ConfigurePush">Optional configuration of the rest of the push configuration</param>
internal record PubsubPushSubscription(
    string PushEndpoint,
    string? DeadLetterTopic,
    int MaxDeliveryAttempts,
    Action<PushConfig>? ConfigurePush)
{
    public PushConfig BuildPushConfig()
    {
        var config = new PushConfig { PushEndpoint = PushEndpoint };
        ConfigurePush?.Invoke(config);
        return config;
    }
}
