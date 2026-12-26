using System.Text;
using Shouldly;
using Wolverine;
using Wolverine.Runtime.Serialization;
using Xunit;

namespace CoreTests.Serialization;

public class repeated_wire_strings_are_shared
{
    private static Envelope anEnvelope() => new()
    {
        Id = Guid.NewGuid(),
        ConversationId = Guid.NewGuid(),
        CorrelationId = Guid.NewGuid().ToString(),
        MessageType = "repeated-strings-message",
        Source = "repeated-strings-source",
        ContentType = "application/json",
        Destination = new Uri("tcp://localhost:5678/repeated"),
        ReplyUri = new Uri("tcp://localhost:5679/replies"),
        Data = [1, 2, 3]
    };

    [Fact]
    public void two_envelopes_keep_their_values_and_their_own_ids()
    {
        var first = anEnvelope();
        var second = anEnvelope();

        var one = EnvelopeSerializer.Deserialize(EnvelopeSerializer.Serialize(first));
        var two = EnvelopeSerializer.Deserialize(EnvelopeSerializer.Serialize(second));

        one.MessageType.ShouldBe(first.MessageType);
        one.Source.ShouldBe(first.Source);
        one.ContentType.ShouldBe(first.ContentType);
        one.Destination.ShouldBe(first.Destination);
        one.ReplyUri.ShouldBe(first.ReplyUri);
        one.Id.ShouldBe(first.Id);
        one.ConversationId.ShouldBe(first.ConversationId);
        one.CorrelationId.ShouldBe(first.CorrelationId);

        two.Id.ShouldBe(second.Id);
        two.ConversationId.ShouldBe(second.ConversationId);
        two.CorrelationId.ShouldBe(second.CorrelationId);

        // Other headers can evict an entry between envelopes, depending on the hash seed.
        two.MessageType.ShouldBe(second.MessageType);
        two.Source.ShouldBe(second.Source);
        two.ContentType.ShouldBe(second.ContentType);
        two.Destination.ShouldBe(second.Destination);
        two.ReplyUri.ShouldBe(second.ReplyUri);
    }

    [Fact]
    public void consecutive_reads_share_the_wire_text_and_parsed_uri()
    {
        const string address = "tcp://HOST:5678/repeated";
        using var reader = readerOver(address, address);

        RepeatedWireStrings.ReadUri(reader, out var first, out var text);
        RepeatedWireStrings.ReadUri(reader, out var second, out var repeated);

        text.ShouldBe(address);
        repeated.ShouldBeSameAs(text);
        second.ShouldBeSameAs(first);
        second!.ToString().ShouldBe("tcp://host:5678/repeated");
    }

    [Theory]
    [InlineData(0)]
    [InlineData(1)]
    [InlineData(RepeatedWireStrings.MaximumLength)]
    [InlineData(RepeatedWireStrings.MaximumLength + 1)]
    [InlineData(5000)]
    public void reads_what_binary_reader_reads_at_every_length(int length)
    {
        var text = new string('x', length);
        using var reader = readerOver(text, "next");

        RepeatedWireStrings.ReadString(reader).ShouldBe(text);
        reader.ReadString().ShouldBe("next");
    }

    [Fact]
    public void reads_text_outside_ascii()
    {
        using var reader = readerOver("prenotación-日本-🎫", "next");

        RepeatedWireStrings.ReadString(reader).ShouldBe("prenotación-日本-🎫");
        reader.ReadString().ShouldBe("next");
    }

    [Fact]
    public void stays_correct_with_far_more_values_than_it_can_hold()
    {
        for (var round = 0; round < 2; round++)
        {
            for (var i = 0; i < 5000; i++)
            {
                using var reader = readerOver($"value-{i}");
                RepeatedWireStrings.ReadString(reader).ShouldBe($"value-{i}");
            }
        }
    }

    [Fact]
    public void stays_correct_when_many_threads_read_at_once()
    {
        Parallel.For(0, 200_000, i =>
        {
            var expected = $"tcp://host-{i % 3000}/";
            using var reader = readerOver(expected);
            RepeatedWireStrings.ReadUri(reader, out var uri, out var text);
            text.ShouldBe(expected);
            uri!.ToString().ShouldBe(expected);
            uri.Host.ShouldBe($"host-{i % 3000}");
        });
    }

    [Fact]
    public void a_string_cut_short_fails_as_before()
    {
        var bytes = bytesOf("repeated-strings-message")[..10];
        using var reader = new BinaryReader(new MemoryStream(bytes));

        Should.Throw<EndOfStreamException>(() => RepeatedWireStrings.ReadString(reader));
    }

    [Fact]
    public void text_that_is_not_a_guid_is_consumed_and_refused()
    {
        using var reader = readerOver("not a guid", "next");

        RepeatedWireStrings.TryReadGuid(reader, out _).ShouldBeFalse();
        reader.ReadString().ShouldBe("next");
    }

    [Fact]
    public void a_destination_that_is_not_a_uri_names_the_header_and_the_value()
    {
        using var stream = new MemoryStream();
        using (var writer = new BinaryWriter(stream, Encoding.UTF8, true))
        {
            writer.Write(DateTime.UtcNow.ToBinary());
            writer.Write(1);
            writer.Write(EnvelopeConstants.DestinationKey);
            writer.Write("not a uri");
            writer.Write(0);
        }

        var failure = Should.Throw<InvalidOperationException>(() => EnvelopeSerializer.Deserialize(stream.ToArray()));
        failure.Message.ShouldContain(EnvelopeConstants.DestinationKey);
        failure.Message.ShouldContain("not a uri");
    }

    private static BinaryReader readerOver(params string[] values) => new(new MemoryStream(bytesOf(values)));

    private static byte[] bytesOf(params string[] values)
    {
        using var stream = new MemoryStream();
        using var writer = new BinaryWriter(stream);
        foreach (var value in values) writer.Write(value);
        writer.Flush();
        return stream.ToArray();
    }
}
