using JasperFx.Core;
using Microsoft.Extensions.Hosting;
using Shouldly;
using Wolverine.ErrorHandling;
using Wolverine.Kafka.Internals;
using Wolverine.Runtime.Handlers;
using Wolverine.Tracking;

namespace Wolverine.Kafka.Tests;

/// <summary>
/// GH-6169. A retry tier ({topic}.retry.{delay}) is an endpoint of its own, registered when the Kafka transport connects,
/// after the handler chains were bound to the endpoints their handlers are sticky to. Nothing bound the source
/// listener's sticky handlers to its tiers, so a message moved to a tier was dead lettered there when every handler of
/// its type is sticky, or relayed to another handler type's local queue when one is not.
/// </summary>
public class kafka_retry_tiers_run_sticky_handlers_6169 : IAsyncLifetime
{
    private static readonly TimeSpan Delay = 1.Seconds();

    private IHost _receiver = null!;
    private IHost _publisher = null!;
    private string _topicA = null!;
    private string _topicB = null!;
    private string _groupTopic = null!;

    public async ValueTask InitializeAsync()
    {
        StickyRetryState.Reset();
        _topicA = $"sticky-retry-a-{Guid.NewGuid():N}";
        _topicB = $"sticky-retry-b-{Guid.NewGuid():N}";
        _groupTopic = $"sticky-retry-group-{Guid.NewGuid():N}";

        _receiver = await Host.CreateDefaultBuilder()
            .UseWolverine(opts =>
            {
                opts.UseKafka(KafkaContainerFixture.ConnectionString)
                    .AutoProvision()
                    .DeadLetterQueueTopicName($"sticky-retry-dlq-{Guid.NewGuid():N}");

                opts.OnException<StickyRetryFailure>().MoveToKafkaRetryTopic(Delay);

                opts.ListenToKafkaTopic(_topicA)
                    .ProcessInline()
                    .EnableNativeDeadLetterQueue()
                    .ConfigureConsumer(earliest)
                    .AddStickyHandler(typeof(StickyInvoiceAHandler))
                    .AddStickyHandler(typeof(StickyPaymentAHandler));

                opts.ListenToKafkaTopic(_topicB)
                    .ProcessInline()
                    .ConfigureConsumer(earliest)
                    .AddStickyHandler(typeof(StickyInvoiceBHandler));

                // Since GH-6127 a topic group's topics get retry tiers too
                opts.ListenToKafkaTopics(_groupTopic)
                    .ProcessInline()
                    .ConfigureConsumer(earliest)
                    .AddStickyHandler(typeof(StickyShipmentGroupHandler));

                opts.Discovery.DisableConventionalDiscovery()
                    .IncludeType<StickyInvoiceAHandler>()
                    .IncludeType<StickyInvoiceBHandler>()
                    .IncludeType<StickyPaymentAHandler>()
                    .IncludeType<StickyPaymentGeneralHandler>()
                    .IncludeType<StickyShipmentGroupHandler>()
                    .IncludeType<StickyShipmentOtherHandler>();
            }).StartAsync();

        _publisher = await Host.CreateDefaultBuilder()
            .UseWolverine(opts =>
            {
                opts.UseKafka(KafkaContainerFixture.ConnectionString).AutoProvision();
                opts.PublishMessage<StickyInvoice>().ToKafkaTopic(_topicA).SendInline();
                opts.PublishMessage<StickyPayment>().ToKafkaTopic(_topicA).SendInline();
                opts.PublishMessage<StickyShipment>().ToKafkaTopic(_groupTopic).SendInline();
                opts.Discovery.DisableConventionalDiscovery();
            }).StartAsync();
    }

    private static void earliest(KafkaConsumerOptions x)
    {
        x.GroupId = Guid.NewGuid().ToString();
        x.AutoOffsetReset = Dekaf.Consumer.AutoOffsetReset.Earliest;
    }

    public async ValueTask DisposeAsync()
    {
        await _publisher.StopAsync();
        _publisher.Dispose();
        await _receiver.StopAsync();
        _receiver.Dispose();
    }

    private Type handlerTypeAt(Type messageType, string sourceTopic)
    {
        var runtime = _receiver.GetRuntime();
        var transport = runtime.Options.Transports.GetOrCreate<KafkaTransport>();
        var tier = transport.Topics[KafkaRetryNaming.RetryTopicName(sourceTopic, Delay)];

        return StickyRetryState.HandlerTypeRunBy(runtime.Handlers.HandlerFor(messageType, tier));
    }

