using System.Collections.Concurrent;
using IntegrationTests;
using Microsoft.Extensions.Hosting;
using Microsoft.Extensions.Logging;
using Shouldly;
using Wolverine;
using Wolverine.Postgresql;
using Wolverine.Tracking;

namespace PostgresqlTests.Agents;

/// <summary>
/// GH-6250. A Balanced node with DisableAllExternalListeners does not listen on its control endpoint, so it never hears
/// the leader's agent commands, but unless it runs no workloads it can still be assigned agents and can still lead. It
/// warns once at startup and points at <c>Durability.RunAsHttpOnlyNode()</c>.
/// </summary>
public class deaf_balanced_node_warning_6250
{
    public enum Shape
    {
        BalancedWithTheFlag,
        BalancedWithTheFlagAsAnHttpOnlyNode,
        SoloWithTheFlag,
        BalancedWithoutTheFlag,
        CommandStartedBesideTheRunningApplication
    }

    private readonly WarningCapture theWarnings = new();

    private async Task<IHost> startAsync(Shape shape)
    {
        var host = Host.CreateDefaultBuilder()
            .ConfigureLogging(x => x.AddProvider(theWarnings))
            .UseWolverine(opts =>
            {
                opts.ServiceName = "DeafBalancedNode6250";
                opts.Discovery.DisableConventionalDiscovery();
                opts.PersistMessagesWithPostgresql(Servers.PostgresConnectionString, "deaf_node_6250");

                opts.Durability.Mode = shape == Shape.SoloWithTheFlag ? DurabilityMode.Solo : DurabilityMode.Balanced;
                opts.DisableAllExternalListeners = shape != Shape.BalancedWithoutTheFlag;

                if (shape == Shape.BalancedWithTheFlagAsAnHttpOnlyNode)
                {
                    opts.Durability.RunAsHttpOnlyNode();
                }
            }).Build();

        // What kafka-replay does to the host it builds before starting it (GH-6242)
        if (shape == Shape.CommandStartedBesideTheRunningApplication)
        {
            host.GetRuntime().Options.Durability.StartedBesideTheRunningApplication = true;
        }

        await host.StartAsync(TestContext.Current.CancellationToken);
        return host;
    }

    [Fact]
    public async Task a_balanced_node_with_the_flag_warns_once()
    {
        using var host = await startAsync(Shape.BalancedWithTheFlag);

        var warning = theWarnings.Messages.ShouldHaveSingleItem();
        warning.ShouldContain("won't hear the leader's agent commands");
        warning.ShouldContain("opts.Durability.RunAsHttpOnlyNode()");
        warning.ShouldContain("listeners.html#disabling-all-external-listeners");

        await host.StopAsync(TestContext.Current.CancellationToken);
    }

    [Theory]
    [InlineData(Shape.BalancedWithTheFlagAsAnHttpOnlyNode)]
    [InlineData(Shape.SoloWithTheFlag)]
    [InlineData(Shape.BalancedWithoutTheFlag)]
    [InlineData(Shape.CommandStartedBesideTheRunningApplication)]
    public async Task no_warning(Shape shape)
    {
        using var host = await startAsync(shape);

        theWarnings.Messages.ShouldBeEmpty();

        await host.StopAsync(TestContext.Current.CancellationToken);
    }

    // Only the GH-6250 warning
    private sealed class WarningCapture : ILoggerProvider, ILogger
    {
        private readonly ConcurrentQueue<string> _messages = new();

        public IReadOnlyList<string> Messages => _messages.ToArray();

        public ILogger CreateLogger(string categoryName) => this;
        public void Dispose() { }
        public IDisposable? BeginScope<TState>(TState state) where TState : notnull => null;
        public bool IsEnabled(LogLevel logLevel) => logLevel == LogLevel.Warning;

        public void Log<TState>(LogLevel logLevel, EventId eventId, TState state, Exception? exception,
            Func<TState, Exception?, string> formatter)
        {
            if (logLevel != LogLevel.Warning) return;

            var message = formatter(state, exception);
            if (message.Contains("DisableAllExternalListeners is set on a node")) _messages.Enqueue(message);
        }
    }
}
