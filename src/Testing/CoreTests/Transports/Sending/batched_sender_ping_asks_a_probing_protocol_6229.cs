using Microsoft.Extensions.Logging.Abstractions;
using NSubstitute;
using Shouldly;
using Wolverine.Transports;
using Wolverine.Transports.Sending;
using Wolverine.Transports.Tcp;
using Xunit;

namespace CoreTests.Transports.Sending;

/// <summary>
/// GH-6229. The sending circuit's resume probe sent a "ping" envelope through the batched sender's protocol and answered
/// true once the protocol returned, whether or not the broker took it. A protocol that can probe its broker now answers
/// the ping itself, and nothing is sent.
/// </summary>
public class batched_sender_ping_asks_a_probing_protocol_6229
{
    private readonly ISenderCallback theCallback = Substitute.For<ISenderCallback>();

    private BatchedSender senderFor(ISenderProtocol protocol)
    {
        var sender = new BatchedSender(new TcpEndpoint(2256), protocol, CancellationToken.None, NullLogger.Instance);
        sender.RegisterCallback(theCallback);
        return sender;
    }

    [Theory]
    [InlineData(true)]
    [InlineData(false)]
    public async Task the_probe_answers_and_no_batch_is_sent(bool reached)
    {
        var protocol = Substitute.For<ISenderProtocolWithPing>();
        protocol.PingAsync().Returns(reached);

        (await senderFor(protocol).PingAsync()).ShouldBe(reached);

        await protocol.DidNotReceive().SendBatchAsync(Arg.Any<ISenderCallback>(), Arg.Any<OutgoingMessageBatch>());
    }

    [Fact]
    public async Task a_protocol_that_cannot_probe_still_gets_a_ping_batch()
    {
        var protocol = Substitute.For<ISenderProtocol>();

        (await senderFor(protocol).PingAsync()).ShouldBeTrue();

        await protocol.Received(1).SendBatchAsync(theCallback, Arg.Is<OutgoingMessageBatch>(x => x.Messages.Single().IsPing()));
    }
}
