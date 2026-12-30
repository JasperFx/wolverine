using Microsoft.Extensions.Logging;
using Shouldly;
using Wolverine.Transports;
using Xunit;

namespace CoreTests.Transports;

public class lost_message_log
{
    private readonly RecordingLogger theLogger = new();
    private readonly LostMessageLog theLog;

    public lost_message_log()
    {
        theLog = new LostMessageLog(theLogger, new Uri("stub://lost"));
    }

    private static Envelope envelope(string type) => new() { Id = Guid.NewGuid(), MessageType = type };

    [Fact]
    public void one_line_with_the_number_the_types_and_the_ids()
    {
        var envelopes = new[] { envelope("order"), envelope("invoice"), envelope("order") };
        foreach (var e in envelopes) theLog.Add(e);

        theLog.Flush();

        var line = theLogger.Lines.ShouldHaveSingleItem();
        line.ShouldContain("3 messages from stub://lost");
        line.ShouldContain("2 x order");
        line.ShouldContain("1 x invoice");
        foreach (var e in envelopes) line.ShouldContain(e.Id.ToString());
    }

    [Fact]
    public void nothing_without_a_lost_message_or_a_second_time()
    {
        theLog.Flush();
        theLogger.Lines.ShouldBeEmpty();

        theLog.Add(envelope("order"));
        theLog.Flush();
        theLog.Flush();
        theLogger.Lines.Length.ShouldBe(1);
    }

    [Fact]
    public void a_long_backlog_names_only_the_first_ids()
    {
        var envelopes = Enumerable.Range(0, LostMessageLog.MaximumIds + 1).Select(_ => envelope("order")).ToArray();
        foreach (var e in envelopes) theLog.Add(e);

        theLog.Flush();

        var line = theLogger.Lines.ShouldHaveSingleItem();
        line.ShouldContain("21 messages");
        line.ShouldContain(envelopes[^2].Id.ToString());
        line.ShouldNotContain(envelopes[^1].Id.ToString());
    }

    [Fact]
    public async Task writes_by_itself_when_nobody_flushes()
    {
        theLog.Add(envelope("order"));
        theLog.Add(envelope("order"));

        var deadline = DateTimeOffset.UtcNow.AddSeconds(20);
        while (theLogger.Lines.Length == 0 && DateTimeOffset.UtcNow < deadline)
        {
            await Task.Delay(50, TestContext.Current.CancellationToken);
        }

        theLogger.Lines.ShouldHaveSingleItem().ShouldContain("2 messages");
    }

    private class RecordingLogger : ILogger
    {
        private readonly List<string> _lines = [];

        public string[] Lines
        {
            get
            {
                lock (_lines) return _lines.ToArray();
            }
        }

        public IDisposable? BeginScope<TState>(TState state) where TState : notnull => null;
        public bool IsEnabled(LogLevel logLevel) => true;

        public void Log<TState>(LogLevel logLevel, EventId eventId, TState state, Exception? exception,
            Func<TState, Exception?, string> formatter)
        {
            logLevel.ShouldBe(LogLevel.Warning);
            lock (_lines) _lines.Add(formatter(state, exception));
        }
    }
}
