using IntegrationTests;
using JasperFx.Events;
using JasperFx.Events.Daemon;
using JasperFx.Events.Projections;
using Marten;
using Microsoft.Extensions.Configuration;
using Microsoft.Extensions.DependencyInjection;
using Microsoft.Extensions.Hosting;
using Microsoft.Extensions.Logging;
using Shouldly;
using Wolverine;
using Wolverine.Diagnostics;
using Wolverine.Marten;

namespace MartenTests.Bugs;

// GH-6119. codegen-preview and describe-routing started the whole host, so an application's async daemon (and
// every other hosted service, Kestrel included) started for a command that only reads the handler graph. The
// daemon was then cancelled as the command's host went away, and logged one fail: entry per projection after the
// command's output. Like describe, the commands now start Wolverine alone, in its lightweight mode.
public class Bug_6119_diagnostic_commands_do_not_start_the_async_daemon : PostgresqlContext
{
    [Theory]
    [InlineData("codegen-preview --handler")]
    [InlineData("describe-routing")]
    [InlineData("describe-routing --all")]
    public async Task the_command_answers_without_starting_the_hosts_background_services(string command)
    {
        var logs = new CapturingLoggerProvider();
        var probe = new ProbeHostedService();

        var host = Host.CreateDefaultBuilder()
            .ConfigureLogging(x => x.AddProvider(logs))
            .UseWolverine(opts =>
            {
                opts.Discovery.DisableConventionalDiscovery().IncludeType(typeof(Bug6119Handler));

                opts.Services.AddMarten(m =>
                    {
                        m.Connection(Servers.PostgresConnectionString);
                        m.DatabaseSchemaName = "bug6119";
                        m.Projections.Snapshot<Bug6119Tally>(SnapshotLifecycle.Async);
                    })
                    .IntegrateWithWolverine()
                    .AddAsyncDaemon(DaemonMode.Solo);

                opts.Services.AddSingleton<IHostedService>(probe);
            })
            .Build();

        var input = command switch
        {
            "codegen-preview --handler" => new WolverineDiagnosticsInput
                { Action = "codegen-preview", HandlerFlag = nameof(Bug6119Message) },
            "describe-routing" => new WolverineDiagnosticsInput
                { Action = "describe-routing", MessageTypeArg = nameof(Bug6119Message) },
            _ => new WolverineDiagnosticsInput { Action = "describe-routing", AllFlag = true }
        };

        // The way JasperFx runs a command against a WebApplication: the host already exists
        input.HostBuilder = new PreBuilt(host);

        var succeeded = await new WolverineDiagnosticsCommand().Execute(input);

        succeeded.ShouldBeTrue();

        probe.WasStarted.ShouldBeFalse("A diagnostic command started the host's hosted services");

        logs.Entries.Where(x => x.Category.StartsWith("Marten.Events.Daemon")).ShouldBeEmpty();
        logs.Entries.Where(x => x.Level >= LogLevel.Error).ShouldBeEmpty();
    }

    private sealed class ProbeHostedService : IHostedService
    {
        public bool WasStarted { get; private set; }

        public Task StartAsync(CancellationToken cancellationToken)
        {
            WasStarted = true;
            return Task.CompletedTask;
        }

        public Task StopAsync(CancellationToken cancellationToken) => Task.CompletedTask;
    }

    private sealed record LogEntry(string Category, LogLevel Level, string Message);

    private sealed class CapturingLoggerProvider : ILoggerProvider
    {
        private readonly List<LogEntry> _entries = [];

        public IReadOnlyList<LogEntry> Entries
        {
            get
            {
                lock (_entries) return _entries.ToArray();
            }
        }

        public ILogger CreateLogger(string categoryName) => new CapturingLogger(categoryName, this);

        public void Dispose()
        {
        }

        private sealed class CapturingLogger(string category, CapturingLoggerProvider parent) : ILogger
        {
            public IDisposable? BeginScope<TState>(TState state) where TState : notnull => null;

            public bool IsEnabled(LogLevel logLevel) => true;

            public void Log<TState>(LogLevel logLevel, EventId eventId, TState state, Exception? exception,
                Func<TState, Exception?, string> formatter)
            {
                lock (parent._entries) parent._entries.Add(new LogEntry(category, logLevel, formatter(state, exception)));
            }
        }
    }

    /// <summary>An <see cref="IHostBuilder" /> over a host that is already built.</summary>
    private sealed class PreBuilt(IHost host) : IHostBuilder
    {
        public IDictionary<object, object> Properties { get; } = new Dictionary<object, object>();
        public IHost Build() => host;
        public IHostBuilder ConfigureAppConfiguration(Action<HostBuilderContext, IConfigurationBuilder> configureDelegate) => this;
        public IHostBuilder ConfigureContainer<TContainerBuilder>(Action<HostBuilderContext, TContainerBuilder> configureDelegate) => this;
        public IHostBuilder ConfigureHostConfiguration(Action<IConfigurationBuilder> configureDelegate) => this;
        public IHostBuilder ConfigureServices(Action<HostBuilderContext, IServiceCollection> configureDelegate) => this;
        public IHostBuilder UseServiceProviderFactory<TContainerBuilder>(IServiceProviderFactory<TContainerBuilder> factory) where TContainerBuilder : notnull => this;
        public IHostBuilder UseServiceProviderFactory<TContainerBuilder>(Func<HostBuilderContext, IServiceProviderFactory<TContainerBuilder>> factory) where TContainerBuilder : notnull => this;
    }
}

public record Bug6119Message(Guid Id);

public record Bug6119Counted(int Amount);

public class Bug6119Tally
{
    public Guid Id { get; set; }
    public int Total { get; set; }

    public void Apply(Bug6119Counted e) => Total += e.Amount;
}

public static class Bug6119Handler
{
    public static void Handle(Bug6119Message message, IDocumentSession session)
    {
        session.Events.Append(message.Id, new Bug6119Counted(1));
    }
}
