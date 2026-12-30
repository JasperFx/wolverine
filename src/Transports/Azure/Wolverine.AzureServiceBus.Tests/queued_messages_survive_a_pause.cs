using System.Collections.Concurrent;
using JasperFx.Core;
using Microsoft.Extensions.DependencyInjection;
using Microsoft.Extensions.Hosting;
using Shouldly;
using Wolverine.Configuration;
using Wolverine.Tracking;
using Wolverine.Transports;
using Xunit;

namespace Wolverine.AzureServiceBus.Tests;

public record AsbQueued(int Number);

public class AsbQueuedState
{
    public TaskCompletionSource Release { get; } = new(TaskCreationOptions.RunContinuationsAsynchronously);
    public TaskCompletionSource Started { get; } = new(TaskCreationOptions.RunContinuationsAsynchronously);
    public ConcurrentBag<int> Handled { get; } = new();
    public ConcurrentBag<Guid> Ids { get; } = new();
}

public static class AsbQueuedHandler
{
    public static async Task HandleAsync(AsbQueued message, AsbQueuedState state, Envelope envelope)
    {
        if (message.Number == 1)
        {
            state.Started.TrySetResult();
            await state.Release.Task;
        }

        state.Ids.Add(envelope.Id);
        state.Handled.Add(message.Number);
    }
}

/// <summary>
/// A buffered listener acknowledges a message as it arrives. When it is paused, the messages that are still queued in
/// memory have to go back to the broker, because nobody else has them
/// </summary>
public class queued_messages_survive_a_pause
{
    private static Task<IHost> startAsync(AsbQueuedState state, string name, Source source, bool slowHandler,
        string? subscription = null)
    {
        return Host.CreateDefaultBuilder()
            .UseWolverine(opts =>
            {
                // The retry queue is named after it
                opts.ServiceName = name;
                opts.Services.AddSingleton(state);
                opts.Discovery.DisableConventionalDiscovery().IncludeType(typeof(AsbQueuedHandler));
                opts.Durability.DrainTimeout = slowHandler ? 500.Milliseconds() : 10.Seconds();

                opts.UseAzureServiceBusTesting()
                    .SystemQueuesAreEnabled(source != Source.SubscriptionWithoutRetryQueue);

                if (source == Source.Queue)
                {
                    opts.ListenToAzureServiceBusQueue(name).BufferedInMemory().Sequential();
                    opts.PublishMessage<AsbQueued>().ToAzureServiceBusQueue(name);
                }
                else
                {
                    opts.ListenToAzureServiceBusSubscription(subscription ?? name).FromTopic(name).BufferedInMemory()
                        .Sequential();
                    opts.PublishMessage<AsbQueued>().ToAzureServiceBusTopic(name);
                }
            }).StartAsync(TestContext.Current.CancellationToken);
    }

    // Pauses a listener with one message in its handler and four behind it, and starts it again
    private static async Task pauseAndRestartAsync(IHost host, AsbQueuedState state, string name, bool slowHandler)
    {
        var token = TestContext.Current.CancellationToken;
        var agent = host.GetRuntime().Endpoints.ActiveListeners().Single(x =>
            x.Uri.ToString().Contains(name) && x.Endpoint.Role == EndpointRole.Application);
        agent.Endpoint.Mode.ShouldBe(EndpointMode.BufferedInMemory);

        await host.MessageBus().PublishAsync(new AsbQueued(1));
        await state.Started.Task.WaitAsync(20.Seconds(), token);
        for (var i = 2; i <= 5; i++) await host.MessageBus().PublishAsync(new AsbQueued(i));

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
    }

    public enum Source
    {
        Queue,
        Subscription,
        SubscriptionWithoutRetryQueue
    }

    [Theory]
    [InlineData(Source.Queue, false)]
    [InlineData(Source.Queue, true)] // the handler outlasts the drain, and ends after the restart
    [InlineData(Source.Subscription, false)]
    [InlineData(Source.Subscription, true)]
    [InlineData(Source.SubscriptionWithoutRetryQueue, false)]
    [InlineData(Source.SubscriptionWithoutRetryQueue, true)]
    public async Task all_of_them_are_handled(Source source, bool slowHandler)
    {
        var name = "queued-" + Guid.NewGuid().ToString("N")[..8];
        var state = new AsbQueuedState();
        using var host = await startAsync(state, name, source, slowHandler);

        await pauseAndRestartAsync(host, state, name, slowHandler);

        await waitAsync(() => state.Handled.Distinct().Count() >= 5);
        state.Handled.Order().ShouldBe([1, 2, 3, 4, 5]);

        await host.StopAsync(TestContext.Current.CancellationToken);
    }

    /// <summary>
    /// Without the retry queue the copies go to the topic, so every other subscription on it gets them as well. A copy
    /// keeps its envelope id, which is what lets a receiver recognize it
    /// </summary>
    [Fact]
    public async Task without_a_retry_queue_other_subscriptions_get_a_copy_with_the_same_id()
    {
        var name = "queued-" + Guid.NewGuid().ToString("N")[..8];
        var state = new AsbQueuedState();
        var others = new AsbQueuedState();
        others.Release.SetResult();

        using var other = await startAsync(others, name, Source.SubscriptionWithoutRetryQueue, false, name + "-other");
        using var host = await startAsync(state, name, Source.SubscriptionWithoutRetryQueue, false);

        await pauseAndRestartAsync(host, state, name, false);

        await waitAsync(() => state.Handled.Count >= 5 && others.Handled.Count >= 9);
        state.Handled.Order().ShouldBe([1, 2, 3, 4, 5]);
        others.Handled.Order().ShouldBe([1, 2, 2, 3, 3, 4, 4, 5, 5]);
        others.Ids.Distinct().Count().ShouldBe(5);

        await host.StopAsync(TestContext.Current.CancellationToken);
        await other.StopAsync(TestContext.Current.CancellationToken);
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
