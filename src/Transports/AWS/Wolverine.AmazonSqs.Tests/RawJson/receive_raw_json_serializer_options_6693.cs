using System.Text.Json;
using Microsoft.Extensions.Hosting;
using Shouldly;
using Wolverine.AmazonSqs.Internal;
using Wolverine.Configuration;
using Wolverine.Runtime.Serialization;
using Wolverine.Tracking;
using Xunit;

namespace Wolverine.AmazonSqs.Tests.RawJson;

// GH-6693. ReceiveRawJsonMessage() read with new JsonSerializerOptions(), which is case-sensitive: camelCase JSON from
// a producer that is not Wolverine bound nothing and raised no error. It now reads with the endpoint's serializer,
// Wolverine's configured System.Text.Json settings, like Kafka's and NATS's ReceiveRawJson and every
// DefaultIncomingMessage<T>() listener. Explicit options replace the endpoint's serializer. The hosts stub their
// transports, so no broker is needed

public record SqsRawStockLevel(Guid ProductId, int OnHand, string? WarehouseCode);

public static class SqsRawStockLevelHandler
{
    public static void Handle(SqsRawStockLevel message)
    {
    }
}

public class receive_raw_json_serializer_options_6693
{
    private static readonly Guid Product = Guid.Parse("4c1f6a0e-2b7d-4f93-8e55-6d0a9b3c2e71");
    private static readonly SqsRawStockLevel Expected = new(Product, 7, "DFW");

    private const string PascalCase =
        """{ "ProductId": "4c1f6a0e-2b7d-4f93-8e55-6d0a9b3c2e71", "OnHand": 7, "WarehouseCode": "DFW" }""";

    private const string CamelCase =
        """{ "productId": "4c1f6a0e-2b7d-4f93-8e55-6d0a9b3c2e71", "onHand": 7, "warehouseCode": "DFW" }""";

    private const string SnakeCase =
        """{ "product_id": "4c1f6a0e-2b7d-4f93-8e55-6d0a9b3c2e71", "on_hand": 7, "warehouse_code": "DFW" }""";

    private static async Task<SqsRawStockLevel> read(string json, Action<AmazonSqsListenerConfiguration> configure,
        Action<WolverineOptions>? wolverine = null)
    {
        using var host = await Host.CreateDefaultBuilder()
            .UseWolverine(opts =>
            {
                wolverine?.Invoke(opts);
                opts.UseAmazonSqsTransportLocally();
                configure(opts.ListenToSqsQueue("raw-stock-levels"));

                opts.Discovery.DisableConventionalDiscovery().IncludeType(typeof(SqsRawStockLevelHandler));
                opts.StubAllExternalTransports();
            }).StartAsync(TestContext.Current.CancellationToken);

        try
        {
            return await listener(host).ReadRawMessageAsync<SqsRawStockLevel>(json);
        }
        finally
        {
            await host.StopAsync(TestContext.Current.CancellationToken);
        }
    }

    private static Endpoint listener(IHost host)
    {
        var runtime = host.GetRuntime();
        var endpoint = runtime.Options.Transports.AllEndpoints()
            .Single(x => x.IsListener && x.EndpointName == "raw-stock-levels");
        return runtime.Endpoints.EndpointFor(endpoint.Uri)!;
    }

    [Fact]
    public async Task default_reads_a_pascal_cased_payload()
    {
        (await read(PascalCase, x => x.ReceiveRawJsonMessage(typeof(SqsRawStockLevel)))).ShouldBe(Expected);
    }

    [Fact]
    public async Task default_reads_a_camel_cased_payload()
    {
        (await read(CamelCase, x => x.ReceiveRawJsonMessage(typeof(SqsRawStockLevel)))).ShouldBe(Expected);
    }

    [Fact]
    public async Task default_reads_with_the_applications_configured_system_text_json_settings()
    {
        var received = await read(SnakeCase, x => x.ReceiveRawJsonMessage(typeof(SqsRawStockLevel)),
            opts => opts.UseSystemTextJsonForSerialization(o => o.PropertyNamingPolicy = JsonNamingPolicy.SnakeCaseLower));

        received.ShouldBe(Expected);
    }

    [Fact]
    public async Task configure_starts_from_wolverines_default_settings()
    {
        // Customizing one setting keeps the case-insensitive reads of Wolverine's defaults
        Action<AmazonSqsListenerConfiguration> configure = x =>
            x.ReceiveRawJsonMessage(typeof(SqsRawStockLevel), o => o.AllowTrailingCommas = false);

        (await read(CamelCase, configure)).ShouldBe(Expected);
        (await read(PascalCase, configure)).ShouldBe(Expected);
    }

