using System.Collections.Concurrent;
using System.Diagnostics;
using DotPulsar;
using JasperFx.Core;
using Microsoft.Extensions.DependencyInjection;
using Microsoft.Extensions.Hosting;
using Shouldly;
using Wolverine.Configuration;
using Wolverine.Runtime;
using Wolverine.Transports;
using Xunit;

namespace Wolverine.Pulsar.Tests;

public record PulsarLimitedWork(int Number);

public class PulsarLimitedWorkHandler
{
    public static readonly ConcurrentBag<int> Handled = new();
    public static TaskCompletionSource? Gate;

    public static async Task Handle(PulsarLimitedWork message)
    {
        if (Gate is { } gate) await gate.Task;
        Handled.Add(message.Number);
    }
}

/// <summary>
/// GH-7118. Pulsar's receiver queue refills as the listener empties it. In native ack mode the listener kept on receiving until
/// its in-memory block was full at 10,000 messages. Its BufferingLimits now pause it well before that.
/// </summary>
[Collection("pulsar")]
public class native_ack_back_pressure_7118 : IAsyncLifetime
{
    public ValueTask InitializeAsync()
    {
        PulsarLimitedWorkHandler.Handled.Clear();
        PulsarLimitedWorkHandler.Gate = new TaskCompletionSource(TaskCreationOptions.RunContinuationsAsynchronously);
        return ValueTask.CompletedTask;
    }

    public ValueTask DisposeAsync()
    {
        PulsarLimitedWorkHandler.Gate?.TrySetResult();
        PulsarLimitedWorkHandler.Gate = null;
        return ValueTask.CompletedTask;
    }

    [Fact]
    public async Task a_listener_over_its_limit_stops_receiving_and_carries_on_once_its_backlog_is_handled()
    {
        var topic = $"persistent://public/default/native-ack-7118-{Guid.NewGuid():N}";

        using var host = await Host.CreateDefaultBuilder()
            .UseWolverine(opts =>
            {
                opts.UsePulsar(b => b.ServiceUrl(PulsarContainerFixture.ServiceUrl));
                opts.ListenToPulsarTopic(topic)
                    .SubscriptionName("limited")
                    .SubscriptionInitialPosition(SubscriptionInitialPosition.Earliest)
                    .BufferedInMemory(new BufferingLimits(20, 10))
                    .ProcessInParallelWithNativeAcks()
                    .MaximumParallelMessages(5);

                opts.Discovery.DisableConventionalDiscovery().IncludeType<PulsarLimitedWorkHandler>();
                opts.Durability.DrainTimeout = 2.Seconds();
                opts.PublishMessage<PulsarLimitedWork>().ToPulsarTopic(topic);
            }).StartAsync(TestContext.Current.CancellationToken);

        var runtime = (WolverineRuntime)host.Services.GetRequiredService<IWolverineRuntime>();
        var agent = runtime.Endpoints.ActiveListeners().OfType<ListeningAgent>()
            .Single(x => x.Endpoint.Mode == EndpointMode.NativeAck);
        var listener = agent.Listener.ShouldNotBeNull();

        var bus = host.MessageBus();
        for (var i = 0; i < 60; i++) await bus.SendAsync(new PulsarLimitedWork(i));

        // The handlers are blocked, so everything the listener takes in stays with it
        await waitUntil(() => agent.Status == ListeningStatus.TooBusy, 30.Seconds());

        // A receive that was under way when the listener was paused may still bring in one more batch
        await Task.Delay(500.Milliseconds(), TestContext.Current.CancellationToken);
        var held = agent.QueueCount;
        held.ShouldBeGreaterThan(20);

        for (var i = 60; i < 100; i++) await bus.SendAsync(new PulsarLimitedWork(i));
        await Task.Delay(4.Seconds(), TestContext.Current.CancellationToken);

        agent.Status.ShouldBe(ListeningStatus.TooBusy);
        agent.QueueCount.ShouldBe(held);

        // Paused, not stopped: the listener that received the messages is the one that has to settle them
        agent.Listener.ShouldBeSameAs(listener);

        PulsarLimitedWorkHandler.Gate!.SetResult();
        await waitUntil(() => PulsarLimitedWorkHandler.Handled.Distinct().Count() == 100, 60.Seconds());

        agent.Listener.ShouldBeSameAs(listener);
        agent.Status.ShouldBe(ListeningStatus.Accepting);

        // The pause handed nothing back to the broker
        PulsarLimitedWorkHandler.Handled.Count.ShouldBe(100);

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
