# Using MQTT

::: warning
Wolverine requires the [V5 version of MQTT](https://docs.oasis-open.org/mqtt/mqtt/v5.0/mqtt-v5.0.html) for its broker support
:::

The Wolverine 1.9 release added a new transport option for the [MQTT standard](https://mqtt.org/) common in IoT Messaging.

## Installing

Wolverine's MQTT transport ships as the `WolverineFx.MQTT` NuGet package, built on version 5 of the
[MQTTnet](https://github.com/dotnet/MQTTnet) client library:

```bash
dotnet add package WolverineFx.MQTT
```

::: info
Before Wolverine 7.0, `WolverineFx.MQTT` was built on MQTTnet 4, and a second package, `WolverineFx.Mqtt5`, offered the same
transport on MQTTnet 5. In 7.0, `WolverineFx.MQTT` moved to MQTTnet 5 and `WolverineFx.Mqtt5` was retired. If you used
`WolverineFx.Mqtt5`, swap the package reference for `WolverineFx.MQTT`; the namespace and the API are the same. See the
[7.0 migration guide](/guide/migration#mqtt-transport-runs-on-mqttnet-5-wolverinefx-mqtt5-retired-breaking).

"MQTTnet 5" (the client library version) is unrelated to the [MQTT v5 protocol](https://docs.oasis-open.org/mqtt/mqtt/v5.0/mqtt-v5.0.html)
required above.
:::

MQTTnet 5 has no managed client, so `WolverineFx.MQTT` brings its own: the `IManagedMqttClient`,
`ManagedMqttClientOptions` and `ManagedMqttClientOptionsBuilder` types the configuration below uses are Wolverine's, kept in
the `MQTTnet.Extensions.ManagedClient` namespace so most code written against MQTTnet 4's managed client compiles unchanged. Wolverine's
client reconnects after `AutoReconnectDelay` (5 seconds by default) when the connection drops, restores its subscriptions on
reconnect, and queues outgoing messages while it is disconnected, up to `MaxPendingMessages`.

In its most simplistic usage you enable the MQTT transport through calling the `WolverineOptions.UseMqtt()` extension method
and defining which MQTT topics you want to publish or subscribe to with the normal [subscriber rules](/guide/messaging/subscriptions) as 
shown in this sample:

```cs
var builder = Host.CreateApplicationBuilder();

builder.UseWolverine(opts =>
{
    // Connect to the MQTT broker
    opts.UseMqtt(mqtt =>
    {
        var mqttServer = builder.Configuration["mqtt_server"];

        mqtt
            .WithMaxPendingMessages(3)
            .WithClientOptions(client => { client.WithTcpServer(mqttServer); });
    });

    // Listen to an MQTT topic, and this could also be a wildcard
    // pattern
    opts.ListenToMqttTopic("app/incoming")
        // In the case of receiving JSON data, but
        // not identifying metadata, tell Wolverine
        // to assume the incoming message is this type
        .DefaultIncomingMessage<Message1>()

        // The default is AtLeastOnce
        .QualityOfService(MqttQualityOfServiceLevel.AtMostOnce);

    // Publish messages to an outbound topic
    opts.PublishAllMessages()
        .ToMqttTopic("app/outgoing");
});

using var host = builder.Build();
await host.StartAsync();
```

::: info
The MQTT transport supports endpoints that are `Inline`, `Buffered` or `Durable`.
:::

::: warning
MQTT has no way to hand a message back to the broker, so the "Requeue" error handling policy keeps the message
unacknowledged and offers it to the listener again in memory. See [Requeued and Deferred Messages](#requeued-and-deferred-messages)
for what that means at each quality of service level.
:::

## Connecting with Aspire or a Named Connection String <Badge type="tip" text="6.52" />

Let's say you're running your system under [.NET Aspire](/guide/aspire) with the CommunityToolkit Mosquitto
integration, and your AppHost declares the broker and references it from your Wolverine service:

```csharp
// In the AppHost
var mqtt = builder.AddMosquitto("mqtt");

builder.AddProject<Projects.MyService>("service")
    .WithReference(mqtt)
    .WaitFor(mqtt);
```

Aspire hands your service a broker URI like `mqtt://localhost:1883` at `ConnectionStrings:mqtt`, and all you need to
tell Wolverine is that name:

<!-- snippet: sample_mqtt_using_named_connection -->
<a id='snippet-sample_mqtt_using_named_connection'></a>
```cs
// Reads the broker URI (e.g. "mqtt://localhost:1883") from the "mqtt"
// connection string in IConfiguration
opts.UseMqttUsingNamedConnection("mqtt");
```
<sup><a href='https://github.com/JasperFx/wolverine/blob/main/src/Transports/MQTT/Wolverine.MQTT.Tests/named_connection_5126.cs#L177-L183' title='Snippet source file'>snippet source</a> | <a href='#snippet-sample_mqtt_using_named_connection' title='Start of snippet'>anchor</a></sup>
<!-- endSnippet -->

Wolverine understands a few different shapes of broker URI:

* `mqtt://host:port` or `tcp://host:port` connects over TCP
* `mqtts://`, `ssl://`, or `tls://` connects over TCP with TLS
* `ws://` or `wss://` connects over a web socket
* A bare `host` or `host:port` is treated as TCP

The port defaults to 1883, or 8883 for TLS, and any `user:password@` in the URI becomes the client credentials.
`UseMqttUsingNamedConnection()` also takes an optional `Action<MqttClientOptionsBuilder>` for things like the client
id or TLS settings, and that's applied after the connection from the named connection string. It takes the same
`MqttJwtAuthenticationOptions` as `UseMqtt()` if you're using [OAuth2 authentication](#authentication-via-oauth2).

If you're connecting to more than one MQTT broker, there's a named broker version too:

<!-- snippet: sample_mqtt_named_broker_using_named_connection -->
<a id='snippet-sample_mqtt_named_broker_using_named_connection'></a>
```cs
// A second MQTT broker, whose connection comes from the "mqtt2" connection string
opts.AddNamedMqttBrokerUsingNamedConnection(new BrokerName("secondary"), "mqtt2");
```
<sup><a href='https://github.com/JasperFx/wolverine/blob/main/src/Transports/MQTT/Wolverine.MQTT.Tests/named_connection_5126.cs#L185-L190' title='Snippet source file'>snippet source</a> | <a href='#snippet-sample_mqtt_named_broker_using_named_connection' title='Start of snippet'>anchor</a></sup>
<!-- endSnippet -->

See [Aspire Integration](/guide/aspire) for the full picture.

## Connecting to Multiple MQTT Brokers

If a single Wolverine application needs to talk to more than one MQTT broker, register the additional broker(s)
with `AddNamedMqttBroker` using a `BrokerName`, then pin publishing or listening to a specific broker with the
`*OnNamedBroker` overloads:

```csharp
opts.UseMqtt(mqtt => mqtt.WithClientOptions(client => client.WithTcpServer("primary-broker")));

// An additional, independent MQTT broker identified by name
opts.AddNamedMqttBroker(new BrokerName("secondary"),
    mqtt => mqtt.WithClientOptions(client => client.WithTcpServer("secondary-broker")));

// Publish a message type to a topic on a named broker
opts.PublishMessage<OrderPlaced>()
    .ToMqttTopicOnNamedBroker(new BrokerName("secondary"), "orders");

// Listen to a topic on a named broker
opts.ListenToMqttTopicOnNamedBroker(new BrokerName("secondary"), "orders");
```

::: info
The Wolverine `Uri` scheme for any endpoint on a named broker is the broker name itself, so in the example above
you would see endpoint URIs like `secondary://topic/orders`. The default broker keeps the canonical `mqtt://`
scheme, which keeps the two brokers' endpoints from colliding.
:::

Each named broker is a completely separate `IManagedMqttClient` with its own per-node response topic, so
request/reply works independently over each broker.

Connecting to multiple named brokers is distinct from [broker-per-tenant multi-tenancy](#broker-per-tenant): a
named broker is a statically-addressed second connection that you target explicitly, whereas per-tenant
connections are selected at runtime from each message's tenant id.

## Disable the MQTT Reply Topic <Badge type="tip" text="7.3" />

Each node subscribes to its own reply topic, `wolverine/response/{node}`, for remote request/reply
(`InvokeAsync<T>()`). `{node}` can change on restart, so an ACL has to allow `wolverine/response/#`. If it doesn't,
turn the topic off:

<!-- snippet: sample_disable_mqtt_system_reply_topic -->
<a id='snippet-sample_disable_mqtt_system_reply_topic'></a>
```cs
using var host = await Host.CreateDefaultBuilder()
    .UseWolverine(opts =>
    {
        opts.UseMqtt(mqtt => mqtt.WithClientOptions(client => client.WithTcpServer("broker")))

            // Stop Wolverine from subscribing to a reply topic
            // for this node if your MQTT user does not have permission
            // to subscribe to it on your broker
            .DisableSystemRequestReplyTopicDeclaration();

        opts.ListenToMqttTopic("app/acme/incoming");
    }).StartAsync();
```
<sup><a href='https://github.com/JasperFx/wolverine/blob/main/src/Transports/MQTT/Wolverine.MQTT.Tests/Samples.cs#L193-L207' title='Snippet source file'>snippet source</a> | <a href='#snippet-sample_disable_mqtt_system_reply_topic' title='Start of snippet'>anchor</a></sup>
<!-- endSnippet -->

`Serverless` and `ServerlessWithOutbox` never subscribe to the reply topic.

::: warning
Without the reply topic, replies go to the listener marked `UseForReplies()`, or else the first MQTT listener, as with
Rabbit MQ. Wildcard and `$share/` listeners are skipped, because a reply is published to that topic. Every node
subscribed to it gets the reply, so use a topic unique to the node. With no such listener, request/reply over MQTT does
not work.
:::

To keep the reply topic inside a namespace the ACL already allows, prefix it:

<!-- snippet: sample_mqtt_reply_topic_prefix -->
<a id='snippet-sample_mqtt_reply_topic_prefix'></a>
```cs
using var host = await Host.CreateDefaultBuilder()
    .UseWolverine(opts =>
    {
        opts.UseMqtt(mqtt => mqtt.WithClientOptions(client => client.WithTcpServer("broker")))

            // The reply topic becomes app/acme/wolverine/response/{node},
            // so a broker ACL that allows app/acme/# covers it
            .ReplyTopicPrefix("app/acme");
    }).StartAsync();
```
<sup><a href='https://github.com/JasperFx/wolverine/blob/main/src/Transports/MQTT/Wolverine.MQTT.Tests/Samples.cs#L212-L223' title='Snippet source file'>snippet source</a> | <a href='#snippet-sample_mqtt_reply_topic_prefix' title='Start of snippet'>anchor</a></sup>
<!-- endSnippet -->

### One Reply Topic per Application <Badge type="tip" text="7.3" />

In `Balanced` mode node numbers are elected per application, so node 1 of two different applications on one broker
both subscribe to `wolverine/response/1`. MQTT delivers a message to every subscriber of a topic, so each application
receives the other's replies, and a reply it was not waiting for is handled as an ordinary message. To keep applications
apart, put the service name in the reply topic:

<!-- snippet: sample_mqtt_reply_topic_with_service_name -->
<a id='snippet-sample_mqtt_reply_topic_with_service_name'></a>
```cs
using var host = await Host.CreateDefaultBuilder()
    .UseWolverine(opts =>
    {
        opts.ServiceName = "orders";

        opts.UseMqtt(mqtt => mqtt.WithClientOptions(client => client.WithTcpServer("broker")))

            // The reply topic becomes wolverine/response/orders/{node}, so node 1 of
            // this application and node 1 of another application on the same broker
            // no longer subscribe to the same reply topic
            .ScopeReplyTopicToApplication();
    }).StartAsync();
```
<sup><a href='https://github.com/JasperFx/wolverine/blob/main/src/Transports/MQTT/Wolverine.MQTT.Tests/mqtt_reply_topic_per_application_6793.cs#L201-L214' title='Snippet source file'>snippet source</a> | <a href='#snippet-sample_mqtt_reply_topic_with_service_name' title='Start of snippet'>anchor</a></sup>
<!-- endSnippet -->

The reply topic becomes `wolverine/response/{service name}/{node}`, still under `ReplyTopicPrefix()` when one is set.
The service name is lower cased, and anything but letters, digits, `-` and `_` becomes `-`, so the topic never
contains a wildcard. This is opt in, because it moves the reply topic: check that the broker ACL allows the new topic
before turning it on.

### Refused Subscriptions and Reconnects

* A subscription the broker refuses (SUBACK reason code, e.g. `NotAuthorized`) is logged as a warning, and the MQTT
  health check reports `Degraded` until it is granted.
* Some brokers, such as RabbitMQ, also close the connection. A connection that closes within 30 seconds of connecting
  waits `AutoReconnectDelay` (default 5 seconds) before reconnecting, doubling on each repeat up to 1 minute. Each wait
  is logged with the broker's disconnect reason.

## Broadcast to User Defined Topics

As long as the MQTT transport is enabled in your application, you can explicitly publish messages to any named topic
through this usage:

<!-- snippet: sample_broadcast_to_mqtt -->
<a id='snippet-sample_broadcast_to_mqtt'></a>
```cs
public static async Task broadcast(IMessageBus bus)
{
    var paymentMade = new PaymentMade(200, "EUR");
    await bus.BroadcastToTopicAsync("region/europe/incoming", paymentMade);
}
```
<sup><a href='https://github.com/JasperFx/wolverine/blob/main/src/Transports/MQTT/Wolverine.MQTT.Tests/Samples.cs#L114-L121' title='Snippet source file'>snippet source</a> | <a href='#snippet-sample_broadcast_to_mqtt' title='Start of snippet'>anchor</a></sup>
<!-- endSnippet -->

## Publishing to Derived Topic Names

::: info
The Wolverine is open to extending the options for determining the topic name from the message type,
but is waiting for feedback from the community before trying to build anything else around this.
:::

As a way of routing messages to MQTT topics, you also have this option:

<!-- snippet: sample_stream_events_to_mqtt_topics -->
<a id='snippet-sample_stream_events_to_mqtt_topics'></a>
```cs
var builder = Host.CreateApplicationBuilder();

builder.UseWolverine(opts =>
{
    // Connect to the MQTT broker
    opts.UseMqtt(mqtt =>
    {
        var mqttServer = builder.Configuration["mqtt_server"];

        mqtt
            .WithMaxPendingMessages(3)
            .WithClientOptions(client => { client.WithTcpServer(mqttServer); });
    });

    // Publish messages to MQTT topics based on
    // the message type
    opts.PublishAllMessages()
        .ToMqttTopics()
        .QualityOfService(MqttQualityOfServiceLevel.AtMostOnce);
});

using var host = builder.Build();
await host.StartAsync();
```
<sup><a href='https://github.com/JasperFx/wolverine/blob/main/src/Transports/MQTT/Wolverine.MQTT.Tests/Samples.cs#L86-L111' title='Snippet source file'>snippet source</a> | <a href='#snippet-sample_stream_events_to_mqtt_topics' title='Start of snippet'>anchor</a></sup>
<!-- endSnippet -->

In this approach, all messages will be routed to MQTT topics. The topic name for each message type
would be derived from either Wolverine's [message type name](/guide/messages.html#message-type-name-or-alias) rules
or by using the `[Topic("topic name")]` attribute as shown below:

<!-- snippet: sample_using_topic_attribute -->
<a id='snippet-sample_using_topic_attribute'></a>
```cs
[Topic("one")]
public class TopicMessage1;
```
<sup><a href='https://github.com/JasperFx/wolverine/blob/main/src/Testing/CoreTests/Configuration/TopicRoutingTester.cs#L7-L11' title='Snippet source file'>snippet source</a> | <a href='#snippet-sample_using_topic_attribute' title='Start of snippet'>anchor</a></sup>
<a id='snippet-sample_using_topic_attribute-1'></a>
```cs
[Topic("color.blue")]
public class FirstMessage
{
    public Guid Id { get; set; } = Guid.NewGuid();
}
```
<sup><a href='https://github.com/JasperFx/wolverine/blob/main/src/Transports/RabbitMQ/Wolverine.RabbitMQ.Tests/send_by_topics.cs#L509-L516' title='Snippet source file'>snippet source</a> | <a href='#snippet-sample_using_topic_attribute-1' title='Start of snippet'>anchor</a></sup>
<!-- endSnippet -->

## Publishing by Topic Rules

You can publish messages to MQTT topics based on user defined logic to determine the actual topic name.

As an example, say you have a marker interfaces for your messages like this:

<!-- snippet: sample_mqtt_itenantmessage -->
<a id='snippet-sample_mqtt_itenantmessage'></a>
```cs
public interface ITenantMessage
{
    string TenantId { get; }
}
```
<sup><a href='https://github.com/JasperFx/wolverine/blob/main/src/Transports/MQTT/Wolverine.MQTT.Tests/Samples.cs#L244-L250' title='Snippet source file'>snippet source</a> | <a href='#snippet-sample_mqtt_itenantmessage' title='Start of snippet'>anchor</a></sup>
<!-- endSnippet -->

To publish any message implementing that interface to an MQTT topic, you could specify the topic name logic like this:

<!-- snippet: sample_mqtt_topic_rules -->
<a id='snippet-sample_mqtt_topic_rules'></a>
```cs
var builder = Host.CreateApplicationBuilder();

builder.UseWolverine(opts =>
{
    // Connect to the MQTT broker
    opts.UseMqtt(mqtt =>
    {
        var mqttServer = builder.Configuration["mqtt_server"];

        mqtt
            .WithMaxPendingMessages(3)
            .WithClientOptions(client => { client.WithTcpServer(mqttServer); });
    });

    // Publish any message that implements ITenantMessage to
    // MQTT with a topic derived from the message
    opts.PublishMessagesToMqttTopic<ITenantMessage>(m => $"{m.GetType().Name.ToLower()}/{m.TenantId}")

        // Specify or configure sending through Wolverine for all
        // MQTT topic broadcasting
        .QualityOfService(MqttQualityOfServiceLevel.ExactlyOnce)
        .BufferedInMemory();
});

using var host = builder.Build();
await host.StartAsync();
```
<sup><a href='https://github.com/JasperFx/wolverine/blob/main/src/Transports/MQTT/Wolverine.MQTT.Tests/Samples.cs#L160-L188' title='Snippet source file'>snippet source</a> | <a href='#snippet-sample_mqtt_topic_rules' title='Start of snippet'>anchor</a></sup>
<!-- endSnippet -->

## Publishing to an MQTT Topic and to a Local Queue at the Same Time <Badge type="tip" text="6.49" />

Let's say you want every message of a certain type to go out to an MQTT topic computed from the message, but you
*also* want the same message handled right here in this application through a local queue. You might reach for
both `PublishMessagesToMqttTopic<T>()` and an explicit `PublishMessage<T>().ToLocalQueue()` rule, but with the original overload the
MQTT topic wins and the local queue rule is never even consulted. To make the MQTT topic routing *additive* so
that Wolverine's other routing rules still apply, pass `additive: true`:

<!-- snippet: sample_publish_to_mqtt_topic_and_local_queue -->
<a id='snippet-sample_publish_to_mqtt_topic_and_local_queue'></a>
```cs
opts.UseMqttWithLocalBroker(port);

// Every AdditiveMqttCommand goes to an MQTT topic computed from the message...
opts.PublishMessagesToMqttTopic<AdditiveMqttCommand>(m => $"commands/{m.Region}", additive: true);

// ...and because that routing is additive, to the local "commands" queue at the same time
opts.PublishMessage<AdditiveMqttCommand>().ToLocalQueue("commands");
```
<sup><a href='https://github.com/JasperFx/wolverine/blob/main/src/Transports/MQTT/Wolverine.MQTT.Tests/additive_topic_routing.cs#L49-L59' title='Snippet source file'>snippet source</a> | <a href='#snippet-sample_publish_to_mqtt_topic_and_local_queue' title='Start of snippet'>anchor</a></sup>
<!-- endSnippet -->

With that configuration, a single `PublishAsync()` sends the message to the `commands/{Region}` MQTT topic and also drops it into the local
`commands` queue. You don't even need the explicit local queue rule if all you want is for a handler in this
application to get the message, because the conventional local routing to that handler applies as well -- just
like it would if the MQTT topic routing weren't there at all.

::: tip
The original overload without the `additive` parameter is unchanged, and the MQTT topic is the only route that
explicit publishing rules or local routing will leave those messages. If you're ever unsure what Wolverine is going
to do with a message type, `IWolverineRuntime.ExplainRoutingFor(type)` will walk you through every routing rule it
consulted. The additive routing shows up there as `[additive, pass-through]`. See
[message routing diagnostics](/guide/messaging/subscriptions#diagnostics) for more.
:::

## Listening by Topic Filter

Wolverine supports topic filters for listening. The syntax is still just the same `ListenToMqttTopic(filter)` as shown
in this snippet from the Wolverine.MQTT test suite:

<!-- snippet: sample_listen_to_mqtt_topic_filter -->
<a id='snippet-sample_listen_to_mqtt_topic_filter'></a>
```cs
_receiver = await Host.CreateDefaultBuilder()
    .UseWolverine(opts =>
    {
        opts.UseMqttWithLocalBroker(port);
        opts.ListenToMqttTopic("incoming/one", "group1").RetainMessages();
    }).StartAsync();
```
<sup><a href='https://github.com/JasperFx/wolverine/blob/main/src/Transports/MQTT/Wolverine.MQTT.Tests/listen_with_emqx_shared_group_topic.cs#L41-L49' title='Snippet source file'>snippet source</a> | <a href='#snippet-sample_listen_to_mqtt_topic_filter' title='Start of snippet'>anchor</a></sup>
<a id='snippet-sample_listen_to_mqtt_topic_filter-1'></a>
```cs
_receiver = await Host.CreateDefaultBuilder()
    .UseWolverine(opts =>
    {
        opts.UseMqttWithLocalBroker(port);
        opts.ListenToMqttTopic("incoming/#").RetainMessages();
    }).StartAsync();
```
<sup><a href='https://github.com/JasperFx/wolverine/blob/main/src/Transports/MQTT/Wolverine.MQTT.Tests/listen_with_topic_wildcards.cs#L73-L81' title='Snippet source file'>snippet source</a> | <a href='#snippet-sample_listen_to_mqtt_topic_filter-1' title='Start of snippet'>anchor</a></sup>
<!-- endSnippet -->

In the case of receiving any message that matches the topic filter *according to the [MQTT topic filter rules](https://cedalo.com/blog/mqtt-topics-and-mqtt-wildcards-explained/)*, that message
will be handled by the listening endpoint defined for that filter.

## Integrating with Non-Wolverine 

It's quite likely that in using Wolverine with an MQTT broker that you will be communicating with non-Wolverine systems
or devices on the other end, so you can't depend on the Wolverine metadata being sent in MQTT `UserProperties` data. Not to
worry, you've got options.

In the case of the external system sending you JSON, but nothing else, if you can design the system such that there's
only one type of message coming into a certain MQTT topic, you can just tell Wolverine to listen for that topic and
what that message type would be so that Wolverine is able to deserialize the message and relay that to the correct
message handler like so:

<!-- snippet: sample_listen_for_raw_json_to_mqtt -->
<a id='snippet-sample_listen_for_raw_json_to_mqtt'></a>
```cs
var builder = Host.CreateApplicationBuilder();
builder.UseWolverine(opts =>
{
    // Connect to the MQTT broker
    opts.UseMqtt(mqtt =>
    {
        var mqttServer = builder.Configuration["mqtt_server"];

        mqtt
            .WithMaxPendingMessages(3)
            .WithClientOptions(client => { client.WithTcpServer(mqttServer); });
    });

    // Listen to an MQTT topic, and this could also be a wildcard
    // pattern
    opts.ListenToMqttTopic("app/payments/made")
        // In the case of receiving JSON data, but
        // not identifying metadata, tell Wolverine
        // to assume the incoming message is this type
        .DefaultIncomingMessage<PaymentMade>();
});

using var host = builder.Build();
await host.StartAsync();
```
<sup><a href='https://github.com/JasperFx/wolverine/blob/main/src/Transports/MQTT/Wolverine.MQTT.Tests/Samples.cs#L55-L81' title='Snippet source file'>snippet source</a> | <a href='#snippet-sample_listen_for_raw_json_to_mqtt' title='Start of snippet'>anchor</a></sup>
<!-- endSnippet -->

For more complex interoperability, you can implement the `IMqttEnvelopeMapper` interface in Wolverine to map between
incoming and outgoing MQTT messages and the Wolverine `Envelope` structure. Here's an example:

<!-- snippet: sample_mymqttenvelopemapper -->
<a id='snippet-sample_mymqttenvelopemapper'></a>
```cs
public class MyMqttEnvelopeMapper : IMqttEnvelopeMapper
{
    public void MapEnvelopeToOutgoing(Envelope envelope, MqttApplicationMessage outgoing)
    {
        // This is the only absolutely mandatory item
        outgoing.PayloadSegment = envelope.Data!;

        // Maybe enrich this more?
        outgoing.ContentType = envelope.ContentType;
    }

    public void MapIncomingToEnvelope(Envelope envelope, MqttApplicationMessage incoming)
    {
        // These are the absolute minimums necessary for Wolverine to function
        envelope.MessageType = typeof(PaymentMade).ToMessageTypeName();
        envelope.Data = incoming.Payload.ToArray();

        // Optional items
        envelope.DeliverWithin = 5.Seconds(); // throw away the message if it
        // is not successfully processed
        // within 5 seconds
    }
}
```
<sup><a href='https://github.com/JasperFx/wolverine/blob/main/src/Transports/MQTT/Wolverine.MQTT.Tests/Samples.cs#L254-L279' title='Snippet source file'>snippet source</a> | <a href='#snippet-sample_mymqttenvelopemapper' title='Start of snippet'>anchor</a></sup>
<!-- endSnippet -->

And apply that to an MQTT topic like so:

<!-- snippet: sample_applying_custom_mqtt_envelope_mapper -->
<a id='snippet-sample_applying_custom_mqtt_envelope_mapper'></a>
```cs
var builder = Host.CreateApplicationBuilder();

builder.UseWolverine(opts =>
{
    // Connect to the MQTT broker
    opts.UseMqtt(mqtt =>
    {
        var mqttServer = builder.Configuration["mqtt_server"];
        
        mqtt
            .WithMaxPendingMessages(3)
            .WithClientOptions(client => { client.WithTcpServer(mqttServer); });
    });

    // Publish messages to MQTT topics based on
    // the message type
    opts.PublishAllMessages()
        .ToMqttTopics()

        // Tell Wolverine to map envelopes to MQTT messages
        // with our custom strategy
        .UseInterop(new MyMqttEnvelopeMapper())
        .QualityOfService(MqttQualityOfServiceLevel.AtMostOnce);

});

using var host = builder.Build();
await host.StartAsync();
```
<sup><a href='https://github.com/JasperFx/wolverine/blob/main/src/Transports/MQTT/Wolverine.MQTT.Tests/Samples.cs#L125-L155' title='Snippet source file'>snippet source</a> | <a href='#snippet-sample_applying_custom_mqtt_envelope_mapper' title='Start of snippet'>anchor</a></sup>
<!-- endSnippet -->

## Requeued and Deferred Messages

MQTT has no way to hand a delivered message back to the broker. Wolverine therefore leaves a requeued or deferred
message unacknowledged and offers it to the listener again in memory, after a one second pause. The PUBACK goes out
only once the message is actually handled.

::: warning Requeue and defer keep the message only at QoS 1 and 2
The guarantee comes from the broker holding an unacknowledged message, and a broker resends only QoS 1 and QoS 2
messages. At QoS 0 (`AtMostOnce`) the in-memory copy is the only one, so a QoS 0 message that is requeued or deferred,
or that is still waiting or in flight when the listener stops or the application shuts down, is lost if it has not been
handled by then. That is MQTT's at-most-once contract. Wolverine logs a warning at startup for every listener that
subscribes at QoS 0. Use `QualityOfService(MqttQualityOfServiceLevel.AtLeastOnce)` (the default) or `ExactlyOnce`
on the listener if these messages must survive a requeue, defer or shutdown.
:::

When the listener stops while such a message is still waiting, the message stays unacknowledged. If the listener is
restarted on the same connection (after a pause, for instance), the new listener picks it up. Otherwise it is up to
the broker: an MQTT broker resends an unacknowledged QoS 1 or 2 message only when a persistent session
(`CleanSession = false`, or a non-zero session expiry on MQTT 5) resumes on a new connection, never on the
connection it was sent over. With a clean session, or a QoS 0 subscription, a message deferred at shutdown is not
redelivered.

When a persistent session resumes, the broker sends whatever was waiting for it as soon as the connection comes up,
which is before Wolverine has registered its listeners. Wolverine holds those messages unacknowledged and hands each one
to its listener when the listener registers. A connection holds at most 1,000 of them. Past that, a message is
left unacknowledged and not held, so the broker resends it the next time the session resumes on a new connection. Any
held message whose topic still has no listener once the application has started is acknowledged and discarded with a
warning, the same as a message for a topic nothing listens to.

## While a Listener Is Paused <Badge type="tip" text="7.5" /> {#while-a-listener-is-paused}

Back pressure, a circuit breaker, an error policy or a person can pause a listener. Wolverine stays subscribed to the
topic then, because a broker doesn't keep messages for a topic that nobody is subscribed to. What happens to a message
that arrives during the pause depends on its quality of service:

| Quality of service | During the pause |
|---|---|
| 0 (`AtMostOnce`) | Wolverine keeps up to `BufferingLimits.Maximum` messages (1,000 by default) for the listener and drops newer ones. When the listener goes on, it logs a warning with the number of dropped messages |
| 1 (`AtLeastOnce`, the default) and 2 (`ExactlyOnce`) | Wolverine keeps the messages unacknowledged until the listener goes on. The broker stops sending when it has reached the limit on unacknowledged messages, and keeps the rest itself |

The limit for quality of service 1 and 2 is the MQTT 5 *Receive Maximum*. Wolverine asks for 10,000 when it connects.
Brokers may use a lower limit of their own. To change what Wolverine asks for:

```csharp
opts.UseMqtt(mqtt => mqtt.WithClientOptions(client =>
{
    client.WithTcpServer("localhost");
    client.WithReceiveMaximum(5000);
}));
```

::: warning The limit counts for the whole connection
Once 10,000 messages of a paused topic are waiting without an acknowledgement, the broker sends nothing more at quality
of service 1 and 2 on that connection. That holds up the other topics, and the topic for replies too, so a request with
`InvokeAsync<T>()` can time out. If a listener is paused often or for long, give it a connection of its own with
[a named broker](#connecting-to-multiple-mqtt-brokers), even if it is the same broker.
:::

### Replies at Quality of Service 0 <Badge type="tip" text="7.5" />

Messages at quality of service 0 don't count towards that limit. To keep replies coming while a listener is paused,
subscribe to this node's reply topic at quality of service 0:

<!-- snippet: sample_mqtt_receive_replies_at_most_once -->
<a id='snippet-sample_mqtt_receive_replies_at_most_once'></a>
```cs
using var host = await Host.CreateDefaultBuilder()
    .UseWolverine(opts =>
    {
        opts.UseMqtt(mqtt => mqtt.WithClientOptions(client => client.WithTcpServer("broker")))

            // Subscribe to this node's reply topic at quality of service 0,
            // so a paused listener can't hold up the replies. A reply that
            // gets lost is not sent again, and its request times out
            .ReceiveRepliesAtMostOnce();
    }).StartAsync();
```
<sup><a href='https://github.com/JasperFx/wolverine/blob/main/src/Transports/MQTT/Wolverine.MQTT.Tests/Samples.cs#L228-L240' title='Snippet source file'>snippet source</a> | <a href='#snippet-sample_mqtt_receive_replies_at_most_once' title='Start of snippet'>anchor</a></sup>
<!-- endSnippet -->

It is off by default, because it has a price: the broker doesn't send a message at quality of service 0 again, so a reply
that gets lost on the way, for example while the connection drops, is gone, and the request that waits for it times out.
It needs no second connection. It only changes the reply topic Wolverine subscribes to for each node, not a listener you
marked with `UseForReplies()`.

A broker doesn't keep an unlimited number of messages for a client either. Mosquitto, for example, queues 1,000
messages plus the Receive Maximum, so 11,000 with Wolverine's default. The 1,000 is Mosquitto's own default
(`max_queued_messages`). After that it drops new messages, at quality of service 1 and 2 as well, and writes "Outgoing
messages are being dropped" to its log. For long pauses, raise the broker's limit.

## Sending Inline <Badge type="tip" text="7.5" /> {#sending-inline}

<!-- Jeremy to review -->

On most transports `SendInline()` means that a send is finished when the broker has the message. On MQTT it doesn't.
There the message goes into the MQTT client's queue in memory, and the client sends it from there. If the client is
connected, it does that right away. If it isn't, the send still succeeds, and the message waits in the queue until the
client is connected again.

So on MQTT an inline send can't tell you that the broker is down:

* `PublishAsync()` and `SendAsync()` don't throw, and your rules for
  [sending errors](/guide/messaging/sending-error-handling) aren't used.
* The messages aren't in the outbox. `SendInline()` and `UseDurableOutbox()` rule each other out.
* The queue holds 10,000 messages. When it's full, sends fail. You can change the number with
  `WithMaxPendingMessages()`.

On a normal shutdown, the client gets time to send what is still in its queue. If it is connected, that's
`opts.Durability.DrainTimeout`, which it shares with the other senders. If it isn't connected, it gets 5 seconds to
connect and send. If messages are left after that, they are lost, and Wolverine logs one warning with their number and
topics. If the process crashes, they are lost without a warning.

Buffered and durable endpoints wait until the broker has confirmed each message. If you can't lose a message, use a
durable endpoint, and don't add `SendInline()`:

```csharp
opts.PublishMessage<MeterReading>()
    .ToMqttTopic("meters/readings")
    .UseDurableOutbox();
```

That costs database work for each message, so choose it for the topics that need it. See
[What a Shutdown Does with Waiting Outgoing Messages](/guide/runtime#what-a-shutdown-does-with-waiting-outgoing-messages).

## Clearing Out Retained Messages

MQTT brokers allow you to publish retained messages to a topic, meaning that the last message will always be retained by the 
broker and sent to any new subscribers. That's a little bit problematic if your Wolverine application happens to be restarted,
because that last retained message may easily be resent to your Wolverine application when you restart.

Not to fear, the MQTT protocol allows you to "clear" out a topic by sending it a zero byte message, and Wolverine has a couple
shortcuts for doing just that by returning a cascading message to "zero out" the topic a message was received on or a named topic like
this:

<!-- snippet: sample_ack_mqtt_topic -->
<a id='snippet-sample_ack_mqtt_topic'></a>
```cs
public static AckMqttTopic Handle(ZeroMessage message)
{
    // "Zero out" the topic that the original message was received from
    return new AckMqttTopic();
}

public static ClearMqttTopic Handle(TriggerZero message)
{
    // "Zero out" the designated topic
    return new ClearMqttTopic("red");
}
```
<sup><a href='https://github.com/JasperFx/wolverine/blob/main/src/Transports/MQTT/Wolverine.MQTT.Tests/ack_smoke_tests.cs#L88-L101' title='Snippet source file'>snippet source</a> | <a href='#snippet-sample_ack_mqtt_topic' title='Start of snippet'>anchor</a></sup>
<!-- endSnippet -->

## Authentication via OAuth2

Wolverine supports MQTT v5 OAuth2/JWT authentication by supplying a token callback and refresh interval when you configure
the transport. The callback returns raw token bytes (use UTF-8 encoding if your token is a string). When configured,
Wolverine sets the MQTT authentication method to `OAUTH2-JWT` by default, sends the initial token with the connect
packet, and re-authenticates on the configured refresh period while the client is connected. Brokers that expect a
different method name are covered [below](#custom-authentication-methods).

::: info
You don't need to configure `AuthenticationMethod` and `AuthenticationData` by yourself. These are overridden when the `MqttJwtAuthenticationOptions` parameter is set.
:::

Minimal configuration example:
```cs
var builder = Host.CreateApplicationBuilder();

builder.UseWolverine(opts =>
{
    opts.UseMqtt(
        mqtt => mqtt.WithClientOptions(client => client.WithTcpServer("broker")),
        new MqttJwtAuthenticationOptions(
            async () => Encoding.UTF8.GetBytes(await GetJwtTokenAsync()),
            30.Minutes()));
});
```

### Custom Authentication Methods <Badge type="tip" text="6.24" />

Brokers do not agree on the *name* of the authentication method for what is otherwise the same bearer token
exchange. Wolverine defaults to `OAUTH2-JWT`, but you can advertise any name the broker expects by passing it as a
third argument to `MqttJwtAuthenticationOptions`. [Azure Event Grid's custom JWT
authentication](https://learn.microsoft.com/en-us/azure/event-grid/mqtt-client-custom-jwt), for example, requires
`CUSTOM-JWT`:

```cs
var builder = Host.CreateApplicationBuilder();

builder.UseWolverine(opts =>
{
    opts.UseMqtt(
        mqtt => mqtt.WithClientOptions(client =>
            client.WithTcpServer("your-namespace.westus2-1.ts.eventgrid.azure.net", 8883)
                .WithTlsOptions(tls => tls.UseTls())),

        new MqttJwtAuthenticationOptions(
            async () => Encoding.UTF8.GetBytes(await GetJwtTokenAsync()),
            30.Minutes(),

            // Anything the broker expects. MqttJwtAuthenticationOptions.OAuth2Jwt ("OAUTH2-JWT")
            // is the default, and there is a constant for Event Grid's custom JWT method.
            MqttJwtAuthenticationOptions.CustomJwt));
});
```

The authentication method applies to both the initial CONNECT packet and every subsequent re-authentication, so
you keep Wolverine's token refresh loop instead of having to hand-roll `WithAuthentication()` on the raw MQTTnet
client options. It works the same way on
[named brokers](#connecting-to-multiple-mqtt-brokers) and on
[per-tenant connections](#broker-per-tenant), each of which takes its own `MqttJwtAuthenticationOptions`:

```cs
opts.UseMqtt(mqtt => mqtt.WithClientOptions(client => client.WithTcpServer("shared-broker")))
    .AddTenant("tenant-west",
        mqtt => mqtt.WithClientOptions(client => client.WithTcpServer("west-broker")),
        new MqttJwtAuthenticationOptions(
            async () => Encoding.UTF8.GetBytes(await GetWestTokenAsync()),
            30.Minutes(),
            MqttJwtAuthenticationOptions.CustomJwt));
```

### Token Refresh, Reconnects and Failures <Badge type="tip" text="7.0" />

<!-- Jeremy to review -->

Wolverine asks your token callback for a new token in two places:

* **On the refresh period, while connected.** The new token is sent to the broker as an MQTT v5 re-authentication on
  the open connection.
* **Before every connection attempt.** This covers the first connection and every automatic reconnect after a network
  blip or broker restart. A reconnect presents a current token, never the one the application started with, so it
  isn't refused once that token has expired.

Failures don't stop the refresh:

* If the callback throws or the broker refuses a re-authentication, Wolverine logs it and retries after 1, 2, 5, 10
  and then every 30 seconds, never waiting longer than the refresh period. Once a refresh succeeds it goes back to the
  refresh period.
* If the callback fails before a reconnect, Wolverine logs a warning and tries the connection with the last token it
  has. The managed client keeps retrying the connection.
* A failure to get the very first token at startup still fails the application's startup.

The callback is called once per connection attempt, so a client that keeps reconnecting during a broker outage asks
for a token on each attempt. Most token sources cache a token until it is close to expiring, which keeps that cheap.
All of this applies to named brokers and to each broker-per-tenant connection as well.

## Broker per Tenant

Named brokers (above) are a *static* topology: you pin specific endpoints to a specific broker by name at
configuration time. **Broker-per-tenant** is different -- it is *runtime* routing. You declare one shared topic
topology, and each tenant is served by its **own dedicated MQTT connection** (a distinct broker). Which
connection a message goes to (and which connection an inbound message came from) is decided at runtime by the
message's [tenant id](/guide/handlers/multi-tenancy), typically set through `DeliveryOptions.TenantId`:

```csharp
opts.UseMqtt(mqtt => mqtt.WithClientOptions(client => client.WithTcpServer("shared-broker")))

    // How should Wolverine route a message whose TenantId is unknown?
    // DeadLetterUnknownTenants (the 7.0 default) dead letters it; FallbackToDefault
    // (the 6.x default) uses the shared connection; TenantIdRequired throws on a
    // missing tenant id; IgnoreUnknownTenants silently drops it.
    .TenantIdBehavior(TenantedIdBehavior.FallbackToDefault)

    // Each tenant gets its OWN dedicated MQTT connection, but shares the
    // topic topology declared below.
    .AddTenant("tenant-west",
        mqtt => mqtt.WithClientOptions(client => client.WithTcpServer("west-broker")))

    .AddTenant("tenant-east",
        mqtt => mqtt.WithClientOptions(client => client.WithTcpServer("east-broker")));

// One shared topology; messages are routed to the right connection at runtime by
// Envelope.TenantId (e.g. new DeliveryOptions { TenantId = "tenant-west" }).
opts.PublishMessage<OrderPlaced>().ToMqttTopic("orders");
opts.ListenToMqttTopic("orders");
```

To route a specific message to a tenant's connection, stamp the tenant id on the send:

```csharp
await bus.SendAsync(new OrderPlaced("blue"), new DeliveryOptions { TenantId = "tenant-west" });
```

Wolverine wraps the outbound endpoint in a `TenantedSender` that dispatches on `Envelope.TenantId`, and builds a
compound listener that runs one subscription per tenant connection -- each inbound envelope is stamped with the
tenant id of the connection it was consumed from. This mirrors the
[RabbitMQ](/guide/messaging/transports/rabbitmq/multi-tenancy) and
[Azure Service Bus](/guide/messaging/transports/azureservicebus/multi-tenancy) broker-per-tenant support.

Under `DeadLetterUnknownTenants`, the 7.0 default, a message for a tenant id that no registered tenant matches is moved to dead letter storage instead of being sent, and a message *received* with such a tenant id is dead lettered too, with an [`UnknownBrokerTenantException`](/errors/unknown-broker-tenant-exception). `FallbackToDefault`, which `RestoreV6Defaults()` brings back, behaves as 6.x did. See [Broker-per-tenant tenancy is strict in 7.0](/guide/migration#broker-per-tenant-tenancy-is-strict-in-7-0). <!-- Jeremy to review -->

::: warning Unique ClientId per tenant (mandatory)
MQTT brokers forcibly disconnect a second connection that shares a `ClientId`. Wolverine therefore always gives
each tenant connection a **unique** `ClientId` derived from the tenant id (`<clientId>-tenant-<tenantId>`), even
if you pre-set one on the tenant options. This is required so tenant connections never kick each other.
:::

::: info Shared topology, isolated broker
Unlike a shared-broker/topic-prefix multi-tenancy model, MQTT tenants use the **same topic string** on each
tenant's **own broker** -- isolation is purely a matter of which broker the tenant's connection points at. One
consequence: [retained messages](#clearing-out-retained-messages) are per-broker, so a retained message on one
tenant's broker is not visible to any other tenant.
:::

::: tip Named broker vs. broker-per-tenant
Use a **named broker** when a *fixed set of endpoints* should always talk to a *specific* broker. Use
**broker-per-tenant** when the *same logical endpoints* should be transparently routed to a *different connection
per tenant* based on the runtime tenant id. They are independent features and can be combined.
:::

## Interoperability

::: tip
Also see the more generic [Wolverine Guide on Interoperability](/tutorials/interop)
:::

The Wolverine MQTT transport supports pluggable interoperability strategies through the `Wolverine.MQTT.IMqttEnvelopeMapper`
interface to map from Wolverine's `Envelope` structure and MQTT's `MqttApplicationMessage` structure.

Here's a simple example:

<!-- snippet: sample_mymqttenvelopemapper -->
<a id='snippet-sample_mymqttenvelopemapper'></a>
```cs
public class MyMqttEnvelopeMapper : IMqttEnvelopeMapper
{
    public void MapEnvelopeToOutgoing(Envelope envelope, MqttApplicationMessage outgoing)
    {
        // This is the only absolutely mandatory item
        outgoing.PayloadSegment = envelope.Data!;

        // Maybe enrich this more?
        outgoing.ContentType = envelope.ContentType;
    }

    public void MapIncomingToEnvelope(Envelope envelope, MqttApplicationMessage incoming)
    {
        // These are the absolute minimums necessary for Wolverine to function
        envelope.MessageType = typeof(PaymentMade).ToMessageTypeName();
        envelope.Data = incoming.Payload.ToArray();

        // Optional items
        envelope.DeliverWithin = 5.Seconds(); // throw away the message if it
        // is not successfully processed
        // within 5 seconds
    }
}
```
<sup><a href='https://github.com/JasperFx/wolverine/blob/main/src/Transports/MQTT/Wolverine.MQTT.Tests/Samples.cs#L254-L279' title='Snippet source file'>snippet source</a> | <a href='#snippet-sample_mymqttenvelopemapper' title='Start of snippet'>anchor</a></sup>
<!-- endSnippet -->

You will need to apply that mapper to each endpoint like so:

<!-- snippet: sample_applying_custom_mqtt_envelope_mapper -->
<a id='snippet-sample_applying_custom_mqtt_envelope_mapper'></a>
```cs
var builder = Host.CreateApplicationBuilder();

builder.UseWolverine(opts =>
{
    // Connect to the MQTT broker
    opts.UseMqtt(mqtt =>
    {
        var mqttServer = builder.Configuration["mqtt_server"];
        
        mqtt
            .WithMaxPendingMessages(3)
            .WithClientOptions(client => { client.WithTcpServer(mqttServer); });
    });

    // Publish messages to MQTT topics based on
    // the message type
    opts.PublishAllMessages()
        .ToMqttTopics()

        // Tell Wolverine to map envelopes to MQTT messages
        // with our custom strategy
        .UseInterop(new MyMqttEnvelopeMapper())
        .QualityOfService(MqttQualityOfServiceLevel.AtMostOnce);

});

using var host = builder.Build();
await host.StartAsync();
```
<sup><a href='https://github.com/JasperFx/wolverine/blob/main/src/Transports/MQTT/Wolverine.MQTT.Tests/Samples.cs#L125-L155' title='Snippet source file'>snippet source</a> | <a href='#snippet-sample_applying_custom_mqtt_envelope_mapper' title='Start of snippet'>anchor</a></sup>
<!-- endSnippet -->

## URI reference

The `MqttEndpointUri` helper class builds canonical endpoint URIs:

| URI form | Helper call |
|---|---|
| `mqtt://topic/{name}` | `MqttEndpointUri.Topic("name")` |

```csharp
using Wolverine.MQTT;

var uri = MqttEndpointUri.Topic("sensor/temperature");
```
