using System.Diagnostics;
using JasperFx.Core;
using Microsoft.Extensions.Logging.Abstractions;
using Shouldly;
using Wolverine.Transports;
using Xunit;

namespace CoreTests.Transports;

/// <summary>
/// GH-7118. Back pressure pauses the receive loop of a native ack listener and lets it carry on later. A paused loop
/// must not look like a hung one, and a stop must not wait for it.
/// </summary>
public class receive_loop_pause_7118
{
    private int _iterations;

    private BackgroundReceiveLoop loop() => new(new Uri("test://pause-7118"), NullLogger.Instance, async token =>
    {
        Interlocked.Increment(ref _iterations);
        await Task.Delay(5.Milliseconds(), token);
        return true;
    }, CancellationToken.None);

    [Fact]
    public async Task a_paused_loop_starts_no_more_iterations_until_it_is_resumed()
    {
        await using var theLoop = loop();
        theLoop.Start();
        await waitUntil(() => _iterations > 2);

        theLoop.Pause();

        // The iteration that was running finishes
        await Task.Delay(100.Milliseconds(), TestContext.Current.CancellationToken);
        var whenPaused = _iterations;
        await Task.Delay(300.Milliseconds(), TestContext.Current.CancellationToken);
        _iterations.ShouldBe(whenPaused);

        theLoop.Resume();
        await waitUntil(() => _iterations > whenPaused + 2);
        theLoop.ReceiveLoopStatus.ShouldBe(ReceiveLoopStatus.Running);
    }

    [Fact]
    public async Task a_paused_loop_keeps_its_heartbeat_going()
    {
        await using var theLoop = loop();
        theLoop.Pause();
        theLoop.Start();

        await waitUntil(() => theLoop.LastReceiveLoopActivityAt.HasValue);
        var first = theLoop.LastReceiveLoopActivityAt!.Value;

        await waitUntil(() => theLoop.LastReceiveLoopActivityAt > first.AddMilliseconds(500));
        _iterations.ShouldBe(0);
        theLoop.ReceiveLoopStatus.ShouldBe(ReceiveLoopStatus.Running);
    }

    [Fact]
    public async Task stopping_a_paused_loop_does_not_wait_for_a_resume()
    {
        await using var theLoop = loop();
        theLoop.Pause();
        theLoop.Start();
        await waitUntil(() => theLoop.LastReceiveLoopActivityAt.HasValue);

        var watch = Stopwatch.StartNew();
        await theLoop.StopAsync(10.Seconds());

        watch.Elapsed.ShouldBeLessThan(5.Seconds());
        theLoop.ReceiveLoopStatus.ShouldBe(ReceiveLoopStatus.Stopped);
        _iterations.ShouldBe(0);
    }

    [Fact]
    public async Task pausing_twice_needs_one_resume_and_a_resume_without_a_pause_does_nothing()
    {
        var pause = new ReceivePause();
        pause.Resume();
        await pause.WaitWhilePausedAsync(CancellationToken.None);

        pause.Pause();
        pause.Pause();
        var waiting = pause.WaitWhilePausedAsync(CancellationToken.None).AsTask();
        waiting.IsCompleted.ShouldBeFalse();

        pause.Resume();
        await waiting.WaitAsync(5.Seconds(), TestContext.Current.CancellationToken);
        pause.IsPaused.ShouldBeFalse();
    }

    private static async Task waitUntil(Func<bool> condition)
    {
        var watch = Stopwatch.StartNew();
        while (!condition())
        {
            if (watch.Elapsed > 10.Seconds()) throw new TimeoutException();
            await Task.Delay(10);
        }
    }
}
