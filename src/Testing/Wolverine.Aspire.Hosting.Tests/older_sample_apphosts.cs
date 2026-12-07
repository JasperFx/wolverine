using Xunit;

namespace Wolverine.Aspire.Hosting.Tests;

/// <summary>
/// GH-5624: an AppHost starts its services with `dotnet run`, which refused a service that declared a single
/// TargetFramework beside the repository's net10.0;net11.0 TargetFrameworks list ("Your project targets multiple
/// frameworks"). Aspire's own Kafka and RabbitMQ resources, read by Wolverine's named connections. GH-6188: these ran the
/// AspireWithKafka and AspireWithRabbitMq sample AppHosts until the samples moved to CritterStackSamples.
/// </summary>
public class older_sample_apphosts
{
    [Fact]
    public async Task the_kafka_apphost_starts_its_service_and_round_trips_a_ping()
    {
        var cancellation = TestContext.Current.CancellationToken;

        await using var app = await SampleAppHost.StartAsync("kafka", "kafka", cancellation);
        await app.ShouldRoundTripAPingAsync(cancellation);
    }

    [Fact]
    public async Task the_rabbitmq_apphost_starts_its_service_and_round_trips_a_ping()
    {
        var cancellation = TestContext.Current.CancellationToken;

        await using var app = await SampleAppHost.StartAsync("rabbitmq", "rabbitmq", cancellation);
        await app.ShouldRoundTripAPingAsync(cancellation);
    }
}
