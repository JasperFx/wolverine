using System.Text;
using RabbitMQ.Client;
using Shouldly;
using Wolverine.RabbitMQ.Internal;
using Wolverine.Transports;
using Xunit;

namespace Wolverine.RabbitMQ.Tests;

public class building_the_dead_letter_copy_that_keeps_the_original_message
{
    private const string Exchange = "incoming-exchange";
    private const string RoutingKey = "incoming-routing-key";

    private readonly Envelope failedEnvelope = new()
    {
        Attempts = 1,
        Destination = new Uri("rabbitmq://queue/incoming")
    };

    public building_the_dead_letter_copy_that_keeps_the_original_message()
    {
        DeadLetterQueueConstants.StampFailureMetadata(failedEnvelope, new InvalidOperationException("boom"));
    }

    private BasicProperties buildCopyOf(BasicProperties received,
        Action<Envelope, IBasicProperties>? configureMessageCopy = null)
    {
        return RabbitMqInteropFriendlyCallback.BuildMessageCopy(received, Exchange, RoutingKey, failedEnvelope,
            configureMessageCopy);
    }

    [Theory]
    [InlineData(DeliveryModes.Persistent, "another-system.message", "message-42")]
    [InlineData(DeliveryModes.Transient, "another-system.message", "message-42")]
    [InlineData(DeliveryModes.Persistent, null, null)]
    public void copy_has_the_received_properties(DeliveryModes deliveryMode, string? type, string? messageId)
    {
        var received = MessageFromAnotherSystem.Properties();
        received.DeliveryMode = deliveryMode;
        received.Type = type;
        received.MessageId = messageId;

        var copy = buildCopyOf(received);

        copy.DeliveryMode.ShouldBe(received.DeliveryMode);
        copy.Type.ShouldBe(received.Type);
        copy.MessageId.ShouldBe(received.MessageId);
        copy.CorrelationId.ShouldBe(received.CorrelationId);
        copy.ContentType.ShouldBe(received.ContentType);
        copy.AppId.ShouldBe(received.AppId);
        copy.Timestamp.ShouldBe(received.Timestamp);
        copy.Priority.ShouldBe(received.Priority);
    }

    public static TheoryData<string, object> ReceivedHeaders => new()
    {
        { "retry-count", 7 },
        { "big-number", 9000000000L },
        { "is-vip", true },
        { "source-system", Encoding.UTF8.GetBytes("another-system") },
        { "x-death", new List<object> { new Dictionary<string, object> { ["queue"] = "retry-queue", ["reason"] = "rejected" } } },
        { "conversation-id", Encoding.UTF8.GetBytes("5d2bd6b4-0c38-4c1e-9a43-7c4f3a3e0f11") },
        { "source", Encoding.UTF8.GetBytes("another-wolverine-application") },
        { "sent-at", Encoding.UTF8.GetBytes("2026-01-01T00:00:00.0000000+00:00") }
    };

    [Theory]
    [MemberData(nameof(ReceivedHeaders))]
    public void copy_has_the_received_header_with_its_value_and_type(string name, object value)
    {
        var received = MessageFromAnotherSystem.Properties();
        received.Headers![name] = value;

        var copy = buildCopyOf(received);

        copy.Headers![name].ShouldBe(value);
    }

    [Fact]
    public void copy_has_no_expiration_and_no_user_id()
    {
        var received = MessageFromAnotherSystem.Properties();
        received.Expiration = "60000";
        received.UserId = "another-system-user";

        var copy = buildCopyOf(received);

        copy.Expiration.ShouldBe(null);
        copy.UserId.ShouldBe(null);
    }

    [Theory]
    [InlineData("exception-type")]
    [InlineData("exception-message")]
    [InlineData("exception-stack")]
    [InlineData("failed-at")]
    [InlineData("original-destination")]
    [InlineData("failure-group")]
    [InlineData("failure-title")]
    public void copy_has_the_diagnostic_header_of_the_failed_envelope_instead_of_the_received_one(string name)
    {
        var received = MessageFromAnotherSystem.Properties();
        received.Headers![name] = Encoding.UTF8.GetBytes("received value");

        var copy = buildCopyOf(received);

        copy.Headers![name].ShouldBe(failedEnvelope.Headers[name]);
    }

    [Fact]
    public void copy_has_the_attempts_of_the_failed_envelope_instead_of_the_received_ones()
    {
        var received = MessageFromAnotherSystem.Properties();
        received.Headers!["attempts"] = Encoding.UTF8.GetBytes("0");

        var copy = buildCopyOf(received);

        copy.Headers!["attempts"].ShouldBe("1");
    }

    [Fact]
    public void copy_has_the_exchange_and_routing_key_the_message_was_received_from()
    {
        var received = MessageFromAnotherSystem.Properties();

        var copy = buildCopyOf(received);

        copy.Headers!["original-exchange"].ShouldBe(Exchange);
        copy.Headers["original-routing-key"].ShouldBe(RoutingKey);
    }

    [Fact]
    public void copy_of_a_message_without_headers_has_the_headers_wolverine_writes()
    {
        var received = MessageFromAnotherSystem.Properties();
        received.Headers = null;

        var copy = buildCopyOf(received);

        copy.Headers!["exception-type"].ShouldBe(failedEnvelope.Headers["exception-type"]);
        copy.Headers["attempts"].ShouldBe("1");
        copy.Headers["original-exchange"].ShouldBe(Exchange);
        copy.Headers["original-routing-key"].ShouldBe(RoutingKey);
    }

    [Fact]
    public void configure_message_copy_gets_the_failed_envelope_and_the_copy_with_the_headers_wolverine_wrote()
    {
        var received = MessageFromAnotherSystem.Properties();
        received.DeliveryMode = DeliveryModes.Transient;

        var copy = buildCopyOf(received, (envelope, messageCopy) =>
        {
            messageCopy.Persistent = true;
            messageCopy.Headers!["x-original-exchange"] = messageCopy.Headers["original-exchange"];
            messageCopy.Headers["seen-attempts"] = envelope.Attempts;
        });

        copy.DeliveryMode.ShouldBe(DeliveryModes.Persistent);
        copy.Headers!["x-original-exchange"].ShouldBe(Exchange);
        copy.Headers["seen-attempts"].ShouldBe(1);
    }
}
