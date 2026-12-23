using System.Text.Json.Serialization;
using Microsoft.Extensions.Hosting;
using Shouldly;
using Wolverine.Tracking;
using Xunit;

namespace Wolverine.Kafka.Tests;

// GH-6914. ReceiveRawJson() names a polymorphic base type, and only its subtypes have handlers. The handler pipeline
// reads the body as the declared type, which it finds by name among the message types the handler graph knows, then
// dispatches on the runtime type. The base type had no handler of its own, so it was unknown and the message was
// completed as "no handler". The host stubs its transports, so no broker is needed

[JsonPolymorphic]
[JsonDerivedType(typeof(KafkaRawParcelShipped), "shipped")]
public abstract record KafkaRawParcelEvent;

public record KafkaRawParcelShipped(string TrackingNumber) : KafkaRawParcelEvent;

public static class KafkaRawParcelShippedHandler
{
    public static void Handle(KafkaRawParcelShipped message)
    {
    }
}

public class receive_raw_json_base_type_without_its_own_handler_6914
{
    [Fact]
    public async Task reads_the_declared_base_type_as_the_subtype_that_has_a_handler()
    {
        using var host = await Host.CreateDefaultBuilder()
            .UseWolverine(opts =>
            {
                opts.UseKafka(KafkaContainerFixture.ConnectionString);
                opts.ListenToKafkaTopic("parcel-events").ReceiveRawJson<KafkaRawParcelEvent>();

                opts.Discovery.DisableConventionalDiscovery().IncludeType(typeof(KafkaRawParcelShippedHandler));
                opts.StubAllExternalTransports();
            }).StartAsync(TestContext.Current.CancellationToken);

        var endpoint = host.GetRuntime().Endpoints.EndpointFor(new Uri("kafka://topic/parcel-events"))!;

        var parcel = await endpoint.ReadRawMessageAsync<KafkaRawParcelEvent>(
            """{"$type":"shipped","trackingNumber":"1Z999"}""");
        parcel.ShouldBe(new KafkaRawParcelShipped("1Z999"));

        await host.StopAsync(TestContext.Current.CancellationToken);
    }
}