    [Fact]
    public void the_tier_runs_the_sticky_handler_when_every_handler_type_is_sticky()
    {
        // Was NoHandlerForEndpointException, so the message was dead lettered on its first tier
        handlerTypeAt(typeof(StickyInvoice), _topicA).ShouldBe(typeof(StickyInvoiceAHandler));
        handlerTypeAt(typeof(StickyInvoice), _topicB).ShouldBe(typeof(StickyInvoiceBHandler));
    }

    [Fact]
    public void the_tier_runs_the_sticky_handler_next_to_an_unsticky_handler_type()
    {
        // Was a FanoutMessageHandler relaying to StickyPaymentGeneralHandler's local queue
        handlerTypeAt(typeof(StickyPayment), _topicA).ShouldBe(typeof(StickyPaymentAHandler));
    }

    [Fact]
    public void the_tier_of_a_topic_group_runs_the_groups_sticky_handler()
    {
        handlerTypeAt(typeof(StickyShipment), _groupTopic).ShouldBe(typeof(StickyShipmentGroupHandler));
    }

    [Fact]
    public async Task a_failing_sticky_handler_is_retried_on_the_tier_when_every_handler_type_is_sticky()
    {
        StickyRetryState.FailUntilAttempt = 1;

        await _publisher.MessageBus().PublishAsync(new StickyInvoice("inv-1"));

        await StickyRetryState.WaitUntilAsync(() => StickyRetryState.InvoiceASucceeded, 30.Seconds());

        StickyRetryState.InvoiceAAttempts.ShouldBe(2); // source + 1s tier
        StickyRetryState.InvoiceBAttempts.ShouldBe(0);
    }

    [Fact]
    public async Task a_failing_sticky_handler_is_retried_on_the_tier_and_the_unsticky_handler_never_runs()
    {
        StickyRetryState.FailUntilAttempt = 1;

        await _publisher.MessageBus().PublishAsync(new StickyPayment("pay-1"));

        await StickyRetryState.WaitUntilAsync(() => StickyRetryState.PaymentASucceeded, 30.Seconds());

        StickyRetryState.PaymentAAttempts.ShouldBe(2); // source + 1s tier
        StickyRetryState.PaymentGeneralAttempts.ShouldBe(0);
    }

    [Fact]
    public async Task a_failing_sticky_handler_of_a_topic_group_is_retried_on_the_tier()
    {
        StickyRetryState.FailUntilAttempt = 1;

        await _publisher.MessageBus().PublishAsync(new StickyShipment("ship-1"));

        await StickyRetryState.WaitUntilAsync(() => StickyRetryState.ShipmentGroupSucceeded, 30.Seconds());

        StickyRetryState.ShipmentGroupAttempts.ShouldBe(2); // source + 1s tier
        StickyRetryState.ShipmentOtherAttempts.ShouldBe(0);
    }
}

public class kafka_retry_tiers_refuse_listeners_with_different_sticky_handlers_6169
{
    [Fact]
    public async Task a_topic_read_by_two_listeners_with_different_sticky_handlers_is_refused()
    {
        var topic = $"sticky-retry-shared-{Guid.NewGuid():N}";
        var other = $"sticky-retry-other-{Guid.NewGuid():N}";

        var ex = await Should.ThrowAsync<InvalidOperationException>(async () =>
        {
            using var host = await Host.CreateDefaultBuilder()
                .UseWolverine(opts =>
                {
                    opts.UseKafka(KafkaContainerFixture.ConnectionString).AutoProvision();

                    opts.OnException<StickyRetryFailure>().MoveToKafkaRetryTopic(1.Seconds());

                    opts.ListenToKafkaTopic(topic).AddStickyHandler(typeof(StickyInvoiceAHandler));
                    opts.ListenToKafkaTopics(topic, other).AddStickyHandler(typeof(StickyInvoiceBHandler));

                    opts.Discovery.DisableConventionalDiscovery()
                        .IncludeType<StickyInvoiceAHandler>()
                        .IncludeType<StickyInvoiceBHandler>();
                }).StartAsync();
        });

        ex.Message.ShouldContain($"Kafka topic '{topic}' is read by listeners");
        ex.Message.ShouldContain(KafkaRetryNaming.RetryTopicName(topic, 1.Seconds()));
    }

