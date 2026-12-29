using System.Diagnostics;
using Bobcat;
using JasperFx.Core;
using Microsoft.Extensions.Logging.Abstractions;
using Shouldly;
using Wolverine.Transports;
using Xunit;

namespace CoreTests.Transports;

// GH-3236: BackgroundReceiveLoop standardizes polling-listener loops (managed task, catch->backoff->continue,
// idle delay, heartbeat, fault detection, safe teardown) and reports loop health for EndpointHealthSnapshot.
public class background_receive_loop_3236
{
    private static BackgroundReceiveLoop loop(Func<CancellationToken, Task<bool>> body, TimeSpan? idle = null)
        => new(new Uri("test://loop"), NullLogger.Instance, body, CancellationToken.None, idle ?? 20.Milliseconds());

    [Fact]
    public void status_is_not_started_before_start()
    {
        var theLoop = loop(_ => Task.FromResult(true));
        theLoop.ReceiveLoopStatus.ShouldBe(ReceiveLoopStatus.NotStarted);
        theLoop.LastReceiveLoopActivityAt.ShouldBeNull();
    }

    [Fact]
    public async Task running_and_heartbeat_advances_while_iterating()
    {
        var count = 0;
        // Idle iterations (return false) so the loop paces itself with the idle delay rather than hot-spinning.
        var theLoop = loop(_ =>
        {
            Interlocked.Increment(ref count);
            return Task.FromResult(false);
        });

        theLoop.Start();
        theLoop.ReceiveLoopStatus.ShouldBe(ReceiveLoopStatus.Running);

        await waitUntil(() => count > 2);
        var first = theLoop.LastReceiveLoopActivityAt;
        first.ShouldNotBeNull();

        await waitUntil(() => count > 6);
        theLoop.LastReceiveLoopActivityAt!.Value.ShouldBeGreaterThanOrEqualTo(first.Value);

        await theLoop.DisposeAsync();
    }

    [Fact]
    public async Task exceptions_increment_consecutive_failures_keep_running_then_recover()
    {
        var fail = true;
        var theLoop = loop(_ =>
        {
            if (Volatile.Read(ref fail))
            {
                throw new InvalidOperationException("boom");
            }

            return Task.FromResult(false);
        }, idle: 10.Milliseconds());

        theLoop.Start();
        await waitUntil(() => theLoop.ConsecutiveFailures >= 2);

        // The loop keeps running through failures (it does not silently die).
        theLoop.ReceiveLoopStatus.ShouldBe(ReceiveLoopStatus.Running);

        Volatile.Write(ref fail, false);
        await waitUntil(() => theLoop.ConsecutiveFailures == 0);

        await theLoop.DisposeAsync();
    }

    [Fact]
    public async Task a_hung_iteration_freezes_the_heartbeat()
    {
        var entered = new TaskCompletionSource(TaskCreationOptions.RunContinuationsAsynchronously);

        var theLoop = loop(async token =>
        {
            entered.TrySetResult();
            // Hang until the loop is cancelled (DisposeAsync below). Token-aware so teardown is clean.
            await Task.Delay(Timeout.Infinite, token);
            return true;
        });

        theLoop.Start();
        await entered.Task.WaitAsync(5.Seconds(), TestContext.Current.CancellationToken); // heartbeat was bumped before the iteration call
        var frozen = theLoop.LastReceiveLoopActivityAt;
        frozen.ShouldNotBeNull();

        // While the iteration is hung, the heartbeat stops advancing — this is exactly the "Accepting but not
        // consuming" signal an external monitor reads.
        (await SpecAssert.ContinuallyAsync(() => theLoop.LastReceiveLoopActivityAt == frozen, TimeSpan.FromMilliseconds(100), cancellation: TestContext.Current.CancellationToken)).ShouldBeTrue("theLoop.LastReceiveLoopActivityAt stays frozen for 100ms");

        // Cancellation unblocks the hung Task.Delay; the loop observes the OCE and stops cleanly.
        await theLoop.DisposeAsync();
    }

