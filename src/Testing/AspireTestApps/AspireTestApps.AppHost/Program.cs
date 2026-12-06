using Wolverine.Aspire.Hosting;

// GH-6188: one broker and the pinger service, which sends a ping through that broker and handles it from the same
// broker. Wolverine.Aspire.Hosting.Tests names the broker: Broker=pulsar|localstack|pubsub|kafka|rabbitmq
var builder = DistributedApplication.CreateBuilder(args);

var broker = builder.Configuration["Broker"]
             ?? throw new InvalidOperationException("Name the broker with a Broker=... argument");

IResourceBuilder<IResourceWithConnectionString> resource = broker switch
{
    // Wolverine's own hosting integrations (WolverineFx.Aspire.Hosting.*)
    "pulsar" => builder.AddPulsar("pulsar"),
    "localstack" => builder.AddLocalStack("aws"),
    "pubsub" => builder.AddPubsubEmulator("pubsub", projectId: "wolverine"),

    // Aspire's own, which Wolverine reads with UseKafkaUsingNamedConnection() and UseRabbitMqUsingNamedConnection()
    "kafka" => builder.AddKafka("kafka"),
    "rabbitmq" => builder.AddRabbitMQ("rabbitmq"),

    _ => throw new InvalidOperationException($"Unknown broker '{broker}'")
};

builder.AddProject<Projects.AspireTestApps_Pinger>("pinger")
    .WithEnvironment("Broker", broker)
    .WithReference(resource)
    // The pinger does not start until the broker's health check passes
    .WaitFor(resource)
    // GET /health, mapped by MapCritterStackDefaultEndpoints() in the pinger
    .WithHttpHealthCheck("/health");

await builder.Build().RunAsync();
