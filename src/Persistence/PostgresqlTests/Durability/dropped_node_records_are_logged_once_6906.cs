using System.Collections.Concurrent;
using IntegrationTests;
using JasperFx.Core;
using Microsoft.Extensions.Hosting;
using Microsoft.Extensions.Logging;
using Shouldly;
using Wolverine;
using Wolverine.Postgresql;
using Wolverine.Runtime.Agents;
using Wolverine.Tracking;

namespace PostgresqlTests.Durability;

/// <summary>
///     GH-6906, a follow-up to GH-6904. With <c>DurabilityAgentEnabled = false</c> the message store drops node records
///     on purpose, as it does the rest of the durability agent's work, but said nothing about it: a test that read the
///     records back found none and had no clue why. The first dropped node record now logs one line naming the setting.
/// </summary>
public class dropped_node_records_are_logged_once_6906
{
    private readonly NodeRecordLogCapture theLogs = new();

    private async Task<IHost> startAsync(bool durabilityAgentEnabled)
    {
        // With the durability agent off, startup applies no schema, but Solo mode still clears the node tables. Run
        // first on a fresh database (or alone), the host then failed to start with 42P01 on
        // dropped_nodes_6906.wolverine_nodes; it only passed when the other test had created the schema. Build the
        // schema first with the agent on, so the test no longer depends on the order its tests run in.
        if (!durabilityAgentEnabled)
        {
            using var schemaHost = await buildHost(true).StartAsync(TestContext.Current.CancellationToken);
            await schemaHost.StopAsync(TestContext.Current.CancellationToken);
        }

        return await buildHost(durabilityAgentEnabled)
            .ConfigureLogging(x => x.AddProvider(theLogs))
            .StartAsync(TestContext.Current.CancellationToken);
    }

    private static IHostBuilder buildHost(bool durabilityAgentEnabled)
    {
        return Host.CreateDefaultBuilder()
            .UseWolverine(opts =>
            {
                opts.ServiceName = "DroppedNodeRecords6906";
                opts.Discovery.DisableConventionalDiscovery();
                opts.PersistMessagesWithPostgresql(Servers.PostgresConnectionString, "dropped_nodes_6906");
                opts.Durability.Mode = DurabilityMode.Solo;
                opts.Durability.DurabilityAgentEnabled = durabilityAgentEnabled;
            });
    }

    private static NodeRecord record(IHost host) => new()
    {
        NodeNumber = host.GetRuntime().Options.Durability.AssignedNodeNumber,
        RecordType = NodeRecordType.AgentStarted,
        Description = "GH-6906"
    };

    [Fact]
    public async Task the_first_dropped_node_record_logs_one_line_naming_the_setting()
    {
        using var host = await startAsync(false);
        var nodes = host.GetRuntime().Storage.Nodes;

        await nodes.LogRecordsAsync(record(host));
        await nodes.LogRecordsAsync(record(host), record(host));

        var message = theLogs.Messages.ShouldHaveSingleItem();
        message.ShouldContain("DurabilityAgentEnabled");

        await host.StopAsync(TestContext.Current.CancellationToken);
    }

    [Fact]
    public async Task nothing_is_logged_when_the_durability_agent_is_on()
    {
        using var host = await startAsync(true);

        await host.GetRuntime().Storage.Nodes.LogRecordsAsync(record(host));

        theLogs.Messages.ShouldBeEmpty();

        await host.StopAsync(TestContext.Current.CancellationToken);
    }

    private sealed class NodeRecordLogCapture : ILoggerProvider, ILogger
    {
        private readonly ConcurrentQueue<string> _messages = new();

        public IReadOnlyList<string> Messages => _messages.ToArray();

        public ILogger CreateLogger(string categoryName) => this;
        public void Dispose() { }
        public IDisposable? BeginScope<TState>(TState state) where TState : notnull => null;
        public bool IsEnabled(LogLevel logLevel) => logLevel >= LogLevel.Information;

        public void Log<TState>(LogLevel logLevel, EventId eventId, TState state, Exception? exception,
            Func<TState, Exception?, string> formatter)
        {
            var message = formatter(state, exception);
            if (message.Contains("node record", StringComparison.OrdinalIgnoreCase) &&
                message.Contains("DurabilityAgentEnabled"))
            {
                _messages.Enqueue(message);
            }
        }
    }
}
