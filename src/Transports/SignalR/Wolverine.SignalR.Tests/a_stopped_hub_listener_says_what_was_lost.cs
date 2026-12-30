using System.Collections.Concurrent;
using JasperFx.Core;
using Microsoft.AspNetCore.Builder;
using Microsoft.AspNetCore.Hosting;
using Microsoft.Extensions.DependencyInjection;
using Microsoft.Extensions.Hosting;
using Microsoft.Extensions.Logging;
using Shouldly;
using Wolverine.Configuration;
using Wolverine.SignalR.Client;
using Wolverine.SignalR.Internals;
using Wolverine.Tracking;
using Wolverine.Util;

namespace Wolverine.SignalR.Tests;

public record HubQueued(int Number) : WebSocketMessage;

public class HubQueuedState
{
    public TaskCompletionSource Release { get; } = new(TaskCreationOptions.RunContinuationsAsynchronously);
    public TaskCompletionSource Started { get; } = new(TaskCreationOptions.RunContinuationsAsynchronously);
    public ConcurrentQueue<int> Handled { get; } = new();
}

public static class HubQueuedHandler
{
    public static async Task HandleAsync(HubQueued message, HubQueuedState state)
    {
        if (message.Number == 1)
        {
            state.Started.TrySetResult();
            await state.Release.Task;
        }

        state.Handled.Enqueue(message.Number);
    }
}

/// <summary>
/// A connection has nothing to put the messages back into that still wait in memory when a buffered listener stops. At
/// least the log says so, in one line
/// </summary>
public class a_stopped_hub_listener_says_what_was_lost
{
    [Theory]
    [InlineData(false)]
    [InlineData(true)]
    public async Task one_warning_for_all_of_them(bool shutdown)
    {
        var token = TestContext.Current.CancellationToken;
        var port = PortFinder.GetAvailablePort();
        var state = new HubQueuedState();
        var logs = new WarningLog();

        var builder = WebApplication.CreateBuilder();
        builder.WebHost.ConfigureKestrel(opts => opts.ListenLocalhost(port));
        builder.Logging.AddProvider(logs);
        builder.Services.AddSignalR();
        builder.Services.AddSingleton(state);
        builder.Host.UseWolverine(opts =>
        {
            opts.Discovery.DisableConventionalDiscovery().IncludeType(typeof(HubQueuedHandler));
            opts.UseSignalR().BufferedInMemory().Sequential();
        });

        await using var app = builder.Build();
        app.MapWolverineSignalRHub();
        await app.StartAsync(token);

        using var client = await Host.CreateDefaultBuilder().UseWolverine(opts =>
        {
            opts.Discovery.DisableConventionalDiscovery();
            opts.UseClientToSignalR(port);
            opts.PublishMessage<HubQueued>().ToSignalRWithClient(port);
        }).StartAsync(token);

        var agent = app.GetRuntime().Endpoints.ActiveListeners().Single(x => x.Endpoint is SignalRTransport);
        agent.Endpoint.Mode.ShouldBe(EndpointMode.BufferedInMemory);

        await client.MessageBus().PublishAsync(new HubQueued(1));
        await state.Started.Task.WaitAsync(20.Seconds(), token);
        for (var i = 2; i <= 5; i++) await client.MessageBus().PublishAsync(new HubQueued(i));

        // Counts the one in the handler too
        await waitAsync(() => agent.QueueCount >= 5);
        agent.QueueCount.ShouldBe(5);

        var stopping = shutdown ? app.StopAsync(token) : agent.StopAndDrainAsync().AsTask();
        await Task.Delay(500.Milliseconds(), token);
        state.Release.SetResult();
        await stopping;

        // Without waiting for it, because a process that shuts down ends here
        state.Handled.ShouldBe([1]);
        logs.Lost.ShouldHaveSingleItem().ShouldContain("4 messages from");

        await client.StopAsync(token);
        await app.StopAsync(token);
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
        private readonly ConcurrentQueue<string> _lines = new();

        public string[] Lost => _lines.Where(x => x.Contains("are lost")).ToArray();

        public ILogger CreateLogger(string categoryName) => this;
        public IDisposable? BeginScope<TState>(TState state) where TState : notnull => null;
        public bool IsEnabled(LogLevel logLevel) => logLevel == LogLevel.Warning;

        public void Log<TState>(LogLevel logLevel, EventId eventId, TState state, Exception? exception,
            Func<TState, Exception?, string> formatter)
        {
            if (logLevel == LogLevel.Warning) _lines.Enqueue(formatter(state, exception));
        }

        public void Dispose()
        {
        }
    }
}
