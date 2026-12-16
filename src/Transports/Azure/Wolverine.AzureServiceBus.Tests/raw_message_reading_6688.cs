using Microsoft.Extensions.Hosting;
using Shouldly;
using Wolverine.Configuration;
using Wolverine.Tracking;
using Xunit;
using IntegrationTests;

namespace Wolverine.AzureServiceBus.Tests;

// GH-6688. A contract test reads a raw payload exactly as this transport's listener would, through the endpoint's own
// envelope mapper and the serializer the handler pipeline picks. The host stubs its transports, so no broker is needed

public record AsbRawInventoryChanged(Guid ProductId, int Inventory);

public static class AsbRawContractHandler
{
    public static void Handle(AsbRawInventoryChanged message)
    {
    }
}

public class raw_message_reading_6688 : IAsyncLifetime
{
    private static readonly Guid Product = Guid.Parse("0b8d2f3e-6a51-4c8e-9a47-1f2d3c4b5a69");
    private IHost _host = null!;

    public async ValueTask InitializeAsync()
    {
        _host = await Host.CreateDefaultBuilder()
            .UseWolverine(opts =>
            {
                opts.UseAzureServiceBus(Servers.AzureServiceBusConnectionString);
                opts.ListenToAzureServiceBusQueue("raw-inventories").DefaultIncomingMessage<AsbRawInventoryChanged>();

                opts.Discovery.DisableConventionalDiscovery().IncludeType(typeof(AsbRawContractHandler));
                opts.StubAllExternalTransports();
            }).StartAsync();
    }

    public async ValueTask DisposeAsync()
    {
        await _host.StopAsync();
        _host.Dispose();
    }

    private Endpoint listener()
    {
        var runtime = _host.GetRuntime();
        var endpoint = runtime.Options.Transports.AllEndpoints().Single(x => x.IsListener && x.EndpointName == "raw-inventories");
        return runtime.Endpoints.EndpointFor(endpoint.Uri)!;
    }

    [Fact]
    public void the_endpoint_supports_raw_message_reading()
    {
        listener().SupportsRawMessageReading.ShouldBeTrue();
    }

    [Fact]
    public async Task reads_a_raw_payload_as_the_listener_would()
    {
        const string sent = """{ "productId": "0b8d2f3e-6a51-4c8e-9a47-1f2d3c4b5a69", "inventory": 5 }""";

        var received = await listener().ReadRawMessageAsync<AsbRawInventoryChanged>(sent);

        received.ShouldBe(new AsbRawInventoryChanged(Product, 5));
    }
}
