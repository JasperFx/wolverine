using Microsoft.Extensions.Hosting;
using Shouldly;
using Wolverine.Configuration;
using Wolverine.Tracking;
using Xunit;

namespace Wolverine.AmazonSqs.Tests;

// GH-6688. A contract test reads a raw payload exactly as this transport's listener would, through the endpoint's own
// envelope mapper and the serializer the handler pipeline picks. The host stubs its transports, so no broker is needed

public record SqsRawInventoryChanged(Guid ProductId, int Inventory);

public static class SqsRawContractHandler
{
    public static void Handle(SqsRawInventoryChanged message)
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
                opts.UseAmazonSqsTransportLocally();
                opts.ListenToSqsQueue("raw-inventories").ReceiveRawJsonMessage(typeof(SqsRawInventoryChanged));

                opts.Discovery.DisableConventionalDiscovery().IncludeType(typeof(SqsRawContractHandler));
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
        const string sent = """{ "ProductId": "0b8d2f3e-6a51-4c8e-9a47-1f2d3c4b5a69", "Inventory": 5 }""";

        var received = await listener().ReadRawMessageAsync<SqsRawInventoryChanged>(sent);

        received.ShouldBe(new SqsRawInventoryChanged(Product, 5));
    }

    [Fact]
    public async Task the_raw_json_mapper_reads_with_its_own_settings_which_are_case_sensitive()
    {
        // ReceiveRawJsonMessage() reads with new JsonSerializerOptions(): camel case JSON binds nothing. A contract test
        // shows it before production does
        var received = await listener().ReadRawMessageAsync<SqsRawInventoryChanged>("""{ "productId": "0b8d2f3e-6a51-4c8e-9a47-1f2d3c4b5a69", "inventory": 5 }""");

        received.ProductId.ShouldBe(Guid.Empty);
    }
}
