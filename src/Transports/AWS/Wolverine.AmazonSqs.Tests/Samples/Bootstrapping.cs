using System.Text;
using System.Text.Json;
using Amazon;
using Amazon.Runtime;
using Amazon.SQS;
using Amazon.SQS.Model;
using CoreTests.Configuration;
using JasperFx.Core;
using Microsoft.Extensions.Hosting;
using Wolverine.ComplianceTests.Compliance;
using Wolverine.Transports.Sending;

namespace Wolverine.AmazonSqs.Tests.Samples;

public class Bootstrapping
{
    private async Task interop_with_nservicebus_and_masstransit()
    {
        #region sample_sqs_interop_with_nservicebus_and_masstransit
        using var host = await Host.CreateDefaultBuilder()
            .UseWolverine(opts =>
            {
                opts.UseAmazonSqsTransport();

                // Send to and receive from an NServiceBus application. The optional
                // queue name tells NServiceBus where to send replies back to this application
                opts.PublishMessage<OrderPlaced>().ToSqsQueue("nsb-orders")
                    .UseNServiceBusInterop("wolverine-replies");

                opts.ListenToSqsQueue("wolverine-replies")
                    .UseNServiceBusInterop();

                // Send to and receive from a MassTransit application
                opts.PublishMessage<OrderShipped>().ToSqsQueue("masstransit-orders")
                    .UseMassTransitInterop();

                opts.ListenToSqsQueue("from-masstransit")
                    .UseMassTransitInterop()
                    .DefaultIncomingMessage<OrderShipped>();
            }).StartAsync();
        #endregion
    }

    private async Task use_named_brokers()
    {
        #region sample_using_multiple_sqs_brokers
        using var host = await Host.CreateDefaultBuilder()
            .UseWolverine(opts =>
            {
                opts.UseAmazonSqsTransport(config =>
                {
                    // Add configuration for connectivity
                });
                
                opts.AddNamedAmazonSqsBroker(new BrokerName("americas"), config =>
                {
                    // Add configuration for connectivity
                });
                
                opts.AddNamedAmazonSqsBroker(new BrokerName("emea"), config =>
                {
                    // Add configuration for connectivity
                });

                // Or explicitly make subscription rules
                opts.PublishMessage<SenderConfigurationTests.ColorMessage>()
                    .ToSqsQueueOnNamedBroker(new BrokerName("emea"), "colors");

                // Listen to topics
                opts.ListenToSqsQueueOnNamedBroker(new BrokerName("americas"), "red");
                // Other configuration
            }).StartAsync();

        #endregion
    }

    private async Task broker_per_tenant()
    {
        #region sample_sqs_broker_per_tenant
        using var host = await Host.CreateDefaultBuilder()
            .UseWolverine(opts =>
            {
                // The "default" / shared SQS connection
                opts.UseAmazonSqsTransport(config =>
                {
                    config.RegionEndpoint = RegionEndpoint.USEast1;
                })
                    .AutoProvision()

                    // How should Wolverine route a message whose TenantId is unknown?
                    // DeadLetterUnknownTenants (the 7.0 default) dead letters it;
                    // FallbackToDefault (the 6.x default) uses the shared connection;
                    // TenantIdRequired throws; IgnoreUnknownTenants silently drops it.
                    .TenantIdBehavior(TenantedIdBehavior.FallbackToDefault)

                    // Each tenant gets its OWN dedicated SQS connection, but shares the
                    // queue topology declared below. This tenant inherits the parent's
                    // AWS credentials, and just re-points at its own region.
                    .AddTenant("tenant-west", config =>
                    {
                        config.RegionEndpoint = RegionEndpoint.USWest2;
                    })

                    // Or give the tenant its own dedicated AWS account by supplying
                    // its own credentials (optionally with its own region/endpoint too):
                    .AddTenant("tenant-eu", new BasicAWSCredentials("tenant-eu-key", "tenant-eu-secret"),
                        config =>
                        {
                            config.RegionEndpoint = RegionEndpoint.EUWest1;
                        });

                // One shared topology; messages are routed to the right connection at
                // runtime by Envelope.TenantId (e.g. new DeliveryOptions { TenantId = "tenant-west" }).
                opts.PublishMessage<SenderConfigurationTests.ColorMessage>().ToSqsQueue("colors");
                opts.ListenToSqsQueue("colors");
            }).StartAsync();

        #endregion
    }

