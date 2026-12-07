using Dekaf.Errors;
using Dekaf.Protocol;
using Shouldly;
using Wolverine.Configuration;
using Wolverine.Kafka.Internals;

namespace Wolverine.Kafka.Tests;

/// <summary>
/// GH-6128. A Dekaf consumer stops fetching for good on an authentication or authorization failure, or on another
/// non-retriable error, and every later consume throws again. The listener now asks its listening agent to rebuild it
/// with a new consumer, waiting longer after each rebuild that did not help.
/// </summary>
public class kafka_consumer_rebuild_6128
{
    [Fact]
    public void a_non_retriable_kafka_error_ends_the_consumer()
    {
        // GH-6227: one that is not an error Dekaf delivers for a single partition, as TopicAuthorizationFailed is
        var error = new KafkaException(ErrorCode.GroupAuthorizationFailed, "not allowed");
        error.IsRetriable.ShouldBeFalse();

        KafkaListener.IsConsumerEnded(error).ShouldBeTrue();
    }

    [Fact]
    public void a_retriable_kafka_error_does_not()
    {
        var error = new KafkaException(ErrorCode.NotLeaderOrFollower, "leader moved");
        error.IsRetriable.ShouldBeTrue();

        KafkaListener.IsConsumerEnded(error).ShouldBeFalse();
    }

    [Fact]
    public void the_kafka_error_inside_another_exception_decides()
    {
        var wrapped = new InvalidOperationException("consume failed",
            new KafkaException(ErrorCode.GroupAuthorizationFailed, "not allowed"));

        KafkaListener.IsConsumerEnded(wrapped).ShouldBeTrue();
    }

    [Fact]
    public void an_error_that_is_not_kafka_s_does_not_end_the_consumer()
    {
        KafkaListener.IsConsumerEnded(new TimeoutException()).ShouldBeFalse();
        KafkaListener.IsConsumerEnded(new InvalidOperationException("boom")).ShouldBeFalse();
    }

    [Fact]
    public void each_rebuild_that_did_not_help_waits_longer_up_to_two_minutes()
    {
        var topic = new KafkaTopic(new KafkaTransport(), "orders", EndpointRole.Application);

        Enumerable.Range(0, 7).Select(_ => topic.NextConsumerRebuildDelay().TotalSeconds)
            .ShouldBe([5, 10, 20, 40, 80, 120, 120]);
    }

    [Fact]
    public void a_consumer_that_works_starts_the_next_rebuild_from_the_shortest_delay()
    {
        var topic = new KafkaTopic(new KafkaTransport(), "orders", EndpointRole.Application);
        topic.NextConsumerRebuildDelay();
        topic.NextConsumerRebuildDelay();

        topic.ConsumerProvedHealthy();

        topic.NextConsumerRebuildDelay().ShouldBe(KafkaTopic.FirstConsumerRebuildDelay);
    }
}
