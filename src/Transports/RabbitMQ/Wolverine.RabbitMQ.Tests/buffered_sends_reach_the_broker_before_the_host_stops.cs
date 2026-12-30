using System.Collections.Concurrent;
using System.Diagnostics;
using JasperFx.Core;
using Microsoft.Extensions.DependencyInjection;
using Microsoft.Extensions.Hosting;
using Shouldly;
using Wolverine.Tracking;
using Xunit;

namespace Wolverine.RabbitMQ.Tests;

/// <summary>
///     The publisher stops right after it published to a buffered queue, and while one of its handlers is about to
///     cascade more, and a second application has to receive every message once and in order
/// </summary>
public class buffered_sends_reach_the_broker_before_the_host_stops : IAsyncLifetime
{
    private readonly RabbitDrained theDrained = new();
    private readonly string _queueName = RabbitTesting.NextQueueName();
    private IHost _receiver = null!;
    private IHost _publisher = null!;

    public async ValueTask InitializeAsync()
    {
        _receiver = await Host.CreateDefaultBuilder()
            .UseWolverine(opts =>
            {
                opts.ServiceName = "drain-receiver";
                opts.UseRabbitMq().AutoProvision().AutoPurgeOnStartup();
                opts.ListenToRabbitQueue(_queueName).Sequential();
                opts.Discovery.DisableConventionalDiscovery().IncludeType<RabbitDrainNumberHandler>();
                opts.Services.AddSingleton(theDrained);
            }).StartAsync();

        _publisher = await Host.CreateDefaultBuilder()
            .UseWolverine(opts =>
            {
                opts.ServiceName = "drain-publisher";
                opts.UseRabbitMq();
                opts.PublishMessage<RabbitDrainNumber>().ToRabbitQueue(_queueName).BufferedInMemory();
                opts.Discovery.DisableConventionalDiscovery().IncludeType<RabbitDrainTriggerHandler>();
                opts.Services.AddSingleton(theDrained);
            }).StartAsync();
    }

    public async ValueTask DisposeAsync()
    {
        _publisher.Dispose();
        await _receiver.StopAsync();
        _receiver.Dispose();
    }

    [Fact]
    public async Task everything_sent_before_and_during_the_stop_is_received()
    {
        for (var i = 0; i < 500; i++)
        {
            await _publisher.MessageBus().PublishAsync(new RabbitDrainNumber(i));
        }

        await _publisher.MessageBus().PublishAsync(new RabbitDrainTrigger(500, 50));
        await theDrained.Entered.Task.WaitAsync(10.Seconds(), TestContext.Current.CancellationToken);

        var stopping = _publisher.StopAsync(TestContext.Current.CancellationToken);
        await Task.Delay(250.Milliseconds(), TestContext.Current.CancellationToken);
        theDrained.Release.TrySetResult();
        await stopping;

        var watch = Stopwatch.StartNew();
        while (theDrained.Received.Count < 550 && watch.Elapsed < 10.Seconds())
        {
            await Task.Delay(50.Milliseconds(), TestContext.Current.CancellationToken);
        }

        theDrained.Received.ShouldBe(Enumerable.Range(0, 550));
    }
}

public record RabbitDrainNumber(int Number);

public record RabbitDrainTrigger(int From, int Count);

public class RabbitDrained
{
    public ConcurrentQueue<int> Received { get; } = [];
    public TaskCompletionSource Entered { get; } = new(TaskCreationOptions.RunContinuationsAsynchronously);
    public TaskCompletionSource Release { get; } = new(TaskCreationOptions.RunContinuationsAsynchronously);
}

public class RabbitDrainNumberHandler
{
    public static void Handle(RabbitDrainNumber message, RabbitDrained drained) =>
        drained.Received.Enqueue(message.Number);
}

public class RabbitDrainTriggerHandler
{
    public static async Task<OutgoingMessages> Handle(RabbitDrainTrigger trigger, RabbitDrained drained)
    {
        drained.Entered.TrySetResult();
        await drained.Release.Task;

        var messages = new OutgoingMessages();
        messages.AddRange(Enumerable.Range(trigger.From, trigger.Count).Select(x => new RabbitDrainNumber(x)));
        return messages;
    }
}
