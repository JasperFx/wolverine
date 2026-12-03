using Confluent.Kafka;
using JasperFx.Core;
using Microsoft.Extensions.Hosting;
using Shouldly;
using Wolverine.Configuration;
using Wolverine.ErrorHandling;
using Wolverine.Kafka.Internals;
using Wolverine.Tracking;

namespace Wolverine.Kafka.Tests;

/// <summary>
/// GH-6127. Retry tiers were registered for the topics in KafkaTransport.Topics only, so the topics of a
/// ListenToKafkaTopics(...) group got none. The retry continuation still moved a group listener's failure to
/// {topic}.retry.{delay} and committed the source offset, and no listener ever read it again.
/// </summary>
public class retry_tier_sources_of_topic_groups_6127
{
    private static readonly TimeSpan[] Delays = [TimeSpan.FromSeconds(1), TimeSpan.FromSeconds(30)];

    [Fact]
    public void the_topics_of_a_topic_group_get_retry_tiers()
    {
        var transport = new KafkaTransport();
        transport.Topics["solo"].IsListener = true;
        transport.TopicGroups.Add(new KafkaTopicGroup(transport, ["grp-a", "grp-b"], EndpointRole.Application)
        {
            IsListener = true
        });

        transport.RetryTierSourceTopics(Delays).ShouldBe(["solo", "grp-a", "grp-b"], ignoreOrder: true);
    }

    [Fact]
    public void a_topic_listened_to_alone_and_in_a_group_gets_its_tiers_once()
    {
        var transport = new KafkaTransport();
        transport.Topics["orders"].IsListener = true;
        transport.TopicGroups.Add(new KafkaTopicGroup(transport, ["orders", "invoices"], EndpointRole.Application)
        {
            IsListener = true
        });

        transport.RetryTierSourceTopics(Delays).ShouldBe(["orders", "invoices"], ignoreOrder: true);
    }
}

public class kafka_retry_topics_for_topic_groups_6127 : IAsyncLifetime
{
    private IHost _receiver = null!;
    private IHost _publisher = null!;
    private string _topicA = null!;
    private string _topicB = null!;
    private string _dlqTopic = null!;

    public async ValueTask InitializeAsync()
    {
        TopicGroupRetryState.Reset();
        _topicA = $"group-retry-a-{Guid.NewGuid():N}";
        _topicB = $"group-retry-b-{Guid.NewGuid():N}";

        // Per-test DLQ topic, as in kafka_retry_topics: the shared default one collects other suites' dead letters
        _dlqTopic = $"group-retry-dlq-{Guid.NewGuid():N}";

        _receiver = await Host.CreateDefaultBuilder()
            .UseWolverine(opts =>
            {
                opts.UseKafka(KafkaContainerFixture.ConnectionString)
                    .AutoProvision()
                    .DeadLetterQueueTopicName(_dlqTopic);

                opts.ListenToKafkaTopics(_topicA, _topicB)
                    .ProcessInline()
                    .EnableNativeDeadLetterQueue()
                    .ConfigureConsumer(x =>
                    {
                        x.GroupId = Guid.NewGuid().ToString();
                        x.AutoOffsetReset = Dekaf.Consumer.AutoOffsetReset.Earliest;
                    });

                opts.OnException<TopicGroupTransientFailure>().MoveToKafkaRetryTopic(1.Seconds(), 2.Seconds());

                opts.Discovery.DisableConventionalDiscovery().IncludeType<TopicGroupFlakyHandler>();
            }).StartAsync();

        _publisher = await Host.CreateDefaultBuilder()
            .UseWolverine(opts =>
            {
                opts.UseKafka(KafkaContainerFixture.ConnectionString).AutoProvision();
                opts.PublishAllMessages().ToKafkaTopic(_topicA).SendInline();
                opts.Discovery.DisableConventionalDiscovery();
            }).StartAsync();
    }

    public async ValueTask DisposeAsync()
    {
        await _publisher.StopAsync();
        _publisher.Dispose();
        await _receiver.StopAsync();
        _receiver.Dispose();
    }

