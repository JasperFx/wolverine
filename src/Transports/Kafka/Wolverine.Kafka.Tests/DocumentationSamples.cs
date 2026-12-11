using System.Text.Json;
using Dekaf.Consumer;
using Microsoft.Extensions.Hosting;
using Microsoft.Extensions.Logging;
using JasperFx.Resources;
using Wolverine.Transports.Sending;
using Wolverine.Util;

namespace Wolverine.Kafka.Tests;

public class DocumentationSamples
{
    public static async Task configure()
    {
        #region sample_bootstrapping_with_kafka
        using var host = await Host.CreateDefaultBuilder()
            .UseWolverine(opts =>
            {
                opts.UseKafka(KafkaContainerFixture.ConnectionString)

                    // These are Wolverine's own option types, named after Dekaf's client options. See https://thomhurst.github.io/Dekaf/
                    .ConfigureClient(client =>
                    {
                        // configure both producers and consumers

                    })

                    .ConfigureConsumers(consumer =>
                    {
                        // configure only consumers
                    })

                    .ConfigureProducers(producer =>
                    {
                        // configure only producers
                    })
                    
                    .ConfigureProducerBuilders(builder =>
                    {
                        // there are some options that are only exposed
                        // on the ProducerBuilder
                    })
                    
                    .ConfigureConsumerBuilders(builder =>
                    {
                        // there are some Kafka client options that
                        // are only exposed from the builder
                    })
                    
                    .ConfigureAdminClientBuilders(builder =>
                    {
                        // configure admin client builders
                    });

                // Just publish all messages to Kafka topics
                // based on the message type (or message attributes)
                // This will get fancier in the near future
                opts.PublishAllMessages().ToKafkaTopics();

                // Or explicitly make subscription rules
                opts.PublishMessage<ColorMessage>()
                    .ToKafkaTopic("colors")
                    
                    // Fine tune how the Kafka Topic is declared by Wolverine
                    .Specification(spec =>
                    {
                        spec.NumPartitions = 6;
                        spec.ReplicationFactor = 3;
                    })
                    
                    // OR, you can completely control topic creation through this:
                    .TopicCreation(async (client, topic) =>
                    {
                        topic.Specification.NumPartitions = 8;
                        topic.Specification.ReplicationFactor = 2;
                        
                        // You do have full access to the IAdminClient to do
                        // whatever you need to do

                        await client.CreateTopicsAsync([topic.Specification.ToNewTopic()],
                            new Dekaf.Admin.CreateTopicsOptions(), CancellationToken.None);
                    })

                    // Override the producer configuration for just this topic
                    .ConfigureProducer(config =>
                    {
                        config.BatchSize = 100;
                        config.EnableIdempotence = true;
                    });

                // Listen to topics
                opts.ListenToKafkaTopic("red")
                    .ProcessInline()
                    
                    // Override the consumer configuration for only this 
                    // topic
                    // This replaces the ConfigureConsumers() settings above for this topic,
                    // but anything left unset still inherits the connection settings,
                    // GroupId, IsolationLevel and MaxPollInterval
                    .ConfigureConsumer(config =>
                    {
                        // This will also set the Envelope.GroupId for any
                        // received messages at this topic
                        config.GroupId = "foo";
                        config.BootstrapServers = KafkaContainerFixture.ConnectionString;

                        // Other configuration
                    })
                    // Extends the consumer configuration for this topic only.
                    // Unlike ConfigureConsumer(), this preserves any existing topic-level
                    // ConsumerConfig and only applies the changes below.
                    .ExtendConsumerConfiguration(config =>
                    {
                        // This also sets Envelope.GroupId for any messages received
                        // from this topic.
                        config.GroupId = "foo";
                        config.BootstrapServers = KafkaContainerFixture.ConnectionString;

                        // Other additive configuration
                    })
                    // Configure circuit breaker behavior for
                    // this specific Kafka listener
                    .CircuitBreaker(cb =>
                    {
                        cb.MinimumThreshold = 10;
                        cb.PauseTime = TimeSpan.FromMinutes(1);
                    })
                    // Fine tune how the Kafka Topic is declared by Wolverine
                    .Specification(spec =>
                    {
                        spec.NumPartitions = 6;
                        spec.ReplicationFactor = 3;
                    });

                opts.ListenToKafkaTopic("green")
                    .BufferedInMemory();


                // This will direct Wolverine to try to ensure that all
                // referenced Kafka topics exist at application start up
                // time
                opts.Services.AddResourceSetupOnStartup();
            }).StartAsync();

        #endregion
    }

    public static async Task disable_producing()
    {
        #region sample_disable_all_kafka_sending
        using var host = await Host.CreateDefaultBuilder()
            .UseWolverine(opts =>
            {
                opts
                    .UseKafka(KafkaContainerFixture.ConnectionString)
                    
                    // Tell Wolverine that this application will never
                    // produce messages to turn off any diagnostics that might
                    // try to "ping" a topic and result in errors
                    .ConsumeOnly();
                
            }).StartAsync();

        #endregion
    }

