using Microsoft.Extensions.Logging;
using Shouldly;
using Wolverine.AzureServiceBus.Internal;
using Xunit;

namespace Wolverine.AzureServiceBus.Tests;

/// <summary>
/// GH-6445. <c>AzureServiceBusHealthCheck.GetBrokerQueueDepthAsync</c> compared the endpoint's scheme with a
/// hard-coded <c>asb</c>, so every endpoint of a named broker got a null depth without asking the broker, and a
/// failed read was swallowed without a log. Neither test needs a broker: the transport has no connection, so a depth
/// read that gets as far as the broker fails, and is logged.
/// </summary>
public class broker_queue_depth_6445
{
    private const string BrokerName = "depth6445";

    [Fact]
    public void a_named_broker_health_check_reports_the_broker_protocol()
    {
        new AzureServiceBusHealthCheck(new AzureServiceBusTransport()).Protocol.ShouldBe("asb");
        new AzureServiceBusHealthCheck(new AzureServiceBusTransport(BrokerName)).Protocol.ShouldBe(BrokerName);
    }

    [Fact]
    public async Task a_queue_on_a_named_broker_is_read_from_that_broker_and_a_failure_is_logged()
    {
        var logger = new CapturingLogger<AzureServiceBusHealthCheck>();
        var healthCheck = new AzureServiceBusHealthCheck(new AzureServiceBusTransport(BrokerName), logger);

        var uri = new Uri($"{BrokerName}://queue/orders");
        (await healthCheck.GetBrokerQueueDepthAsync(uri, TestContext.Current.CancellationToken)).ShouldBeNull();

        // Asked the broker (and failed, as there is no connection), rather than answering null for the scheme
        var entry = logger.Entries.ShouldHaveSingleItem();
        entry.Level.ShouldBe(LogLevel.Warning);
        entry.Exception.ShouldNotBeNull();
        entry.Message.ShouldContain(uri.ToString());
    }

    [Fact]
    public async Task endpoints_this_broker_does_not_answer_for_are_null_without_a_log()
    {
        var logger = new CapturingLogger<AzureServiceBusHealthCheck>();
        var healthCheck = new AzureServiceBusHealthCheck(new AzureServiceBusTransport(BrokerName), logger);

        // Another broker's queue
        (await healthCheck.GetBrokerQueueDepthAsync(new Uri("asb://queue/orders"), TestContext.Current.CancellationToken))
            .ShouldBeNull();

        // A subscription has no queue depth
        (await healthCheck.GetBrokerQueueDepthAsync(new Uri($"{BrokerName}://topic/orders/audit"),
            TestContext.Current.CancellationToken)).ShouldBeNull();

        logger.Entries.ShouldBeEmpty();
    }
}

internal class CapturingLogger<T> : ILogger<T>
{
    public List<(LogLevel Level, string Message, Exception? Exception)> Entries { get; } = new();

    public IDisposable? BeginScope<TState>(TState state) where TState : notnull => null;
    public bool IsEnabled(LogLevel logLevel) => true;

    public void Log<TState>(LogLevel logLevel, EventId eventId, TState state, Exception? exception,
        Func<TState, Exception?, string> formatter)
    {
        Entries.Add((logLevel, formatter(state, exception), exception));
    }
}
