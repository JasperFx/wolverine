using System.Collections.Concurrent;
using Microsoft.Extensions.Hosting;
using Microsoft.Extensions.Logging;
using Microsoft.Extensions.Logging.Abstractions;
using Shouldly;
using Wolverine;
using Wolverine.Sqlite;
using Wolverine.Runtime.Agents;

namespace SqliteTests;

/// <summary>
///     GH-6964. With <c>DurabilityAgentEnabled = false</c> startup applies no message store schema, but Solo mode still
///     cleared the node tables and released inbox and outbox ownership at startup. On a database where nothing else had
///     applied the schema the host failed to start with "no such table" on wolverine_nodes (SQLite). A Solo node with the agent off
///     now checks for the storage first and skips that bookkeeping, with one line saying why, when it isn't there.
/// </summary>
public class solo_mode_without_the_durability_agent_6964 : IDisposable
{
    // A new database file each time, so nothing has applied the schema to it
    private readonly SqliteTestDatabase _database = Servers.CreateDatabase("solo_no_agent_6964");

    private readonly ErrorLogCapture theErrors = new();

    public void Dispose() => _database.Dispose();

    private IHostBuilder buildHost(bool durabilityAgentEnabled)
    {
        return Host.CreateDefaultBuilder()
            .ConfigureLogging(x => x.AddProvider(theErrors))
            .UseWolverine(opts =>
            {
                opts.ServiceName = "SoloNoAgent6964";
                opts.Discovery.DisableConventionalDiscovery();
                opts.PersistMessagesWithSqlite(_database.ConnectionString);
                opts.Durability.Mode = DurabilityMode.Solo;
                opts.Durability.DurabilityAgentEnabled = durabilityAgentEnabled;
            });
    }

    [Fact]
    public async Task a_solo_node_without_the_durability_agent_starts_on_a_database_without_the_schema()
    {
        using var host = await buildHost(false).StartAsync(TestContext.Current.CancellationToken);

        await host.StopAsync(TestContext.Current.CancellationToken);

        theErrors.Messages.ShouldBeEmpty();

        // and it says why it skipped the node bookkeeping
        theErrors.Information.ShouldContain(x => x.Contains("DurabilityAgentEnabled") && x.Contains("missing"));
    }

    [Fact]
    public async Task a_solo_node_without_the_durability_agent_starts_on_a_database_with_the_schema()
    {
        // The schema built by a host with the agent on, as a deployment that turned the agent off later would have
        using (var schemaHost = await buildHost(true).StartAsync(TestContext.Current.CancellationToken))
        {
            await schemaHost.StopAsync(TestContext.Current.CancellationToken);
        }

        using var host = await buildHost(false).StartAsync(TestContext.Current.CancellationToken);

        await host.StopAsync(TestContext.Current.CancellationToken);

        theErrors.Messages.ShouldBeEmpty();

        // With the schema there, Solo startup clears and releases as it always has
        theErrors.Information.ShouldNotContain(x => x.Contains("DurabilityAgentEnabled") && x.Contains("missing"));
    }

    /// <summary>
    ///     What the node agent controller logs at Information and above. Startup errors from it are what a missing
    ///     node table used to cause; the scheduled message poller's own complaints about a missing schema are not
    ///     this issue
    /// </summary>
    private sealed class ErrorLogCapture : ILoggerProvider
    {
        private readonly ConcurrentQueue<(LogLevel Level, string Message)> _messages = new();

        public IReadOnlyList<string> Messages =>
            _messages.Where(x => x.Level >= LogLevel.Error).Select(x => x.Message).ToArray();

        public IReadOnlyList<string> Information =>
            _messages.Where(x => x.Level == LogLevel.Information).Select(x => x.Message).ToArray();

        public ILogger CreateLogger(string categoryName) =>
            categoryName.EndsWith(nameof(NodeAgentController)) ? new Capture(this) : NullLogger.Instance;

        public void Dispose() { }

        private sealed class Capture(ErrorLogCapture parent) : ILogger
        {
            public IDisposable? BeginScope<TState>(TState state) where TState : notnull => null;
            public bool IsEnabled(LogLevel logLevel) => logLevel >= LogLevel.Information;

            public void Log<TState>(LogLevel logLevel, EventId eventId, TState state, Exception? exception,
                Func<TState, Exception?, string> formatter)
            {
                if (logLevel < LogLevel.Information) return;
                parent._messages.Enqueue((logLevel, formatter(state, exception) + Environment.NewLine + exception));
            }
        }
    }
}
