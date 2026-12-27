using Shouldly;
using Xunit;

namespace Wolverine.AzureEventHubs.Tests;

public class AzureEventHubsEndpointUriTests
{
    [Fact]
    public void hub_uri()
    {
        AzureEventHubsEndpointUri.Hub("orders").ShouldBe(new Uri("eventhubs://hub/orders"));
    }

    [Theory]
    [InlineData(null)]
    [InlineData("")]
    [InlineData(" ")]
    public void hub_name_is_required(string? name)
    {
        Should.Throw<ArgumentException>(() => AzureEventHubsEndpointUri.Hub(name!));
    }

    [Fact]
    public void matches_the_endpoint_the_transport_builds()
    {
        var transport = new AzureEventHubsTransport();
        var hub = transport.Hubs["Orders.v1_a-b"];

        hub.Uri.ShouldBe(AzureEventHubsEndpointUri.Hub("Orders.v1_a-b"));
        transport.GetOrCreateEndpoint(hub.Uri).ShouldBeSameAs(hub);
    }
}
