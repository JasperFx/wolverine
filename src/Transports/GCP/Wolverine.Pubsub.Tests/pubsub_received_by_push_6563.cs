using Google.Api.Gax;
using Google.Cloud.PubSub.V1;
using Grpc.Core;
using JasperFx.Resources;
using Microsoft.Extensions.Hosting;
using Microsoft.Extensions.Logging;
using Shouldly;
using Wolverine.Tracking;
using Xunit;

namespace Wolverine.Pubsub.Tests;

/// <summary>
/// GH-6563. A Pub/Sub endpoint whose messages are pushed to the application over HTTP used to be declared with
/// ListenToPubsubTopic(), so AutoProvision() created a pull subscription nothing ever read, the requeue fan-out warning
/// fired, and the push subscription and its dead-letter policy had to be created with a script. ReceivedByPush() declares
/// it: provisioning creates the push subscription, with its dead-letter policy, and no listener is ever started
/// </summary>
public class pubsub_received_by_push_6563
{
    private const string PushUrl = "https://orders.example.com/pubsub/push";

    private static PubsubEndpoint declare(Action<PubsubTopicListenerConfiguration> configure, string topic = "orders6563")
    {
        var options = new WolverineOptions();
        options.UsePubsub("wolverine");
        configure(options.ListenToPubsubTopic(topic));

        return options.Transports.GetOrCreate<PubsubTransport>().Topics[topic];
    }

    [Fact]
    public void declares_a_push_endpoint_that_is_not_a_listener()
    {
        var endpoint = declare(x => x.ReceivedByPush(PushUrl, "orders6563-dlq", 7));

        endpoint.IsListener.ShouldBeFalse();
        endpoint.IsPushReceived.ShouldBeTrue();
        endpoint.Push!.PushEndpoint.ShouldBe(PushUrl);
        endpoint.Push.DeadLetterTopic.ShouldBe("orders6563-dlq");
        endpoint.Push.MaxDeliveryAttempts.ShouldBe(7);
    }

    [Fact]
    public void the_push_endpoint_has_to_be_an_absolute_http_url()
    {
        Should.Throw<ArgumentOutOfRangeException>(() => declare(x => x.ReceivedByPush("/pubsub/push")));
        Should.Throw<ArgumentOutOfRangeException>(() => declare(x => x.ReceivedByPush("ftp://orders.example.com/push")));
    }

    [Fact]
    public void the_delivery_attempts_have_to_be_ones_pubsub_accepts()
    {
        Should.Throw<ArgumentOutOfRangeException>(() => declare(x => x.ReceivedByPush(PushUrl, "orders6563-dlq", 4)));
        Should.Throw<ArgumentOutOfRangeException>(() => declare(x => x.ReceivedByPush(PushUrl, "orders6563-dlq", 101)));

        // Without a dead-letter topic the attempts do not apply
        Should.NotThrow(() => declare(x => x.ReceivedByPush(PushUrl, null, 0)));
    }

    [Fact]
    public void does_not_apply_to_an_existing_subscription()
    {
        var options = new WolverineOptions();
        options.UsePubsub("wolverine");

        Should.Throw<InvalidOperationException>(() =>
            options.ListenToPubsubSubscription("orders6563-sub").ReceivedByPush(PushUrl));
    }

    [Theory]
    [InlineData(DurabilityMode.Solo)]
    [InlineData(DurabilityMode.Balanced)]
    public async Task no_requeue_fan_out_warning_for_a_push_endpoint(DurabilityMode mode)
    {
        var recorder = new RecordingLoggerProvider();

        using var host = await Host.CreateDefaultBuilder()
            .ConfigureLogging(x => x.AddProvider(recorder))
            .UseWolverine(opts =>
            {
                opts.Durability.Mode = mode;
                opts.UsePubsub("wolverine");
                opts.ListenToPubsubTopic("fanout6563push").ReceivedByPush(PushUrl);
                opts.StubAllExternalTransports();
            }).StartAsync(TestContext.Current.CancellationToken);

        await host.StopAsync(TestContext.Current.CancellationToken);

        recorder.Warnings.Where(x => x.Contains("receives the copy again")).ShouldBeEmpty();
    }

    [Fact]
    public async Task auto_provision_creates_the_push_subscription_with_its_dead_letter_policy_and_no_listener()
    {
        var topic = $"push6563-{Guid.NewGuid():N}";
        var deadLetterTopic = $"{topic}-dlq";

        using var host = await Host.CreateDefaultBuilder()
            .UseWolverine(opts =>
            {
                // Solo starts every listener, so this is the mode where a pull listener would show up
                opts.Durability.Mode = DurabilityMode.Solo;
                opts.UsePubsubTesting().AutoProvision();
                opts.ListenToPubsubTopic(topic).ReceivedByPush(PushUrl, deadLetterTopic, 10);
            }).StartAsync(TestContext.Current.CancellationToken);

        var subscriber = await subscriberAsync();
        var subscription = await subscriber.GetSubscriptionAsync(new SubscriptionName("wolverine", topic));

        subscription.PushConfig.PushEndpoint.ShouldBe(PushUrl);
        subscription.DeadLetterPolicy.ShouldNotBeNull();
        subscription.DeadLetterPolicy.DeadLetterTopic.ShouldBe(new TopicName("wolverine", deadLetterTopic).ToString());
        subscription.DeadLetterPolicy.MaxDeliveryAttempts.ShouldBe(10);

        var publisher = await publisherAsync();
        await publisher.GetTopicAsync(new TopicName("wolverine", deadLetterTopic));

        // Nothing pulls from it
        var uri = new Uri($"pubsub://wolverine/{topic}");
        host.GetRuntime().Endpoints.ActiveListeners().Select(x => x.Uri).ShouldNotContain(uri);

        await host.StopAsync(TestContext.Current.CancellationToken);
    }

    [Fact]
    public async Task resources_setup_creates_the_push_subscription_without_auto_provision()
    {
        var topic = $"push6563-{Guid.NewGuid():N}";

        using var host = await Host.CreateDefaultBuilder()
            .UseWolverine(opts =>
            {
                opts.Durability.Mode = DurabilityMode.ServerlessWithOutbox;
                opts.UsePubsubTesting();
                opts.ListenToPubsubTopic(topic).ReceivedByPush(PushUrl);
            }).StartAsync(TestContext.Current.CancellationToken);

        var subscriber = await subscriberAsync();

        // Not provisioned at startup without AutoProvision()
        await Should.ThrowAsync<RpcException>(async () =>
            await subscriber.GetSubscriptionAsync(new SubscriptionName("wolverine", topic)));

        // What `resources setup` does
        await host.SetupResources(TestContext.Current.CancellationToken);

        var subscription = await subscriber.GetSubscriptionAsync(new SubscriptionName("wolverine", topic));
        subscription.PushConfig.PushEndpoint.ShouldBe(PushUrl);

        await host.StopAsync(TestContext.Current.CancellationToken);
    }

    private static Task<SubscriberServiceApiClient> subscriberAsync()
    {
        Environment.SetEnvironmentVariable("PUBSUB_EMULATOR_HOST", TestingExtensions.EmulatorHost);
        return new SubscriberServiceApiClientBuilder { EmulatorDetection = EmulatorDetection.EmulatorOnly }.BuildAsync();
    }

    private static Task<PublisherServiceApiClient> publisherAsync()
    {
        Environment.SetEnvironmentVariable("PUBSUB_EMULATOR_HOST", TestingExtensions.EmulatorHost);
        return new PublisherServiceApiClientBuilder { EmulatorDetection = EmulatorDetection.EmulatorOnly }.BuildAsync();
    }
}
