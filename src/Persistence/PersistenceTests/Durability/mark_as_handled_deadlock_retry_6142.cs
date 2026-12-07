using Microsoft.Extensions.Logging;
using Shouldly;
using Wolverine.RDBMS;
using Xunit;

namespace PersistenceTests.Durability;

/// <summary>
/// GH-6142. A mark-as-handled chosen as a deadlock victim is retried by the store and logged below Error, so only a
/// deadlock that outlasts the retries, or a different failure, reaches DurableReceiver's retry block (which logs at
/// Error).
/// </summary>
public class mark_as_handled_deadlock_retry_6142
{
    private readonly RecordingLogger theLogger = new();

    private static bool isDeadlock(Exception e) => e is FakeDeadlockException;

    private Task markAsync(Func<Task> mark) => MarkAsHandledDeadlockRetry.ExecuteAsync(1, "main", mark, isDeadlock,
        theLogger, CancellationToken.None);

    [Fact]
    public async Task a_deadlock_is_retried_and_logged_at_information()
    {
        var calls = 0;
        await markAsync(() =>
        {
            calls++;
            return calls == 1 ? throw new FakeDeadlockException() : Task.CompletedTask;
        });

        calls.ShouldBe(2);
        theLogger.Levels.ShouldBe([LogLevel.Information]);
    }

    [Fact]
    public async Task a_deadlock_wrapped_in_another_exception_is_retried()
    {
        var calls = 0;
        await markAsync(() =>
        {
            calls++;
            return calls == 1
                ? throw new InvalidOperationException("wrapper", new FakeDeadlockException())
                : Task.CompletedTask;
        });

        calls.ShouldBe(2);
    }

    [Fact]
    public async Task a_deadlock_on_the_last_attempt_goes_back_to_the_caller()
    {
        var calls = 0;
        await Should.ThrowAsync<FakeDeadlockException>(() => markAsync(() =>
        {
            calls++;
            throw new FakeDeadlockException();
        }));

        calls.ShouldBe(MarkAsHandledDeadlockRetry.Attempts);
        theLogger.Levels.Count.ShouldBe(MarkAsHandledDeadlockRetry.Attempts - 1);
    }

    [Fact]
    public async Task any_other_failure_is_not_retried()
    {
        var calls = 0;
        await Should.ThrowAsync<TimeoutException>(() => markAsync(() =>
        {
            calls++;
            throw new TimeoutException();
        }));

        calls.ShouldBe(1);
        theLogger.Levels.ShouldBeEmpty();
    }

    private class FakeDeadlockException : Exception;

    private class RecordingLogger : ILogger
    {
        public List<LogLevel> Levels { get; } = [];

        public IDisposable? BeginScope<TState>(TState state) where TState : notnull => null;

        public bool IsEnabled(LogLevel logLevel) => true;

        public void Log<TState>(LogLevel logLevel, EventId eventId, TState state, Exception? exception,
            Func<TState, Exception?, string> formatter)
        {
            Levels.Add(logLevel);
        }
    }
}
