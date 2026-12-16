# Interoperability

::: tip
Also see the more generic [Wolverine Guide on Interoperability](/tutorials/interop)
:::

Hey, it's a complicated world and Wolverine is a relative newcomer, so it's somewhat likely you'll find yourself needing to make a Wolverine application talk via Rabbit MQ to 
a non-Wolverine application. Not to worry (too much), Wolverine has you covered with the ability to customize Wolverine to Rabbit MQ mapping and some built in recipes for 
interoperability with commonly used .NET messaging frameworks.

## Receiving Raw Data

::: tip
Wolverine will be able to publish JSON to non-Wolverine applications out of the box with no further configuration
:::

A lot of Wolverine functionality (request/reply, message correlation) relies on message metadata sent through
Rabbit MQ headers. Sometimes though, you'll simply need Wolverine to receive data from external systems that
certainly aren't speaking Wolverine's header protocol. In the simplest common scenario, you need Wolverine to
be able to process JSON data (JSON is Wolverine's default data format) being published from another system.

If you can make the assumption that Wolverine will only be receiving one type of message at a particular queue, and that
the data will be valid JSON that can be deserialized to that single message type, you can simply tell
Wolverine what the default message type is for that queue like this:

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

With this setting, there is **no other required headers** for Wolverine to process incoming messages. However, Wolverine will be
unable to send responses back to the sender and may have a limited ability to create correlated tracking between
the upstream non-Wolverine system and your Wolverine system.

### Testing the contract <Badge type="tip" text="7.2" />

The payload a system that is not Wolverine sends is a contract. `ReadRawMessageAsync()` reads a sample payload exactly as
this endpoint's listener would: through its own envelope mapper and its `DefaultIncomingMessage<T>()`. A `content-type` header is the delivery's `content_type` property too and the serializer the handler pipeline
picks. It needs no running broker, so the test host can stub its transports:

```csharp
var listener = host.GetRuntime().Endpoints.EndpointFor(new Uri("rabbitmq://queue/emails"))!;
var received = await listener.ReadRawMessageAsync<SendEmail>(json);
```

See [reading a raw message as the listener would](/guide/messaging/transports/kafka#reading-a-raw-message-as-the-listener-would)
for the overloads and what they throw, and Bobcat's [`WhenReceivedRaw`](/guide/testing-with-bobcat#raw-messages) to
take the payload on through the handler.


## Roll Your Own Interoperability

For interoperability, Wolverine needs to map data elements from the Rabbit MQ client `IBasicProperties` model to 
Wolverine's internal `Envelope` model. If you want a more advanced interoperability model that actually tries
to map message metadata, you can implement Wolverine's `IRabbitMqEnvelopeMapper` as shown in this sample:

<!-- snippet: sample_rabbit_special_mapper -->
<a id='snippet-sample_rabbit_special_mapper'></a>
```cs
public class SpecialMapper : IRabbitMqEnvelopeMapper
{
    public void MapEnvelopeToOutgoing(Envelope envelope, IBasicProperties outgoing)
    {
        // All of this is default behavior, but this sample does show
        // what's possible here
        outgoing.CorrelationId = envelope.CorrelationId;
        outgoing.MessageId = envelope.Id.ToString();
        outgoing.ContentType = "application/json";

        if (envelope.DeliverBy.HasValue)
        {
            var ttl = Convert.ToInt32(envelope.DeliverBy.Value.Subtract(DateTimeOffset.Now).TotalMilliseconds);
            outgoing.Expiration = ttl.ToString();
        }

        if (envelope.TenantId.IsNotEmpty())
        {
            outgoing.Headers ??= new Dictionary<string, object?>();
            outgoing.Headers["tenant-id"] = envelope.TenantId;
        }
    }

    public void MapIncomingToEnvelope(Envelope envelope, IReadOnlyBasicProperties incoming)
    {
        envelope.CorrelationId = incoming.CorrelationId;
        envelope.ContentType = "application/json";
        if (Guid.TryParse(incoming.MessageId, out var id))
        {
            envelope.Id = id;
        }
        else
        {
            envelope.Id = Guid.NewGuid();
        }

        if (incoming.Headers != null && incoming.Headers.TryGetValue("tenant-id", out var tenantId))
        {
            // Watch this in real life, some systems will send header values as
            // byte arrays
            envelope.TenantId = (string)tenantId!;
        }
    }
}
```
<sup><a href='https://github.com/JasperFx/wolverine/blob/main/src/Transports/RabbitMQ/Wolverine.RabbitMQ.Tests/SpecialMapper.cs#L8-L54' title='Snippet source file'>snippet source</a> | <a href='#snippet-sample_rabbit_special_mapper' title='Start of snippet'>anchor</a></sup>
<!-- endSnippet -->

And register that special mapper like this:

<!-- snippet: sample_registering_custom_rabbit_mq_envelope_mapper -->
<a id='snippet-sample_registering_custom_rabbit_mq_envelope_mapper'></a>
```cs
var builder = Host.CreateApplicationBuilder();

builder.UseWolverine(opts =>
{
    var rabbitMqConnectionString = builder.Configuration.GetConnectionString("rabbit");

    opts.UseRabbitMq(rabbitMqConnectionString!);

    opts.ListenToRabbitQueue("emails")
        // Apply your custom interoperability strategy here
        .UseInterop(new SpecialMapper())

        // You may still want to define the default incoming
        // message as the message type name may not be sent
        // by the upstream system
        .DefaultIncomingMessage<SendEmail>();
});

using var host = builder.Build();
await host.StartAsync();
```
<sup><a href='https://github.com/JasperFx/wolverine/blob/main/src/Transports/RabbitMQ/Wolverine.RabbitMQ.Tests/Samples.cs#L576-L598' title='Snippet source file'>snippet source</a> | <a href='#snippet-sample_registering_custom_rabbit_mq_envelope_mapper' title='Start of snippet'>anchor</a></sup>
<!-- endSnippet -->


## Publishing to Wolverine through the Rabbit MQ Console

Some users like to use the Rabbit MQ management application to send messages to a running Wolverine application for 
exploratory testing. To do so with an out of the box Wolverine integration (i.e., you haven't opted out of JSON serialization),
put your message as JSON in the `Payload` field and specify that the `type` property (**not header, property**) equals
the [Wolverine message type name](/guide/messages.html#message-type-name-or-alias) for the message type, which by default would be the full .NET name. 

## Interoperability with NServiceBus

::: warning
You may need to override Wolverine's Rabbit MQ dead letter queue settings to avoid Wolverine and NServiceBus declaring queues
with different settings and stomping all over each other. The Wolverine team blames NServiceBus for this one:-)
:::

Wolverine is the new kid on the block, and it's quite likely that many folks will already be using NServiceBus for messaging.
Fortunately, Wolverine has some ability to exchange messages with NServiceBus applications, so both tools can live and
work together.

NServiceBus interoperability isn't just for Rabbit MQ. Azure Service Bus, Amazon SQS, and the SQL Server and PostgreSQL
queues support it too. See [Interop with NServiceBus](/tutorials/interop#interop-with-nservicebus) for the other transports.

Here's a sample:

```cs
Wolverine = await Host.CreateDefaultBuilder().UseWolverine(opts =>
{
    opts.UseRabbitMq()
        .AutoProvision().AutoPurgeOnStartup()
        .BindExchange("wolverine").ToQueue("wolverine")
        .BindExchange("nsb").ToQueue("nsb")
        .BindExchange("NServiceBusRabbitMqService:ResponseMessage").ToQueue("wolverine");

    opts.PublishAllMessages().ToRabbitExchange("nsb")

        // Tell Wolverine to make this endpoint send messages out in a format
        // for NServiceBus
        .UseNServiceBusInterop();

    opts.ListenToRabbitQueue("wolverine")
        .UseNServiceBusInterop()

        .UseForReplies();

    // This facilitates messaging from NServiceBus (or MassTransit) sending as interface
    // types, whereas Wolverine only wants to deal with concrete types
    opts.Policies.RegisterInteropMessageAssembly(typeof(IInterfaceMessage).Assembly);
}).StartAsync();
```

NServiceBus endpoints that still use the NServiceBus `XmlSerializer` are supported too. See
[XML serialization with NServiceBus](/tutorials/interop#xml-serialization-with-nservicebus).

## Interoperability with Mass Transit

Wolverine can interoperate bi-directionally with [MassTransit](https://masstransit-project.com/) using [RabbitMQ](http://www.rabbitmq.com/).
At this point, the interoperability is **only** functional if MassTransit is using its standard "envelope" serialization
approach (i.e., **not** using raw JSON serialization).

::: warning
At this point, if an endpoint is set up for interoperability with MassTransit, reserve that endpoint for traffic
with MassTransit, and don't try to use that endpoint for Wolverine to Wolverine traffic
:::

The configuration to do this is shown below:

```cs
Wolverine = await Host.CreateDefaultBuilder().UseWolverine(opts =>
{
    opts.ApplicationAssembly = GetType().Assembly;

    opts.UseRabbitMq()
        .CustomizeDeadLetterQueueing(new DeadLetterQueue("errors", DeadLetterQueueMode.InteropFriendly))
        .AutoProvision().AutoPurgeOnStartup()
        .BindExchange("wolverine").ToQueue("wolverine")
        .BindExchange("masstransit").ToQueue("masstransit");

    opts.PublishAllMessages().ToRabbitExchange("masstransit")

        // Tell Wolverine to make this endpoint send messages out in a format
        // for MassTransit
        .UseMassTransitInterop();

    opts.ListenToRabbitQueue("wolverine")

        // Tell Wolverine to make this endpoint interoperable with MassTransit
        .UseMassTransitInterop(mt =>
        {
            // optionally customize the inner JSON serialization, or map the Wolverine
            // tenant id from each incoming MassTransit message (see below)
        })
        .DefaultIncomingMessage<ResponseMessage>().UseForReplies();
}).StartAsync();
```

### Mapping the Tenant Id

When consuming messages from MassTransit, you can derive Wolverine's tenant id for each incoming
message from either the message body or the MassTransit envelope metadata (headers, addresses,
correlation ids). Register one or more `MapTenantIdFrom<T>` mappers inside `UseMassTransitInterop`:

```cs
opts.ListenToRabbitQueue("orders")
    .UseMassTransitInterop(mt =>
    {
        // Pull the tenant id straight off the strongly-typed message body
        mt.MapTenantIdFrom<OrderPlaced>(env => env.Message?.TenantId);

        // ...or from a MassTransit header carried on the envelope
        mt.MapTenantIdFrom<OrderShipped>(env =>
            env.Headers.TryGetValue("tenant-id", out var value) ? value?.ToString() : null);
    });
```

The lambda receives the strongly-typed MassTransit envelope (`MassTransitEnvelope<T>`), which exposes
the deserialized `Message` alongside the MassTransit metadata. Each registration applies only to its own
message type, and returning `null` or an empty string leaves the tenant id untouched. Tenant mapping
affects only the inbound (deserialization) path, and works on any MassTransit-interop listener
(Rabbit MQ, Azure Service Bus, Amazon SQS).