    [Fact]
    public void each_topic_of_the_group_has_its_tier_listeners()
    {
        var transport = _receiver.GetRuntime().Options.Transports.GetOrCreate<KafkaTransport>();

        foreach (var topic in new[] { _topicA, _topicB })
        {
            foreach (var delay in new[] { 1.Seconds(), 2.Seconds() })
            {
                var tier = transport.Topics[KafkaRetryNaming.RetryTopicName(topic, delay)];
                tier.IsListener.ShouldBeTrue();
                tier.RetryTierDelay.ShouldBe(delay);
                tier.NativeDeadLetterQueueEnabled.ShouldBeTrue();
            }
        }

        // The group's topics are not registered as listeners of their own
        transport.Topics.Where(x => x.TopicName == _topicA || x.TopicName == _topicB).ShouldBeEmpty();
    }

    [Fact]
    public async Task transient_failure_on_a_group_topic_is_retried_via_the_tiers_then_succeeds()
    {
        // Fail on the source topic and the first tier, succeed on the second tier
        TopicGroupRetryState.FailUntilAttempt = 2;

        await _publisher.MessageBus().PublishAsync(new TopicGroupFlakyMessage("abc"));

        await waitUntilAsync(() => TopicGroupRetryState.Succeeded, 30_000);

        TopicGroupRetryState.Attempts.ShouldBe(3); // source + 1s tier + 2s tier
    }

    [Fact]
    public async Task permanent_failure_on_a_group_topic_walks_all_tiers_then_dead_letters()
    {
        TopicGroupRetryState.FailUntilAttempt = 999;

        await _publisher.MessageBus().PublishAsync(new TopicGroupFlakyMessage("perm"));

        await waitUntilAsync(() => TopicGroupRetryState.Attempts >= 3, 30_000);

        using var consumer = new ConsumerBuilder<string, byte[]>(new ConsumerConfig
        {
            BootstrapServers = KafkaContainerFixture.ConnectionString,
            GroupId = Guid.NewGuid().ToString(),
            AutoOffsetReset = AutoOffsetReset.Earliest
        }).Build();
        consumer.Subscribe(_dlqTopic);

        var deadline = DateTime.UtcNow.AddSeconds(15);
        ConsumeResult<string, byte[]>? dlq = null;
        while (DateTime.UtcNow < deadline)
        {
            var result = consumer.Consume(TimeSpan.FromSeconds(1));
            if (result?.Message != null)
            {
                dlq = result;
                break;
            }
        }
        consumer.Close();

        dlq.ShouldNotBeNull("The exhausted message was not moved to the Kafka dead letter queue");
        TopicGroupRetryState.Succeeded.ShouldBeFalse();
        TopicGroupRetryState.Attempts.ShouldBe(3);
    }

    private static async Task waitUntilAsync(Func<bool> condition, int timeoutMs)
    {
        var cutoff = DateTimeOffset.UtcNow.AddMilliseconds(timeoutMs);
        while (DateTimeOffset.UtcNow < cutoff)
        {
            if (condition()) return;
            await Task.Delay(150);
        }

        throw new TimeoutException(
            $"Condition not met within {timeoutMs}ms (attempts so far: {TopicGroupRetryState.Attempts})");
    }
}

public record TopicGroupFlakyMessage(string Id);

public class TopicGroupTransientFailure : Exception
{
    public TopicGroupTransientFailure() : base("transient")
    {
    }
}

public static class TopicGroupRetryState
{
    private static int _attempts;
    public static int FailUntilAttempt;
    public static bool Succeeded;

    public static int Attempts => _attempts;

    public static void Reset()
    {
        _attempts = 0;
        FailUntilAttempt = 0;
        Succeeded = false;
    }

    public static int NextAttempt() => Interlocked.Increment(ref _attempts);
}

public class TopicGroupFlakyHandler
{
    public static void Handle(TopicGroupFlakyMessage message)
    {
        var attempt = TopicGroupRetryState.NextAttempt();
        if (attempt <= TopicGroupRetryState.FailUntilAttempt)
        {
            throw new TopicGroupTransientFailure();
        }

        TopicGroupRetryState.Succeeded = true;
    }
}
