using JasperFx.Core;
using Microsoft.Extensions.Logging;
using Shouldly;
using Wolverine.Transports;
using Xunit;

namespace CoreTests.Transports;

/// <summary>
/// GH-6218. Some drivers report a call their token cancelled as their own exception (SqlClient throws a
/// SqlException, "Operation cancelled by user."), so a receive loop stopped mid-poll logged its own shutdown as a
/// failed iteration. <see cref="BackgroundReceiveLoop.IsCancellation" /> lets a transport say what that looks like.
/// </summary>
public class receive_loop_driver_cancellation_6218
{
    private sealed class DriverCancelledException : Exception;

    private sealed class ErrorCounter : ILogger
    {
        public int Errors;

        public IDisposable? BeginScope<TState>(TState state) where TState : notnull => null;
        public bool IsEnabled(LogLevel logLevel) => true;

        public void Log<TState>(LogLevel logLevel, EventId eventId, TState state, Exception? exception,
            Func<TState, Exception?, string> formatter)
        {
            if (logLevel >= LogLevel.Error) Interlocked.Increment(ref Errors);
        }
    }

    private readonly TaskCompletionSource thePollIsRunning = new(TaskCreationOptions.RunContinuationsAsynchronously);

    // An iteration that waits inside its "statement" until the loop is cancelled, then fails the way a driver does
    private async Task<bool> pollUntilCancelled(CancellationToken token)
    {
        thePollIsRunning.TrySetResult();

        try
        {
            await Task.Delay(Timeout.Infinite, token);
        }
        catch (OperationCanceledException)
        {
            throw new DriverCancelledException();
        }

        return false;
    }

    private async Task stopMidPollAsync(BackgroundReceiveLoop theLoop)
    {
        theLoop.Start();
        await thePollIsRunning.Task.WaitAsync(5.Seconds());
        await theLoop.StopAsync(5.Seconds());
    }

    [Fact]
    public async Task a_driver_cancellation_after_stop_is_a_stop_not_a_failure()
    {
        var logger = new ErrorCounter();
        var theLoop = new BackgroundReceiveLoop(new Uri("test://loop-6218"), logger, pollUntilCancelled,
            CancellationToken.None, 20.Milliseconds())
        {
            IsCancellation = e => e is DriverCancelledException
        };

        await stopMidPollAsync(theLoop);

        theLoop.ReceiveLoopStatus.ShouldBe(ReceiveLoopStatus.Stopped);
        theLoop.ConsecutiveFailures.ShouldBe(0);
        logger.Errors.ShouldBe(0);
    }

    [Fact]
    public async Task without_the_classifier_the_driver_exception_is_still_a_failure()
    {
        var logger = new ErrorCounter();
        var theLoop = new BackgroundReceiveLoop(new Uri("test://loop-6218"), logger, pollUntilCancelled,
            CancellationToken.None, 20.Milliseconds());

        await stopMidPollAsync(theLoop);

        theLoop.ConsecutiveFailures.ShouldBe(1);
        logger.Errors.ShouldBe(1);
    }
}
