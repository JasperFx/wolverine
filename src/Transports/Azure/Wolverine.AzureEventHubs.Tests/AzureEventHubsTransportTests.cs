using Azure;
using Azure.Core;
using Azure.Identity;
using NSubstitute;
using Shouldly;
using Wolverine.Configuration;
using Wolverine.Runtime;
using Wolverine.Transports;
using Xunit;

namespace Wolverine.AzureEventHubs.Tests;

public class AzureEventHubsTransportTests
{
    private const string Namespace = "mine.servicebus.windows.net";

    private const string ConnectionString =
        $"Endpoint=sb://{Namespace}/;SharedAccessKeyName=RootManageSharedAccessKey;SharedAccessKey=super-secret=";

    [Theory]
    [InlineData("eventhubs://hub")]
    [InlineData("eventhubs://hub/one/two")]
    [InlineData("eventhubs://queue/one")]
    public void rejects_a_malformed_uri(string uri)
    {
        Should.Throw<ArgumentOutOfRangeException>(() => new AzureEventHubsTransport().GetOrCreateEndpoint(new Uri(uri)))
            .Message.ShouldContain("eventhubs://hub/{eventHubName}");
    }

    [Fact]
    public void the_connection_string_is_described_without_its_key()
    {
        var transport = new AzureEventHubsTransport { ConnectionString = ConnectionString };

        transport.ConnectionSummary!.ShouldContain(Namespace);
        transport.ConnectionSummary!.ShouldNotContain("super-secret");
        transport.DescribeEndpoint().ShouldBe(Namespace);
        transport.ResourceUri.ShouldBe(new Uri($"eventhubs://{Namespace}"));
    }

    [Fact]
    public void a_shared_access_signature_is_masked_too()
    {
        var transport = new AzureEventHubsTransport
        {
            ConnectionString = $"Endpoint=sb://{Namespace}/;SharedAccessSignature=SharedAccessSignature sr=x&sig=super-secret"
        };

        transport.ConnectionSummary!.ShouldNotContain("super-secret");
    }

    [Fact]
    public void describing_an_unconfigured_or_malformed_connection_does_not_throw()
    {
        new AzureEventHubsTransport().DescribeEndpoint().ShouldBeNull();
        new AzureEventHubsTransport().ResourceUri.ShouldBe(new Uri("eventhubs://"));
        new AzureEventHubsTransport { ConnectionString = "nonsense" }.DescribeEndpoint().ShouldBeNull();
    }

    [Fact]
    public async Task each_way_to_connect_builds_a_producer()
    {
        var configurations = new Action<WolverineOptions>[]
        {
            x => x.UseAzureEventHubs(ConnectionString),
            x => x.UseAzureEventHubs(Namespace, new DefaultAzureCredential()),
            x => x.UseAzureEventHubs(Namespace, new AzureNamedKeyCredential("name", "key")),
            x => x.UseAzureEventHubs(Namespace, new AzureSasCredential("SharedAccessSignature sr=x&sig=y&se=1&skn=z"))
        };

        foreach (var configure in configurations)
        {
            var options = new WolverineOptions();
            configure(options);

            await using var transport = options.AzureEventHubsTransport();
            var producer = transport.ProducerFor("orders");

            producer.FullyQualifiedNamespace.ShouldBe(Namespace);
            producer.EventHubName.ShouldBe("orders");
            transport.ProducerFor("orders").ShouldBeSameAs(producer);
        }
    }

    [Fact]
    public void no_connection_says_how_to_configure_one()
    {
        Should.Throw<InvalidOperationException>(() => new AzureEventHubsTransport().ProducerFor("orders"))
            .Message.ShouldContain("UseAzureEventHubs()");
    }

    [Fact]
    public async Task disposing_closes_the_shared_producers()
    {
        var transport = new AzureEventHubsTransport { ConnectionString = ConnectionString };
        var producer = transport.ProducerFor("orders");

        await transport.DisposeAsync();

        producer.IsClosed.ShouldBeTrue();
    }

    [Fact]
    public void publishing_to_a_hub_subscribes_its_endpoint()
    {
        var options = new WolverineOptions();
        options.UseAzureEventHubs(ConnectionString).PrefixIdentifiers("brian's mac");
        options.PublishMessage<KeyedMessage>().ToAzureEventHub("orders").SendInline();

        var hub = options.AzureEventHubsTransport().Hubs.Single();
        hub.HubName.ShouldBe("brian_s_mac-orders");
        hub.EndpointName.ShouldBe("orders");
        hub.Subscriptions.Count.ShouldBe(1);
    }

    [Fact]
    public void native_acks_are_refused()
    {
        var hub = new AzureEventHubsTransport().Hubs["orders"];

        Should.Throw<Exception>(() => hub.Mode = EndpointMode.NativeAck);
    }

    [Fact]
    public async Task listening_is_refused_for_now()
    {
        var hub = new AzureEventHubsTransport().Hubs["orders"];

        (await Should.ThrowAsync<NotSupportedException>(async () =>
                await hub.BuildListenerAsync(Substitute.For<IWolverineRuntime>(), Substitute.For<IReceiver>())))
            .Message.ShouldContain("eventhubs://hub/orders");
    }
}

public record KeyedMessage(string Key, int Number);
