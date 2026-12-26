using System.Collections.Concurrent;
using Azure.Messaging.EventHubs;
using Azure.Messaging.EventHubs.Producer;
using Microsoft.Extensions.Logging.Abstractions;
using NSubstitute;
using Shouldly;
using Wolverine.AzureEventHubs.Internal;
using Wolverine.Transports;
using Wolverine.Transports.Sending;
using Xunit;

namespace Wolverine.AzureEventHubs.Tests;

/// <summary>
/// The batching rules over a faked producer, whose batches hold three events
/// </summary>
public class EventHubSenderProtocolTests
{
    private const int TooLarge = 100;
    private const int Unmappable = 66;

    private readonly RecordingCallback theCallback = new();
    private readonly FakeProducer theProducer = new();
    private readonly AzureEventHub theHub = new AzureEventHubsTransport().Hubs["orders"];
    private readonly EventHubSenderProtocol theProtocol;

    public EventHubSenderProtocolTests()
    {
        var mapper = Substitute.For<IOutgoingMapper<EventData>>();
        mapper.When(x => x.MapEnvelopeToOutgoing(Arg.Any<Envelope>(), Arg.Any<EventData>())).Do(call =>
        {
            var body = call.Arg<Envelope>().Data!;
            if (body[0] == Unmappable) throw new InvalidOperationException("cannot map");
            call.Arg<EventData>().EventBody = new BinaryData(body);
        });

        theProtocol = new EventHubSenderProtocol(theHub, mapper, theProducer, NullLogger.Instance,
            CancellationToken.None);
    }

    private static Envelope envelope(byte number, string? partitionKey = null, string? groupId = null)
    {
        return new Envelope { Data = [number], MessageType = "x", PartitionKey = partitionKey, GroupId = groupId };
    }

    private Task sendAsync(params Envelope[] envelopes)
    {
        return theProtocol.SendBatchAsync(theCallback, new OutgoingMessageBatch(theHub.Uri, envelopes));
    }

    [Fact]
    public async Task unkeyed_messages_share_one_batch_without_a_key()
    {
        await sendAsync(envelope(1), envelope(2), envelope(3));

        theProducer.Sent.ShouldHaveSingleItem();
        theProducer.Sent.Single().Key.ShouldBeNull();
        theProducer.Sent.Single().Numbers.ShouldBe([1, 2, 3]);
        theCallback.Successful.ShouldBe([1, 2, 3]);
        theCallback.Reports.ShouldBe(1);
    }

    [Fact]
    public async Task each_key_gets_its_own_batch_in_order()
    {
        await sendAsync(envelope(1, "a"), envelope(2, "b"), envelope(3, "a"), envelope(4), envelope(5, "b"));

        theProducer.Sent.Count.ShouldBe(3);
        theProducer.NumbersFor("a").ShouldBe([1, 3]);
        theProducer.NumbersFor("b").ShouldBe([2, 5]);
        theProducer.NumbersFor(null).ShouldBe([4]);
        theCallback.Successful.ShouldBe([1, 2, 3, 4, 5]);
    }

    [Fact]
    public async Task the_group_id_wins_over_the_partition_key()
    {
        await sendAsync(envelope(1, "partition", "group"), envelope(2, "partition", ""));

        theProducer.NumbersFor("group").ShouldBe([1]);
        theProducer.NumbersFor("partition").ShouldBe([2]);
    }

    [Fact]
    public async Task a_full_batch_continues_in_another_one()
    {
        await sendAsync(Enumerable.Range(1, 7).Select(i => envelope((byte)i, "a")).ToArray());

        theProducer.Sent.Select(x => x.Numbers.Length).ShouldBe([3, 3, 1]);
        theProducer.NumbersFor("a").ShouldBe([1, 2, 3, 4, 5, 6, 7]);
        theCallback.Successful.Count.ShouldBe(7);
    }

    [Theory]
    [InlineData(0)]
    [InlineData(1)]
    [InlineData(4)]
    public async Task only_the_oversized_message_fails(int position)
    {
        var numbers = new List<byte> { 1, 2, 3, 4 };
        numbers.Insert(position, TooLarge);

        await sendAsync(numbers.Select(x => envelope(x, "a")).ToArray());

        theProducer.NumbersFor("a").ShouldBe([1, 2, 3, 4]);
        theCallback.Successful.ShouldBe([1, 2, 3, 4]);
        var (failed, exception) = theCallback.Failures.ShouldHaveSingleItem();
        failed.ShouldBe([TooLarge]);
        exception.ShouldBeOfType<MessageTooLargeException>().Message.ShouldContain("claim check");
    }

