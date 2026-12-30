using System.Diagnostics;
using JasperFx.Core;
using Microsoft.Extensions.DependencyInjection;
using Microsoft.Extensions.Hosting;
using Shouldly;
using Wolverine;
using Wolverine.Tracking;
using Wolverine.Transports;
using Wolverine.Transports.Local;
using Xunit;

namespace CoreTests.Transports.Local;

/// <summary>
/// GH-7137. The listener of a global partition slot drains its companion queue when it stops, and the shutdown then
/// drains every local queue. With a handler that outlasts the drain timeout each of the two waited the whole time
/// </summary>
public class a_drained_durable_queue_is_not_waited_for_again_7137 : IAsyncLifetime
{
    private readonly OutlastingWork _work = new();
    private IHost _host = null!;
    private DurableLocalQueue _queue = null!;

    public async ValueTask InitializeAsync()
    {
        _host = await Host.CreateDefaultBuilder()
            .UseWolverine(opts =>
            {
                opts.Discovery.DisableConventionalDiscovery().IncludeType<OutlastingHandler>();
                opts.Services.AddSingleton(_work);
                opts.Policies.UseDurableLocalQueues();
                opts.Durability.DrainTimeout = 1.Seconds();
                opts.PublishMessage<OutlastingMessage>().ToLocalQueue("outlasting");
            }).StartAsync(TestContext.Current.CancellationToken);

        _queue = _host.GetRuntime().Endpoints.AgentForLocalQueue("outlasting").ShouldBeOfType<DurableLocalQueue>();
    }

    public async ValueTask DisposeAsync()
    {
        _work.Release.TrySetResult();
        await _host.StopAsync();
        _host.Dispose();
    }

    private async Task startAHandlerThatGoesOnAsync()
    {
        var before = _work.Entered;
        await _host.MessageBus().PublishAsync(new OutlastingMessage());
        var watch = Stopwatch.StartNew();
        while (_work.Entered == before)
        {
            watch.Elapsed.ShouldBeLessThan(10.Seconds());
            await Task.Delay(10, TestContext.Current.CancellationToken);
        }
    }

    private async Task<TimeSpan> drainAsync()
    {
        var watch = Stopwatch.StartNew();
        // As the listener of a slot does when it stops
        _queue.LatchReceiver();
        await ((IReceiver)_queue).DrainAsync();
        return watch.Elapsed;
    }

    [Fact]
    public async Task the_second_drain_does_not_wait_again()
    {
        await startAHandlerThatGoesOnAsync();

        (await drainAsync()).ShouldBeInRange(900.Milliseconds(), 3.Seconds());
        (await drainAsync()).ShouldBeLessThan(500.Milliseconds());
    }

    [Fact]
    public async Task two_drains_at_the_same_time_both_wait_for_the_one_timeout()
    {
        await startAHandlerThatGoesOnAsync();

        var both = await Task.WhenAll(drainAsync(), drainAsync());
        both.ShouldAllBe(x => x > 900.Milliseconds() && x < 1900.Milliseconds());
    }

    [Fact]
    public async Task a_queue_that_was_started_again_is_waited_for_again()
    {
        await startAHandlerThatGoesOnAsync();
        await drainAsync();

        await ((IListenerCircuit)_queue).StartAsync();
        await startAHandlerThatGoesOnAsync();

        (await drainAsync()).ShouldBeInRange(900.Milliseconds(), 3.Seconds());
    }
}

public record OutlastingMessage;

public class OutlastingWork
{
    private int _entered;
    public int Entered => Volatile.Read(ref _entered);
    public void Enter() => Interlocked.Increment(ref _entered);
    public TaskCompletionSource Release { get; } = new(TaskCreationOptions.RunContinuationsAsynchronously);
}

public class OutlastingHandler
{
    public static async Task Handle(OutlastingMessage message, OutlastingWork work)
    {
        work.Enter();
        await work.Release.Task;
    }
}
