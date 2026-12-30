using System.Collections.Concurrent;
using JasperFx.Core;
using Microsoft.Extensions.DependencyInjection;
using Microsoft.Extensions.Hosting;
using Microsoft.Extensions.Logging;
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
}

public static class AsbQueuedHandler
{
    public static async Task HandleAsync(AsbQueued message, AsbQueuedState state)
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
public class queued_messages_survive_a_pause
{
    private static Task<IHost> startAsync(AsbQueuedState state, string name, Source source, bool slowHandler,
        ILoggerProvider? logs = null)
    {
        return Host.CreateDefaultBuilder()
            .ConfigureLogging(x =>
            {
                if (logs != null) x.AddProvider(logs);
            })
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
                    opts.ListenToAzureServiceBusSubscription(name).FromTopic(name).BufferedInMemory().Sequential();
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
        await waitAsync(() => agent.QueueCount >= 4);
        agent.QueueCount.ShouldBeGreaterThanOrEqualTo(4);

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
    /// The only place for a copy would be the topic, where every other subscription gets it too
    /// </summary>
    [Fact]
    public async Task a_subscription_without_a_retry_queue_says_what_was_lost()
    {
        var name = "queued-" + Guid.NewGuid().ToString("N")[..8];
        var state = new AsbQueuedState();
        var logs = new WarningLog();
        using var host = await startAsync(state, name, Source.SubscriptionWithoutRetryQueue, false, logs);

        await pauseAndRestartAsync(host, state, name, false);

        await Task.Delay(3.Seconds(), TestContext.Current.CancellationToken);
        state.Handled.ShouldBe([1]);
        logs.Lines.ShouldContain(x => x.Contains("4 messages from") && x.Contains(name));

        await host.StopAsync(TestContext.Current.CancellationToken);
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

    private class WarningLog : ILoggerProvider, ILogger
    {
        public ConcurrentQueue<string> Lines { get; } = new();

        public ILogger CreateLogger(string categoryName) => this;
        public IDisposable? BeginScope<TState>(TState state) where TState : notnull => null;
        public bool IsEnabled(LogLevel logLevel) => logLevel == LogLevel.Warning;

        public void Log<TState>(LogLevel logLevel, EventId eventId, TState state, Exception? exception,
            Func<TState, Exception?, string> formatter)
        {
            if (logLevel == LogLevel.Warning) Lines.Enqueue(formatter(state, exception));
        }

        public void Dispose()
        {
        }
    }
}