    [Fact]
    public async Task only_the_unmappable_message_is_a_serialization_failure()
    {
        await sendAsync(envelope(1), envelope(Unmappable), envelope(3));

        theCallback.Successful.ShouldBe([1, 3]);
        theCallback.SerializationFailures.ShouldBe([Unmappable]);
        theCallback.Failures.ShouldBeEmpty();
    }

    [Fact]
    public async Task a_failure_stops_its_own_key_and_no_other()
    {
        // The second batch of "a" is refused
        theProducer.FailWhen = sent => sent.Numbers.Contains((byte)5);

        await sendAsync(envelope(1, "a"), envelope(10, "b"), envelope(3, "a"), envelope(4, "a"), envelope(5, "a"),
            envelope(6, "a"), envelope(7, "a"), envelope(8, "a"));

        // Nothing behind the failure went ahead of it, and what was accepted is not sent again
        theProducer.NumbersFor("a").ShouldBe([1, 3, 4]);
        theCallback.Successful.ShouldBe([1, 10, 3, 4]);
        var (failed, exception) = theCallback.Failures.ShouldHaveSingleItem();
        failed.ShouldBe([5, 6, 7, 8]);
        exception.ShouldBeOfType<EventHubsException>();
    }

    [Fact]
    public async Task several_keys_that_fail_alike_are_one_report()
    {
        theProducer.FailWhen = _ => true;

        await sendAsync(envelope(1, "a"), envelope(2, "b"), envelope(3));

        theCallback.Successful.ShouldBeEmpty();
        theCallback.Failures.ShouldHaveSingleItem().Numbers.ShouldBe([1, 2, 3]);
    }

    // A sending failure policy picks its action from the exception, so a key must not be reported with another's
    [Fact]
    public async Task unlike_failures_are_reported_apart()
    {
        theProducer.FailWith = sent => sent.Key switch
        {
            "a" or "c" => new EventHubsException(true, "orders", "down",
                EventHubsException.FailureReason.ServiceCommunicationProblem),
            "b" => new EventHubsException(false, "orders", "full", EventHubsException.FailureReason.QuotaExceeded),
            "d" => new UnauthorizedAccessException("refused"),
            _ => null
        };

        await sendAsync(envelope(1, "a"), envelope(2, "b"), envelope(3, "c"), envelope(4, "d"), envelope(5, "e"));

        theCallback.Successful.ShouldBe([5]);
        theCallback.Failures.Count.ShouldBe(3);

        var failures = theCallback.Failures.ToDictionary(x => x.Numbers[0], x => x);
        failures[1].Numbers.ShouldBe([1, 3]);
        failures[1].Exception.ShouldBeOfType<EventHubsException>().Reason
            .ShouldBe(EventHubsException.FailureReason.ServiceCommunicationProblem);
        failures[2].Numbers.ShouldBe([2]);
        failures[2].Exception.ShouldBeOfType<EventHubsException>().Reason
            .ShouldBe(EventHubsException.FailureReason.QuotaExceeded);
        failures[4].Numbers.ShouldBe([4]);
        failures[4].Exception.ShouldBeOfType<UnauthorizedAccessException>();
    }

    [Fact]
    public async Task many_keys_are_sent_at_once_within_the_limit()
    {
        theProducer.Delay = TimeSpan.FromMilliseconds(50);

        await sendAsync(Enumerable.Range(1, 40).Select(i => envelope((byte)i, "key" + i)).ToArray());

        theCallback.Successful.Count.ShouldBe(40);
        theProducer.MostAtOnce.ShouldBeInRange(2, EventHubSenderProtocol.MaximumParallelKeys);
    }

    [Fact]
    public async Task the_inline_sender_applies_the_same_key_and_size_rules()
    {
        var sender = new InlineEventHubSender(theHub, new EventHubEnvelopeMapper(theHub), theProducer,
            CancellationToken.None);

        await sender.SendAsync(envelope(1, "a"));
        theProducer.NumbersFor("a").ShouldBe([1]);

        await Should.ThrowAsync<MessageTooLargeException>(async () => await sender.SendAsync(envelope(TooLarge)));
        theProducer.Sent.Count.ShouldBe(1);
    }

