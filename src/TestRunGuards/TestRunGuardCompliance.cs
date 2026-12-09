using System.Diagnostics;
using Shouldly;
using Xunit;

namespace IntegrationTests;

/// <summary>
///     GH-6375: what every suite's <see cref="TestRunGuard" /> has to do on its own server. A suite runs these by deriving
///     a class that names its guard and how to make another lock on its server.
/// </summary>
public abstract class TestRunGuardCompliance
{
    // Taking the fixture makes sure this run holds its lock before a test asks about it
    protected TestRunGuardCompliance(TestRunGuard suiteGuard)
    {
        SuiteGuard = suiteGuard;
    }

    protected TestRunGuard SuiteGuard { get; }

    /// <summary>Another run of this suite, starting the way this one did, that gives up at its first refusal.</summary>
    protected abstract TestRunGuard AnotherRunOfThisSuite();

    /// <summary>A lock of the suite's kind on the suite's server, not yet taken.</summary>
    protected abstract RunLock NewLock();

    [Fact]
    public async Task another_run_of_this_suite_cannot_start_while_this_run_holds_the_server()
    {
        var other = AnotherRunOfThisSuite();

        var refused = await Should.ThrowAsync<TimeoutException>(() => other.InitializeAsync().AsTask());
        refused.Message.ShouldContain(SuiteGuard.Suite);

        await other.DisposeAsync();
    }

    [Fact]
    public async Task a_second_run_waits_for_the_first_and_starts_when_it_finishes()
    {
        // A suite name of this test's own, so nothing else on the server ever holds it
        var suite = $"guard-{Guid.NewGuid():N}";

        var first = new AdHocRunGuard(suite, NewLock()) { Log = TextWriter.Null };
        await first.InitializeAsync();

        var waitingLog = new StringWriter();
        var second = new AdHocRunGuard(suite, NewLock()) { Log = waitingLog };
        var starting = second.InitializeAsync().AsTask();

        // The second run says it is waiting once its first attempt is refused, and does not start
        await waitForAsync(() => waitingLog.ToString().Contains("Waiting for it to finish"), TimeSpan.FromSeconds(30));
        starting.IsCompleted.ShouldBeFalse();

        // The first run finishes: the second starts, it does not stay stuck behind a lock nobody holds
        await first.DisposeAsync();
        await starting.WaitAsync(TimeSpan.FromSeconds(30), TestContext.Current.CancellationToken);
        waitingLog.ToString().ShouldContain("the other run finished");

        await second.DisposeAsync();
    }

    [Fact]
    public async Task a_run_alone_on_the_server_starts_at_once_and_lets_go_when_it_finishes()
    {
        var suite = $"guard-{Guid.NewGuid():N}";

        // Nobody else holds it, so no attempt waits on the server
        var stopwatch = Stopwatch.StartNew();
        var run = new AdHocRunGuard(suite, NewLock()) { MaximumWait = TimeSpan.Zero };
        await run.InitializeAsync();
        stopwatch.Elapsed.ShouldBeLessThan(TimeSpan.FromSeconds(5));
        await run.DisposeAsync();

        // Finishing let go of the lock: the next run takes it at its first attempt, so a run never waits on itself
        var next = new AdHocRunGuard(suite, NewLock()) { MaximumWait = TimeSpan.Zero };
        await next.InitializeAsync();
        await next.DisposeAsync();
    }

    private static async Task waitForAsync(Func<bool> condition, TimeSpan timeout)
    {
        var stopwatch = Stopwatch.StartNew();
        while (!condition())
        {
            if (stopwatch.Elapsed > timeout) throw new TimeoutException("The condition never held");
            await Task.Delay(100, TestContext.Current.CancellationToken);
        }
    }

    private sealed class AdHocRunGuard(string suite, params RunLock[] locks) : TestRunGuard(suite, locks);
}
