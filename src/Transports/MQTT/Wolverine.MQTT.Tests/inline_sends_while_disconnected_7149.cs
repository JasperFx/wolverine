using System.Collections.Concurrent;
using System.Diagnostics;
using JasperFx.Core;
using Microsoft.Extensions.Hosting;
using Microsoft.Extensions.Logging;
using MQTTnet.Extensions.ManagedClient;
using MQTTnet.Server;
using Shouldly;
using Wolverine.Configuration;
using Wolverine.MQTT.Internals;
using Wolverine.Runtime;
using Wolverine.Tracking;
using Wolverine.Util;
using Xunit;

namespace Wolverine.MQTT.Tests;

/// <summary>
///     GH-7149. An inline MQTT endpoint hands its messages to the client's queue in memory, also while the client is
///     disconnected. What a normal stop does with the messages that are still in there
/// </summary>
[Collection("acceptance")]
public class inline_sends_while_disconnected_7149 : IAsyncLifetime
{
    private readonly int _port = PortFinder.GetAvailablePort();
    private readonly ConcurrentQueue<string> theReceivedTopics = new();
    private readonly WarningLog theWarnings = new();
    private MqttServer? _broker;
    private IHost _publisher = null!;

    public async ValueTask InitializeAsync()
    {
        await startBrokerAsync();

        _publisher = await Host.CreateDefaultBuilder()
            .ConfigureLogging(logging => logging.AddProvider(theWarnings))
            .UseWolverine(opts =>
            {
                opts.ServiceName = "inline-publisher";
                opts.Durability.DrainTimeout = 20.Seconds();
                opts.UseMqtt(client => client
                    .WithClientOptions(c => c.WithTcpServer("127.0.0.1", _port))
                    .WithAutoReconnectDelay(500.Milliseconds()));
                opts.Discovery.DisableConventionalDiscovery();
                opts.PublishMessage<InlineOne>().ToMqttTopic("inline/one").SendInline();
                opts.PublishMessage<InlineTwo>().ToMqttTopic("inline/two").SendInline();
            }).StartAsync();
    }

    public async ValueTask DisposeAsync()
    {
        _publisher.Dispose();
        await stopBrokerAsync();
    }

    private async Task startBrokerAsync()
    {
        _broker = new MqttServerFactory().CreateMqttServer(new MqttServerOptionsBuilder()
            .WithDefaultEndpoint().WithDefaultEndpointPort(_port).Build());
        _broker.InterceptingPublishAsync += e =>
        {
            theReceivedTopics.Enqueue(e.ApplicationMessage.Topic);
            return Task.CompletedTask;
        };
        await _broker.StartAsync();
    }

    private async Task stopBrokerAsync()
    {
        if (_broker == null) return;
        await _broker.StopAsync();
        _broker.Dispose();
        _broker = null;
    }

    private async Task publishWhileDisconnectedAsync()
    {
        await stopBrokerAsync();

        var client = _publisher.GetRuntime().Options.Transports.GetOrCreate<MqttTransport>().Client;
        var watch = Stopwatch.StartNew();
        while (client.IsConnected)
        {
            watch.Elapsed.ShouldBeLessThan(10.Seconds());
            await Task.Delay(20, TestContext.Current.CancellationToken);
        }

        for (var i = 0; i < 3; i++) await _publisher.MessageBus().PublishAsync(new InlineOne());
        for (var i = 0; i < 2; i++) await _publisher.MessageBus().PublishAsync(new InlineTwo());
        client.PendingApplicationMessagesCount.ShouldBe(5);
    }

    private string[] lossWarnings() => theWarnings.Messages.Where(x => x.Contains("lost")).ToArray();

    [Fact]
    public async Task a_stop_waits_a_short_time_and_one_warning_names_the_number_and_the_topics()
    {
        await publishWhileDisconnectedAsync();

        var watch = Stopwatch.StartNew();
        await _publisher.StopAsync(TestContext.Current.CancellationToken);
        watch.Elapsed.ShouldBeLessThan(9.Seconds());

        var warning = lossWarnings().ShouldHaveSingleItem();
        warning.ShouldStartWith("5 message(s)");
        warning.ShouldContain("3 x inline/one");
        warning.ShouldContain("2 x inline/two");
    }

    [Fact]
    public async Task what_waits_in_the_queue_is_sent_when_the_client_connects_again_during_the_stop()
    {
        await publishWhileDisconnectedAsync();

        var stopping = _publisher.StopAsync(TestContext.Current.CancellationToken);
        await Task.Delay(1.Seconds(), TestContext.Current.CancellationToken);
        await startBrokerAsync();
        await stopping;

        theReceivedTopics.ShouldBe(["inline/one", "inline/one", "inline/one", "inline/two", "inline/two"]);
        lossWarnings().ShouldBeEmpty();
    }

    [Fact]
    public async Task a_stop_with_nothing_in_the_queue_does_not_wait_for_a_client_that_is_disconnected()
    {
        await stopBrokerAsync();

        var watch = Stopwatch.StartNew();
        await _publisher.StopAsync(TestContext.Current.CancellationToken);

        watch.Elapsed.ShouldBeLessThan(4.Seconds());
        lossWarnings().ShouldBeEmpty();
    }
}

public record InlineOne;

public record InlineTwo;

internal class WarningLog : ILoggerProvider, ILogger
{
    public ConcurrentQueue<string> Messages { get; } = new();

    public ILogger CreateLogger(string categoryName) => this;
    public IDisposable? BeginScope<TState>(TState state) where TState : notnull => null;
    public bool IsEnabled(LogLevel logLevel) => logLevel == LogLevel.Warning;

    public void Log<TState>(LogLevel logLevel, EventId eventId, TState state, Exception? exception,
        Func<TState, Exception?, string> formatter)
    {
        if (IsEnabled(logLevel)) Messages.Enqueue(formatter(state, exception));
    }

    public void Dispose()
    {
    }
}
