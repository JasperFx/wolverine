using System.Collections.Concurrent;
using IntegrationTests;
using JasperFx.Resources;
using Marten;
using Microsoft.Extensions.DependencyInjection;
using Microsoft.Extensions.Hosting;
using Microsoft.Extensions.Logging;
using Shouldly;
using Wolverine;
using Wolverine.Marten;
using Wolverine.Tracking;

namespace MartenTests.Bugs;

// GH-6674, end to end: under UseFastEventForwarding a handler appends two events nothing handles. Each is forwarded, has
// no route, and logs once at Debug, named for the event type, and nothing about it reaches Information.
public class fast_event_forwarding_no_route_log_6674
{
    [Fact]
    public async Task appended_events_with_no_route_log_at_debug_named_for_the_event()
    {
        var logs = new CapturingLoggerProvider();

        using var host = await Host.CreateDefaultBuilder()
            .UseWolverine(opts =>
            {
                opts.Discovery.DisableConventionalDiscovery().IncludeType(typeof(OpenTab6674Handler));
                opts.Durability.Mode = DurabilityMode.Solo;
                opts.Policies.AutoApplyTransactions();
                opts.Services.AddMarten(m =>
                    {
                        m.Connection(Servers.PostgresConnectionString);
                        m.DatabaseSchemaName = "forwarding_no_route_6674";
                    })
                    .IntegrateWithWolverine(x => x.UseFastEventForwarding = true);
                opts.Services.AddResourceSetupOnStartup();
            })
            .ConfigureLogging(x => x.ClearProviders().SetMinimumLevel(LogLevel.Debug).AddProvider(logs))
            .StartAsync(TestContext.Current.CancellationToken);

        await host.InvokeMessageAndWaitAsync(new OpenTab6674(Guid.NewGuid()));

        var noRoutes = logs.Records.Where(x => x.Message.StartsWith("No routes can be determined")).ToArray();

        noRoutes.Length.ShouldBe(2);
        noRoutes.ShouldAllBe(x => x.Level == LogLevel.Debug);
        noRoutes.ShouldContain(x => x.Message.StartsWith($"No routes can be determined for event {nameof(TabOpened6674)}#"));
        noRoutes.ShouldContain(x => x.Message.StartsWith($"No routes can be determined for event {nameof(DrinkOrdered6674)}#"));
        noRoutes.ShouldAllBe(x => !x.Message.Contains("Event`1"));
    }

    private class CapturingLoggerProvider : ILoggerProvider, ILogger
    {
        private readonly ConcurrentQueue<(LogLevel Level, string Message)> _records = new();

        public IReadOnlyList<(LogLevel Level, string Message)> Records => _records.ToArray();

        public ILogger CreateLogger(string categoryName) => this;

        public void Dispose()
        {
        }

        public IDisposable? BeginScope<TState>(TState state) where TState : notnull => null;

        public bool IsEnabled(LogLevel logLevel) => true;

        public void Log<TState>(LogLevel logLevel, EventId eventId, TState state, Exception? exception,
            Func<TState, Exception?, string> formatter)
            => _records.Enqueue((logLevel, formatter(state, exception)));
    }
}

public record OpenTab6674(Guid TabId);

public record TabOpened6674(Guid TabId);

public record DrinkOrdered6674(string Drink);

public static class OpenTab6674Handler
{
    public static void Handle(OpenTab6674 command, IDocumentSession session)
        => session.Events.StartStream(command.TabId, new TabOpened6674(command.TabId), new DrinkOrdered6674("Stout"));
}
