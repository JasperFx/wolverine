# Interoperability

::: tip
Also see the more generic [Wolverine Guide on Interoperability](/tutorials/interop)
:::

Hey, it's a complicated world and Wolverine is a relative newcomer, so it's somewhat likely you'll find yourself needing to make a Wolverine application talk via AWS SQS to
a non-Wolverine application. Not to worry (too much), Wolverine has you covered with the ability to customize Wolverine to Amazon SQS mapping.

## Receive Raw JSON

If you need to receive raw JSON from an upstream system *and* you can expect only one message type for the current
queue, you can do that with this option:

<!-- snippet: sample_receive_raw_json_in_sqs -->
<a id='snippet-sample_receive_raw_json_in_sqs'></a>
```cs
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
```
<sup><a href='https://github.com/JasperFx/wolverine/blob/main/src/Transports/AWS/Wolverine.AmazonSqs.Tests/Samples/Bootstrapping.cs#L331-L347' title='Snippet source file'>snippet source</a> | <a href='#snippet-sample_receive_raw_json_in_sqs' title='Start of snippet'>anchor</a></sup>
<!-- endSnippet -->

### How the JSON is read <Badge type="warning" text="7.2" />

`ReceiveRawJsonMessage()` reads the body the way Kafka's and NATS's `ReceiveRawJson()` and every
`DefaultIncomingMessage<T>()` listener on RabbitMQ, Azure Service Bus, Google Pub/Sub, MQTT, Pulsar and Redis do: with
the endpoint's serializer, which is the application's configured serializer unless you give the listener its own.
With Wolverine's default System.Text.Json settings, property names are matched case-insensitively, so
`{ "orderId": ... }` and `{ "OrderId": ... }` both bind. Anything you configure with
`opts.UseSystemTextJsonForSerialization(...)`, such as a naming policy or converters, applies to the raw JSON too.

To read one queue with its own settings, either customize a copy of Wolverine's default System.Text.Json settings:

```csharp
opts.ListenToSqsQueue("incoming").ReceiveRawJsonMessage(typeof(Message1),
    o => o.PropertyNamingPolicy = JsonNamingPolicy.SnakeCaseLower);
```

or pass the exact `JsonSerializerOptions` to use:

```csharp
opts.ListenToSqsQueue("incoming").ReceiveRawJsonMessage(typeof(Message1),
    new JsonSerializerOptions(JsonSerializerDefaults.Web));
```

Either way the options become that endpoint's serializer, as with Kafka's `ReceiveRawJson(type, options)`.

::: warning Behaviour change in 7.2
Before 7.2, `ReceiveRawJsonMessage()` read with `new JsonSerializerOptions()`: case-sensitive and PascalCase. camelCase
JSON from a producer that is not Wolverine bound nothing, and every property kept its default value without an error.
It now reads case-insensitively, and the `configure` callback starts from Wolverine's default settings instead of
`new JsonSerializerOptions()`. To keep the old strict reads, pass `new JsonSerializerOptions()` explicitly.
:::

### A polymorphic message type <Badge type="tip" text="7.4.2" />

The message type a listener declares does not need a handler of its own. It can be an abstract, polymorphic base type
where only the subtypes have handlers. The body is read as the declared type, and the message is handled by the
handler of whichever subtype it turns out to be:

```csharp
opts.ListenToSqsQueue("animals").ReceiveRawJsonMessage(typeof(Animal));

[JsonPolymorphic]
[JsonDerivedType(typeof(Dog), "dog")]
public abstract record Animal;

public record Dog(string Name) : Animal;

public static class DogHandler
{
    // Handles { "$type": "dog", "name": "Rex" } received at the "animals" queue
    public static void Handle(Dog dog) { }
}
```

This works the same way for `DefaultIncomingMessage()` and `ReceiveRawJson()` listeners on the other transports.

::: warning Fixed in 7.4.2
From 7.2.0 through 7.4.1, a message type declared on a raw JSON SQS listener that had no handler of its own was not
read at all. Every message was treated as having no handler and was dropped, or dead lettered when
`UnknownMessageBehavior` is `DeadLetterQueue`. The workaround on those versions was `opts.RegisterMessageType(typeof(Animal))`.
:::

Likewise, to send raw JSON to external systems, you have this option:

<!-- snippet: sample_publish_raw_json_in_sqs -->
<a id='snippet-sample_publish_raw_json_in_sqs'></a>
```cs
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
```
<sup><a href='https://github.com/JasperFx/wolverine/blob/main/src/Transports/AWS/Wolverine.AmazonSqs.Tests/Samples/Bootstrapping.cs#L387-L401' title='Snippet source file'>snippet source</a> | <a href='#snippet-sample_publish_raw_json_in_sqs' title='Start of snippet'>anchor</a></sup>
<!-- endSnippet -->

`SendRawJsonMessage()` writes with `new JsonSerializerOptions()` (PascalCase) unless you configure it, and that wire
format is unchanged in 7.2. When the same application also listens to that queue without `ReceiveRawJsonMessage()`, its
mapper reads the queue too, and from 7.2 that read matches property names case-insensitively.

### Testing the contract <Badge type="tip" text="7.2" />