    [Fact]
    public async Task a_ping_asks_the_service_and_sends_nothing()
    {
        (await theProtocol.PingAsync()).ShouldBeTrue();

        theProducer.PropertiesFailure = new EventHubsException(true, "orders");
        (await theProtocol.PingAsync()).ShouldBeFalse();

        // Refused means reached
        theProducer.PropertiesFailure = new UnauthorizedAccessException();
        (await theProtocol.PingAsync()).ShouldBeTrue();

        theProducer.Sent.ShouldBeEmpty();
    }

    private record SentBatch(string? Key, byte[] Numbers);

    private class FakeProducer : EventHubProducerClient
    {
        private readonly ConcurrentDictionary<EventDataBatch, (string? Key, List<EventData> Events)> _batches = new();
        private int _sending;

        public ConcurrentQueue<SentBatch> Sent { get; } = new();
        public Func<SentBatch, bool> FailWhen { get; set; } = _ => false;
        public Func<SentBatch, Exception?> FailWith { get; set; } = _ => null;
        public TimeSpan Delay { get; set; }
        public int MostAtOnce { get; private set; }
        public Exception? PropertiesFailure { get; set; }

        public IEnumerable<byte> NumbersFor(string? key) => Sent.Where(x => x.Key == key).SelectMany(x => x.Numbers);

        public override ValueTask<EventDataBatch> CreateBatchAsync(CreateBatchOptions options,
            CancellationToken cancellationToken = default)
        {
            var events = new List<EventData>();
            var batch = EventHubsModelFactory.EventDataBatch(1024, events, options,
                data => events.Count < 3 && data.EventBody.ToArray()[0] != TooLarge);
            _batches[batch] = (options.PartitionKey, events);
            return ValueTask.FromResult(batch);
        }

        public override async Task SendAsync(EventDataBatch eventBatch, CancellationToken cancellationToken = default)
        {
            var now = Interlocked.Increment(ref _sending);
            lock (_batches) MostAtOnce = Math.Max(MostAtOnce, now);
            await Task.Delay(Delay, cancellationToken);
            Interlocked.Decrement(ref _sending);

            var (key, events) = _batches[eventBatch];
            var sent = new SentBatch(key, events.Select(x => x.EventBody.ToArray()[0]).ToArray());
            if (FailWhen(sent)) throw new EventHubsException(true, "orders");
            if (FailWith(sent) is { } failure) throw failure;
            Sent.Enqueue(sent);
        }

        public override Task<EventHubProperties> GetEventHubPropertiesAsync(CancellationToken cancellationToken = default)
        {
            return PropertiesFailure == null
                ? Task.FromResult(EventHubsModelFactory.EventHubProperties("orders", DateTimeOffset.UtcNow, ["0"]))
                : Task.FromException<EventHubProperties>(PropertiesFailure);
        }
    }

    private class RecordingCallback : ISenderCallback
    {
        public List<byte> Successful { get; } = [];
        public List<byte> SerializationFailures { get; } = [];
        public List<(byte[] Numbers, Exception? Exception)> Failures { get; } = [];
        public int Reports { get; private set; }

        private static byte[] numbers(OutgoingMessageBatch batch) => batch.Messages.Select(x => x.Data![0]).ToArray();

        public Task MarkSuccessfulAsync(OutgoingMessageBatch outgoing)
        {
            Reports++;
            Successful.AddRange(numbers(outgoing));
            return Task.CompletedTask;
        }

        public Task MarkSerializationFailureAsync(OutgoingMessageBatch outgoing)
        {
            Reports++;
            SerializationFailures.AddRange(numbers(outgoing));
            return Task.CompletedTask;
        }

        public Task MarkProcessingFailureAsync(OutgoingMessageBatch outgoing, Exception? exception)
        {
            Reports++;
            Failures.Add((numbers(outgoing), exception));
            return Task.CompletedTask;
        }

        public Task MarkProcessingFailureAsync(OutgoingMessageBatch outgoing) => throw new NotSupportedException();
        public Task MarkTimedOutAsync(OutgoingMessageBatch outgoing) => throw new NotSupportedException();
        public Task MarkQueueDoesNotExistAsync(OutgoingMessageBatch outgoing) => throw new NotSupportedException();
        public Task MarkSenderIsLatchedAsync(OutgoingMessageBatch outgoing) => throw new NotSupportedException();
    }
}
