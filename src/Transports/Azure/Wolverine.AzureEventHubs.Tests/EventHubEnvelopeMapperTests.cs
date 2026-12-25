using System.Text;
using Azure.Messaging.EventHubs;
using Shouldly;
using Wolverine.AzureEventHubs.Internal;
using Xunit;

namespace Wolverine.AzureEventHubs.Tests;

public class EventHubEnvelopeMapperTests
{
    private readonly EventHubEnvelopeMapper theMapper = new(new AzureEventHubsTransport().Hubs["orders"]);

    private Envelope roundTrip(Envelope envelope, Action<EventData>? alter = null)
    {
        var data = new EventData();
        theMapper.MapEnvelopeToOutgoing(envelope, data);
        alter?.Invoke(data);

        var received = new Envelope();
        theMapper.MapIncomingToEnvelope(received, data);
        return received;
    }

    [Fact]
    public void round_trips_an_envelope()
    {
        var original = new Envelope
        {
            Id = Guid.NewGuid(), Data = [1, 2, 3], MessageType = "order-placed", ContentType = "application/json",
            CorrelationId = "abc", ConversationId = Guid.NewGuid(), TenantId = "blue", Source = "orders", Attempts = 2,
            SentAt = DateTimeOffset.UtcNow, ScheduledTime = DateTimeOffset.UtcNow.AddHours(1),
            ReplyUri = new Uri("tcp://localhost:5000"), DeduplicationId = "once"
        };
        original.Headers["color"] = "green";

        var received = roundTrip(original);

        received.Id.ShouldBe(original.Id);
        received.Data.ShouldBe(original.Data);
        received.MessageType.ShouldBe(original.MessageType);
        received.ContentType.ShouldBe(original.ContentType);
        received.CorrelationId.ShouldBe(original.CorrelationId);
        received.ConversationId.ShouldBe(original.ConversationId);
        received.TenantId.ShouldBe(original.TenantId);
        received.Source.ShouldBe(original.Source);
        received.Attempts.ShouldBe(original.Attempts);
        received.SentAt.ShouldBe(original.SentAt);
        received.ScheduledTime.ShouldBe(original.ScheduledTime);
        received.ReplyUri.ShouldBe(original.ReplyUri);
        received.DeduplicationId.ShouldBe(original.DeduplicationId);
        received.Headers["color"].ShouldBe("green");
    }

    [Fact]
    public void an_envelope_with_only_the_required_values_maps()
    {
        var received = roundTrip(new Envelope { Data = [1], MessageType = "order-placed" });

        received.CorrelationId.ShouldBeNull();
        received.TenantId.ShouldBeNull();
    }

    // C15: Kafka headers arrive over AMQP as untyped bytes
    [Fact]
    public void reads_headers_written_by_a_kafka_client()
    {
        var received = roundTrip(new Envelope { Data = [1], MessageType = "replaced" }, data =>
        {
            data.Properties[EnvelopeConstants.MessageTypeKey] = Encoding.UTF8.GetBytes("from-kafka");
            data.Properties["color"] = Encoding.UTF8.GetBytes("grün");
        });

        received.MessageType.ShouldBe("from-kafka");
        received.Headers["color"].ShouldBe("grün");
    }

    [Fact]
    public void reads_typed_properties_as_invariant_text()
    {
        var received = roundTrip(new Envelope { Data = [1], MessageType = "x" }, data =>
        {
            data.Properties["ratio"] = 1.5;
            data.Properties["nothing"] = null!;
        });

        received.Headers["ratio"].ShouldBe("1.5");
        received.Headers["nothing"].ShouldBeNull();
    }
}
