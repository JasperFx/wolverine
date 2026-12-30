using System.Collections.Concurrent;
using Microsoft.Extensions.Logging;

namespace ActorTests.Specs;

/// <summary>The warnings and errors a host logs, for specifications that check what was logged</summary>
internal sealed class CapturedLog : ILoggerProvider
{
    private readonly ConcurrentQueue<(LogLevel Level, string Message)> _messages = new();

    public bool Has(LogLevel level, params string[] fragments) =>
        _messages.Any(x => x.Level == level && fragments.All(f => x.Message.Contains(f)));

    public int Count(LogLevel level, params string[] fragments) =>
        _messages.Count(x => x.Level == level && fragments.All(f => x.Message.Contains(f)));

    public void Clear() => _messages.Clear();

    public ILogger CreateLogger(string categoryName) => new Logger(this);

    public void Dispose()
    {
    }

    private sealed class Logger(CapturedLog log) : ILogger
    {
        public IDisposable? BeginScope<TState>(TState state) where TState : notnull => null;

        public bool IsEnabled(LogLevel logLevel) => logLevel >= LogLevel.Warning;

        public void Log<TState>(LogLevel logLevel, EventId eventId, TState state, Exception? exception,
            Func<TState, Exception?, string> formatter)
        {
            if (logLevel >= LogLevel.Warning) log._messages.Enqueue((logLevel, formatter(state, exception)));
        }
    }
}
