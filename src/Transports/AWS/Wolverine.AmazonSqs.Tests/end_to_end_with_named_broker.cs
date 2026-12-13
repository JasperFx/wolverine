using JasperFx.Core;
using Microsoft.Extensions.DependencyInjection;
using Wolverine.ComplianceTests;
using Wolverine.ComplianceTests.Compliance;
using Xunit;
namespace Wolverine.AmazonSqs.Tests;

public class end_to_end_with_named_broker
{
    private readonly ITestOutputHelper _output;
    private readonly BrokerName theName = new BrokerName("other");

    public end_to_end_with_named_broker(ITestOutputHelper output)
    {
        _output = output;
    }
    
    [Fact]
    public async Task send_message_to_and_receive_through_kafka_with_inline_receivers()
    {
        var queueName = Guid.NewGuid().ToString();
        using var publisher = await WolverineHost.ForAsync(opts =>
        {
            opts.UseAmazonSqsTransportLocallyAsNamedBroker(theName).AutoProvision().AutoPurgeOnStartup();

            opts.PublishAllMessages()
                .ToSqsQueueOnNamedBroker(theName, queueName)
                .SendInline();
        });


        using var receiver = await WolverineHost.ForAsync(opts =>
        {
            opts.UseAmazonSqsTransportLocallyAsNamedBroker(theName).AutoProvision();

            opts.ListenToSqsQueueOnNamedBroker(theName, queueName).ProcessInline().Named(queueName);
            opts.Services.AddSingleton<ColorHistory>();

        });

        ColorHandler.Received = new(TaskCreationOptions.RunContinuationsAsynchronously);

        // GH-6484: a few messages, sent and awaited. This used to start 10,000 inline sends on a task nothing waited
        // for, which went on sending to LocalStack after the test had finished and both hosts were gone
        for (var i = 0; i < 5; i++)
        {
            await publisher.SendAsync(new ColorChosen { Name = "blue" });
        }

        await ColorHandler.Received.Task.TimeoutAfterAsync(10000);
    }
    
}

public record RequestId(Guid Id);
public record ResponseId(Guid Id);

public static class RequestIdHandler
{
    public static ResponseId Handle(RequestId message) => new ResponseId(message.Id);
}

public class ColorHandler
{
    public void Handle(ColorChosen message, ColorHistory history, Envelope envelope)
    {
        history.Name = message.Name;
        history.Envelope = envelope;

        Received.TrySetResult(true);
    }

    // GH-6484: continuations run asynchronously. TrySetResult above used to run the rest of the test on this
    // handler's own call stack, and the test disposes the receiver host, whose listener drain then waited on this
    // same handler: the test sat out three 30 second drain timeouts on every run
    public static TaskCompletionSource<bool> Received { get; set; } =
        new(TaskCreationOptions.RunContinuationsAsynchronously);
}