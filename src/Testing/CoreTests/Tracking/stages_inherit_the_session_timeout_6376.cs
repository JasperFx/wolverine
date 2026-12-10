using JasperFx.Core;
using Microsoft.Extensions.Hosting;
using Shouldly;
using Wolverine;
using Wolverine.Tracking;
using Xunit;

namespace CoreTests.Tracking;

// GH-6376, reported and diagnosed by Petteroe. A secondary stage (AddStage(), and so
// PauseThenCatchUpOnMartenDaemonActivity()) runs in a child TrackedSession. The child copied most of the parent's
// settings but not Timeout or AssertNoTimeout, so a stage gave up after the 5 second default however long the
// session allowed, and asserted on a timeout the session had opted out of with DoNotAssertOnTimeout().
public class stages_inherit_the_session_timeout_6376
{
    [Fact]
    public async Task a_stage_gets_the_session_timeout_and_timeout_assertion()
    {
        using var host = await Host.CreateDefaultBuilder()
            .UseWolverine(opts => opts.Discovery.DisableConventionalDiscovery())
            .StartAsync(TestContext.Current.CancellationToken);

        // Longer than the 5 second default, which is what the reported session asked for
        var parent = new TrackedSession(host)
        {
            Timeout = 60.Seconds(),
            AssertNoTimeout = false
        };

        var child = new TrackedSession(parent, (_, _, _) => Task.CompletedTask);

        child.Timeout.ShouldBe(60.Seconds());
        child.AssertNoTimeout.ShouldBeFalse();
    }

    [Fact]
    public async Task a_stage_runs_under_the_session_timeout()
    {
        using var host = await Host.CreateDefaultBuilder()
            .UseWolverine(opts => opts.Discovery.DisableConventionalDiscovery())
            .StartAsync(TestContext.Current.CancellationToken);

        // The stage takes 3 seconds: inside the 5 second default, outside the session's 1 second. It times out
        // only if the stage runs under the session's Timeout.
        var ex = await Should.ThrowAsync<TimeoutException>(async () =>
        {
            await host.TrackActivity()
                .Timeout(1.Seconds())
                .AddStage((_, _, _) => Task.Delay(3.Seconds()))
                .ExecuteAndWaitAsync(_ => Task.CompletedTask);
        });

        ex.Message.ShouldContain("timed out before all activity completed");
    }

    [Fact]
    public async Task DoNotAssertOnTimeout_reaches_a_stage()
    {
        using var host = await Host.CreateDefaultBuilder()
            .UseWolverine(opts =>
            {
                opts.Discovery.DisableConventionalDiscovery().IncludeType(typeof(HeldUntilReleased6376Handler));
            })
            .StartAsync(TestContext.Current.CancellationToken);

        var release = new TaskCompletionSource(TaskCreationOptions.RunContinuationsAsynchronously);
        HeldUntilReleased6376Handler.Release = release.Task;

        try
        {
            // The stage's message is held until the test ends, so the stage's activity never completes and the
            // stage times out. The session opted out of asserting on that, so the stage must not throw.
            var session = await host.TrackActivity()
                .Timeout(1.Seconds())
                .DoNotAssertOnTimeout()
                .AddStage((_, context, _) => context.PublishAsync(new HeldUntilReleased6376()).AsTask())
                .ExecuteAndWaitAsync(_ => Task.CompletedTask);

            session.ShouldNotBeNull();
        }
        finally
        {
            release.TrySetResult();
        }
    }
}

public record HeldUntilReleased6376;

public static class HeldUntilReleased6376Handler
{
    public static Task Release { get; set; } = Task.CompletedTask;

    public static Task Handle(HeldUntilReleased6376 message) => Release;
}
