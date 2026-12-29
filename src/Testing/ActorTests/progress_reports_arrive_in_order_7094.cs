using System.Collections.Concurrent;
using ActorTests.Backends;
using JasperFx.Core;
using Microsoft.Extensions.DependencyInjection;
using Microsoft.Extensions.Hosting;
using Microsoft.Extensions.Logging.Abstractions;
using Shouldly;
using Wolverine;
using Wolverine.Actors;
using Wolverine.RDBMS;
using Wolverine.Tracking;

namespace ActorTests;

// GH-7094. The reports of one long-running step reach an IActorProgressObserver one after another, in the order the step
// made them, however long the observer takes over each, and the step never waits for the observer
public class progress_reports_arrive_in_order_7094
{
    // A step needs nothing but the container and the logger of its application here: no slots and no storage
    private static Task<IHost> startAsync(params IActorProgressObserver[] observers) =>
        Host.CreateDefaultBuilder()
            .UseWolverine(opts =>
            {
                opts.Durability.Mode = DurabilityMode.MediatorOnly;
                opts.Discovery.DisableConventionalDiscovery();
                foreach (var observer in observers) opts.Services.AddSingleton(observer);
            }).StartAsync();

    private static ActorStep startStep(IHost host) =>
        new("actor://backfill/ordered", null, null, host.GetRuntime(), CancellationToken.None);

    [Fact]
    public async Task the_end_of_a_step_does_not_overtake_a_report_the_observer_is_still_busy_with()
    {
        var observer = new HeldObserver(x => x.Transition == ActorProgressTransition.Started);
        using var host = await startAsync(observer);

        var step = startStep(host);
        await Poll.UntilAsync(() => observer.Called.Count == 1);

        step.End(true, null);
        observer.Release();

        await Poll.UntilAsync(() => observer.Delivered.Count == 2);
        observer.Transitions().ShouldBe([ActorProgressTransition.Started, ActorProgressTransition.Completed]);
    }

    [Fact]
    public async Task page_seven_does_not_overtake_page_six()
    {
        var observer = new HeldObserver(x => x.Processed == 6);
        using var host = await startAsync(observer);

        var step = startStep(host);
        step.Report(6, 10);
        await Poll.UntilAsync(() => observer.Called.Any(x => x.Processed == 6));

        // Long enough for the throttle to let page 7 through while the observer is still busy with page 6. However long
        // it really takes, page 7 may only arrive after page 6
        step.Report(7);
        await Task.Delay(ActorStep.Throttle * 2, TestContext.Current.CancellationToken);
        observer.Release();

        await Poll.UntilAsync(() => observer.Delivered.Any(x => x.Processed == 6) &&
                                    observer.Delivered.Any(x => x.Processed == 7));
        observer.Delivered.Where(x => x.Transition == ActorProgressTransition.Progressed).Select(x => x.Processed)
            .ShouldBe([6, 7]);

        step.End(true, null);
    }

    [Fact]
    public async Task a_step_does_not_wait_for_an_observer_that_blocks_its_thread()
    {
        using var observer = new BlockingObserver();
        using var host = await startAsync(observer);

        try
        {
            // Start, report and end a whole step while the observer is still blocked in its first report
            await Task.Run(() =>
            {
                var step = startStep(host);
                step.Report(5, 10);
                step.End(true, null);
            }, TestContext.Current.CancellationToken).WaitAsync(10.Seconds(), TestContext.Current.CancellationToken);

            observer.Delivered.ShouldBeEmpty();
        }
        finally
        {
            observer.Release();
        }

        await Poll.UntilAsync(() => observer.Delivered.Count == 2);
        observer.Delivered.Select(x => x.Transition)
            .ShouldBe([ActorProgressTransition.Started, ActorProgressTransition.Completed]);
    }

    [Fact]
    public async Task an_observer_that_throws_still_hears_the_later_reports()
    {
        var synchronous = new ThrowingObserver(false);
        var asynchronous = new ThrowingObserver(true);
        using var host = await startAsync(synchronous, asynchronous);

        var step = startStep(host);
        step.End(true, null);

        foreach (var observer in new[] { synchronous, asynchronous })
        {
            await Poll.UntilAsync(() => observer.Called.Count == 2);
            observer.Called.ShouldBe([ActorProgressTransition.Started, ActorProgressTransition.Completed]);
        }
    }