    private async Task for_local_development()
    {
        #region sample_connect_to_sqs_and_localstack
        var host = await Host.CreateDefaultBuilder()
            .UseWolverine(opts =>
            {
                // Connect to an SQS broker running locally
                // through LocalStack
                opts.UseAmazonSqsTransportLocally();
            }).StartAsync();

        #endregion
    }

    private async Task connect_to_broker()
    {
        #region sample_simplistic_aws_sqs_setup
        var host = await Host.CreateDefaultBuilder()
            .UseWolverine(opts =>
            {
                // This does depend on the server having an AWS credentials file
                // See https://docs.aws.amazon.com/cli/latest/userguide/cli-configure-files.html for more information
                opts.UseAmazonSqsTransport()

                    // Let Wolverine create missing queues as necessary
                    .AutoProvision()

                    // Optionally purge all queues on application startup.
                    // Warning though, this is potentially slow
                    .AutoPurgeOnStartup();
            }).StartAsync();

        #endregion
    }

    private async Task connect_with_customization()
    {
        #region sample_config_aws_sqs_connection
        var builder = Host.CreateApplicationBuilder();
        builder.UseWolverine(opts =>
        {
            var config = builder.Configuration;

            opts.UseAmazonSqsTransport(sqsConfig =>
                {
                    sqsConfig.ServiceURL = config["AwsUrl"];
                    // And any other elements of the SQS AmazonSQSConfig
                    // that you may need to configure
                })

                // Let Wolverine create missing queues as necessary
                .AutoProvision()

                // Optionally purge all queues on application startup.
                // Warning though, this is potentially slow
                .AutoPurgeOnStartup();
        });

        using var host = builder.Build();
        await host.StartAsync();

        #endregion
    }

    private async Task setting_credentials()
    {
        #region sample_setting_aws_credentials
        var builder = Host.CreateApplicationBuilder();
        builder.UseWolverine(opts =>
        {
            var config = builder.Configuration;

            opts.UseAmazonSqsTransport(sqsConfig =>
                {
                    sqsConfig.ServiceURL = config["AwsUrl"];
                    // And any other elements of the SQS AmazonSQSConfig
                    // that you may need to configure
                })

                // And you can also add explicit AWS credentials
                .Credentials(new BasicAWSCredentials(config["AwsAccessKey"], config["AwsSecretKey"]))

                // Let Wolverine create missing queues as necessary
                .AutoProvision()

                // Optionally purge all queues on application startup.
                // Warning though, this is potentially slow
                .AutoPurgeOnStartup();
        });

        using var host = builder.Build();
        await host.StartAsync();

        #endregion
    }

    private async Task configuring_queues()
    {
        #region sample_listen_to_sqs_queue
        var host = await Host.CreateDefaultBuilder()
            .UseWolverine(opts =>
            {
                opts.UseAmazonSqsTransport()

                    // Let Wolverine create missing queues as necessary
                    .AutoProvision()

                    // Optionally purge all queues on application startup.
                    // Warning though, this is potentially slow
                    .AutoPurgeOnStartup();

                opts.ListenToSqsQueue("incoming", queue =>
                    {
                        queue.Configuration.Attributes[QueueAttributeName.DelaySeconds]
                            = "5";

                        queue.Configuration.Attributes[QueueAttributeName.MessageRetentionPeriod]
                            = 4.Days().TotalSeconds.ToString();
                    })
                    // You can optimize the throughput by running multiple listeners
                    // in parallel
                    .ListenerCount(5);
            }).StartAsync();

        #endregion
    }

