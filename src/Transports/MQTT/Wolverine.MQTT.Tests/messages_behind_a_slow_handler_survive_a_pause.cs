using Microsoft.Extensions.DependencyInjection;
using Microsoft.Extensions.Hosting;
using MQTTnet.Protocol;
using Shouldly;
using Wolverine.Configuration;
using Wolverine.Tracking;
using Wolverine.Transports;
using Wolverine.Util;

namespace Wolverine.MQTT.Tests;

public record SlowlyHandled(int Number);

public class SlowHandling
{
    public TaskCompletionSource Release { get; } = new(TaskCreationOptions.RunContinuationsAsynchronously);
    public TaskCompletionSource Started { get; } = new(TaskCreationOptions.RunContinuationsAsynchronously);
    public List<int> Handled { get; } = new();

    public int[] HandledNumbers()
    {
        lock (Handled) return Handled.Order().ToArray();
    }
}

public static class SlowlyHandledHandler
{
    public static async Task HandleAsync(SlowlyHandled message, SlowHandling state)
    {
        if (message.Number == 1)
        {
            state.Started.TrySetResult();
            await state.Release.Task;
        }

        lock (state.Handled) state.Handled.Add(message.Number);
    }
}

/// <summary>
/// A pause waits for the running handlers, but only as long as the drain timeout. What is still queued behind a slower
/// handler comes back to the stopped listener later, when a new one may have replaced it already. It belongs to that new
/// listener then. Nobody else has it: the broker has its acknowledgement, or sends nothing again on a live connection
/// </summary>
[Collection("acceptance")]
public class messages_behind_a_slow_handler_survive_a_pause
{
    [Theory]
    [InlineData(MqttQualityOfServiceLevel.AtMostOnce, 1)]
    [InlineData(MqttQualityOfServiceLevel.AtLeastOnce, 1)]
    [InlineData(MqttQualityOfServiceLevel.AtMostOnce, 2)]
    [InlineData(MqttQualityOfServiceLevel.AtLeastOnce, 2)]
    public async Task all_of_them_are_handled(MqttQualityOfServiceLevel quality, int pauses)
    {
        var token = TestContext.Current.CancellationToken;
        var port = PortFinder.GetAvailablePort();
        await using var broker = new LocalMqttBroker(port);
        await broker.StartAsync();

        var state = new SlowHandling();
        using var host = await Host.CreateDefaultBuilder().UseWolverine(opts =>
        {
            opts.Services.AddSingleton(state);
            opts.Discovery.DisableConventionalDiscovery().IncludeType(typeof(SlowlyHandledHandler));
            opts.Durability.DrainTimeout = TimeSpan.FromMilliseconds(500);
            opts.UseMqttWithLocalBroker(port);
            opts.ListenToMqttTopic("slow/handler").QualityOfService(quality).BufferedInMemory().Sequential();
            opts.PublishMessage<SlowlyHandled>().ToMqttTopic("slow/handler").QualityOfService(quality);
        }).StartAsync(token);

        var agent = host.GetRuntime().Endpoints.ActiveListeners().Single(x => x.Uri.ToString().Contains("slow"));

        for (var i = 1; i <= 5; i++) await host.MessageBus().PublishAsync(new SlowlyHandled(i));
        await state.Started.Task.WaitAsync(TimeSpan.FromSeconds(10), token);

        // Counts the one in the handler too
        await waitAsync(() => agent.QueueCount >= 5);

        // Really buffered, and really behind the slow handler
        agent.Endpoint.Mode.ShouldBe(EndpointMode.BufferedInMemory);
        agent.QueueCount.ShouldBe(5);

        for (var i = 0; i < pauses; i++)
        {
            await agent.StopAndDrainAsync();
            await agent.StartAsync();
        }

        agent.Status.ShouldBe(ListeningStatus.Accepting);
        state.Release.SetResult();

        await waitAsync(() => state.HandledNumbers().Length >= 5);
        state.HandledNumbers().ShouldBe([1, 2, 3, 4, 5]);

        await host.StopAsync(token);
    }

    // The assertion after it says what is missing
    private static async Task waitAsync(Func<bool> condition)
    {
        var deadline = DateTimeOffset.UtcNow.AddSeconds(5);
        while (!condition() && DateTimeOffset.UtcNow < deadline)
        {
            await Task.Delay(20, TestContext.Current.CancellationToken);
        }
    }
}