    [Fact]
    public async Task a_slow_observer_does_not_hold_up_another_one()
    {
        var slow = new HeldObserver(x => x.Transition == ActorProgressTransition.Started);
        var quick = new HeldObserver(_ => false);

        // The slow one is registered first, so it is always told first
        using var host = await startAsync(slow, quick);

        var step = startStep(host);
        await Poll.UntilAsync(() => slow.Called.Count == 1);
        step.End(true, null);

        await Poll.UntilAsync(() => quick.Delivered.Count == 2);
        quick.Transitions().ShouldBe([ActorProgressTransition.Started, ActorProgressTransition.Completed]);
        slow.Delivered.ShouldBeEmpty();

        slow.Release();
        await Poll.UntilAsync(() => slow.Delivered.Count == 2);
        slow.Transitions().ShouldBe([ActorProgressTransition.Started, ActorProgressTransition.Completed]);
    }
}

// GH-7094. The queue itself, without a step's throttle in front of it
public class the_progress_queue_of_a_step_7094
{
    private const string TheActor = "actor://backfill/queued";

    private static ActorProgress report(ActorProgressTransition transition, long processed = 0) =>
        new() { ActorUri = TheActor, Transition = transition, Processed = processed };

    private static ActorProgressQueue queueFor(params IActorProgressObserver[] observers) =>
        new(TheActor, observers, NullLogger.Instance);

    // The most an observer that fell behind has waiting for it is the start, the latest progress and the end
    [Fact]
    public async Task an_observer_that_falls_behind_hears_the_latest_progress_and_every_start_and_end()
    {
        var observer = new HeldObserver(x => x.Processed == 1);
        var queue = queueFor(observer);

        queue.Enqueue(report(ActorProgressTransition.Progressed, 1));
        await Poll.UntilAsync(() => observer.Called.Count == 1);

        queue.Enqueue(report(ActorProgressTransition.Started));
        for (var i = 2; i <= 1000; i++) queue.Enqueue(report(ActorProgressTransition.Progressed, i));
        queue.Enqueue(report(ActorProgressTransition.Completed, 1000));

        observer.Release();
        await queue.Delivery.WaitAsync(30.Seconds(), TestContext.Current.CancellationToken);

        observer.Delivered.Select(x => (x.Transition, x.Processed)).ShouldBe([
            (ActorProgressTransition.Progressed, 1),
            (ActorProgressTransition.Started, 0),
            (ActorProgressTransition.Progressed, 1000),
            (ActorProgressTransition.Completed, 1000)
        ]);
    }

    [Fact]
    public async Task an_observer_that_never_finishes_is_let_go_some_time_after_the_step_ended()
    {
        var stuck = new HeldObserver(x => x.Transition == ActorProgressTransition.Started);
        var quick = new HeldObserver(_ => false);
        var queue = queueFor(stuck, quick);
        var deliveries = new ActorProgressDeliveries(NullLogger.Instance, 100.Milliseconds());

        queue.Enqueue(report(ActorProgressTransition.Started));
        await Poll.UntilAsync(() => stuck.Called.Count == 1);
        queue.Enqueue(report(ActorProgressTransition.Completed));

        deliveries.StepEnded(queue);
        await Poll.UntilAsync(() => deliveries.Count == 0);

        // Its last report was dropped, so nothing is left once the observer does come back
        stuck.Release();
        await queue.Delivery.WaitAsync(30.Seconds(), TestContext.Current.CancellationToken);
        stuck.Transitions().ShouldBe([ActorProgressTransition.Started]);
        quick.Transitions().ShouldBe([ActorProgressTransition.Started, ActorProgressTransition.Completed]);
    }

    [Fact]
    public async Task a_step_whose_reports_were_all_delivered_is_not_kept()
    {
        var queue = queueFor(new HeldObserver(_ => false));
        var deliveries = new ActorProgressDeliveries(NullLogger.Instance, 1.Hours());

        queue.Enqueue(report(ActorProgressTransition.Completed));
        deliveries.StepEnded(queue);

        await Poll.UntilAsync(() => deliveries.Count == 0);
    }
}

