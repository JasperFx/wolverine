using System.Collections.Concurrent;
using IntegrationTests;
using JasperFx.Core;
using Microsoft.Extensions.DependencyInjection;
using Microsoft.Extensions.Hosting;
using Microsoft.Extensions.Logging;
using Shouldly;
using Wolverine.Postgresql;
using Wolverine.Runtime;
using Wolverine.Runtime.Partitioning;
using Wolverine.Tracking;
using Xunit;

namespace Wolverine.RabbitMQ.Tests;

/// <summary>
/// GH-6482. During a global partitioning re-route cool-down the source delivery is deferred without being re-routed.
/// RabbitMQ's DeferAsync puts it straight back on the queue, so it bounced between the broker and the listener for the
/// whole cool-down. The listener now holds the delivery unacked until the cool-down ends, then defers it once.
/// </summary>
public class global_partitioned_re_route_cool_down_6482 : IAsyncLifetime
{
    private static readonly TimeSpan CoolDown = 3.Seconds();

    private readonly DeferralLogRecorder _logs = new();
    private IHost _host = null!;

    public async ValueTask InitializeAsync()
    {
        Gp6482Handler.Reset();

        _host = await Host.CreateDefaultBuilder()
            .ConfigureLogging(logging =>
            {
                logging.AddProvider(_logs);
                logging.SetMinimumLevel(LogLevel.Debug);
            })
            .UseWolverine(opts =>
            {
                opts.Durability.Mode = DurabilityMode.Solo;
                opts.UseRabbitMq().AutoProvision().AutoPurgeOnStartup();

                // The sharded queues are durable listeners, which refuse to start without a message store
                opts.PersistMessagesWithPostgresql(Servers.PostgresConnectionString, "gp6482");

                opts.Discovery.DisableConventionalDiscovery().IncludeType(typeof(Gp6482Handler));

                // The external queue the message arrives on, outside the partitioned topology, so the global
                // partitioning interceptor re-routes it to its slot
                opts.ListenToRabbitQueue("gp6482-source");

                opts.MessagePartitioning.ByMessage<Gp6482Message>(x => x.Id);
                opts.MessagePartitioning.GlobalPartitioned(topology =>
                {
                    topology.UseShardedRabbitQueues("gp6482", 2);
                    topology.Message<Gp6482Message>();
                });
            }).StartAsync();
    }

    public async ValueTask DisposeAsync()
    {
        await _host.StopAsync();
        _host.Dispose();
    }

    [Fact]
    public async Task the_source_waits_out_the_cool_down_instead_of_bouncing_off_the_broker()
    {
        var runtime = _host.GetRuntime();

        // As if a re-route had just timed out: every slot transport cools down. In Solo mode the slots are the
        // companion local queues
        var until = DateTimeOffset.UtcNow.Add(CoolDown);
        foreach (var scheme in new[] { "local", "rabbitmq" })
        {
            runtime.Options.MessagePartitioning.ReRouteCoolDowns.Start(scheme, until);
        }

        var message = new Gp6482Message(Guid.NewGuid().ToString());
        await _host.MessageBus().EndpointFor(new Uri("rabbitmq://queue/gp6482-source")).SendAsync(message);

        var handledAt = await Gp6482Handler.Handled.Task.WaitAsync(30.Seconds(), TestContext.Current.CancellationToken);

        // Handled once the cool-down was over, through the re-route
        handledAt.ShouldBeGreaterThanOrEqualTo(until.AddMilliseconds(-250));

        // Deferred once and held, not redelivered and deferred over and over until the cool-down ended
        _logs.Deferrals.ShouldBe(1);
    }
}

public record Gp6482Message(string Id);

public static class Gp6482Handler
{
    public static TaskCompletionSource<DateTimeOffset> Handled { get; private set; } = newSource();

    private static TaskCompletionSource<DateTimeOffset> newSource() =>
        new(TaskCreationOptions.RunContinuationsAsynchronously);

    public static void Reset() => Handled = newSource();

    public static void Handle(Gp6482Message message) => Handled.TrySetResult(DateTimeOffset.UtcNow);
}

internal sealed class DeferralLogRecorder : ILoggerProvider
{
    private int _deferrals;

    public int Deferrals => _deferrals;

    public ILogger CreateLogger(string categoryName)
    {
        return categoryName.EndsWith(nameof(GlobalPartitionedInterceptor)) ? new Logger(this) : NullLogger.Instance;
    }

    public void Dispose()
    {
    }

    private sealed class Logger(DeferralLogRecorder parent) : ILogger
    {
        public IDisposable? BeginScope<TState>(TState state) where TState : notnull => null;

        public bool IsEnabled(LogLevel logLevel) => true;

        public void Log<TState>(LogLevel logLevel, EventId eventId, TState state, Exception? exception,
            Func<TState, Exception?, string> formatter)
        {
            if (formatter(state, exception).StartsWith("Deferring globally partitioned message"))
            {
                Interlocked.Increment(ref parent._deferrals);
            }
        }
    }

    private sealed class NullLogger : ILogger
    {
        public static readonly NullLogger Instance = new();
        public IDisposable? BeginScope<TState>(TState state) where TState : notnull => null;
        public bool IsEnabled(LogLevel logLevel) => false;

        public void Log<TState>(LogLevel logLevel, EventId eventId, TState state, Exception? exception,
            Func<TState, Exception?, string> formatter)
        {
        }
    }
}