    private async Task extending_visibility_while_handling()
    {
        var host = await Host.CreateDefaultBuilder()
            .UseWolverine(opts =>
            {
                opts.UseAmazonSqsTransport().AutoProvision();

                #region sample_sqs_extend_visibility_while_handling
                opts.ListenToSqsQueue("slow-work", q => q.VisibilityTimeout = 60)
                    .ProcessInline()
                    // GH-4019: keep the messages of each received batch invisible while their
                    // handlers run, extending by the visibility timeout every half timeout
                    .ExtendVisibilityWhileHandling();
                #endregion
            }).StartAsync();
    }

    private async Task publishing()
    {
        #region sample_subscriber_rules_for_sqs
        var host = await Host.CreateDefaultBuilder()
            .UseWolverine(opts =>
            {
                opts.UseAmazonSqsTransport();

                opts.PublishMessage<Message1>()
                    .ToSqsQueue("outbound1")

                    // Increase the outgoing message throughput, but at the cost
                    // of strict ordering
                    .MessageBatchMaxDegreeOfParallelism(Environment.ProcessorCount);


                opts.PublishMessage<Message2>()
                    .ToSqsQueue("outbound2").ConfigureQueueCreation(request =>
                    {
                        request.Attributes[QueueAttributeName.MaximumMessageSize] = "1024";
                    });
            }).StartAsync();

        #endregion
    }

    private async Task using_conventional_routing()
    {
        #region sample_using_conventional_sqs_routing
        var host = await Host.CreateDefaultBuilder()
            .UseWolverine(opts =>
            {
                opts.UseAmazonSqsTransport()
                    .UseConventionalRouting();
            }).StartAsync();

        #endregion
    }

    private async Task overriding_dead_letter_queueing()
    {
        #region sample_configuring_dead_letter_queue_for_sqs
        var host = await Host.CreateDefaultBuilder()
            .UseWolverine(opts =>
            {
                opts.UseAmazonSqsTransport();

                // No dead letter queueing
                opts.ListenToSqsQueue("incoming")
                    .DisableDeadLetterQueueing();

                // Use a different dead letter queue
                opts.ListenToSqsQueue("important")
                    .ConfigureDeadLetterQueue("important_errors", q =>
                    {
                        // optionally configure how the dead letter queue itself
                        // is built by Wolverine
                        q.MaxNumberOfMessages = 1000;
                    });
            }).StartAsync();

        #endregion
    }

    private async Task receive_raw_json()
    {
        #region sample_receive_raw_json_in_sqs
        using var host = await Host.CreateDefaultBuilder()
            .UseWolverine(opts =>
            {
                opts.UseAmazonSqsTransport();

                opts.ListenToSqsQueue("incoming").ReceiveRawJsonMessage(
                    // Specify the single message type for this queue
                    typeof(Message1),

                    // Optionally customize System.Text.Json configuration. Without it, the JSON is read with
                    // Wolverine's configured serializer (camelCase or PascalCase both bind). With it, this starts
                    // from Wolverine's default System.Text.Json settings
                    o => { o.PropertyNamingPolicy = JsonNamingPolicy.SnakeCaseLower; });
            }).StartAsync();

        #endregion
    }
    
    
    private async Task receive_sns_topic_metadata()
    {
        #region sample_receive_sns_topic_metadata_in_sqs
        using var host = await Host.CreateDefaultBuilder()
            .UseWolverine(opts =>
            {
                opts.UseAmazonSqsTransport();

                opts.ListenToSqsQueue("incoming")
                    // Interops with SNS structured metadata
                    .ReceiveSnsTopicMessage();
            }).StartAsync();

        #endregion
    }
    
    private async Task receive_sns_topic_metadata_with_custom_mapper()
    {
        #region sample_receive_sns_topic_metadata_with_custom_mapper_in_sqs
        using var host = await Host.CreateDefaultBuilder()
            .UseWolverine(opts =>
            {
                opts.UseAmazonSqsTransport();

                opts.ListenToSqsQueue("incoming")
                    // Interops with SNS structured metadata
                    .ReceiveSnsTopicMessage(
                        // Sets inner mapper for original message
                        new RawJsonSqsEnvelopeMapper(typeof(Message1), new JsonSerializerOptions()));
            }).StartAsync();

        #endregion
    }