    [Fact]
    public async Task configure_can_change_the_naming_policy()
    {
        var received = await read(SnakeCase,
            x => x.ReceiveRawJsonMessage(typeof(SqsRawStockLevel), o => o.PropertyNamingPolicy = JsonNamingPolicy.SnakeCaseLower));

        received.ShouldBe(Expected);
    }

    [Fact]
    public async Task explicit_options_are_used_exactly_as_given()
    {
        // Case-sensitive, PascalCase: the 7.1 behaviour, now an explicit choice
        Action<AmazonSqsListenerConfiguration> configure = x =>
            x.ReceiveRawJsonMessage(typeof(SqsRawStockLevel), new JsonSerializerOptions());

        (await read(PascalCase, configure)).ShouldBe(Expected);

        var camel = await read(CamelCase, configure);
        camel.ProductId.ShouldBe(Guid.Empty);
        camel.OnHand.ShouldBe(0);
    }

    [Fact]
    public async Task explicit_options_become_the_endpoints_serializer()
    {
        var options = new JsonSerializerOptions { PropertyNamingPolicy = JsonNamingPolicy.SnakeCaseLower };

        using var host = await Host.CreateDefaultBuilder()
            .UseWolverine(opts =>
            {
                opts.UseAmazonSqsTransportLocally();
                opts.ListenToSqsQueue("raw-stock-levels").ReceiveRawJsonMessage(typeof(SqsRawStockLevel), options);

                opts.Discovery.DisableConventionalDiscovery().IncludeType(typeof(SqsRawStockLevelHandler));
                opts.StubAllExternalTransports();
            }).StartAsync(TestContext.Current.CancellationToken);

        var endpoint = listener(host);
        endpoint.DefaultSerializer.ShouldBeOfType<SystemTextJsonSerializer>().Options.ShouldBeSameAs(options);

        (await endpoint.ReadRawMessageAsync<SqsRawStockLevel>(SnakeCase)).ShouldBe(Expected);

        await host.StopAsync(TestContext.Current.CancellationToken);
    }

    [Fact]
    public async Task the_receive_mapper_writes_with_the_endpoints_serializer()
    {
        // A queue this application both listens to and sends to writes the JSON it reads: camel cased by default
        using var host = await Host.CreateDefaultBuilder()
            .UseWolverine(opts =>
            {
                opts.UseAmazonSqsTransportLocally();
                opts.ListenToSqsQueue("raw-stock-levels").ReceiveRawJsonMessage(typeof(SqsRawStockLevel));

                opts.Discovery.DisableConventionalDiscovery().IncludeType(typeof(SqsRawStockLevelHandler));
                opts.StubAllExternalTransports();
            }).StartAsync(TestContext.Current.CancellationToken);

        var queue = listener(host).ShouldBeOfType<AmazonSqsQueue>();
        var body = queue.Mapper!.BuildMessageBody(new Envelope { Message = Expected });

        body.ShouldContain("\"productId\"");
        (await queue.ReadRawMessageAsync<SqsRawStockLevel>(body)).ShouldBe(Expected);

        await host.StopAsync(TestContext.Current.CancellationToken);
    }

    [Fact]
    public void send_raw_json_still_writes_pascal_case_but_reads_either_casing()
    {
        // SendRawJsonMessage() keeps its wire format. Its mapper also reads the queue when the application listens to
        // it, and that read is now case-insensitive
        var queue = new AmazonSqsTransport().Queues["raw-stock-levels"];
        var configuration = new AmazonSqsSubscriberConfiguration(queue).SendRawJsonMessage(typeof(SqsRawStockLevel));
        ((IDelayedEndpointConfiguration)configuration).Apply();

        var mapper = queue.Mapper.ShouldBeOfType<RawJsonSqsEnvelopeMapper>();
        mapper.BuildMessageBody(new Envelope { Message = Expected }).ShouldContain("\"ProductId\"");

        foreach (var json in new[] { PascalCase, CamelCase })
        {
            var envelope = new Envelope();
            mapper.ReadEnvelopeData(envelope, json, new Dictionary<string, Amazon.SQS.Model.MessageAttributeValue>());
            envelope.Message.ShouldBe(Expected);
        }
    }
}