The payload a system that is not Wolverine sends is a contract. `ReadRawMessageAsync()` reads a sample payload exactly as
this endpoint's listener would: through its own envelope mapper (`ReceiveRawJsonMessage()`'s) and the serializer the handler pipeline
picks, which is the endpoint's serializer described [above](#how-the-json-is-read). It needs no running broker, so the test host can stub its transports:

```csharp
var listener = host.GetRuntime().Endpoints.EndpointFor(new Uri("sqs://incoming"))!;
var received = await listener.ReadRawMessageAsync<Message1>(json);
```

See [reading a raw message as the listener would](/guide/messaging/transports/kafka#reading-a-raw-message-as-the-listener-would)
for the overloads and what they throw, and Bobcat's [`WhenReceivedRaw`](/guide/testing-with-bobcat#raw-messages) to
take the payload on through the handler.

## Advanced Interoperability

For any kind of advanced interoperability between Wolverine and any other kind of application communicating with your
Wolverine application using SQS, you can build custom implementations of the `ISqsEnvelopeMapper` like this one:

<!-- snippet: sample_custom_sqs_mapper -->
<a id='snippet-sample_custom_sqs_mapper'></a>
```cs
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
```
<sup><a href='https://github.com/JasperFx/wolverine/blob/main/src/Transports/AWS/Wolverine.AmazonSqs.Tests/Samples/Bootstrapping.cs#L462-L493' title='Snippet source file'>snippet source</a> | <a href='#snippet-sample_custom_sqs_mapper' title='Start of snippet'>anchor</a></sup>
<!-- endSnippet -->

And apply this to any or all of your SQS endpoints with the configuration fluent interface as shown in this sample:

<!-- snippet: sample_apply_custom_sqs_mapping -->
<a id='snippet-sample_apply_custom_sqs_mapping'></a>
```cs
using var host = await Host.CreateDefaultBuilder()
    .UseWolverine(opts =>
    {
        opts.UseAmazonSqsTransport()
            .UseConventionalRouting()
            .DisableAllNativeDeadLetterQueues()
            .ConfigureListeners(l => l.InteropWith(new CustomSqsMapper()))
            .ConfigureSenders(s => s.InteropWith(new CustomSqsMapper()));
    }).StartAsync(cancellationToken: TestContext.Current.CancellationToken);
```
<sup><a href='https://github.com/JasperFx/wolverine/blob/main/src/Transports/AWS/Wolverine.AmazonSqs.Tests/Samples/Bootstrapping.cs#L409-L420' title='Snippet source file'>snippet source</a> | <a href='#snippet-sample_apply_custom_sqs_mapping' title='Start of snippet'>anchor</a></sup>
<!-- endSnippet -->

## Receive messages from Amazon SNS

By default, Amazon SNS wraps their messages in a structured format that includes metadata.
You can either turn this feature off in SNS or let Wolverine handle the mapping like this:

<!-- snippet: sample_receive_sns_topic_metadata_in_sqs -->
<a id='snippet-sample_receive_sns_topic_metadata_in_sqs'></a>
```cs
using var host = await Host.CreateDefaultBuilder()
    .UseWolverine(opts =>
    {
        opts.UseAmazonSqsTransport();

        opts.ListenToSqsQueue("incoming")
            // Interops with SNS structured metadata
            .ReceiveSnsTopicMessage();
    }).StartAsync();
```
<sup><a href='https://github.com/JasperFx/wolverine/blob/main/src/Transports/AWS/Wolverine.AmazonSqs.Tests/Samples/Bootstrapping.cs#L353-L364' title='Snippet source file'>snippet source</a> | <a href='#snippet-sample_receive_sns_topic_metadata_in_sqs' title='Start of snippet'>anchor</a></sup>
<!-- endSnippet -->

It's possible for the original message that was sent to SNS to be in a different format. 
You can also specify a custom mapper to deal with the format of the original message as shown here:

<!-- snippet: sample_receive_sns_topic_metadata_with_custom_mapper_in_sqs -->
<a id='snippet-sample_receive_sns_topic_metadata_with_custom_mapper_in_sqs'></a>
```cs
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
```
<sup><a href='https://github.com/JasperFx/wolverine/blob/main/src/Transports/AWS/Wolverine.AmazonSqs.Tests/Samples/Bootstrapping.cs#L369-L382' title='Snippet source file'>snippet source</a> | <a href='#snippet-sample_receive_sns_topic_metadata_with_custom_mapper_in_sqs' title='Start of snippet'>anchor</a></sup>
<!-- endSnippet -->

## Interoperability with NServiceBus and MassTransit

Amazon SQS has built in recipes for exchanging messages with NServiceBus and MassTransit applications. Opt into
either one endpoint by endpoint:

<!-- snippet: sample_sqs_interop_with_nservicebus_and_masstransit -->
<a id='snippet-sample_sqs_interop_with_nservicebus_and_masstransit'></a>
```cs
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
```
<sup><a href='https://github.com/JasperFx/wolverine/blob/main/src/Transports/AWS/Wolverine.AmazonSqs.Tests/Samples/Bootstrapping.cs#L19-L41' title='Snippet source file'>snippet source</a> | <a href='#snippet-sample_sqs_interop_with_nservicebus_and_masstransit' title='Start of snippet'>anchor</a></sup>
<!-- endSnippet -->

See [Interop with NServiceBus](/tutorials/interop#interop-with-nservicebus) and
[Interop with MassTransit](/tutorials/interop#interop-with-masstransit) for the details and caveats.