    [Fact]
    public async Task stop_async_cancels_and_marks_stopped()
    {
        var theLoop = loop(_ => Task.FromResult(false));
        theLoop.Start();
        await Task.Delay(30, TestContext.Current.CancellationToken);

        await theLoop.StopAsync(2.Seconds());

        theLoop.ReceiveLoopStatus.ShouldBe(ReceiveLoopStatus.Stopped);
        await theLoop.DisposeAsync();
    }

    [Fact]
    public async Task wake_interrupts_the_idle_delay()
    {
        var iterations = 0;
        var secondIteration = new TaskCompletionSource(TaskCreationOptions.RunContinuationsAsynchronously);
        var theLoop = loop(_ =>
        {
            if (Interlocked.Increment(ref iterations) == 2)
            {
                secondIteration.TrySetResult();
            }

            return Task.FromResult(false);
        }, TimeSpan.FromHours(1));

        theLoop.Start();
        await waitUntil(() => Volatile.Read(ref iterations) == 1);
        theLoop.Wake();

        await secondIteration.Task.WaitAsync(5.Seconds(), TestContext.Current.CancellationToken);
        await theLoop.DisposeAsync();
    }

    [Fact]
    public async Task wake_bursts_are_coalesced_and_interrupt_a_work_delay()
    {
        await using var theLoop = loop(_ => Task.FromResult(true));

        for (var i = 0; i < 1000; i++)
        {
            theLoop.Wake();
        }

        (await theLoop.WaitForWakeupOrTimeoutAsync(TimeSpan.FromHours(1), TestContext.Current.CancellationToken))
            .ShouldBeTrue();

        var stopwatch = Stopwatch.StartNew();
        (await theLoop.WaitForWakeupOrTimeoutAsync(100.Milliseconds(), TestContext.Current.CancellationToken))
            .ShouldBeFalse();
        stopwatch.Elapsed.ShouldBeGreaterThanOrEqualTo(50.Milliseconds());

        var interruptedWait = theLoop.WaitForWakeupOrTimeoutAsync(TimeSpan.FromHours(1),
            TestContext.Current.CancellationToken);
        theLoop.Wake();
        (await interruptedWait.WaitAsync(5.Seconds(), TestContext.Current.CancellationToken)).ShouldBeTrue();
    }

    // GH-3434: the Kafka listener used to await this loop with Timeout.InfiniteTimeSpan, so a consume loop wedged
    // in a blocking IConsumer.Consume(token) that never observed cancellation hung host shutdown forever. StopAsync
    // must honor its finite budget and return even when the iteration ignores the token entirely.
    [Fact]
    public async Task stop_async_returns_within_budget_when_iteration_ignores_cancellation()
    {
        using var release = new ManualResetEventSlim(false);
        var entered = new TaskCompletionSource(TaskCreationOptions.RunContinuationsAsynchronously);

        var theLoop = loop(_ =>
        {
            entered.TrySetResult();
            // Block synchronously, ignoring the cancellation token — exactly the wedged Consume shape.
            release.Wait();
            return Task.FromResult(true);
        });

        theLoop.Start();
        await entered.Task.WaitAsync(5.Seconds(), TestContext.Current.CancellationToken);

        var stopwatch = Stopwatch.StartNew();
        await theLoop.StopAsync(200.Milliseconds());
        stopwatch.Stop();

        // Before the fix an infinite await never returned; now the finite budget bounds it.
        stopwatch.Elapsed.ShouldBeLessThan(2.Seconds());

        // Let the wedged iteration unwind so the background task can exit cleanly.
        release.Set();
        await theLoop.DisposeAsync();
    }

    private static async Task waitUntil(Func<bool> condition, int timeoutMs = 5000)
    {
        var stopwatch = Stopwatch.StartNew();
        while (!condition() && stopwatch.ElapsedMilliseconds < timeoutMs)
        {
            await Task.Delay(10);
        }

        condition().ShouldBeTrue();
    }
}
