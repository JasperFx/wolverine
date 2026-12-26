using Azure.Identity;
using Microsoft.Extensions.Configuration;
using Microsoft.Extensions.Hosting;
using Shouldly;
using Wolverine.Configuration;
using Wolverine.Tracking;
using Xunit;

namespace Wolverine.AzureEventHubs.Tests;

public class NamedConnectionTests
{
    private const string EmulatorValue =
        "Endpoint=sb://localhost:61234;SharedAccessKeyName=RootManageSharedAccessKey;SharedAccessKey=SAS_KEY_VALUE=;UseDevelopmentEmulator=true";

    private static readonly BrokerName theOther = new("other");

    private static async Task<IHost> startAsync(Action<WolverineOptions> configure, params (string Name, string Value)[] connections)
    {
        return await Host.CreateDefaultBuilder()
            .ConfigureAppConfiguration(c => c.AddInMemoryCollection(connections.Select(x =>
                new KeyValuePair<string, string?>($"ConnectionStrings:{x.Name}", x.Value))))
            .UseWolverine(opts =>
            {
                configure(opts);
                opts.StubAllExternalTransports();
            }).StartAsync(TestContext.Current.CancellationToken);
    }

    [Fact]
    public async Task connections_reach_the_default_and_the_named_broker()
    {
        using var host = await startAsync(opts =>
        {
            opts.UseAzureEventHubsUsingNamedConnection("eh");
            opts.AddNamedAzureEventHubsBrokerUsingNamedConnection(theOther, "eh2");
        }, ("eh", EmulatorValue), ("eh2", "https://other.servicebus.windows.net:443/"));

        var transport = host.GetRuntime().Options.AzureEventHubsTransport();
        transport.ConnectionString.ShouldBe(EmulatorValue);
        transport.FullyQualifiedNamespace.ShouldBeNull();

        var other = host.GetRuntime().Options.AzureEventHubsTransport(theOther);
        other.ConnectionString.ShouldBeNull();
        other.FullyQualifiedNamespace.ShouldBe("other.servicebus.windows.net");
        other.TokenCredential.ShouldBeOfType<DefaultAzureCredential>();
    }

    [Fact]
    public async Task a_missing_name_fails_startup()
    {
        var ex = await Should.ThrowAsync<MissingNamedConnectionStringsException>(() =>
            startAsync(opts => opts.UseAzureEventHubsUsingNamedConnection("eh")));

        ex.Message.ShouldContain("builder.AddAzureEventHubs(\"eh\")");
    }

    [Theory]
    [InlineData("https://myns.servicebus.windows.net:443/")]
    [InlineData("myns.servicebus.windows.net")]
    [InlineData("Endpoint=sb://myns.servicebus.windows.net/")]
    [InlineData("Endpoint=https://myns.servicebus.windows.net:443/;EntityPath=orders;ConsumerGroup=group")]
    public void a_namespace_uses_the_credential(string value)
    {
        var transport = new AzureEventHubsTransport();
        var credential = new FakeCredential();

        AzureEventHubsTransportExtensions.ApplyNamedConnection(transport, value, credential);

        transport.FullyQualifiedNamespace.ShouldBe("myns.servicebus.windows.net");
        transport.TokenCredential.ShouldBeSameAs(credential);
        transport.ConnectionString.ShouldBeNull();
    }

    // The SDK would refuse a client for any other hub
    [Fact]
    public void a_single_hub_and_group_are_dropped_from_a_connection_string()
    {
        var transport = new AzureEventHubsTransport();

        AzureEventHubsTransportExtensions.ApplyNamedConnection(transport,
            EmulatorValue + ";EntityPath=orders;ConsumerGroup=group", null);

        transport.ConnectionString.ShouldBe(EmulatorValue);
        transport.TokenCredential.ShouldBeNull();
    }

    [Fact]
    public void a_named_broker_has_hubs_of_its_own()
    {
        var options = new WolverineOptions();
        options.UseAzureEventHubs(EmulatorValue);
        options.AddNamedAzureEventHubsBroker(theOther, "other.servicebus.windows.net", new FakeCredential());

        options.ListenToAzureEventHub("orders");
        options.ListenToAzureEventHubOnNamedBroker(theOther, "orders");
        options.PublishMessage<KeyedMessage>().ToAzureEventHubOnNamedBroker(theOther, "sent");

        options.AzureEventHubsTransport().Hubs.Select(x => x.Uri.ToString()).ShouldBe(["eventhubs://hub/orders"]);
        options.AzureEventHubsTransport(theOther).Hubs.Select(x => x.Uri.ToString()).Order()
            .ShouldBe(["other://hub/orders", "other://hub/sent"]);
    }
}
