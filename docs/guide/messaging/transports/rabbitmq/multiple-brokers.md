# Connecting to Multiple Brokers <Badge type="tip" text="3.0" />

If you have a need to exchange messages with multiple Rabbit MQ brokers from one application, you have the option
to add additional, named brokers identified by Wolverine's `BrokerName` identity. Here's the syntax to work with
extra, named brokers:

<!-- snippet: sample_configure_additional_rabbit_mq_broker -->
<a id='snippet-sample_configure_additional_rabbit_mq_broker'></a>
```cs
var builder = Host.CreateApplicationBuilder();
builder.UseWolverine(opts =>
{
    // Connect to the "main" Rabbit MQ broker for this application
    opts.UseRabbitMq(builder.Configuration.GetConnectionString("internal-rabbit-mq")!);

    // Listen for incoming messages on the main broker at the queue named "incoming"
    opts.ListenToRabbitQueue("incoming");

    // Let's say there's one Rabbit MQ broker for internal communications
    // and a second one for external communications
    var external = new BrokerName("external");

    // BUT! Let's also use a second broker
    opts.AddNamedRabbitMqBroker(external, factory =>
    {
        factory.Uri = new Uri(builder.Configuration.GetConnectionString("external-rabbit-mq")!);
    });

    // Listen to a queue on the named, secondary broker
    opts.ListenToRabbitQueueOnNamedBroker(external, "incoming");
    
    // Other options for publishing messages to the named broker
    opts.PublishAllMessages().ToRabbitExchangeOnNamedBroker(external, "exchange1");

    opts.PublishAllMessages().ToRabbitQueueOnNamedBroker(external, "outgoing");

    opts.PublishAllMessages().ToRabbitRoutingKeyOnNamedBroker(external, "exchange1", "key2");

    opts.PublishAllMessages().ToRabbitTopicsOnNamedBroker(external, "topics");
});
```
<sup><a href='https://github.com/JasperFx/wolverine/blob/main/src/Transports/RabbitMQ/Wolverine.RabbitMQ.Tests/Samples.cs#L765-L798' title='Snippet source file'>snippet source</a> | <a href='#snippet-sample_configure_additional_rabbit_mq_broker' title='Start of snippet'>anchor</a></sup>
<!-- endSnippet -->

The `Uri` values for endpoints to the additional broker follows the same rules as the normal usage of the Rabbit MQ
transport, but the `Uri.Scheme` is the name of the additional broker. For example, connecting to a queue named
"incoming" at a broker named by `new BrokerName("external")` would be `external://queue/incoming`.

::: tip Broker names are not case sensitive <Badge type="tip" text="7.5" />
Because a broker's name becomes the `Uri` scheme of its endpoints, and `System.Uri` always lower cases a scheme,
`BrokerName` lower cases the name too. `new BrokerName("External")` and `new BrokerName("external")` are the same
broker, `BrokerName.Name` returns `"external"` for both, and the endpoint above is `external://queue/incoming`
either way. Before 7.5, a name with an upper case letter was kept as written, so its endpoints never matched it:
publishing to it failed with "Unknown Transport scheme", and its listeners didn't resolve back to their endpoints.
This applies to the named brokers of every transport, not only Rabbit MQ. <!-- Jeremy to review -->
:::

The sharded queues of [partitioned messaging](/guide/messaging/partitioning) can live on a named broker too, through
`PublishToShardedRabbitQueuesOnNamedBroker()` and, for [global partitioning](/guide/messaging/transports/rabbitmq/#global-partitioning),
`UseShardedRabbitQueuesOnNamedBroker()`.

::: warning
`UseRabbitMq()` always configures the default broker. An application that registers only a named broker with
`AddNamedRabbitMqBroker()` and then calls `UseRabbitMq()` gets a second, default broker, not more configuration for
the named one. Configure a named broker through its own `AddNamedRabbitMqBroker()` call. Before 6.67, `UseRabbitMq()`
in that order configured the named broker. The same applies to the `UseX()` method of every other transport with
named brokers. <!-- Jeremy to review -->
:::

Each named broker has its own [dead letter queue recovery](/guide/messaging/transports/rabbitmq/deadletterqueues#recovering-native-dead-letters-to-durable-storage)
and its own [credential refresh](/guide/messaging/transports/rabbitmq/#rotating-credentials-oauth2-and-iam-tokens) settings. <!-- Jeremy to review -->

[One Application, Many Brokers: Wolverine's Multi-Transport and Broker-per-Tenant Story](https://jasperfx.net/news/one-application-many-brokers-wolverine-multi-transport-multi-tenancy) covers this along with a broker per tenant.
