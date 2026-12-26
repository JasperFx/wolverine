# Interoperability with Non Wolverine Systems

::: tip
Interoperability depends on the exact versions and settings of the system on the other side, so test it against the real thing early. Please feel free to post issues to GitHub or use the Discord server
to report any issues.
:::

It's a complicated world, Wolverine is a relative newcomer in the asynchronous messaging space in the .NET ecosystem,
and who knows what other systems on completely different technical platforms you might have going on. As Wolverine has
gained adoption, and as a prerequisite for other folks to even consider adopting Wolverine, we've had to improve Wolverine's 
ability to exchange messages with non-Wolverine systems. We hope this guide will answer any questions you might have
about how to leverage interoperability with Wolverine and non-Wolverine systems.

Wolverine has built in support for the most common cases, and you can write your own mapping for anything else:

| The other system | Start with |
| --- | --- |
| MassTransit | [Interop with MassTransit](#interop-with-masstransit) |
| NServiceBus | [Interop with NServiceBus](#interop-with-nservicebus) |
| Anything that speaks CloudEvents, like Dapr | [Interop with CloudEvents](#interop-with-cloudevents) |
| Anything that sends plain JSON | [Receiving Raw JSON](#receiving-raw-json) |
| Something else entirely | [Writing a Custom Envelope Mapper](#writing-a-custom-envelope-mapper) |

Not every transport supports every option. This is what's built in for each transport, with a link to its envelope mapper for when you
need to [write your own](#writing-a-custom-envelope-mapper):

| Transport                                                         | Envelope Mapper Name                                                                           | Built In Interop                                |
|-------------------------------------------------------------------|------------------------------------------------------------------------------------------------|-------------------------------------------------|
| [Rabbit MQ](/guide/messaging/transports/rabbitmq/)                | [IRabbitMqEnvelopeMapper](/guide/messaging/transports/rabbitmq/interoperability)               | MassTransit, NServiceBus, CloudEvents, Raw Json |
| [Azure Service Bus](/guide/messaging/transports/azureservicebus/) | [IAzureServiceBusEnvelopeMapper](/guide/messaging/transports/azureservicebus/interoperability) | MassTransit, NServiceBus, CloudEvents, Raw Json |
| [Amazon SQS](/guide/messaging/transports/sqs/)                    | [ISqsEnvelopeMapper](/guide/messaging/transports/sqs/interoperability)                         | MassTransit, NServiceBus, CloudEvents, Raw Json |        
| [Amazon SNS](/guide/messaging/transports/sns) | [ISnsEnvelopeMapper](/guide/messaging/transports/sns#interoperability)                    | MassTransit, NServiceBus, CloudEvents, Raw Json |
| [Kafka](/guide/messaging/transports/kafka) | [IKafkaEnvelopeMapper](/guide/messaging/transports/kafka#interoperability)                | CloudEvents, Raw Json                           |
| [Azure Event Hubs](/guide/messaging/transports/azureeventhubs/) | [IEventHubEnvelopeMapper](/guide/messaging/transports/azureeventhubs/#interoperability) | CloudEvents, Raw Json                           |
| [Apache Pulsar](/guide/messaging/transports/pulsar) | [IPulsarEnvelopeMapper](/guide/messaging/transports/pulsar#interoperability)              | CloudEvents                                     | 
| [MQTT](/guide/messaging/transports/mqtt) | [IMqttEnvelopeMapper](/guide/messaging/transports/mqtt#interoperability)                 | CloudEvents                                     |
| [Redis](/guide/messaging/transports/redis) | [IRedisEnvelopeMapper](/guide/messaging/transports/redis#interoperability) | CloudEvents                                     |
| [GCP Pub/Sub](/guide/messaging/transports/gcp-pubsub/) | [IPubsubEnvelopeMapper](/guide/messaging/transports/gcp-pubsub/interoperability) | CloudEvents                                     |
| [NATS](/guide/messaging/transports/nats) | [INatsEnvelopeMapper](/guide/messaging/transports/nats#interoperability) | CloudEvents, Raw Json                           |

## Interop with MassTransit

Amazon SQS, Amazon SNS, Azure Service Bus, or Rabbit MQ can interoperate with MassTransit by opting into this setting on an endpoint
by endpoint basis as shown in this sample with Rabbit MQ:

<!-- snippet: sample_rabbitmq_interop_with_masstransit -->
<a id='snippet-sample_rabbitmq_interop_with_masstransit'></a>
```cs
using var host = await Host.CreateDefaultBuilder()
    .UseWolverine(opts =>
    {
        // *A* way to configure Rabbit MQ using their Uri schema
        // documented here: https://www.rabbitmq.com/uri-spec.html
        opts.UseRabbitMq(new Uri("amqp://localhost"));

        // Set up a listener for a queue
        opts.ListenToRabbitQueue("incoming1")
            
            // There is a limitation here in that you will also
            // have to tell Wolverine what the message type is
            // because it cannot today figure out what the Wolverine
            // message type in the current application is from 
            // MassTransit's metadata
            .DefaultIncomingMessage<Message1>()
            .UseMassTransitInterop(
                
                // This is optional, but just letting you know it's there
                interop =>
                {
                    interop.UseSystemTextJsonForSerialization(stj =>
                    {
                        // Don't worry all of this is optional, but
                        // just making sure you know that you can configure
                        // JSON serialization to work seamlessly with whatever
                        // the application on the other end is doing
                    });
                });
    }).StartAsync();
```
<sup><a href='https://github.com/JasperFx/wolverine/blob/main/src/Transports/RabbitMQ/Wolverine.RabbitMQ.Tests/Samples.cs#L269-L301' title='Snippet source file'>snippet source</a> | <a href='#snippet-sample_rabbitmq_interop_with_masstransit' title='Start of snippet'>anchor</a></sup>
<!-- endSnippet -->

Here's some details that you will need to know:

* While Wolverine *can* send message type information to MassTransit, Wolverine is not (yet) able to glean the message
  type from MassTransit metadata, so you will have to hard code the incoming message type for a particular Wolverine endpoint
  that is receiving messages from a MassTransit application
* Wolverine is able to do request/reply semantics with MassTransit, but there might be hiccups using Wolverine's automatic reply queues just because
  of differing naming conventions or reserved characters leaking through.
* You probably want to use the `RegisterInteropMessageAssembly(Assembly)` for any assemblies of reused DTO message types between
  MassTransit and your Wolverine application to help Wolverine be able to map from MassTransit publishing by an interface and Wolverine only
  handling concrete types

### Interop with MassTransit over Database Transports

Wolverine can also interoperate with MassTransit over its
[PostgreSQL SQL transport](https://masstransit.io/documentation/transports/sql). This is quite different from the
NServiceBus database interop above: MassTransit's SQL transport is a function-driven, two-table model
(`transport.message` + `transport.message_delivery`) that MassTransit owns and migrates itself. Rather than reading and
writing a table, Wolverine calls MassTransit's stored functions: `send_message` to publish, `fetch_messages` to lease
a batch, and `delete_message` / `unlock_message` to ack / nack. The methods are in the `Wolverine.Postgresql.Transport.MassTransit` namespace.

<!-- snippet: sample_masstransit_postgresql_interop -->
<a id='snippet-sample_masstransit_postgresql_interop'></a>
```cs
builder.UseWolverine(opts =>
{
    opts.PersistMessagesWithPostgresql(connectionString, "wolverine");

    opts.UseMassTransitPostgresqlInterop(autoProvision: true);

    opts.PublishMessage<OrderPlaced>().ToMassTransitPostgresqlQueue("masstransit");

    opts.ListenToMassTransitPostgresqlQueue("wolverine").UseForReplies();

    opts.Policies.RegisterInteropMessageAssembly(typeof(IOrderContract).Assembly);
});
```
<sup><a href='https://github.com/JasperFx/wolverine/blob/main/src/Persistence/PostgresqlTests/Transport/Interop/MassTransitInteropSamples.cs#L16-L29' title='Snippet source file'>snippet source</a> | <a href='#snippet-sample_masstransit_postgresql_interop' title='Start of snippet'>anchor</a></sup>
<!-- endSnippet -->

A few things to note:

* MassTransit owns and migrates its `transport` schema, so it must be running (or have run) to create it. Wolverine
  never provisions that schema. `autoProvision: true` only calls `create_queue_v2` for the queues Wolverine listens to.
* Wolverine writes the **bare** message JSON to the `body` column plus the envelope fields as columns, and emits the
  MassTransit `urn:message:{Namespace}:{TypeName}` message type. This is *not* the wrapped
  `application/vnd.masstransit+json` envelope used by the broker transports above.
* Receive is lease-based: each fetched message carries a `(message_delivery_id, lock_id)` pair that Wolverine uses to
  ack (`delete_message`) on success or nack (`unlock_message`) on failure.

See the [PostgreSQL transport guide](/guide/durability/postgresql#masstransit-interoperability) for the full set of
options. The Wolverine-side configuration shown above is the complete setup; MassTransit owns and migrates its own
`transport` schema.

## Interop with NServiceBus

NServiceBus has a wire protocol that is much more similar to Wolverine and works a little more cleanly, except for Amazon SQS and SNS, where the mapping is quite different.

For the transports that support NServiceBus, opt into the interoperability on an endpoint by endpoint basis with this syntax:

<!-- snippet: sample_opting_into_nservicebus -->
<a id='snippet-sample_opting_into_nservicebus'></a>
```cs
var builder = Host.CreateApplicationBuilder();
builder.UseWolverine(opts =>
{
    // One way or another, you're probably pulling the Azure Service Bus
    // connection string out of configuration
    var azureServiceBusConnectionString = builder
        .Configuration
        .GetConnectionString("azure-service-bus")!;

    // Connect to the broker in the simplest possible way
    opts.UseAzureServiceBus(azureServiceBusConnectionString).AutoProvision();

    opts.ListenToAzureServiceBusQueue("incoming")
        .UseNServiceBusInterop();
    
    // This facilitates messaging from NServiceBus (or MassTransit) sending as interface
    // types, whereas Wolverine only wants to deal with concrete types
    opts.Policies.RegisterInteropMessageAssembly(typeof(IInterfaceMessage).Assembly);
});
```
<sup><a href='https://github.com/JasperFx/wolverine/blob/main/src/Transports/Azure/Wolverine.AzureServiceBus.Tests/DocumentationSamples.cs#L807-L828' title='Snippet source file'>snippet source</a> | <a href='#snippet-sample_opting_into_nservicebus' title='Start of snippet'>anchor</a></sup>
<!-- endSnippet -->

And some details that you will need to know:

* Wolverine is able to detect the message type from the standard NServiceBus headers. You *might* need to utilize the [message type aliasing](/guide/messages#message-type-name-or-alias) to match
  the NServiceBus name for a message type
* You probably want to use the `RegisterInteropMessageAssembly(Assembly)` for any assemblies of reused DTO message types between 
  NServiceBus and your Wolverine application to help Wolverine be able to map from NServiceBus publishing by an interface and Wolverine only
  handling concrete types
* Wolverine does support request/reply interactions with NServiceBus. Wolverine is able to interpret and also translate to NServiceBus's version of Wolverine's `Envelope.ReplyUri`

### XML Serialization with NServiceBus <Badge type="tip" text="6.57" />

NServiceBus used its own `XmlSerializer` by default for years, so a lot of existing NServiceBus systems still exchange XML
on the wire. You don't have to move those systems to JSON before you can start bringing in Wolverine.

Every NServiceBus interop endpoint in Wolverine reads **both** JSON and XML message bodies, and picks the right one per
message from the `NServiceBus.ContentType` header that NServiceBus puts on every message. Nothing needs to be configured
for that. This holds for Rabbit MQ, Azure Service Bus, Amazon SQS and SNS, and the
[SQL Server and PostgreSQL NServiceBus transports](#interop-with-nservicebus-over-database-transports).

To *send* XML to an NServiceBus endpoint that is still on its `XmlSerializer`, make Wolverine's `NServiceBusXmlSerializer`
the default serializer for that endpoint:

<!-- snippet: sample_nservicebus_xml_interop -->
<a id='snippet-sample_nservicebus_xml_interop'></a>
```cs
opts.PublishMessage<NServiceBusXmlMessage>().ToRabbitQueue(theQueueName)

    // NServiceBus headers and conventions
    .UseNServiceBusInterop()

    // Send the message bodies in the XML format of NServiceBus' XmlSerializer
    // instead of JSON
    .DefaultSerializer(new NServiceBusXmlSerializer());
```
<sup><a href='https://github.com/JasperFx/wolverine/blob/main/src/Transports/RabbitMQ/Wolverine.RabbitMQ.Tests/nservicebus_xml_interop_5244.cs#L46-L57' title='Snippet source file'>snippet source</a> | <a href='#snippet-sample_nservicebus_xml_interop' title='Start of snippet'>anchor</a></sup>
<!-- endSnippet -->

Wolverine writes the same XML that NServiceBus does: the root element is named for the message type in the
`http://tempuri.net/{message type namespace}` XML namespace, followed by an element for each public property and then each
public field. Wolverine also writes `text/xml` into the `NServiceBus.ContentType` header so the NServiceBus endpoint knows
to use its XML deserializer. If you changed the namespace on the NServiceBus side with
`UseSerialization<XmlSerializer>().Namespace("...")`, set the same value on Wolverine's side with
`new NServiceBusXmlSerializer { Namespace = "..." }`. Wolverine ignores XML namespaces when it reads messages, so this
setting only affects outgoing messages.

Because reading doesn't depend on the outgoing format, the XML support also works for moving off XML gradually. A Wolverine
endpoint keeps handling messages from NServiceBus endpoints that have already switched to JSON as well as from those that
haven't yet, and you can switch Wolverine's own outgoing format endpoint by endpoint when the receiving NServiceBus
endpoint is ready for JSON.

A few things to know about the XML support:

* Wolverine needs the `NServiceBus.EnclosedMessageTypes` header to know which type to read the XML into. NServiceBus always
  sends it. Messages that NServiceBus sends as interfaces are handled just like they are with JSON, through
  `RegisterInteropMessageAssembly()`.
* The supported types are the ones the NServiceBus `XmlSerializer` supports: primitives, `string`, `Guid`, `DateTime`,
  `DateTimeOffset`, `TimeSpan`, enums (including flags), `Uri`, `byte[]` (as base64), nullable values, nested objects,
  arrays and generic collections, and dictionaries.
* NServiceBus [property encryption](https://docs.particular.net/nservicebus/security/property-encryption) and message
  properties that hold raw `XDocument` or `XElement` values are not supported.

### Interop with NServiceBus over Database Transports

Besides the broker transports above, Wolverine can interoperate with NServiceBus over its
[SQL Server **and** PostgreSQL transports](https://docs.particular.net/transports/sql/) by reading and writing the
NServiceBus queue tables directly. Rather than a custom envelope mapper layered onto a shared broker, these are
dedicated transports that speak Particular's documented
[native integration](https://docs.particular.net/transports/sql/native-integration) contract: one table per queue
with a JSON `Headers` column and a raw `Body` column. The SQL Server flavor is shown below; PostgreSQL is identical
with `UseNServiceBusPostgresqlInterop()` / `ListenToNServiceBusPostgresqlQueue()` / `ToNServiceBusPostgresqlQueue()`
from `Wolverine.Postgresql.Transport.NServiceBus`. The SQL Server methods are in the `Wolverine.SqlServer.Transport.NServiceBus` namespace.

<!-- snippet: sample_nservicebus_sql_server_interop -->
<a id='snippet-sample_nservicebus_sql_server_interop'></a>
```cs
builder.UseWolverine(opts =>
{
    // Wolverine's own durable inbox/outbox still lives in SQL Server
    opts.PersistMessagesWithSqlServer(connectionString, "wolverine");

    opts.UseNServiceBusSqlServerInterop();

    // Publish to an NServiceBus endpoint's queue table
    opts.PublishMessage<OrderPlaced>().ToNServiceBusSqlServerQueue("nsb");

    // Listen to Wolverine's own queue table and use it for replies
    opts.ListenToNServiceBusSqlServerQueue("wolverine").UseForReplies();

    // Bind NServiceBus interface-typed messages to Wolverine's concrete types
    opts.Policies.RegisterInteropMessageAssembly(typeof(IOrderContract).Assembly);
});
```
<sup><a href='https://github.com/JasperFx/wolverine/blob/main/src/Persistence/SqlServerTests/Transport/NServiceBus/NServiceBusInteropSamples.cs#L16-L33' title='Snippet source file'>snippet source</a> | <a href='#snippet-sample_nservicebus_sql_server_interop' title='Start of snippet'>anchor</a></sup>
<!-- endSnippet -->

A few things to note about NServiceBus database interop:

* NServiceBus normally owns and provisions its own queue tables, so `AutoProvision` is **off by default** for these
  endpoints. Pass `UseNServiceBusSqlServerInterop(autoProvision: true)` only when you want Wolverine to create them.
* Message-type identity is mapped two ways. Outgoing messages carry the `NServiceBus.EnclosedMessageTypes` hierarchy
  (concrete type *plus* implemented interfaces) so an NServiceBus handler registered against a shared interface still
  binds. Incoming `EnclosedMessageTypes` are resolved against the assemblies you register with
  `RegisterInteropMessageAssembly`.
* Request/reply works: Wolverine stamps `NServiceBus.ReplyToAddress` from the endpoint you mark `UseForReplies()`.
* By default the listener receives with a destructive delete that commits right away. In the default
  `BufferedInMemory` mode that's at-most-once delivery, and in `Inline` mode a process that crashes mid-handler loses
  the message it was handling. Add `ProcessInline().UseReceiveTransaction()` to the listener to receive the way
  NServiceBus does, inside a transaction that stays open until the handler is done. That costs a database connection
  and an open transaction per message in flight, one message at a time. See
  [Delivery Guarantees and the Receive Transaction](/guide/durability/sqlserver#delivery-guarantees-and-the-receive-transaction).

See the [SQL Server](/guide/durability/sqlserver#nservicebus-interoperability) and
[PostgreSQL](/guide/durability/postgresql#nservicebus-interoperability) transport guides for the full set of
options, including complete inline samples of both frameworks hosted side by side and the multi-tenant case.

## Interop with CloudEvents

We're honestly not sure how pervasive the [CloudEvents specification](https://cloudevents.io/) is really used outside of
Microsoft's [Dapr](https://dapr.io/), but there have been enough mentions of this from the Wolverine community to justify its adoption. 

CloudEvents works by publishing messages in its own standardized JSON [envelope wrapper](https://www.enterpriseintegrationpatterns.com/patterns/messaging/EnvelopeWrapper.html). The Wolverine to CloudEvents interoperability
is mapping between Wolverine's `Envelope` and the CloudEvents JSON payload, with the actual message data being embedded in
the CloudEvents JSON.

For the transports that support CloudEvents, you need to opt into the CloudEvents interoperability on an endpoint by endpoint
basis like this:

<!-- snippet: sample_rabbitmq_interop_with_cloudevents -->
<a id='snippet-sample_rabbitmq_interop_with_cloudevents'></a>
```cs
using var host = await Host.CreateDefaultBuilder()
    .UseWolverine(opts =>
    {
        // *A* way to configure Rabbit MQ using their Uri schema
        // documented here: https://www.rabbitmq.com/uri-spec.html
        opts.UseRabbitMq(new Uri("amqp://localhost"));

        // Set up a listener for a queue
        opts.ListenToRabbitQueue("incoming1")

            // Just note that you *can* override the STJ serialization
            // settings for messages coming in with the CloudEvents
            // wrapper
            .InteropWithCloudEvents(new JsonSerializerOptions());
    }).StartAsync();
```
<sup><a href='https://github.com/JasperFx/wolverine/blob/main/src/Transports/RabbitMQ/Wolverine.RabbitMQ.Tests/Samples.cs#L306-L323' title='Snippet source file'>snippet source</a> | <a href='#snippet-sample_rabbitmq_interop_with_cloudevents' title='Start of snippet'>anchor</a></sup>
<!-- endSnippet -->

With CloudEvents interoperability:

* Basic correlation and causation is mapped for Open Telemetry style traceability
* Wolverine is again depending on [message type aliases](/guide/messages#message-type-name-or-alias) to "know" what message type the CloudEvents envelopes are referring to, and you might very well
  have to explicitly register message type aliases to bridge the gap between CloudEvents and your Wolverine application.
* Custom headers are carried as CloudEvents extension attributes. See the next section.

### Deduplicating CloudEvents

The durable inbox recognizes a redelivered message by its envelope id. How a CloudEvent gets its envelope id depends on
which CloudEvents mode the producer is using:

* **Binary mode**, where the CloudEvents attributes ride in transport headers like `ce_id` and the message body is
  just your data. Wolverine doesn't read `ce_id` as the envelope id. Instead, a durable listener derives a stable id
  from the broker's own identity for the message, so a redelivery is still discarded as a duplicate on the transports
  that support it. See [Messages from producers that aren't Wolverine](/guide/durability/idempotency#messages-from-producers-that-aren-t-wolverine).
* **Structured mode**, where the entire CloudEvents JSON document is the message body and you've opted in with
  `InteropWithCloudEvents()`. If the CloudEvent's `id` is a GUID, Wolverine uses it as the envelope id and you're in
  good shape. If it's anything else (and the CloudEvents spec only asks for a string that's unique per `source`, so
  values like `"order-123"` are perfectly legal), Wolverine currently assigns a brand new random envelope id every
  time the message is read, and that *replaces* the stable id the transport would otherwise have derived.

::: warning
That last case means that a structured-mode CloudEvent with a non-GUID `id` is **not** deduplicated by the durable
inbox today, and a broker redelivery of it will be handled again. Amazon SQS is the one exception, where Wolverine
keeps the id it derived from the SQS (or SNS) message instead. Until Wolverine derives the envelope id from the
CloudEvent's `source` and `id` (which is unique by the spec), the workarounds are to have the producer use GUID ids,
to use binary mode instead, or to make the handler itself idempotent, for example with
[logical message deduplication](/guide/durability/idempotency#logical-message-deduplication).
:::

### Custom Headers with CloudEvents

Wolverine carries the custom headers on an outgoing `Envelope` as top level CloudEvents
[extension attributes](https://github.com/cloudevents/spec/blob/v1.0.2/cloudevents/spec.md#extension-context-attributes),
and reads extension attributes on incoming CloudEvents back into `Envelope.Headers`. That's what lets headers survive
transports like Amazon SQS, Amazon SNS, the [HTTP transport](/guide/http/transport), or [SignalR](/guide/messaging/transports/signalr)
where the CloudEvents document is the entire message. It doesn't matter how the header got onto the envelope:
`DeliveryOptions`, your own `IEnvelopeRule`, or [header propagation](/guide/messaging/header-propagation) all work the same way.

Here's a sample of sending a message with a couple of custom headers through an Amazon SQS queue that's configured
with `InteropWithCloudEvents()` on both the publishing and listening side:

<!-- snippet: sample_sending_custom_headers_with_cloudevents -->
<a id='snippet-sample_sending_custom_headers_with_cloudevents'></a>
```cs
// Only lower case header names are carried as CloudEvents extension attributes
var options = new DeliveryOptions();
options.Headers["x-user"] = "alice";
options.Headers["x-country"] = "ca";

var session = await _host.TrackActivity()
    .IncludeExternalTransports()
    .Timeout(30.Seconds())
    .SendMessageAndWaitAsync(new SqsMessage("Josh Allen"), options);

// The headers come back out of the CloudEvents document on the receiving side
var envelope = session.Received.SingleEnvelope<SqsMessage>();
envelope.Headers["x-user"].ShouldBe("alice");
envelope.Headers["x-country"].ShouldBe("ca");
```
<sup><a href='https://github.com/JasperFx/wolverine/blob/main/src/Transports/AWS/Wolverine.AmazonSqs.Tests/send_and_receive_with_CloudEvents.cs#L55-L70' title='Snippet source file'>snippet source</a> | <a href='#snippet-sample_sending_custom_headers_with_cloudevents' title='Start of snippet'>anchor</a></sup>
<!-- endSnippet -->

The CloudEvents document that goes over the wire looks like this, with the two headers at the end:

```json
{
  "topic": null,
  "tenantid": null,
  "traceid": "e5a0c86b-1b8f-4d0c-9d3c-0b7a3a1f2a10",
  "tracestate": null,
  "data": {
    "orderId": 7
  },
  "id": "08df2d5f-751b-271a-baa4-8b734d750000",
  "specversion": "1.0",
  "datacontenttype": "application/json; charset=utf-8",
  "source": "warehouse",
  "type": "com.example.ship-order",
  "time": "2026-10-18T13:16:39.6944610+00:00",
  "traceparent": null,
  "x-user": "alice",
  "x-country": "ca"
}
```

On the receiving side, a handler just reads the headers off of the `Envelope` like any other header. This works the same
way whether the CloudEvents document came from another Wolverine application or from some other CloudEvents producer:

<!-- snippet: sample_reading_cloudevents_extension_attributes_in_a_handler -->
<a id='snippet-sample_reading_cloudevents_extension_attributes_in_a_handler'></a>
```cs
public record ShipOrder(int OrderId);

public record OrderShipped(int OrderId, string? ShippedBy);

public static class ShipOrderHandler
{
    public static OrderShipped Handle(ShipOrder command, Envelope envelope)
    {
        // "x-user" arrived as a CloudEvents extension attribute
        envelope.Headers.TryGetValue("x-user", out var user);

        return new OrderShipped(command.OrderId, user);
    }
}
```
<sup><a href='https://github.com/JasperFx/wolverine/blob/main/src/Testing/CoreTests/Runtime/Interop/CloudEvents_custom_headers.cs#L201-L216' title='Snippet source file'>snippet source</a> | <a href='#snippet-sample_reading_cloudevents_extension_attributes_in_a_handler' title='Start of snippet'>anchor</a></sup>
<!-- endSnippet -->

A few rules apply:

* Only headers with **lower case** names are carried as extension attributes. `x-user` works, but `X-User` is
  silently left out of the CloudEvents document.
* A header named like a CloudEvents attribute (`id`, `source`, `specversion`, `type`, `datacontenttype`,
  `dataschema`, `subject`, `time`, `data`, `data_base64`) or like an attribute Wolverine writes itself (`topic`,
  `tenantid`, `traceid`, `tracestate`, `traceparent`) is never written, so it can't overwrite the real value.
  The same goes for Wolverine's own envelope header keys like `correlation-id` or `message-type`.
* On the way in, string values are read as is, numbers and booleans are read as their text, and object or array
  values are ignored.
* Transports that can carry native headers, like Kafka, Rabbit MQ, Azure Service Bus, or Pulsar, still send custom
  headers as native broker headers when you use `InteropWithCloudEvents()`, so the headers travel in both places. If
  an incoming message has the same header in both places, the native broker header wins.


## Receiving Raw JSON

Sometimes the other system just puts a JSON document on a queue, with no headers that Wolverine would recognize. If only one type of message
arrives at that endpoint, tell Wolverine what it is:

<!-- snippet: sample_setting_default_message_type_with_rabbit -->
<a id='snippet-sample_setting_default_message_type_with_rabbit'></a>
```cs
var builder = Host.CreateApplicationBuilder();
builder.UseWolverine(opts =>
{
    var rabbitMqConnectionString = builder.Configuration.GetConnectionString("rabbit");

    opts.UseRabbitMq(rabbitMqConnectionString!);

    opts.ListenToRabbitQueue("emails")
        // Tell Wolverine to assume that all messages
        // received at this queue are the SendEmail
        // message type
        .DefaultIncomingMessage<SendEmail>();
});

using var host = builder.Build();
await host.StartAsync();
```
<sup><a href='https://github.com/JasperFx/wolverine/blob/main/src/Transports/RabbitMQ/Wolverine.RabbitMQ.Tests/Samples.cs#L553-L571' title='Snippet source file'>snippet source</a> | <a href='#snippet-sample_setting_default_message_type_with_rabbit' title='Start of snippet'>anchor</a></sup>
<!-- endSnippet -->

That same `DefaultIncomingMessage<T>()` setting exists on the listening endpoints of the other transports. See the interoperability
page of your transport, linked in the table at the top of this page, for the options it has for sending raw JSON too.

## Writing a Custom Envelope Mapper

As is typical for messaging tools, Wolverine has an internal ["envelope wrapper"](https://www.enterpriseintegrationpatterns.com/patterns/messaging/EnvelopeWrapper.html) structure called `Envelope`
that holds the .NET message object and/or the binary representation of the message and all known metadata about the message like:

* Correlation information
* The [message type name for Wolverine](/guide/messages#message-type-name-or-alias)
* The number of attempts in case of failures
* When a message was originally sent
* The content type of any serialized data
* Topic name, group id, and deduplication id for transports that can use that information
* Information about expected replies and a `ReplyUri` that tells Wolverine where to send any responses to the current message
* Other headers

Here's a little sample of how an `Envelope` might be used internally by Wolverine:

<!-- snippet: sample_create_an_outgoing_envelope -->
<a id='snippet-sample_create_an_outgoing_envelope'></a>
```cs
var message = new ApproveInvoice("1234");

// I'm really creating an outgoing message here
var envelope = new Envelope(message);

// This information is assigned internally,
// but it's good to know that it exists
envelope.CorrelationId = "AAA";

// This would refer to whatever Wolverine message
// started a set of related activity
envelope.ConversationId = Guid.NewGuid();

// For both outgoing and incoming messages,
// this identifies how the message data is structured
envelope.ContentType = "application/json";

// When using multi-tenancy, this is used to track
// what tenant a message applies to
envelope.TenantId = "222";

// Not every broker cares about this of course
envelope.GroupId = "BBB";
```
<sup><a href='https://github.com/JasperFx/wolverine/blob/main/src/Samples/DocumentationSamples/InteropSamples.cs#L9-L34' title='Snippet source file'>snippet source</a> | <a href='#snippet-sample_create_an_outgoing_envelope' title='Start of snippet'>anchor</a></sup>
<!-- endSnippet -->

As you can probably imagine, Wolverine uses this structure all throughout its internals to handle, send, track, and otherwise
coordinate message processing. When using Wolverine with external transport brokers like Kafka, Pulsar, Google Pubsub,
or Rabbit MQ, Wolverine goes through a bi-directional mapping from whatever each broker's own representation of a "message"
is to Wolverine's own `Envelope` structure. Likewise, when Wolverine sends messages through an external messaging broker,
it's having to map its `Envelope` to the transport's outgoing message structure as shown below:

![Envelope Mapping](/envelope-mappers.png)

As you can probably surmise from the diagram, there's an important abstraction in Wolverine called an "envelope mapper"
that does the work of translating Wolverine's `Envelope` structure to and from each message broker's own model for messages.

The interface is a little bit different for each external broker, and the table at the top of this page links to each one.

Let's say that you're needing to interact with an upstream system that publishes messages to Wolverine
through an external message broker in a format that's 
completely different than what Wolverine itself uses or any built in envelope mapping recipe, which is actually quite common. 

When you map incoming transport messages to Wolverine's `Envelope`, **at a bare minimum**, Wolverine needs to know the binary data that Wolverine will later try to deserialize to a .NET type 
in its own execution pipeline (`Envelope.Data`) and how to read that binary data into a .NET message object. When Wolverine
tries to handle an incoming `Envelope` in its execution pipeline, it will:

1. Start some Open Telemetry span tracking using the metadata from the incoming `Envelope` to create traceability between the
   upstream publisher and the current message execution. You don't *have* to support this in your custom mapper, but you'd ideally *like* to have this.
2. Checks if the `Envelope` has expired based on its `DeliverBy` property, and discards the `Envelope` if so
3. Tries to choose a [message serializer](/guide/messages) based on the `Envelope.Serializer`, then the matching serializer based on `Envelope.ContentType` if that exists, then it falls through to
   the default serializer for the application (SystemTextJson by default).

As is hopefully clear from that series of steps above, when you are writing to the incoming `Envelope` in a custom mapper,
you have to set the binary data for the incoming message, you'd ideally like to set the correlation information on `Envelope`
to reflect the incoming data, and you need to either set at least `Envelope.MessageType` so Wolverine knows what
message type to try to deserialize to, or just set a specific `IMessageSerializer` on `Envelope.Serializer` that Wolverine
assumes will "know" how to build out the right type and maybe even infer more valuable metadata to the `Envelope` from
the raw binary data (the MassTransit and CloudEvents interoperability works this way).

In this first sample, I'm going to write a simplistic mapper for Kafka that assumes everything coming into an 
endpoint is JSON and a specific type:

<!-- snippet: sample_ourkafkajsonmapper -->
<a id='snippet-sample_ourkafkajsonmapper'></a>
```cs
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
```
<sup><a href='https://github.com/JasperFx/wolverine/blob/main/src/Transports/Kafka/Wolverine.Kafka.Tests/DocumentationSamples.cs#L248-L283' title='Snippet source file'>snippet source</a> | <a href='#snippet-sample_ourkafkajsonmapper' title='Start of snippet'>anchor</a></sup>
<!-- endSnippet -->

Which is essentially how the built in "Raw JSON" mapper works in external transport mappers. In the envelope mapper above
we can assume that the actual message data is something that a straightforward serializer can deal with the raw data, and
we really just need to deal with setting a few headers.

In some cases you might just have to do a little bit different mapping of header information to `Envelope` properties
than Wolverine's built in protocol. For most transports (Amazon SQS and SNS are the exceptions), you can just modify
the "header name to Envelope" mappings something like this example from Azure Service Bus:

<!-- snippet: sample_customized_envelope_mapping -->
<a id='snippet-sample_customized_envelope_mapping'></a>
```cs
var builder = Host.CreateApplicationBuilder();
builder.UseWolverine(opts =>
{
    // One way or another, you're probably pulling the Azure Service Bus
    // connection string out of configuration
    var azureServiceBusConnectionString = builder
        .Configuration
        .GetConnectionString("azure-service-bus")!;

    // Connect to the broker in the simplest possible way
    opts.UseAzureServiceBus(azureServiceBusConnectionString).AutoProvision();

    opts.ListenToAzureServiceBusQueue("incoming")
        .UseInterop((queue, mapper) =>
        {
            // Not sure how useful this would be, but we can start from
            // the baseline Wolverine mapping and just override a few mappings
            mapper.MapPropertyToHeader(x => x.ContentType!, "OtherTool.ContentType");
            mapper.MapPropertyToHeader(x => x.CorrelationId!, "OtherTool.CorrelationId");
            // and more
            
            // or a little uglier where you might be mapping and transforming data between
            // the transport's model and the Wolverine Envelope
            mapper.MapProperty(x => x.ReplyUri!,
                (e, msg) => e.ReplyUri = new Uri($"asb://queue/{msg.ReplyTo}"),
                (e, msg) => msg.ReplyTo = "response");

            // customize the incoming mapping
            mapper.MapIncomingProperty(x => x.ReplyUri!,
                (e, msg) => e.ReplyUri = new Uri($"asb://queue/{msg.ReplyTo}"));
            
        });

});
```
<sup><a href='https://github.com/JasperFx/wolverine/blob/main/src/Transports/Azure/Wolverine.AzureServiceBus.Tests/DocumentationSamples.cs#L763-L799' title='Snippet source file'>snippet source</a> | <a href='#snippet-sample_customized_envelope_mapping' title='Start of snippet'>anchor</a></sup>
<!-- endSnippet -->

That code isn't necessarily for the faint of heart, but that will sometimes be an easier recipe than trying to write
a custom mapper from scratch. The NServiceBus interoperability for everything but Amazon SQS/SNS transports uses this 
approach:

<!-- snippet: sample_show_the_nservicebus_mapping -->
<a id='snippet-sample_show_the_nservicebus_mapping'></a>
```cs
public void UseNServiceBusInterop()
{
    // We haven't tried to address this yet, but NSB can stick in some characters
    // that STJ chokes on, but good ol' Newtonsoft handles just fine
    //
    // GH-5244: XML bodies are read too, and sent instead of JSON when the endpoint's default serializer is
    // an NServiceBusXmlSerializer
    NServiceBusInterop.UseNServiceBusSerializers(this, new NewtonsoftSerializer(new JsonSerializerSettings()));

    customizeMapping((m, _) =>
    {
        m.MapPropertyToHeader(x => x.ConversationId, "NServiceBus.ConversationId");
        m.MapPropertyToHeader(x => x.SentAt, "NServiceBus.TimeSent");
        m.MapPropertyToHeader(x => x.CorrelationId!, "NServiceBus.CorrelationId");

        var replyAddress = new Lazy<string>(() =>
        {
            // NServiceBus replies through an exchange named after this address, which Wolverine's own
            // system response queue never has. Its system queue is also flagged for replies, so an
            // application queue marked with UseForReplies() has to win over it explicitly
            var replyEndpoint = _parent.Queues
                                    .FirstOrDefault(x => x is { IsListener: true, IsUsedForReplies: true, Role: EndpointRole.Application })
                                ?? (RabbitMqEndpoint)_parent.ReplyEndpoint()!;
            return replyEndpoint.RoutingKey();
        });

        void WriteReplyToAddress(Envelope e, IBasicProperties props)
        {
            props.Headers!["NServiceBus.ReplyToAddress"] = replyAddress.Value;
        }

        void ReadReplyUri(Envelope e, IReadOnlyBasicProperties props)
        {
            if (props.Headers!.TryGetValue("NServiceBus.ReplyToAddress", out var raw))
            {
                var queueName = (raw is byte[] b ? Encoding.UTF8.GetString(b) : raw!.ToString())!;
                e.ReplyUri = new Uri($"{_parent.Protocol}://queue/{queueName}");
            }
        }

        m.MapProperty(x => x.ReplyUri!, ReadReplyUri, WriteReplyToAddress);

        // NServiceBus picks its deserializer from the NServiceBus.ContentType header, so stamp it next to
        // the native content type, and prefer it on the way in
        void ReadContentType(Envelope e, IReadOnlyBasicProperties props)
        {
            e.ContentType = props.Headers != null &&
                            props.Headers.TryGetValue(NServiceBusInterop.ContentTypeHeader, out var raw) &&
                            raw != null
                ? raw is byte[] b ? Encoding.UTF8.GetString(b) : raw.ToString()
                : props.ContentType;
        }

        void WriteContentType(Envelope e, IBasicProperties props)
        {
            props.ContentType = e.ContentType;
            if (e.ContentType != null)
            {
                props.Headers![NServiceBusInterop.ContentTypeHeader] = e.ContentType;
            }
        }

        m.MapProperty(x => x.ContentType!, ReadContentType, WriteContentType);
    });
}
```
<sup><a href='https://github.com/JasperFx/wolverine/blob/main/src/Transports/RabbitMQ/Wolverine.RabbitMQ/Internal/RabbitMqEndpoint.NServiceBus.cs#L12-L79' title='Snippet source file'>snippet source</a> | <a href='#snippet-sample_show_the_nservicebus_mapping' title='Start of snippet'>anchor</a></sup>
<!-- endSnippet -->

Finally, here's another example that works quite differently where the mapper sets a serializer directly on the `Envelope`:

<!-- snippet: sample_masstransitmapper_for_sqs -->
<a id='snippet-sample_masstransitmapper_for_sqs'></a>
```cs
// This guy is the envelope mapper for interoperating
// with MassTransit 
internal class MassTransitMapper : ISqsEnvelopeMapper
{
    private readonly IMassTransitInteropEndpoint _endpoint;
    private MassTransitJsonSerializer _serializer;

    public MassTransitMapper(IMassTransitInteropEndpoint endpoint, Action<IMassTransitInterop>? configure = null)
    {
        _endpoint = endpoint;
        _serializer = new MassTransitJsonSerializer(endpoint);
        configure?.Invoke(_serializer);
    }

    public override string ToString() => "MassTransit Interop";

    public MassTransitJsonSerializer Serializer => _serializer;

    public string BuildMessageBody(Envelope envelope)
    {
        return Encoding.UTF8.GetString(_serializer.Write(envelope));
    }

    public IEnumerable<KeyValuePair<string, MessageAttributeValue>> ToAttributes(Envelope envelope)
    {
        if (!string.IsNullOrEmpty(envelope.ParentId))
        {
            yield return new KeyValuePair<string, MessageAttributeValue>(
                MassTransitHeaders.ActivityId,
                new MessageAttributeValue { DataType = "String", StringValue = envelope.ParentId });
        }
    }

    public void ReadEnvelopeData(Envelope envelope, string messageBody, IDictionary<string, MessageAttributeValue> attributes)
    {
        // TODO -- this could be more efficient of course
        envelope.Data = Encoding.UTF8.GetBytes(messageBody);

        // This is the really important part
        // of the mapping
        envelope.Serializer = _serializer;

        if (attributes.TryGetValue(MassTransitHeaders.ActivityId, out var activityId))
        {
            envelope.ParentId = activityId.StringValue;
        }
    }
}
```
<sup><a href='https://github.com/JasperFx/wolverine/blob/main/src/Transports/AWS/Wolverine.AmazonSqs/Internal/MassTransitMapper.cs#L7-L57' title='Snippet source file'>snippet source</a> | <a href='#snippet-sample_masstransitmapper_for_sqs' title='Start of snippet'>anchor</a></sup>
<!-- endSnippet -->

In the case above, the `MassTransitSerializer` is a two step process that first deserializes a JSON document that contains
metadata about the message and also embedded JSON for the actual message, then figures out the proper message type to deserialize
the inner JSON and *finally* sends the real message and all the expected correlation metadata about the message on to
Wolverine's execution pipeline in such a way that Wolverine can create traceability between MassTransit on the other side and 
Wolverine. 

## Next Steps

* [Migrating to Wolverine](/guide/migrating-to-wolverine) covers moving an application over from MassTransit, NServiceBus or MediatR
* Moving to Wolverine for good? Migrate one endpoint at a time, and use the interoperability in the meantime. The [JasperFx AI Skills](https://ai-skills.jasperfx.net) include conversions from MassTransit and NServiceBus
* [Idempotency in Messaging](/tutorials/idempotency), because other systems may send a message twice
* [Message Serialization](/guide/messages)
