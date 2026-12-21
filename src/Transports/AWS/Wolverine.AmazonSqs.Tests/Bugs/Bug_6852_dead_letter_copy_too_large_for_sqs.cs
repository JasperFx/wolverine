using Amazon.SQS.Model;
using JasperFx.Core;
using Microsoft.Extensions.Hosting;
using Shouldly;
using Wolverine.AmazonSqs.Internal;
using Wolverine.ErrorHandling;
using Wolverine.Tracking;
using Wolverine.Transports;
using Wolverine.Util;

namespace Wolverine.AmazonSqs.Tests.Bugs;

public record Gh6852LargeMessage(string Payload);

public class Gh6852Failure(string message) : Exception(message);

public static class Gh6852LargeMessageHandler
{
    public static void Handle(Gh6852LargeMessage message)
    {
        // A long exception message, which StampFailureMetadata copies into the dead-letter copy's headers
        throw new Gh6852Failure(new string('e', 20_000));
    }
}

/// <summary>
/// GH-6852, the reproduction from the report against LocalStack. A message of about 240 KB fits in one SQS message,
/// and its dead-letter copy, with the failure headers of an exception with a 20,000 character message, does not. The
/// copy used to be discarded and the original deleted, so the message was in neither queue. The copy now goes to the
/// dead letter queue without the exception message and stack trace.
/// </summary>
public class Bug_6852_dead_letter_copy_too_large_for_sqs : IAsyncLifetime
{
    private readonly string _queue = $"gh6852-{Guid.NewGuid().ToString("N")[..8]}";
    private string DeadLetterQueue => _queue + "-dlq";
    private IHost _host = null!;

    public async ValueTask InitializeAsync()
    {
        _host = await Host.CreateDefaultBuilder()
            .UseWolverine(opts =>
            {
                opts.UseAmazonSqsTransportLocally().AutoProvision();

                opts.Discovery.DisableConventionalDiscovery().IncludeType(typeof(Gh6852LargeMessageHandler));
                opts.OnException<Gh6852Failure>().MoveToErrorQueue();

                opts.ListenToSqsQueue(_queue, q => q.WaitTimeSeconds = 1)
                    .ProcessInParallelWithNativeAcks()
                    .ConfigureDeadLetterQueue(DeadLetterQueue);

                // Deliberately not SendInline(), which would put the listening queue back in Inline mode
                opts.PublishMessage<Gh6852LargeMessage>().ToSqsQueue(_queue);
            }).StartAsync();
    }

    public async ValueTask DisposeAsync()
    {
        await _host.StopAsync();
        _host.Dispose();
    }

    [Fact]
    public async Task the_copy_lands_in_the_dead_letter_queue_with_the_exception_type()
    {
        await _host.TrackActivity()
            .IncludeExternalTransports()
            .DoNotAssertOnExceptionsDetected()
            .Timeout(60.Seconds())
            .SendMessageAndWaitAsync(new Gh6852LargeMessage(new string('x', 180_000)));

        var transport = _host.GetRuntime().Options.Transports.GetOrCreate<AmazonSqsTransport>();
        var client = transport.Client!;
        var token = TestContext.Current.CancellationToken;
        var deadLetterQueueUrl = (await client.GetQueueUrlAsync(DeadLetterQueue, token)).QueueUrl;

        Message? copy = null;
        var deadline = DateTimeOffset.UtcNow.Add(20.Seconds());
        while (copy == null && DateTimeOffset.UtcNow < deadline)
        {
            var received = await client.ReceiveMessageAsync(new ReceiveMessageRequest(deadLetterQueueUrl)
            {
                WaitTimeSeconds = 1,
                MaxNumberOfMessages = 1
            }, token);

            copy = received.Messages?.FirstOrDefault();
        }

        copy.ShouldNotBeNull("The message is in neither the queue nor its dead letter queue");

        var deadLetter = new Envelope();
        new DefaultSqsEnvelopeMapper().ReadEnvelopeData(deadLetter, copy.Body,
            new Dictionary<string, MessageAttributeValue>());

        deadLetter.Headers[DeadLetterQueueConstants.ExceptionTypeHeader].ShouldBe(typeof(Gh6852Failure).FullName);
        deadLetter.Headers.ContainsKey(DeadLetterQueueConstants.ExceptionMessageHeader).ShouldBeFalse();
        deadLetter.MessageType.ShouldBe(typeof(Gh6852LargeMessage).ToMessageTypeName());
    }
}