    public static async Task use_named_brokers()
    {
        #region sample_using_multiple_kafka_brokers
        using var host = await Host.CreateDefaultBuilder()
            .UseWolverine(opts =>
            {
                opts.UseKafka(KafkaContainerFixture.ConnectionString);
                opts.AddNamedKafkaBroker(new BrokerName("americas"), "americas-kafka:9092");
                opts.AddNamedKafkaBroker(new BrokerName("emea"), "emea-kafka:9092");

                // Just publish all messages to Kafka topics
                // based on the message type (or message attributes)
                // This will get fancier in the near future
                opts.PublishAllMessages().ToKafkaTopicsOnNamedBroker(new BrokerName("americas"));

                // Or explicitly make subscription rules
                opts.PublishMessage<ColorMessage>()
                    .ToKafkaTopicOnNamedBroker(new BrokerName("emea"), "colors");

                // Listen to topics
                opts.ListenToKafkaTopicOnNamedBroker(new BrokerName("americas"), "red");
                // Other configuration
            }).StartAsync();

        #endregion
    }

    public static async Task broker_per_tenant()
    {
        #region sample_kafka_broker_per_tenant
        using var host = await Host.CreateDefaultBuilder()
            .UseWolverine(opts =>
            {
                // The "default" / shared Kafka cluster
                opts.UseKafka(KafkaContainerFixture.ConnectionString)
                    .AutoProvision()

                    // How should Wolverine route a message whose TenantId is unknown?
                    // DeadLetterUnknownTenants (the 7.0 default) dead letters it;
                    // FallbackToDefault (the 6.x default) uses the shared cluster;
                    // TenantIdRequired throws; IgnoreUnknownTenants silently drops it.
                    .TenantIdBehavior(TenantedIdBehavior.FallbackToDefault)

                    // Each tenant gets its OWN dedicated Kafka cluster, but shares the
                    // topic topology declared below. The tenant inherits the parent's
                    // client configuration (auth, SASL/SSL, idempotence, DLQ topic, ...)
                    // with just the bootstrap servers re-pointed.
                    .AddTenant("tenant-a", "tenant-a-kafka:9092")

                    // Or configure the tenant cluster through the full Kafka surface,
                    // seeded from the parent settings, when it needs its own credentials:
                    .AddTenant("tenant-b", tenant => tenant.ConfigureClient(client =>
                    {
                        client.BootstrapServers = "tenant-b-kafka:9092";
                        client.SaslUsername = "tenant-b-user";
                        client.SaslPassword = "tenant-b-secret";
                    }));

                // One shared topology; messages are routed to the right cluster at
                // runtime by Envelope.TenantId (e.g. new DeliveryOptions { TenantId = "tenant-a" }).
                opts.PublishMessage<ColorMessage>().ToKafkaTopic("colors");
                opts.ListenToKafkaTopic("colors");
            }).StartAsync();
        #endregion
    }
}

#region sample_kafkainstrumentation_middleware
public static class KafkaInstrumentation
{
    // Just showing what data elements are available to use for 
    // extra instrumentation when listening to Kafka topics
    public static void Before(Envelope envelope, ILogger logger)
    {
        logger.LogDebug("Received message from Kafka topic {TopicName} with Offset={Offset} and GroupId={GroupId}", 
            envelope.TopicName, envelope.Offset, envelope.GroupId);
    }
}

#endregion

#region sample_ourkafkajsonmapper
// Simplistic envelope mapper that expects every message to be of
// type "T" and serialized as JSON that works perfectly well w/ our
// application's default JSON serialization
public class OurKafkaJsonMapper<TMessage> : IKafkaEnvelopeMapper
{
    // Wolverine needs to know the 
    private readonly string _messageTypeName = typeof(TMessage).ToMessageTypeName();

    // Map the Wolverine Envelope structure to the outgoing Kafka record
    public void MapEnvelopeToOutgoing(Envelope envelope, OutgoingKafkaRecord outgoing)
    {
        // We'll come back to this later...
        throw new NotSupportedException();
    }

    // Map the incoming record from Kafka to the incoming Wolverine envelope
    public void MapIncomingToEnvelope(Envelope envelope, ConsumeResult<string, byte[]> incoming)
    {
        // We're making an assumption here that only one type of message
        // is coming in on this particular Kafka topic, so we're telling
        // Wolverine what the message type is according to Wolverine's own
        // message naming scheme
        envelope.MessageType = _messageTypeName;

        // Tell Wolverine to use JSON serialization for the message 
        // data
        envelope.ContentType = "application/json";

        // Put the raw binary data right on the Envelope where
        // Wolverine "knows" how to get at it later
        envelope.Data = incoming.Value;
    }
}

#endregion

/*
// Who knows, maybe the upstream app uses a different JSON naming
// scheme than our .NET message types, so let's have the ability
// to specify JSON serialization policies just in case
_options = options;
*/

