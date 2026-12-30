using System.Collections.Concurrent;
using System.Diagnostics;
using JasperFx.Core;
using Microsoft.Extensions.DependencyInjection;
using Microsoft.Extensions.Hosting;
using Shouldly;
using Wolverine.Util;
using Xunit;

namespace Wolverine.MQTT.Tests;

/// <summary>
///     The publisher stops right after it published to a buffered topic, with the last batch still filling up, and a
///     second application has to receive every message
/// </summary>
[Collection("acceptance")]
public class buffered_sends_reach_the_broker_before_the_host_stops : IAsyncLifetime
{
    private readonly ITestOutputHelper _output;
    private readonly DrainedNumbers theNumbers = new();
    private LocalMqttBroker _broker = null!;
    private IHost _receiver = null!;
    private IHost _publisher = null!;

    public buffered_sends_reach_the_broker_before_the_host_stops(ITestOutputHelper output) => _output = output;

    public async ValueTask InitializeAsync()
    {
        var port = PortFinder.GetAvailablePort();
        _broker = new LocalMqttBroker(port) { Logger = new XUnitLogger(_output, "MQTT") };
        await _broker.StartAsync();

        _receiver = await Host.CreateDefaultBuilder()
            .UseWolverine(opts =>
            {
                opts.ServiceName = "drain-receiver";
                opts.UseMqttWithLocalBroker(port);
                opts.ListenToMqttTopic("drain/numbers");
                opts.Discovery.DisableConventionalDiscovery().IncludeType<DrainedNumberHandler>();
                opts.Services.AddSingleton(theNumbers);
            }).StartAsync();

        _publisher = await Host.CreateDefaultBuilder()
            .UseWolverine(opts =>
            {
                opts.ServiceName = "drain-publisher";
                opts.UseMqttWithLocalBroker(port);
                opts.Discovery.DisableConventionalDiscovery();
                opts.PublishMessage<DrainedNumber>().ToMqttTopic("drain/numbers").BufferedInMemory();
            }).StartAsync();
    }

    public async ValueTask DisposeAsync()
    {
        _publisher.Dispose();
        await _receiver.StopAsync();
        _receiver.Dispose();
        await _broker.StopAsync();
    }

    [Fact]
    public async Task every_message_published_before_the_stop_is_received()
    {
        for (var i = 0; i < 250; i++)
        {
            await _publisher.MessageBus().PublishAsync(new DrainedNumber(i));
        }

        await _publisher.StopAsync(TestContext.Current.CancellationToken);

        var watch = Stopwatch.StartNew();
        while (theNumbers.Received.Count < 250 && watch.Elapsed < 5.Seconds())
        {
            await Task.Delay(50.Milliseconds(), TestContext.Current.CancellationToken);
        }

        theNumbers.Received.Order().ShouldBe(Enumerable.Range(0, 250));
    }
}

public record DrainedNumber(int Number);

public class DrainedNumbers
{
    public ConcurrentBag<int> Received { get; } = [];
}

public class DrainedNumberHandler
{
    public static void Handle(DrainedNumber message, DrainedNumbers numbers) => numbers.Received.Add(message.Number);
}