    private async Task publish_raw_json()
    {
        #region sample_publish_raw_json_in_sqs
        using var host = await Host.CreateDefaultBuilder()
            .UseWolverine(opts =>
            {
                opts.UseAmazonSqsTransport();

                opts.PublishAllMessages().ToSqsQueue("outgoing").SendRawJsonMessage(
                    // Specify the single message type for this queue
                    typeof(Message1),

                    // Optionally customize System.Text.Json configuration
                    o => { o.PropertyNamingPolicy = JsonNamingPolicy.CamelCase; });
            }).StartAsync();

        #endregion
    }

    // Compile-checked only, like every other sample in this file. The snippet is documentation, so
    // it shows the real `UseAmazonSqsTransport()` a reader would write — which means running it
    // would talk to a real AWS account, and CI has no credentials.
    private async Task customize_mappers()
    {
        #region sample_apply_custom_sqs_mapping
        using var host = await Host.CreateDefaultBuilder()
            .UseWolverine(opts =>
            {
                opts.UseAmazonSqsTransport()
                    .UseConventionalRouting()
                    .DisableAllNativeDeadLetterQueues()
                    .ConfigureListeners(l => l.InteropWith(new CustomSqsMapper()))
                    .ConfigureSenders(s => s.InteropWith(new CustomSqsMapper()));
            }).StartAsync(cancellationToken: TestContext.Current.CancellationToken);

        #endregion
    }

    private async Task customize_mappers_with_all_message_attributes()
    {
        #region sample_receive_all_message_attributes
        using var host = await Host.CreateDefaultBuilder()
            .UseWolverine(opts =>
            {
                opts.UseAmazonSqsTransport()
                    .ConfigureSenders(s => s.InteropWith(new CustomSqsMapper()));

                opts.ListenToSqsQueue("incoming", queue =>
                {
                    // Ask SQS for all user-defined attributes
                    queue.MessageAttributeNames = new List<string> { "All" };
                });
            }).StartAsync();

        #endregion
    }

    private async Task customize_mappers_with_specific_message_attributes()
    {
        #region sample_receive_specific_message_attributes
        using var host = await Host.CreateDefaultBuilder()
            .UseWolverine(opts =>
            {
                opts.UseAmazonSqsTransport()
                    .ConfigureSenders(s => s.InteropWith(new CustomSqsMapper()));

                opts.ListenToSqsQueue("incoming", queue =>
                {
                    // Ask only for specific attributes
                    queue.MessageAttributeNames = new List<string> { "wolverineId", "jasperId" };
                });
            }).StartAsync();

        #endregion
    }
}

#region sample_custom_sqs_mapper
public class CustomSqsMapper : ISqsEnvelopeMapper
{
    public string BuildMessageBody(Envelope envelope)
    {
        // Serialized data from the Wolverine message
        return Encoding.UTF8.GetString(envelope.Data!);
    }

    // Specify header values for the SQS message from the Wolverine envelope
    public IEnumerable<KeyValuePair<string, MessageAttributeValue>> ToAttributes(Envelope envelope)
    {
        if (envelope.TenantId.IsNotEmpty())
        {
            yield return new KeyValuePair<string, MessageAttributeValue>("tenant-id",
                new MessageAttributeValue { StringValue = envelope.TenantId });
        }
    }

    public void ReadEnvelopeData(Envelope envelope, string messageBody,
        IDictionary<string, MessageAttributeValue> attributes)
    {
        envelope.Data = Encoding.UTF8.GetBytes(messageBody);

        if (attributes.TryGetValue("tenant-id", out var att))
        {
            envelope.TenantId = att.StringValue;
        }
    }
}

#endregion

public record OrderPlaced(Guid Id);

public record OrderShipped(Guid Id);
