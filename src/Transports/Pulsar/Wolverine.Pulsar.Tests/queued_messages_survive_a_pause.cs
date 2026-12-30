using System.Collections.Concurrent;
using JasperFx.Core;
using Microsoft.Extensions.DependencyInjection;
using Microsoft.Extensions.Hosting;
using Shouldly;
using Wolverine.Configuration;
using Wolverine.Tracking;
using Wolverine.Transports;
using Xunit;

namespace Wolverine.Pulsar.Tests;

public record PulsarQueued(int Number);

public class PulsarQueuedState
{
    public TaskCompletionSource Release { get; } = new(TaskCreationOptions.RunContinuationsAsynchronously);
    public TaskCompletionSource Started { get; } = new(TaskCreationOptions.RunContinuationsAsynchronously);
    public ConcurrentBag<int> Handled { get; } = new();
}

public static class PulsarQueuedHandler
{
    public static async Task HandleAsync(PulsarQueued message, PulsarQueuedState state)
    {
        if (message.Number == 1)
        {
            state.Started.TrySetResult();
            await state.Release.Task;
        }

        state.Handled.Add(message.Number);
    }
}

/// <summary>
/// A buffered listener acknowledges a message as it arrives. When it is paused, the messages that are still queued in
/// memory have to go back to the broker, because nobody else has them
/// </summary>
[Collection("pulsar")]
public class queued_messages_survive_a_pause
{
    private static Task<IHost> startAsync(PulsarQueuedState state, string name, bool slowHandler, bool unsubscribe,
        bool nativeAcks = false, bool deduplicate = false)
    {
        return Host.CreateDefaultBuilder().UseWolverine(opts =>
        {
            opts.Services.AddSingleton(state);
            opts.Discovery.DisableConventionalDiscovery().IncludeType(typeof(PulsarQueuedHandler));
            opts.Durability.DrainTimeout = slowHandler ? 500.Milliseconds() : 10.Seconds();

            var topic = "persistent://public/default/" + name;
            opts.UsePulsar(b => b.ServiceUrl(PulsarContainerFixture.ServiceUrl));
            var listener = opts.ListenToPulsarTopic(topic).SubscriptionName("queued").UnsubscribeOnClose(unsubscribe);
            if (nativeAcks) listener.ProcessInParallelWithNativeAcks();
            else listener.BufferedInMemory().Sequential();

            var publisher = opts.PublishMessage<PulsarQueued>().ToPulsarTopic(topic);
            if (deduplicate) publisher.EnableDeduplication();
        }).StartAsync(TestContext.Current.CancellationToken);
    }

    [Theory]
    [InlineData(true, false)] // the default
    [InlineData(false, false)]
    [InlineData(true, true)]
    public async Task messages_published_during_a_pause_are_handled_after_it(bool unsubscribe, bool nativeAcks)
    {
        var token = TestContext.Current.CancellationToken;
        var name = "queued-" + Guid.NewGuid().ToString("N")[..8];
        var state = new PulsarQueuedState();
        state.Release.SetResult();
        using var host = await startAsync(state, name, false, unsubscribe, nativeAcks);
        var agent = host.GetRuntime().Endpoints.ActiveListeners().Single(x => x.Uri.ToString().Contains(name));

        await host.MessageBus().PublishAsync(new PulsarQueued(1));
        await waitAsync(() => state.Handled.Count == 1);

        await agent.StopAndDrainAsync();
        for (var i = 2; i <= 5; i++) await host.MessageBus().PublishAsync(new PulsarQueued(i));
        await Task.Delay(1.Seconds(), token);
        await agent.StartAsync();

        await waitAsync(() => state.Handled.Distinct().Count() >= 5);
        state.Handled.Distinct().Order().ShouldBe([1, 2, 3, 4, 5]);

        await host.StopAsync(token);
    }

    [Theory]
    [InlineData(true, false, false)]
    [InlineData(true, true, false)] // the handler outlasts the drain, and ends after the restart
    [InlineData(true, true, true)] // Pulsar refuses a second producer of the same name
    [InlineData(false, false, false)]
    [InlineData(false, true, false)]
    public async Task all_of_them_are_handled(bool unsubscribe, bool slowHandler, bool deduplicate)
    {
        var token = TestContext.Current.CancellationToken;
        var name = "queued-" + Guid.NewGuid().ToString("N")[..8];
        var state = new PulsarQueuedState();
        using var host = await startAsync(state, name, slowHandler, unsubscribe,
            deduplicate: deduplicate);

        var agent = host.GetRuntime().Endpoints.ActiveListeners().Single(x => x.Uri.ToString().Contains(name));
        agent.Endpoint.Mode.ShouldBe(EndpointMode.BufferedInMemory);

        await host.MessageBus().PublishAsync(new PulsarQueued(1));
        await state.Started.Task.WaitAsync(20.Seconds(), token);
        for (var i = 2; i <= 5; i++) await host.MessageBus().PublishAsync(new PulsarQueued(i));

        // Counts the one in the handler too
        await waitAsync(() => agent.QueueCount >= 5);
        agent.QueueCount.ShouldBe(5);

        var stopping = agent.StopAndDrainAsync().AsTask();
        if (!slowHandler)
        {
            await Task.Delay(1.Seconds(), token);
            state.Release.SetResult();
        }

        await stopping;
        await agent.StartAsync();
        state.Release.TrySetResult();

        await waitAsync(() => state.Handled.Distinct().Count() >= 5);
        state.Handled.Order().ShouldBe([1, 2, 3, 4, 5]);

        await host.StopAsync(token);
    }

    // The assertion after it says what is missing
    private static async Task waitAsync(Func<bool> condition)
    {
        var deadline = DateTimeOffset.UtcNow.AddSeconds(15);
        while (!condition() && DateTimeOffset.UtcNow < deadline)
        {
            await Task.Delay(50, TestContext.Current.CancellationToken);
        }
    }
}
