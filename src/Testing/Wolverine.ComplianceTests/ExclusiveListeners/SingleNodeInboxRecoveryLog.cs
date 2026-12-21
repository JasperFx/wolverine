using Microsoft.Extensions.Logging;

namespace Wolverine.ComplianceTests.ExclusiveListeners;

/// <summary>
/// GH-6805. Counts what a single node listener's inbox recovery did with the rows it claimed: queued them
/// ("Recovered ...") or left them to the copy still in flight on the node ("Skipped ..."). Either one means the recovery
/// has been over those rows, which is what a test waits for before it lets the work go on. Add it to a host with
/// <see cref="AddTo" />, which also lets the Debug-level skip through.
/// </summary>
public sealed class SingleNodeInboxRecoveryLog : ILoggerProvider
{
    private int _recovered;
    private int _skipped;

    /// <summary>
    /// Messages a single node listener's inbox recovery claimed and queued
    /// </summary>
    public int Recovered => Volatile.Read(ref _recovered);

    /// <summary>
    /// Messages a single node listener's inbox recovery claimed and left to the copy still in flight on its node
    /// </summary>
    public int Skipped => Volatile.Read(ref _skipped);

    public void AddTo(ILoggingBuilder logging)
    {
        logging.AddProvider(this);
        logging.AddFilter<SingleNodeInboxRecoveryLog>(null, LogLevel.Debug);
    }

    public ILogger CreateLogger(string categoryName) => new Recorder(this);

    public void Dispose()
    {
    }

    private void record(string format, int count)
    {
        if (!format.Contains("single node listener", StringComparison.Ordinal)) return;

        if (format.StartsWith("Recovered", StringComparison.Ordinal))
        {
            Interlocked.Add(ref _recovered, count);
        }
        else if (format.StartsWith("Skipped", StringComparison.Ordinal))
        {
            Interlocked.Add(ref _skipped, count);
        }
    }

    private sealed class Recorder : ILogger
    {
        private readonly SingleNodeInboxRecoveryLog _parent;

        public Recorder(SingleNodeInboxRecoveryLog parent)
        {
            _parent = parent;
        }

        public IDisposable? BeginScope<TState>(TState state) where TState : notnull => null;

        public bool IsEnabled(LogLevel logLevel) => logLevel >= LogLevel.Debug;

        public void Log<TState>(LogLevel logLevel, EventId eventId, TState state, Exception? exception,
            Func<TState, Exception?, string> formatter)
        {
            if (state is not IReadOnlyList<KeyValuePair<string, object?>> values) return;

            string? format = null;
            int? count = null;
            foreach (var (key, value) in values)
            {
                if (key == "{OriginalFormat}") format = value as string;
                else if (key == "Count" && value is int i) count = i;
            }

            if (format != null && count.HasValue) _parent.record(format, count.Value);
        }
    }
}
