using Microsoft.Extensions.Hosting;
using MQTTnet;
using MQTTnet.Extensions.ManagedClient;
using Shouldly;
using Wolverine.Configuration;
using Wolverine.MQTT.Internals;
using Wolverine.Tracking;
using Wolverine.Util;

namespace Wolverine.MQTT.Tests;

/// <summary>
/// GH-7119. Every connection names a Receive Maximum, so that a broker without a limit of its own does not fill the memory
/// of a node with a paused listener. A value the application names is left alone
/// </summary>
[Collection("acceptance")]
public class receive_maximum_7119
{
    [Fact]
    public async Task is_10000_for_the_default_broker_a_named_broker_and_a_tenant()
    {
        var name = new BrokerName("other7119");
        var (transport, named) = await startAsync(name, _ => { });

        transport.Options.ClientOptions.ReceiveMaximum.ShouldBe((ushort)10_000);
        named.Options.ClientOptions.ReceiveMaximum.ShouldBe((ushort)10_000);
        transport.Tenants.Single().Options.ClientOptions.ReceiveMaximum.ShouldBe((ushort)10_000);
    }

    [Fact]
    public async Task is_what_the_application_says()
    {
        var name = new BrokerName("other7119");
        var (transport, named) = await startAsync(name, x => x.WithReceiveMaximum(50));

        transport.Options.ClientOptions.ReceiveMaximum.ShouldBe((ushort)50);
        named.Options.ClientOptions.ReceiveMaximum.ShouldBe((ushort)50);
        transport.Tenants.Single().Options.ClientOptions.ReceiveMaximum.ShouldBe((ushort)50);
    }

    private static async Task<(MqttTransport, MqttTransport)> startAsync(BrokerName name,
        Action<MqttClientOptionsBuilder> configure)
    {
        var port = PortFinder.GetAvailablePort();
        await using var broker = new LocalMqttBroker(port);
        await broker.StartAsync();

        void connect(ManagedMqttClientOptionsBuilder builder) => builder.WithClientOptions(x =>
        {
            x.WithTcpServer("127.0.0.1", port);
            configure(x);
        });

        using var host = await Host.CreateDefaultBuilder().UseWolverine(opts =>
        {
            opts.Discovery.DisableConventionalDiscovery();
            opts.UseMqtt(connect).AddTenant("red", connect);
            opts.AddNamedMqttBroker(name, connect);
        }).StartAsync(TestContext.Current.CancellationToken);

        var transports = host.GetRuntime().Options.Transports;
        var result = (transports.GetOrCreate<MqttTransport>(), transports.GetOrCreate<MqttTransport>(name));
        await host.StopAsync(TestContext.Current.CancellationToken);
        return result;
    }
}