// GH-7094. What a stopping application does about an observer that has not heard how a step ended
public class progress_reports_when_the_application_stops_7094
{
    private static Task<IHost> startAsync(IActorProgressObserver observer, TimeSpan drainTimeout) =>
        Host.CreateDefaultBuilder()
            .UseWolverine(opts =>
            {
                opts.Durability.Mode = DurabilityMode.Solo;
                opts.Durability.DrainTimeout = drainTimeout;
                opts.Discovery.DisableConventionalDiscovery().IncludeType<BackfillActor>();
                new PostgresqlActors().PersistMessages(opts, "actor_progress_7094");
                opts.AddSagaType<BackfillActor>();
                opts.Services.AddSingleton(observer);

                opts.UseActors(actors => actors.GlobalPartitioned(t =>
                    new PostgresqlActors().UseSlots(opts, t, "actor_progress_7094", "steps", 1)));
            }).StartAsync();

    private static ActorStep startStep(IHost host) =>
        new("actor://backfill/stopping", null, null, host.GetRuntime(), CancellationToken.None);

    [Fact]
    public async Task stopping_waits_for_a_slow_observer_to_hear_how_the_step_ended()
    {
        var observer = new HeldObserver(x => x.Transition == ActorProgressTransition.Completed);
        using var host = await startAsync(observer, 30.Seconds());

        startStep(host).End(true, null);
        await Poll.UntilAsync(() => observer.Called.Count == 2);

        // It waits for up to 5 seconds, so it cannot be done in one
        var stopping = host.StopAsync(CancellationToken.None);
        var first = await Task.WhenAny(stopping, Task.Delay(1.Seconds(), TestContext.Current.CancellationToken));
        first.ShouldNotBe(stopping);
        observer.Delivered.Count.ShouldBe(1);

        observer.Release();
        await stopping.WaitAsync(60.Seconds(), TestContext.Current.CancellationToken);
        observer.Transitions().ShouldBe([ActorProgressTransition.Started, ActorProgressTransition.Completed]);
    }

    [Fact]
    public async Task stopping_does_not_wait_forever_for_an_observer_that_never_finishes()
    {
        var observer = new HeldObserver(_ => true);
        using var host = await startAsync(observer, 1.Seconds());

        startStep(host).End(true, null);
        await Poll.UntilAsync(() => observer.Called.Count == 1);

        await host.StopAsync(CancellationToken.None).WaitAsync(60.Seconds(), TestContext.Current.CancellationToken);

        // Given up on: the end it had not heard was dropped
        observer.Release();
        await Poll.UntilAsync(() => observer.Delivered.Count == 1);
        observer.Transitions().ShouldBe([ActorProgressTransition.Started]);
    }
}

/// <summary>
///     Takes its time over the reports it is told to, until it is released. <see cref="Called" /> is what it was told,
///     and <see cref="Delivered" /> what it finished with, as a client it forwards to would see it
/// </summary>
internal class HeldObserver(Func<ActorProgress, bool> holds) : IActorProgressObserver
{
    private readonly TaskCompletionSource _released = new(TaskCreationOptions.RunContinuationsAsynchronously);

    public readonly ConcurrentQueue<ActorProgress> Called = new();
    public readonly ConcurrentQueue<ActorProgress> Delivered = new();

    public ActorProgressTransition[] Transitions() => Delivered.Select(x => x.Transition).ToArray();

    public void Release() => _released.TrySetResult();

    public async ValueTask OnProgressAsync(ActorProgress progress)
    {
        Called.Enqueue(progress);
        if (holds(progress)) await _released.Task;
        Delivered.Enqueue(progress);
    }
}

/// <summary>Blocks the thread it is called on until it is released, as an observer doing synchronous I/O would</summary>
internal sealed class BlockingObserver : IActorProgressObserver, IDisposable
{
    private readonly ManualResetEventSlim _released = new();

    public readonly ConcurrentQueue<ActorProgress> Delivered = new();

    public void Release() => _released.Set();

    public void Dispose() => _released.Dispose();

    public ValueTask OnProgressAsync(ActorProgress progress)
    {
        _released.Wait();
        Delivered.Enqueue(progress);
        return ValueTask.CompletedTask;
    }
}

/// <summary>Fails on every report, before or after its first await</summary>
internal class ThrowingObserver(bool afterAnAwait) : IActorProgressObserver
{
    public readonly ConcurrentQueue<ActorProgressTransition> Called = new();

    public ValueTask OnProgressAsync(ActorProgress progress)
    {
        Called.Enqueue(progress.Transition);
        return afterAnAwait ? throwLaterAsync() : throw new InvalidOperationException("This observer always fails");
    }

    private static async ValueTask throwLaterAsync()
    {
        await Task.Yield();
        throw new InvalidOperationException("This observer always fails");
    }
}
