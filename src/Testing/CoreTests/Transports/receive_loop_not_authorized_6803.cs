using Bobcat;
using JasperFx.Core;
using Microsoft.Extensions.Logging;
using Microsoft.Extensions.Time.Testing;
using Shouldly;
using Wolverine.Transports;
using Xunit;

namespace CoreTests.Transports;

/// <summary>
/// GH-6803. A permanent permission refusal in a polling listener (an SQS queue policy, a Redis ACL, a database grant)
/// was logged at Error on every iteration, with the back-off capped at one second: an error line a second for the life
/// of the process. It is now its own status, on Kafka's 5 second to 2 minute curve, logged on the first refusal and on
/// every tenth after it
/// </summary>
public class receive_loop_not_authorized_6803
{
    private sealed class AccessDeniedException : Exception;

    private sealed class CountingLogger : ILogger
    {
        public int Errors;
        public int Warnings;

        public IDisposable? BeginScope<TState>(TState state) where TState : notnull => null;
        public bool IsEnabled(LogLevel logLevel) => true;

        public void Log<TState>(LogLevel logLevel, EventId eventId, TState state, Exception? exception,
            Func<TState, Exception?, string> formatter)
        {
            if (logLevel == LogLevel.Error) Interlocked.Increment(ref Errors);
            if (logLevel == LogLevel.Warning) Interlocked.Increment(ref Warnings);
        }
    }

    private static BackgroundReceiveLoop loop(Func<CancellationToken, Task<bool>> body, ILogger logger,
        TimeProvider clock, Func<Exception, bool>? isNotAuthorized = null)
    {
        return new BackgroundReceiveLoop(new Uri("test://loop-6803"), logger, body, CancellationToken.None,
            20.Milliseconds())
        {
            IsNotAuthorized = isNotAuthorized ?? (e => e is AccessDeniedException),
            Clock = clock
        };
    }

    [Theory]
    [InlineData(1, 5)]
    [InlineData(2, 10)]
    [InlineData(3, 20)]
    [InlineData(4, 40)]
    [InlineData(5, 80)]
    [InlineData(6, 120)]
    [InlineData(50, 120)]
    public void the_back_off_doubles_from_five_seconds_to_two_minutes(int refusals, int seconds)
    {
        BackgroundReceiveLoop.NotAuthorizedBackoff(refusals).ShouldBe(seconds.Seconds());
    }

    [Fact]
    public async Task a_refusal_is_reported_as_not_authorized_and_waits_on_the_long_curve()
    {
        var attempts = 0;
        var clock = new FakeTimeProvider();
        var logger = new CountingLogger();

        var theLoop = loop(_ =>
        {
            Interlocked.Increment(ref attempts);
            throw new AccessDeniedException();
        }, logger, clock);

        theLoop.Start();

        await waitUntil(() => theLoop.ReceiveLoopStatus == ReceiveLoopStatus.NotAuthorized);
        Volatile.Read(ref attempts).ShouldBe(1);

        // Not after the one second the old curve would have waited
        clock.Advance(4.Seconds());
        (await SpecAssert.ContinuallyAsync("Volatile.Read(ref attempts)", () => Volatile.Read(ref attempts), 1, 100.Milliseconds(), cancellation: TestContext.Current.CancellationToken)).ShouldBeTrue("Volatile.Read(ref attempts) stays 1 for 100.Milliseconds()");

        clock.Advance(1.Seconds());
        await waitUntil(() => Volatile.Read(ref attempts) == 2);

        await theLoop.DisposeAsync();
    }

    [Fact]
    public async Task a_lasting_refusal_is_logged_on_the_first_attempt_and_every_tenth()
    {
        var attempts = 0;
        var clock = new FakeTimeProvider();
        var logger = new CountingLogger();

        var theLoop = loop(_ =>
        {
            Interlocked.Increment(ref attempts);
            throw new AccessDeniedException();
        }, logger, clock);

        theLoop.Start();

        await waitUntil(() =>
        {
            clock.Advance(2.Minutes());
            return Volatile.Read(ref attempts) >= 20;
        });

        await theLoop.DisposeAsync();

        // One Error for the start of the streak, a Warning on the 10th and 20th, never one per attempt
        logger.Errors.ShouldBe(1);
        logger.Warnings.ShouldBeInRange(1, 2);
    }

    [Fact]
    public async Task an_unauthorized_access_exception_is_classified_without_a_transport_classifier()
    {
        var clock = new FakeTimeProvider();

        var theLoop = new BackgroundReceiveLoop(new Uri("test://loop-6803-uae"), new CountingLogger(),
            _ => throw new InvalidOperationException("wrapped", new UnauthorizedAccessException()),
            CancellationToken.None, 20.Milliseconds())
        {
            Clock = clock
        };

        theLoop.Start();

        await waitUntil(() => theLoop.ReceiveLoopStatus == ReceiveLoopStatus.NotAuthorized);

        await theLoop.DisposeAsync();
    }

    [Fact]
    public async Task a_granted_permission_heals_the_loop()
    {
        var granted = false;
        var clock = new FakeTimeProvider();

        var theLoop = loop(_ => Volatile.Read(ref granted) ? Task.FromResult(false) : throw new AccessDeniedException(),
            new CountingLogger(), clock);

        theLoop.Start();

        await waitUntil(() => theLoop.ReceiveLoopStatus == ReceiveLoopStatus.NotAuthorized);

        Volatile.Write(ref granted, true);

        await waitUntil(() =>
        {
            clock.Advance(5.Seconds());
            return theLoop.ReceiveLoopStatus == ReceiveLoopStatus.Running;
        });

        theLoop.ConsecutiveFailures.ShouldBe(0);

        await theLoop.DisposeAsync();
    }

    [Fact]
    public async Task other_failures_keep_the_short_back_off()
    {
        var attempts = 0;
        var clock = new FakeTimeProvider();

        var theLoop = loop(_ =>
        {
            Interlocked.Increment(ref attempts);
            throw new InvalidOperationException("a blip");
        }, new CountingLogger(), clock);

        theLoop.Start();

        await waitUntil(() =>
        {
            clock.Advance(1.Seconds());
            return Volatile.Read(ref attempts) >= 5;
        });

        theLoop.ReceiveLoopStatus.ShouldBe(ReceiveLoopStatus.Running);

        await theLoop.DisposeAsync();
    }

    private static async Task waitUntil(Func<bool> condition)
    {
        var deadline = DateTimeOffset.UtcNow.AddSeconds(30);
        while (DateTimeOffset.UtcNow < deadline)
        {
            if (condition()) return;
            await Task.Delay(20);
        }

        throw new TimeoutException("Condition never became true");
    }
}