    [Fact]
    public async Task a_topic_read_by_two_listeners_with_the_same_sticky_handlers_is_accepted()
    {
        var topic = $"sticky-retry-shared-{Guid.NewGuid():N}";
        var other = $"sticky-retry-other-{Guid.NewGuid():N}";

        using var host = await Host.CreateDefaultBuilder()
            .UseWolverine(opts =>
            {
                opts.UseKafka(KafkaContainerFixture.ConnectionString).AutoProvision();

                opts.OnException<StickyRetryFailure>().MoveToKafkaRetryTopic(1.Seconds());

                opts.ListenToKafkaTopic(topic).AddStickyHandler(typeof(StickyInvoiceAHandler));
                opts.ListenToKafkaTopics(topic, other).AddStickyHandler(typeof(StickyInvoiceAHandler));

                opts.Discovery.DisableConventionalDiscovery()
                    .IncludeType<StickyInvoiceAHandler>()
                    .IncludeType<StickyInvoiceBHandler>();
            }).StartAsync(TestContext.Current.CancellationToken);

        var runtime = host.GetRuntime();
        var tier = runtime.Options.Transports.GetOrCreate<KafkaTransport>()
            .Topics[KafkaRetryNaming.RetryTopicName(topic, 1.Seconds())];

        StickyRetryState.HandlerTypeRunBy(runtime.Handlers.HandlerFor(typeof(StickyInvoice), tier))
            .ShouldBe(typeof(StickyInvoiceAHandler));
    }
}

public record StickyInvoice(string Id);

public record StickyPayment(string Id);

public record StickyShipment(string Id);

public class StickyRetryFailure : Exception
{
    public StickyRetryFailure() : base("transient")
    {
    }
}

public class StickyInvoiceAHandler
{
    public void Handle(StickyInvoice message)
    {
        StickyRetryState.Attempt(ref StickyRetryState.InvoiceAAttempts);
        StickyRetryState.InvoiceASucceeded = true;
    }
}

public class StickyInvoiceBHandler
{
    public void Handle(StickyInvoice message) => StickyRetryState.Attempt(ref StickyRetryState.InvoiceBAttempts);
}

public class StickyPaymentAHandler
{
    public void Handle(StickyPayment message)
    {
        StickyRetryState.Attempt(ref StickyRetryState.PaymentAAttempts);
        StickyRetryState.PaymentASucceeded = true;
    }
}

public class StickyPaymentGeneralHandler
{
    public void Handle(StickyPayment message) => Interlocked.Increment(ref StickyRetryState.PaymentGeneralAttempts);
}

public class StickyShipmentGroupHandler
{
    public void Handle(StickyShipment message)
    {
        StickyRetryState.Attempt(ref StickyRetryState.ShipmentGroupAttempts);
        StickyRetryState.ShipmentGroupSucceeded = true;
    }
}

public class StickyShipmentOtherHandler
{
    public void Handle(StickyShipment message) => Interlocked.Increment(ref StickyRetryState.ShipmentOtherAttempts);
}

public static class StickyRetryState
{
    public static int FailUntilAttempt;

    public static int InvoiceAAttempts;
    public static int InvoiceBAttempts;
    public static int PaymentAAttempts;
    public static int PaymentGeneralAttempts;
    public static int ShipmentGroupAttempts;
    public static int ShipmentOtherAttempts;

    public static volatile bool InvoiceASucceeded;
    public static volatile bool PaymentASucceeded;
    public static volatile bool ShipmentGroupSucceeded;

    public static void Reset()
    {
        FailUntilAttempt = 0;
        InvoiceAAttempts = InvoiceBAttempts = PaymentAAttempts = PaymentGeneralAttempts = 0;
        ShipmentGroupAttempts = ShipmentOtherAttempts = 0;
        InvoiceASucceeded = PaymentASucceeded = ShipmentGroupSucceeded = false;
    }

    // The handler type a handler resolved for an endpoint runs. A relay to other handler types' local queues
    // (GH-5137) carries the message type's first chain, so it is refused here rather than read through
    public static Type HandlerTypeRunBy(IMessageHandler? handler)
    {
        var messageHandler = handler.ShouldBeAssignableTo<MessageHandler>()!;
        messageHandler.GetType().Name.ShouldNotStartWith("FanoutMessageHandler");
        return messageHandler.Chain!.Handlers.Single().HandlerType;
    }

    // Counts the attempt and fails it while it is at or below FailUntilAttempt
    public static void Attempt(ref int attempts)
    {
        if (Interlocked.Increment(ref attempts) <= FailUntilAttempt)
        {
            throw new StickyRetryFailure();
        }
    }

    public static async Task WaitUntilAsync(Func<bool> condition, TimeSpan timeout)
    {
        var cutoff = DateTimeOffset.UtcNow.Add(timeout);
        while (DateTimeOffset.UtcNow < cutoff)
        {
            if (condition()) return;
            await Task.Delay(150);
        }

        throw new TimeoutException($"Condition not met within {timeout}");
    }
}
