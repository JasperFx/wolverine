using Amazon.SQS;
using Amazon.SQS.Model;
using Microsoft.Extensions.Logging.Abstractions;
using NSubstitute;
using NSubstitute.ExceptionExtensions;
using Shouldly;
using Wolverine.AmazonSqs.Internal;
using Wolverine.Configuration;
using Wolverine.Runtime;
using Wolverine.Transports;

namespace Wolverine.AmazonSqs.Tests.Internal;

/// <summary>
/// GH-6852. On an Inline or NativeAck endpoint SQS holds the original until the envelope is settled, and
/// MoveToErrorQueue settles it -- deletes the original -- as soon as MoveToErrorsAsync returns. The dead-letter copy
/// used to go to a fire-and-forget retry block, which discarded a copy too large for SQS and kept retrying a failing
/// send in the background, so the original was deleted while its copy was never sent and the message was lost.
/// The copy is now sent before MoveToErrorsAsync returns, and when it cannot be sent MoveToErrorsAsync throws
/// <see cref="DeadLetterMoveFailedException" />, which leaves the original on SQS.
/// </summary>
public class sqs_dead_letter_move_keeps_the_original_6852 : IAsyncDisposable
{
    private const string DeadLetterQueue = "gh6852-dlq";

    private readonly IAmazonSQS theClient = Substitute.For<IAmazonSQS>();
    private readonly AmazonSqsTransport theTransport = new();
    private readonly List<SendMessageRequest> theSentCopies = new();
    private SqsListener? theListener;

    private async Task<SqsListener> buildListenerAsync(EndpointMode mode)
    {
        theTransport.Client = theClient;

        theClient.CreateQueueAsync(Arg.Any<CreateQueueRequest>(), Arg.Any<CancellationToken>())
            .Returns(x => new CreateQueueResponse
                { QueueUrl = $"http://localhost:4566/000000000000/{x.Arg<CreateQueueRequest>().QueueName}" });

        var queue = theTransport.Queues["gh6852"];
        queue.DeadLetterQueueName = DeadLetterQueue;
        queue.Mode = mode;
        await queue.SetupAsync(theClient);

        // One-at-a-time deletes go straight at IAmazonSQS.DeleteMessageAsync, so a delete is observable
        queue.DeleteMessageBatchSize = 1;

        await theTransport.Queues[DeadLetterQueue].SetupAsync(theClient);

        var runtime = Substitute.For<IWolverineRuntime>();
        runtime.LoggerFactory.Returns(NullLoggerFactory.Instance);
        runtime.DurabilitySettings.Returns(new DurabilitySettings());

        theListener = new SqsListener(runtime, queue, theTransport, Substitute.For<IReceiver>());
        return theListener;
    }

    private void theDeadLetterQueueAccepts()
    {
        theClient.SendMessageAsync(Arg.Do<SendMessageRequest>(theSentCopies.Add), Arg.Any<CancellationToken>())
            .Returns(new SendMessageResponse());
    }

    private void theDeadLetterQueueRefuses()
    {
        theClient.SendMessageAsync(Arg.Any<SendMessageRequest>(), Arg.Any<CancellationToken>())
            .ThrowsAsync(new AmazonSQSException("Access to the resource is denied"));
    }

    // A received envelope carries its serialized body, which the dead-letter copy is built from
    private static AmazonSqsEnvelope receivedEnvelope(int bodyBytes = 2)
    {
        var data = new byte[bodyBytes];
        Array.Fill(data, (byte)'x');

        return new AmazonSqsEnvelope(new Message { MessageId = "m-1", ReceiptHandle = "receipt-1" })
        {
            Data = data,
            MessageType = "ping",
            ContentType = "application/json"
        };
    }

    // The original fits in one SQS message, and the failure headers of an exception with a long message push the
    // copy over the limit. The numbers of GH-6852: an original of about 247 KB and a copy of 275 KB
    private const int BodyThatFitsOnItsOwn = 180_000;
    private static readonly Exception LongFailure = new InvalidOperationException(new string('e', 20_000));

    public async ValueTask DisposeAsync()
    {
        if (theListener != null)
        {
            await theListener.DisposeAsync();
        }
    }

    [Theory]
    [InlineData(EndpointMode.NativeAck)]
    [InlineData(EndpointMode.Inline)]
    public async Task a_copy_that_is_never_sent_leaves_the_original_on_sqs(EndpointMode mode)
    {
        theDeadLetterQueueRefuses();
        var listener = await buildListenerAsync(mode);
        var envelope = receivedEnvelope();

        await Should.ThrowAsync<DeadLetterMoveFailedException>(() =>
            listener.MoveToErrorsAsync(envelope, new DivideByZeroException()));

        // A few attempts, inline, before giving up
        await theClient.Received(SqsListener.DeadLetterSendAttempts)
            .SendMessageAsync(Arg.Any<SendMessageRequest>(), Arg.Any<CancellationToken>());

        await theClient.DidNotReceive()
            .DeleteMessageAsync(Arg.Any<string>(), Arg.Any<string>(), Arg.Any<CancellationToken>());
        envelope.WasDeleted.ShouldBeFalse();
    }

