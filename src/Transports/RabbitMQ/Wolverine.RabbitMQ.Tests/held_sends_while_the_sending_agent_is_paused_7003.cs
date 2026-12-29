using System.Collections.Concurrent;
using Bobcat;
using JasperFx.Core;
using Microsoft.Extensions.Hosting;
using Shouldly;
using Wolverine.Tracking;
using Wolverine.Transports.Sending;
using Xunit;

namespace Wolverine.RabbitMQ.Tests;

/// <summary>
///     GH-7003. A message published outside a handler goes through the sending agent's StoreAndForwardAsync. On a
///     buffered RabbitMQ endpoint whose sending agent is paused, it went straight to the broker anyway. It is held now,
///     as Envelope.QuickSendAsync holds what a handler sends, and goes out when the agent resumes
/// </summary>
public class held_sends_while_the_sending_agent_is_paused_7003
{
    [Fact]
    public async Task a_message_published_outside_a_handler_waits_for_a_paused_agent_to_resume()
    {
        var queueName = $"held-sends-7003-{Guid.NewGuid():N}";
        HeldSend7003Handler.Received.Clear();

        using var host = await Host.CreateDefaultBuilder()
            .UseWolverine(opts =>
            {
                opts.Discovery.DisableConventionalDiscovery().IncludeType(typeof(HeldSend7003Handler));
                opts.UseRabbitMq().AutoProvision().AutoPurgeOnStartup();
                opts.PublishMessage<HeldSend7003>().ToRabbitQueue(queueName).BufferedInMemory();
                opts.ListenToRabbitQueue(queueName);
            }).StartAsync(TestContext.Current.CancellationToken);

        var agent = (SendingAgent)host.GetRuntime().Endpoints
            .GetOrBuildSendingAgent(new Uri($"rabbitmq://queue/{queueName}"));
        agent.IsDurable.ShouldBeFalse();

        await agent.PauseAsync(1.Hours());

        var held = new[] { Guid.NewGuid(), Guid.NewGuid(), Guid.NewGuid() };
        foreach (var id in held) await host.MessageBus().PublishAsync(new HeldSend7003(id));

        // Plenty of time for a message that went to the broker to come back to the listener
        (await SpecAssert.ContinuallyAsync(() => HeldSend7003Handler.Received.IsEmpty, 3.Seconds(),
                cancellation: TestContext.Current.CancellationToken))
            .ShouldBeTrue("HeldSend7003Handler.Received stays empty for 3.Seconds()");

        await agent.ResumeSendingAsync();

        var deadline = DateTimeOffset.UtcNow.Add(30.Seconds());
        while (HeldSend7003Handler.Received.Count < held.Length && DateTimeOffset.UtcNow < deadline)
        {
            await Task.Delay(100, TestContext.Current.CancellationToken);
        }

        HeldSend7003Handler.Received.ToArray().ShouldBe(held, ignoreOrder: true);
    }
}

public record HeldSend7003(Guid Id);

public static class HeldSend7003Handler
{
    public static readonly ConcurrentQueue<Guid> Received = new();

    public static void Handle(HeldSend7003 message) => Received.Enqueue(message.Id);
}
