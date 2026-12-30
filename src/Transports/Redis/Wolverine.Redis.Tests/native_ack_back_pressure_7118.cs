using System.Collections.Concurrent;
using System.Diagnostics;
using JasperFx.Core;
using Microsoft.Extensions.DependencyInjection;
using Microsoft.Extensions.Hosting;
using Shouldly;
using Wolverine.Configuration;
using Wolverine.Runtime;
using Wolverine.Transports;
using Xunit;

namespace Wolverine.Redis.Tests;

public record RedisLimitedWork(int Number);

public class RedisLimitedWorkHandler
{
    public static readonly ConcurrentBag<int> Handled = new();
    public static TaskCompletionSource? Gate;

    public static async Task Handle(RedisLimitedWork message)
    {
        if (Gate is { } gate) await gate.Task;
        Handled.Add(message.Number);
    }
}

/// <summary>
/// GH-7118. Redis does not limit how many stream entries stay pending. In native ack mode the listener kept on receiving until
/// its in-memory block was full at 10,000 messages. Its BufferingLimits now pause it well before that.
/// </summary>
public class native_ack_back_pressure_7118 : IAsyncLifetime
{
    public ValueTask InitializeAsync()
    {
        RedisLimitedWorkHandler.Handled.Clear();
        RedisLimitedWorkHandler.Gate = new TaskCompletionSource(TaskCreationOptions.RunContinuationsAsynchronously);
        return ValueTask.CompletedTask;
    }

    public ValueTask DisposeAsync()
    {
        RedisLimitedWorkHandler.Gate?.TrySetResult();
        RedisLimitedWorkHandler.Gate = null;
        return ValueTask.CompletedTask;
    }

    [Fact]
    public async Task a_listener_over_its_limit_stops_receiving_and_carries_on_once_its_backlog_is_handled()
    {
        var streamKey = $"native-ack-7118-{Guid.NewGuid():N}";

        using var host = await Host.CreateDefaultBuilder()
            .UseWolverine(opts =>
            {
                opts.UseRedisTransport(RedisContainerFixture.ConnectionString).AutoProvision();
                opts.ListenToRedisStream(streamKey, "limited")
                    .BufferedInMemory(new BufferingLimits(20, 10))
                    .ProcessInParallelWithNativeAcks()
                    .MaximumParallelMessages(5)
                    .BlockTimeout(100.Milliseconds())
                    .StartFromBeginning();

                opts.Discovery.DisableConventionalDiscovery().IncludeType<RedisLimitedWorkHandler>();
                opts.Durability.DrainTimeout = 2.Seconds();
                opts.PublishMessage<RedisLimitedWork>().ToRedisStream(streamKey);
            }).StartAsync(TestContext.Current.CancellationToken);

        var runtime = (WolverineRuntime)host.Services.GetRequiredService<IWolverineRuntime>();
        var agent = runtime.Endpoints.ActiveListeners().OfType<ListeningAgent>()
            .Single(x => x.Endpoint.Mode == EndpointMode.NativeAck);
        var listener = agent.Listener.ShouldNotBeNull();

        var bus = host.MessageBus();
        for (var i = 0; i < 60; i++) await bus.SendAsync(new RedisLimitedWork(i));

        // The handlers are blocked, so everything the listener takes in stays with it
        await waitUntil(() => agent.Status == ListeningStatus.TooBusy, 30.Seconds());

        // A receive that was under way when the listener was paused may still bring in one more batch
        await Task.Delay(500.Milliseconds(), TestContext.Current.CancellationToken);
        var held = agent.QueueCount;
        held.ShouldBeGreaterThan(20);

        for (var i = 60; i < 100; i++) await bus.SendAsync(new RedisLimitedWork(i));
        await Task.Delay(4.Seconds(), TestContext.Current.CancellationToken);

        agent.Status.ShouldBe(ListeningStatus.TooBusy);
        agent.QueueCount.ShouldBe(held);

        // Paused, not stopped: the listener that received the messages is the one that has to settle them
        agent.Listener.ShouldBeSameAs(listener);

        RedisLimitedWorkHandler.Gate!.SetResult();
        await waitUntil(() => RedisLimitedWorkHandler.Handled.Distinct().Count() == 100, 60.Seconds());

        agent.Listener.ShouldBeSameAs(listener);
        agent.Status.ShouldBe(ListeningStatus.Accepting);

        // The pause handed nothing back to the broker
        RedisLimitedWorkHandler.Handled.Count.ShouldBe(100);

        await host.StopAsync(TestContext.Current.CancellationToken);
    }

    private static async Task waitUntil(Func<bool> condition, TimeSpan timeout)
    {
        var watch = Stopwatch.StartNew();
        while (!condition())
        {
            if (watch.Elapsed > timeout) throw new TimeoutException();
            await Task.Delay(50);
        }
    }
}