    [Fact]
    public async Task the_copy_is_sent_before_the_move_returns()
    {
        theDeadLetterQueueAccepts();
        var listener = await buildListenerAsync(EndpointMode.NativeAck);
        var envelope = receivedEnvelope();

        await listener.MoveToErrorsAsync(envelope, new DivideByZeroException("boom"));

        var copy = theSentCopies.ShouldHaveSingleItem();
        copy.QueueUrl.ShouldEndWith(DeadLetterQueue);

        envelope.Headers[DeadLetterQueueConstants.ExceptionTypeHeader].ShouldBe(typeof(DivideByZeroException).FullName);
        envelope.Headers[DeadLetterQueueConstants.ExceptionMessageHeader].ShouldBe("boom");

        // The move does not settle the original itself: MoveToErrorQueue completes the envelope afterwards
        envelope.WasDeleted.ShouldBeFalse();
    }

    [Fact]
    public async Task a_copy_too_large_for_sqs_is_sent_without_the_exception_message_and_stack()
    {
        theDeadLetterQueueAccepts();
        var listener = await buildListenerAsync(EndpointMode.NativeAck);
        var envelope = receivedEnvelope(BodyThatFitsOnItsOwn);

        await listener.MoveToErrorsAsync(envelope, LongFailure);

        var copy = theSentCopies.ShouldHaveSingleItem();
        copy.QueueUrl.ShouldEndWith(DeadLetterQueue);

        var deadLetter = new Envelope();
        new DefaultSqsEnvelopeMapper().ReadEnvelopeData(deadLetter, copy.MessageBody,
            new Dictionary<string, MessageAttributeValue>());

        deadLetter.Headers[DeadLetterQueueConstants.ExceptionTypeHeader]
            .ShouldBe(typeof(InvalidOperationException).FullName);
        deadLetter.Headers.ContainsKey(DeadLetterQueueConstants.ExceptionMessageHeader).ShouldBeFalse();
        deadLetter.Headers.ContainsKey(DeadLetterQueueConstants.ExceptionStackHeader).ShouldBeFalse();
        deadLetter.Data!.Length.ShouldBe(BodyThatFitsOnItsOwn);
    }

    [Fact]
    public async Task a_copy_too_large_even_without_the_exception_message_is_sent_without_the_body()
    {
        theDeadLetterQueueAccepts();
        var listener = await buildListenerAsync(EndpointMode.NativeAck);

        // In practice a message right at the limit with headers of its own, but too large either way
        var envelope = receivedEnvelope(250_000);
        envelope.CorrelationId = "correlation-1";
        envelope.TenantId = "red";
        envelope.Headers["application-header"] = "dropped with the body";

        await listener.MoveToErrorsAsync(envelope, LongFailure);

        var copy = theSentCopies.ShouldHaveSingleItem();
        copy.QueueUrl.ShouldEndWith(DeadLetterQueue);

        var deadLetter = new Envelope();
        new DefaultSqsEnvelopeMapper().ReadEnvelopeData(deadLetter, copy.MessageBody,
            new Dictionary<string, MessageAttributeValue>());

        // Who it was and why it failed
        deadLetter.Id.ShouldBe(envelope.Id);
        deadLetter.MessageType.ShouldBe("ping");
        deadLetter.CorrelationId.ShouldBe("correlation-1");
        deadLetter.TenantId.ShouldBe("red");
        deadLetter.Headers[DeadLetterQueueConstants.ExceptionTypeHeader]
            .ShouldBe(typeof(InvalidOperationException).FullName);
        deadLetter.Headers.ContainsKey(DeadLetterQueueConstants.FailedAtHeader).ShouldBeTrue();

        // ... and that its body was dropped, and how large it was
        deadLetter.Headers[SqsListener.BodyDroppedHeader].ShouldBe("250000");
        (deadLetter.Data ?? []).ShouldBeEmpty();
        deadLetter.Headers.ContainsKey("application-header").ShouldBeFalse();
        deadLetter.Headers.ContainsKey(DeadLetterQueueConstants.ExceptionMessageHeader).ShouldBeFalse();

        // The minimal copy is in the dead letter queue, so the error policy deletes the original as usual
        envelope.WasDeleted.ShouldBeFalse();
    }

    [Fact]
    public async Task a_copy_too_large_even_without_the_body_leaves_the_original_on_sqs()
    {
        theDeadLetterQueueAccepts();
        var listener = await buildListenerAsync(EndpointMode.NativeAck);

        // Contrived: a dead letter tag is the one large header the minimal copy keeps
        var envelope = receivedEnvelope(250_000);
        envelope.Headers[DeadLetterQueueConstants.DeadLetterTagHeader] = new string('t', 300_000);

        var thrown = await Should.ThrowAsync<DeadLetterMoveFailedException>(() =>
            listener.MoveToErrorsAsync(envelope, LongFailure));
        thrown.InnerException.ShouldBeOfType<SqsMessageTooLargeException>();

        theSentCopies.ShouldBeEmpty();
        await theClient.DidNotReceive()
            .DeleteMessageAsync(Arg.Any<string>(), Arg.Any<string>(), Arg.Any<CancellationToken>());
    }

    [Fact]
    public async Task a_buffered_endpoint_has_no_original_left_to_keep_and_still_hands_the_copy_to_its_retry_block()
    {
        theDeadLetterQueueRefuses();
        var listener = await buildListenerAsync(EndpointMode.BufferedInMemory);

        // Buffered deleted the original when it received it, so there is nothing for an exception to protect
        await listener.MoveToErrorsAsync(receivedEnvelope(), new DivideByZeroException());
    }
}
