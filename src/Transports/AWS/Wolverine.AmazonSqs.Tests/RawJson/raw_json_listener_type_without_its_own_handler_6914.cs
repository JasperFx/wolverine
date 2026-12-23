using System.Text.Json.Serialization;
using Amazon.Runtime;
using Amazon.SQS;
using JasperFx.Core;
using Microsoft.Extensions.Hosting;
using Shouldly;
using Wolverine.Configuration;
using Wolverine.Tracking;
using Xunit;

namespace Wolverine.AmazonSqs.Tests.RawJson;

// GH-6914. A raw JSON listener that declares a polymorphic base type, where only the subtypes have handlers. Since
// GH-6693 the mapper leaves deserialization to the handler pipeline, which looks the declared type up among the message
// types the handler graph knows. The base type has no handler of its own, so it was unknown there: the message was
// completed as "no handler" and lost. The type a listener declares is now known to the handler graph, so the body is
// read as the declared type and dispatched on its runtime type, as it was on 7.1.1

[JsonPolymorphic]
[JsonDerivedType(typeof(SqsRawDog), "dog")]
public abstract record SqsRawAnimal;

public record SqsRawDog(string Name) : SqsRawAnimal;

public static class SqsRawDogHandler
{
    public static void Handle(SqsRawDog dog)
    {
    }
}

public class raw_json_listener_type_without_its_own_handler_6914
{
    private const string Rex = """{"$type":"dog","name":"Rex"}""";

    [Fact]
    public async Task reads_the_declared_type_when_only_its_subtypes_have_handlers()
    {
        using var host = await Host.CreateDefaultBuilder()
            .UseWolverine(opts =>
            {
                opts.UseAmazonSqsTransportLocally();
                opts.ListenToSqsQueue("raw-animals").ReceiveRawJsonMessage(typeof(SqsRawAnimal));

                opts.Discovery.DisableConventionalDiscovery().IncludeType(typeof(SqsRawDogHandler));
                opts.StubAllExternalTransports();
            }).StartAsync(TestContext.Current.CancellationToken);

        var runtime = host.GetRuntime();
        var configured = runtime.Options.Transports.AllEndpoints()
            .Single(x => x.IsListener && x.EndpointName == "raw-animals");
        Endpoint endpoint = runtime.Endpoints.EndpointFor(configured.Uri)!;

        var dog = await endpoint.ReadRawMessageAsync<SqsRawAnimal>(Rex);
        dog.ShouldBe(new SqsRawDog("Rex"));

        await host.StopAsync(TestContext.Current.CancellationToken);
    }

    [Fact]
    public async Task handles_a_raw_message_whose_declared_type_has_no_handler_of_its_own_end_to_end()
    {
        var queueName = "raw_animals_" + Guid.NewGuid().ToString("N")[..8];

        using var host = await Host.CreateDefaultBuilder()
            .UseWolverine(opts =>
            {
                opts.UseAmazonSqsTransportLocally().AutoProvision().AutoPurgeOnStartup();

                opts.ListenToSqsQueue(queueName).ReceiveRawJsonMessage(typeof(SqsRawAnimal));

                opts.Discovery.DisableConventionalDiscovery().IncludeType(typeof(SqsRawDogHandler));
            }).StartAsync(TestContext.Current.CancellationToken);

        var session = await host
            .TrackActivity(20.Seconds())
            .WaitForMessageToBeReceivedAt<SqsRawDog>(host)
            .ExecuteAndWaitAsync(_ => sendRawJsonAsync(queueName, Rex));

        session.Executed.SingleMessage<SqsRawDog>().ShouldBe(new SqsRawDog("Rex"));

        await host.StopAsync(TestContext.Current.CancellationToken);
    }

    private static async Task sendRawJsonAsync(string queueName, string json)
    {
        using var sqs = new AmazonSQSClient(new BasicAWSCredentials("ignore", "ignore"),
            new AmazonSQSConfig { ServiceURL = "http://localhost:4566" });

        var queueUrl = (await sqs.GetQueueUrlAsync(queueName)).QueueUrl;
        await sqs.SendMessageAsync(queueUrl, json);
    }
}
