using JasperFx.Core;
using Microsoft.Extensions.Hosting;
using Shouldly;
using Wolverine.Tracking;

namespace Wolverine.AmazonSqs.Tests;

public class send_and_receive : IAsyncLifetime
{
    // GH-6484: a queue of its own for every test. Each test builds a new host, and the host the previous test just
    // stopped can still have a long-poll receive open (WaitTimeSeconds) on the same queue. LocalStack does not notice
    // the cancelled request and hands it the next test's message, which then stays invisible for the whole
    // visibility timeout: two minutes per test on a shared queue name.
    private readonly string _queueName = "send_and_receive_" + Guid.NewGuid().ToString("N");

    private IHost _host = null!;

    public async ValueTask InitializeAsync()
    {
        _host = await Host.CreateDefaultBuilder()
            .UseWolverine(opts =>
            {
                opts.UseAmazonSqsTransportLocally()
                    .AutoProvision().AutoPurgeOnStartup();

                opts.ListenToSqsQueue(_queueName);

                opts.PublishAllMessages().ToSqsQueue(_queueName).MessageBatchMaxDegreeOfParallelism(5);
            }).StartAsync();
    }

    public async ValueTask DisposeAsync()
    {
        await _host.StopAsync();
        _host.Dispose();
    }

    [Fact]
    public async Task send_and_receive_a_single_message()
    {
        var message = new SqsMessage("Josh Allen");

        var session = await _host.TrackActivity()
            .IncludeExternalTransports()
            .Timeout(5.Minutes())
            .SendMessageAndWaitAsync(message);

        session.Received.SingleMessage<SqsMessage>()
            .Name.ShouldBe(message.Name);
    }

    [Fact]
    public async Task send_and_receive_many_messages()
    {
        Func<IMessageBus, Task> sending = async bus =>
        {
            for (int i = 0; i < 100; i++)
            {
                await bus.PublishAsync(new SqsMessage(Guid.NewGuid().ToString()));
            }
        };

        await _host.TrackActivity()
            .IncludeExternalTransports()
            .Timeout(5.Minutes())
            .ExecuteAndWaitAsync(sending);

    }
}

public record SqsMessage(string Name);

public static class SqsMessageHandler
{
    public static void Handle(SqsMessage message)
    {
        // nothing
    }
}