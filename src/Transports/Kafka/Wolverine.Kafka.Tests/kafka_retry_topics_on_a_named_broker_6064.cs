using JasperFx.Core;
using Microsoft.Extensions.Hosting;
using Shouldly;
using Wolverine.ErrorHandling;
using Wolverine.Kafka.Internals;
using Wolverine.Tracking;

namespace Wolverine.Kafka.Tests;

/// <summary>
/// GH-6064. A failure on a listener of a named Kafka broker under the retry-topic policy used to be produced through
/// an unnamed transport lookup, so the retry copy went to another broker's cluster. The named broker's retry-tier
/// listeners never saw it, and the source offset was committed anyway, so the message was lost. Both brokers point at
/// the same local Kafka here, so the test tells them apart by which transport's producers did the work: the default
/// broker has no publishers of its own and must never build a producer.
/// </summary>
public class kafka_retry_topics_on_a_named_broker_6064 : IAsyncLifetime
{
    private readonly BrokerName theBrokerName = new("retrynamed");
    private IHost _receiver = null!;
    private IHost _publisher = null!;
    private string _topic = null!;

    private const string NoKafkaHere = "localhost:1";

    public async ValueTask InitializeAsync()
    {
        NamedBrokerRetryState.Reset();
        _topic = $"named-retry-{Guid.NewGuid():N}";

        _receiver = await Host.CreateDefaultBuilder()
            .UseWolverine(opts =>
            {
                // The default broker is registered first and points at a cluster that is not there. Nothing of the
                // application's uses it, so only a retry wrongly produced through it would ever touch it
                opts.UseKafka(NoKafkaHere);

                opts.AddNamedKafkaBroker(theBrokerName, KafkaContainerFixture.ConnectionString).AutoProvision();
                opts.ListenToKafkaTopicOnNamedBroker(theBrokerName, _topic)
                    .ProcessInline()
                    .ConfigureConsumer(x =>
                    {
                        x.GroupId = Guid.NewGuid().ToString();
                        x.AutoOffsetReset = Confluent.Kafka.AutoOffsetReset.Earliest;
                    });

                opts.OnException<NamedBrokerTransientFailure>().MoveToKafkaRetryTopic(1.Seconds(), 2.Seconds());

                opts.Discovery.DisableConventionalDiscovery().IncludeType<NamedBrokerFlakyHandler>();
            }).StartAsync();

        _publisher = await Host.CreateDefaultBuilder()
            .UseWolverine(opts =>
            {
                opts.AddNamedKafkaBroker(theBrokerName, KafkaContainerFixture.ConnectionString).AutoProvision();
                opts.PublishAllMessages().ToKafkaTopicOnNamedBroker(theBrokerName, _topic).SendInline();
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
    public async Task a_failure_on_the_named_broker_is_retried_through_the_named_broker()
    {
        // Fail on the source topic and the first tier, succeed on the second tier
        NamedBrokerRetryState.FailUntilAttempt = 2;

        await _publisher.MessageBus().PublishAsync(new NamedBrokerFlakyMessage("abc"));

        var cutoff = DateTimeOffset.UtcNow.AddSeconds(30);
        while (!NamedBrokerRetryState.Succeeded && DateTimeOffset.UtcNow < cutoff)
        {
            await Task.Delay(150, TestContext.Current.CancellationToken);
        }

        NamedBrokerRetryState.Succeeded.ShouldBeTrue(
            $"The message was not retried through the named broker's retry tiers (attempts: {NamedBrokerRetryState.Attempts})");
        NamedBrokerRetryState.Attempts.ShouldBe(3);

        var transports = _receiver.GetRuntime().Options.Transports;
        var named = transports.GetOrCreate<KafkaTransport>(theBrokerName);
        var defaultBroker = transports.GetOrCreate<KafkaTransport>();

        defaultBroker.ShouldNotBeSameAs(named);
        MoveToKafkaRetryTopicContinuation.ResolveTransport(
                new Envelope { Destination = new Uri($"{theBrokerName.Name}://topic/{_topic}") }, _receiver.GetRuntime())
            .ShouldBeSameAs(named);
    }
}

public record NamedBrokerFlakyMessage(string Id);

public class NamedBrokerTransientFailure : Exception
{
    public NamedBrokerTransientFailure() : base("transient")
    {
    }
}

public static class NamedBrokerRetryState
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

public class NamedBrokerFlakyHandler
{
    public static void Handle(NamedBrokerFlakyMessage message)
    {
        var attempt = NamedBrokerRetryState.NextAttempt();
        if (attempt <= NamedBrokerRetryState.FailUntilAttempt)
        {
            throw new NamedBrokerTransientFailure();
        }

        NamedBrokerRetryState.Succeeded = true;
    }
}
