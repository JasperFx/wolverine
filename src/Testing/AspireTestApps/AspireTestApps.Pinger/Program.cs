using AspireTestApps.Pinger;
using Wolverine;
using Wolverine.AmazonSns;
using Wolverine.AmazonSqs;
using Wolverine.Kafka;
using Wolverine.Pubsub;
using Wolverine.Pulsar;
using Wolverine.RabbitMQ;

var builder = WebApplication.CreateBuilder(args);

// Set by AspireTestApps.AppHost beside the connection string of the broker it runs
var broker = builder.Configuration["Broker"]
             ?? throw new InvalidOperationException("No Broker configured");

// WolverineFx.ServiceDefaults: OpenTelemetry and the default health checks, then UseWolverine()
builder.UseWolverineFromAspire(opts =>
{
    // Each broker's connection string comes from the AppHost's WithReference(), read by name
    switch (broker)
    {
        case "pulsar":
            opts.UsePulsarUsingNamedConnection("pulsar");
            opts.PublishMessage<Ping>().ToPulsarTopic("persistent://public/default/pings");
            opts.PublishMessage<Pong>().ToPulsarTopic("persistent://public/default/pongs");

            // A brand-new subscription starts at the latest message, so a ping sent before the subscription is
            // established on a broker that has only just come up would be missed
            opts.ListenToPulsarTopic("persistent://public/default/pings").BeginAtEarliest();
            opts.ListenToPulsarTopic("persistent://public/default/pongs").BeginAtEarliest();
            break;

        case "localstack":
            opts.UseAmazonSqsTransportUsingNamedConnection("aws").AutoProvision();
            opts.UseAmazonSnsTransportUsingNamedConnection("aws").AutoProvision();

            // Pings through an SQS queue, pongs through an SNS topic and the SQS queue subscribed to it
            opts.PublishMessage<Ping>().ToSqsQueue("pings");
            opts.ListenToSqsQueue("pings");
            opts.PublishMessage<Pong>().ToSnsTopic("pongs").SubscribeSqsQueue("pongs");
            opts.ListenToSqsQueue("pongs").ReceiveSnsTopicMessage();
            break;

        case "pubsub":
            opts.UsePubsubUsingNamedConnection("wolverine", "pubsub").AutoProvision();
            opts.PublishMessage<Ping>().ToPubsubTopic("pings");
            opts.ListenToPubsubTopic("pings");
            opts.PublishMessage<Pong>().ToPubsubTopic("pongs");
            opts.ListenToPubsubTopic("pongs");
            break;

        case "kafka":
            // From the earliest offset, so a ping sent before the consumer has its partition is still read
            opts.UseKafkaUsingNamedConnection("kafka").AutoProvision().BeginAtEarliest();
            opts.PublishMessage<Ping>().ToKafkaTopic("pings");
            opts.ListenToKafkaTopic("pings");
            opts.PublishMessage<Pong>().ToKafkaTopic("pongs");
            opts.ListenToKafkaTopic("pongs");
            break;

        case "rabbitmq":
            opts.UseRabbitMqUsingNamedConnection("rabbitmq").AutoProvision();
            opts.PublishMessage<Ping>().ToRabbitQueue("pings");
            opts.ListenToRabbitQueue("pings");
            opts.PublishMessage<Pong>().ToRabbitQueue("pongs");
            opts.ListenToRabbitQueue("pongs");
            break;

        default:
            throw new InvalidOperationException($"Unknown broker '{broker}'");
    }
});

builder.Services.AddSingleton<PongTally>();

var app = builder.Build();

// GET /health and GET /alive, which the AppHost polls through WithHttpHealthCheck()
app.MapCritterStackDefaultEndpoints();

// Publish a ping through the broker, and report how many pongs came back through it
app.MapPost("/pings", async (IMessageBus bus) =>
{
    var ping = new Ping(Guid.NewGuid());
    await bus.PublishAsync(ping);
    return ping.Id;
});

app.MapGet("/pings", (PongTally tally) => tally.Count);

await app.RunAsync();
