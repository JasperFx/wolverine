# Messages and Serialization

The ultimate goal of Wolverine is to allow developers to route messages representing some work to do within the system
to the proper handler that can handle that message. Here's some facts about messages in Wolverine:

* By role, you can think of messages as either a command you want to execute or as an event raised somewhere in your system
  that you want to be handled by separate code or in a separate thread
* Messages in Wolverine **must be public types**
* Unlike other .NET messaging or command handling frameworks, there's no requirement for Wolverine messages to be an interface or require any mandatory interface or framework base classes
* Have a string identity for the message type that Wolverine will use as an identification when storing messages
  in either durable message storage or within external transports

The default serialization option is [System.Text.Json](https://learn.microsoft.com/en-us/dotnet/api/system.text.json), as this is now mature, seems to work with just about anything now, and sets you up
for relatively easy integration with a range of external non-Wolverine applications. You also have the option to fall back
to Newtonsoft.JSON or to use higher performance [MemoryPack](/guide/messages.html#memorypack-serialization) or [MessagePack](/guide/messages.html#messagepack-serialization) or [Protobuf](/guide/messages.html#protobuf-serialization) integrations with Wolverine.

## Message Type Name or Alias

Let's say that you have a basic message structure like this:

<!-- snippet: sample_personborn1 -->
<a id='snippet-sample_personborn1'></a>
```cs
public class PersonBorn
{
    public string FirstName { get; set; } = null!;
    public string LastName { get; set; } = null!;

    // This is obviously a contrived example
    // so just let this go for now;)
    public int Day { get; set; }
    public int Month { get; set; }
    public int Year { get; set; }
}
```
<sup><a href='https://github.com/JasperFx/wolverine/blob/main/src/Samples/DocumentationSamples/MessageVersioning.cs#L14-L27' title='Snippet source file'>snippet source</a> | <a href='#snippet-sample_personborn1' title='Start of snippet'>anchor</a></sup>
<!-- endSnippet -->

By default, Wolverine will identify this type by just using the .NET full name like so:

<!-- snippet: sample_ootb_message_alias -->
<a id='snippet-sample_ootb_message_alias'></a>
```cs
[Fact]
public void message_alias_is_fullname_by_default()
{
    new Envelope(new PersonBorn())
        .MessageType.ShouldBe(typeof(PersonBorn).FullName);
}
```
<sup><a href='https://github.com/JasperFx/wolverine/blob/main/src/Samples/DocumentationSamples/MessageVersioning.cs#L32-L40' title='Snippet source file'>snippet source</a> | <a href='#snippet-sample_ootb_message_alias' title='Start of snippet'>anchor</a></sup>
<!-- endSnippet -->

However, if you want to explicitly control the message type because you aren't sharing the DTO types or for some
other reason (readability? diagnostics?), you can override the message type alias with an attribute:

<!-- snippet: sample_override_message_alias -->
<a id='snippet-sample_override_message_alias'></a>
```cs
[MessageIdentity("person-born")]
public class PersonBorn
{
    public string FirstName { get; set; } = null!;
    public string LastName { get; set; } = null!;
    public int Day { get; set; }
    public int Month { get; set; }
    public int Year { get; set; }
}
```
<sup><a href='https://github.com/JasperFx/wolverine/blob/main/src/Samples/DocumentationSamples/MessageVersioning.cs#L46-L57' title='Snippet source file'>snippet source</a> | <a href='#snippet-sample_override_message_alias' title='Start of snippet'>anchor</a></sup>
<!-- endSnippet -->

Which now gives you different behavior:

<!-- snippet: sample_explicit_message_alias -->
<a id='snippet-sample_explicit_message_alias'></a>
```cs
[Fact]
public void message_alias_is_fullname_by_default()
{
    new Envelope(new PersonBorn())
        .MessageType.ShouldBe("person-born");
}
```
<sup><a href='https://github.com/JasperFx/wolverine/blob/main/src/Samples/DocumentationSamples/MessageVersioning.cs#L61-L69' title='Snippet source file'>snippet source</a> | <a href='#snippet-sample_explicit_message_alias' title='Start of snippet'>anchor</a></sup>
<!-- endSnippet -->

::: tip
Renaming a message type changes its message type name, so any messages of the old name still sitting in a message store,
such as scheduled saga timeouts or dead letters, can no longer be handled. Give the type its old name as an alias until they
are gone. Wolverine can warn you about them at startup; see
[stored messages with an unknown message type](/guide/durability/managing#stored-messages-with-an-unknown-message-type).
<!-- Jeremy to review -->
:::

## Message Discovery

::: tip
Wolverine does not yet support the Async API standard, but the message discovery described in this section
is also partially meant to enable that support later.
:::

Strictly for diagnostic purposes in Wolverine (like the message routing preview report in `dotnet run -- describe`), you can mark your message types to help Wolverine "discover" outgoing message 
types that will be published by the application by either implementing one of these marker interfaces (all in the main `Wolverine` namespace):

<!-- snippet: sample_message_type_discovery -->
<a id='snippet-sample_message_type_discovery'></a>
```cs
public record CreateIssue(string Name) : IMessage;

public record DeleteIssue(Guid Id) : IMessage;

public record IssueCreated(Guid Id, string Name) : IMessage;
```
<sup><a href='https://github.com/JasperFx/wolverine/blob/main/src/Samples/DocumentationSamples/MessageDiscovery.cs#L6-L13' title='Snippet source file'>snippet source</a> | <a href='#snippet-sample_message_type_discovery' title='Start of snippet'>anchor</a></sup>
<!-- endSnippet -->

::: tip
The marker types shown above may be helpful in transitioning an existing codebase from NServiceBus to Wolverine.
:::

You can optionally use an attribute to mark a type as a message:

<!-- snippet: sample_using_wolverinemessage_attribute -->
<a id='snippet-sample_using_wolverinemessage_attribute'></a>
```cs
[WolverineMessage]
public record CloseIssue(Guid Id);
```
<sup><a href='https://github.com/JasperFx/wolverine/blob/main/src/Samples/DocumentationSamples/MessageDiscovery.cs#L15-L19' title='Snippet source file'>snippet source</a> | <a href='#snippet-sample_using_wolverinemessage_attribute' title='Start of snippet'>anchor</a></sup>
<!-- endSnippet -->

Or lastly, make up your own criteria to find and mark message types within your system as shown below:

<!-- snippet: sample_use_your_own_marker_type -->
<a id='snippet-sample_use_your_own_marker_type'></a>
```cs
opts.Discovery.CustomizeHandlerDiscovery(types => types.Includes.Implements<IDiagnosticsMessageHandler>());
```
<sup><a href='https://github.com/JasperFx/wolverine/blob/main/src/Samples/Diagnostics/DiagnosticsApp/Program.cs#L35-L38' title='Snippet source file'>snippet source</a> | <a href='#snippet-sample_use_your_own_marker_type' title='Start of snippet'>anchor</a></sup>
<!-- endSnippet -->

Note that only types that are in assemblies either marked with `[assembly: WolverineModule]` or the main application assembly
or an explicitly registered assembly will be discovered. See [Handler Discovery](/guide/handlers/discovery) for more information about the assembly scanning.


## Versioning

By default, Wolverine will just assume that any message is "V1" unless marked otherwise.
Going back to the original `PersonBorn` message class in previous sections, let's say that you
create a new version of that message that is no longer structurally equivalent to the original message:

<!-- snippet: sample_personborn_v2 -->
<a id='snippet-sample_personborn_v2'></a>
```cs
[MessageIdentity("person-born", Version = 2)]
public class PersonBornV2
{
    public string FirstName { get; set; } = null!;
    public string LastName { get; set; } = null!;
    public DateTime Birthday { get; set; }
}
```
<sup><a href='https://github.com/JasperFx/wolverine/blob/main/src/Samples/DocumentationSamples/MessageVersioning.cs#L75-L84' title='Snippet source file'>snippet source</a> | <a href='#snippet-sample_personborn_v2' title='Start of snippet'>anchor</a></sup>
<!-- endSnippet -->

The `[MessageIdentity("person-born", Version = 2)]` attribute usage tells Wolverine that this class is "Version 2" for the `message-type` = "person-born."

Wolverine will now accept or publish this message using the built in Json serialization with the content type of `application/vnd.person-born.v2+json`.
Any custom serializers should follow some kind of naming convention for content types that identify versioned representations.


## Serialization

::: warning
Just in time for 1.0, Wolverine switched to using System.Text.Json as the default serializer instead of Newtonsoft.Json. Fingers crossed!
:::

Wolverine needs to be able to serialize and deserialize your message objects when sending messages with external transports like Rabbit MQ or when using the inbox/outbox message storage.
To that end, the default serialization is performed with [System.Text.Json](https://docs.microsoft.com/en-us/dotnet/api/system.text.json). You may also opt into using
the battle-tested Newtonsoft.Json by installing the separate `WolverineFx.Newtonsoft` NuGet package (see below).

To opt into using System.Text.Json with different defaults -- which can give you better performance but with
increased risk of serialization failures -- use this syntax where `opts` is a `WolverineOptions` object:

<!-- snippet: sample_opting_into_stj -->
<a id='snippet-sample_opting_into_stj'></a>
```cs
opts.UseSystemTextJsonForSerialization(stj =>
{
    stj.UnknownTypeHandling = JsonUnknownTypeHandling.JsonNode;
});
```
<sup><a href='https://github.com/JasperFx/wolverine/blob/main/src/Testing/CoreTests/Transports/Local/local_integration_specs.cs#L26-L32' title='Snippet source file'>snippet source</a> | <a href='#snippet-sample_opting_into_stj' title='Start of snippet'>anchor</a></sup>
<!-- endSnippet -->

### Source generated System.Text.Json (trimming and Native AOT) <Badge type="tip" text="7.0" /> {#source-generated-system-text-json-trimming-and-native-aot}

The default System.Text.Json serializer uses reflection to read message types. For a trimmed or
Native AOT application, hand Wolverine a source generated `JsonSerializerContext` that declares every
message type the default serializer handles:

```cs
[JsonSerializable(typeof(CreateOrder))]
[JsonSerializable(typeof(OrderCreated))]
internal partial class MessagesJsonContext : JsonSerializerContext;

// In your Wolverine configuration
opts.UseSystemTextJsonForSerialization(MessagesJsonContext.Default);
```

The context becomes the `TypeInfoResolver` of the serializer's `JsonSerializerOptions` (Wolverine's
defaults, such as camel casing, still apply), and the serializer then calls the `JsonTypeInfo`
overloads of `JsonSerializer`, which are trim and AOT safe. A message type the context does not
declare fails with a `NotSupportedException`. To fall back to reflection for undeclared types while
you migrate, chain a reflection resolver after the context:

```cs
opts.UseSystemTextJsonForSerialization(MessagesJsonContext.Default, stj =>
{
    stj.TypeInfoResolverChain.Add(new DefaultJsonTypeInfoResolver());
});
```

### Newtonsoft.Json Serialization

::: tip
As of **Wolverine 6.0**, Newtonsoft.Json support lives in a separate `WolverineFx.Newtonsoft` NuGet package. The core `WolverineFx` package no longer depends on Newtonsoft.Json; install `WolverineFx.Newtonsoft` alongside it to opt in.
:::

To install:

```bash
dotnet add package WolverineFx.Newtonsoft
```

The `WolverineFx.Newtonsoft` package provides the same `UseNewtonsoftForSerialization` /
`CustomNewtonsoftJsonSerialization` API as Wolverine 5.x, now exposed as extension methods on
`WolverineOptions` and per-endpoint configuration. Add the `using Wolverine.Newtonsoft;` directive
to bring the extensions into scope.

::: tip
For HTTP-endpoint JSON serialization, there's a parallel `WolverineFx.Http.Newtonsoft` package that
extracts the HTTP-side Newtonsoft surface (`WolverineHttpOptions.UseNewtonsoftJsonForSerialization`) from
core `WolverineFx.Http` in 6.0. See [the HTTP JSON docs](/guide/http/json.html#using-newtonsoft-json) for setup.
:::

The default configuration is:

```cs
return new JsonSerializerSettings
{
    TypeNameHandling = TypeNameHandling.Auto,
    PreserveReferencesHandling = PreserveReferencesHandling.Objects
};
```

To customize the Newtonsoft.Json serialization, use this option:

<!-- snippet: sample_customizingjsonserialization -->
<a id='snippet-sample_customizingjsonserialization'></a>
```cs
using var host = await Host.CreateDefaultBuilder()
    .UseWolverine(opts =>
    {
        opts.UseNewtonsoftForSerialization(settings =>
        {
            settings.ConstructorHandling = ConstructorHandling.AllowNonPublicDefaultConstructor;
        });
    }).StartAsync();
```
<sup><a href='https://github.com/JasperFx/wolverine/blob/main/src/Samples/DocumentationSamples/MessageVersioning.cs#L155-L165' title='Snippet source file'>snippet source</a> | <a href='#snippet-sample_customizingjsonserialization' title='Start of snippet'>anchor</a></sup>
<!-- endSnippet -->

### MessagePack Serialization

Wolverine supports the [MessagePack](https://github.com/neuecc/MessagePack-CSharp) serializer for message serialization through the `WolverineFx.MessagePack` Nuget package.
To enable MessagePack serialization through the entire application, use:

<!-- snippet: sample_using_messagepack_for_the_default_for_the_app -->
<a id='snippet-sample_using_messagepack_for_the_default_for_the_app'></a>
```cs
using var host = await Host.CreateDefaultBuilder()
    .UseWolverine(opts =>
    {
        // Make MessagePack the default serializer throughout this application
        opts.UseMessagePackSerialization();
    }).StartAsync();
```
<sup><a href='https://github.com/JasperFx/wolverine/blob/main/src/Extensions/Wolverine.MessagePack.Tests/Samples.cs#L10-L18' title='Snippet source file'>snippet source</a> | <a href='#snippet-sample_using_messagepack_for_the_default_for_the_app' title='Start of snippet'>anchor</a></sup>
<!-- endSnippet -->

Likewise, you can use MessagePack on selected endpoints like this:

<!-- snippet: sample_using_messagepack_on_selected_endpoints -->
<a id='snippet-sample_using_messagepack_on_selected_endpoints'></a>
```cs
using var host = await Host.CreateDefaultBuilder()
    .UseWolverine(opts =>
    {
        // Use MessagePack on a local queue
        opts.LocalQueue("one").UseMessagePackSerialization();

        // Use MessagePack on a listening endpoint
        opts.ListenAtPort(2223).UseMessagePackSerialization();

        // Use MessagePack on one subscriber
        opts.PublishAllMessages().ToPort(2222).UseMessagePackSerialization();
    }).StartAsync();
```
<sup><a href='https://github.com/JasperFx/wolverine/blob/main/src/Extensions/Wolverine.MessagePack.Tests/Samples.cs#L23-L37' title='Snippet source file'>snippet source</a> | <a href='#snippet-sample_using_messagepack_on_selected_endpoints' title='Start of snippet'>anchor</a></sup>
<!-- endSnippet -->

### MemoryPack Serialization

Wolverine supports the high performance [MemoryPack](https://github.com/Cysharp/MemoryPack) serializer through the `WolverineFx.MemoryPack` Nuget package.
To enable MemoryPack serialization through the entire application, use:

<!-- snippet: sample_using_memorypack_for_the_default_for_the_app -->
<a id='snippet-sample_using_memorypack_for_the_default_for_the_app'></a>
```cs
using var host = await Host.CreateDefaultBuilder()
    .UseWolverine(opts =>
    {
        // Make MemoryPack the default serializer throughout this application
        opts.UseMemoryPackSerialization();
    }).StartAsync();
```
<sup><a href='https://github.com/JasperFx/wolverine/blob/main/src/Extensions/Wolverine.MemoryPack.Tests/Samples.cs#L10-L18' title='Snippet source file'>snippet source</a> | <a href='#snippet-sample_using_memorypack_for_the_default_for_the_app' title='Start of snippet'>anchor</a></sup>
<!-- endSnippet -->

Likewise, you can use MemoryPack on selected endpoints like this:

<!-- snippet: sample_using_memorypack_on_selected_endpoints -->
<a id='snippet-sample_using_memorypack_on_selected_endpoints'></a>
```cs
using var host = await Host.CreateDefaultBuilder()
    .UseWolverine(opts =>
    {
        // Use MemoryPack on a local queue
        opts.LocalQueue("one").UseMemoryPackSerialization();

        // Use MemoryPack on a listening endpoint
        opts.ListenAtPort(2223).UseMemoryPackSerialization();

        // Use MemoryPack on one subscriber
        opts.PublishAllMessages().ToPort(2222).UseMemoryPackSerialization();
    }).StartAsync();
```
<sup><a href='https://github.com/JasperFx/wolverine/blob/main/src/Extensions/Wolverine.MemoryPack.Tests/Samples.cs#L23-L37' title='Snippet source file'>snippet source</a> | <a href='#snippet-sample_using_memorypack_on_selected_endpoints' title='Start of snippet'>anchor</a></sup>
<!-- endSnippet -->

### Protobuf Serialization

Wolverine supports Google's data interchange format [Protobuf](https://github.com/protocolbuffers/protobuf) through the `WolverineFx.Protobuf` Nuget package.
To enable Protobuf serialization through the entire application, use:

<!-- snippet: sample_using_protobuf_for_the_default_for_the_app -->
<a id='snippet-sample_using_protobuf_for_the_default_for_the_app'></a>
```cs
using var host = await Host.CreateDefaultBuilder()
    .UseWolverine(opts =>
    {
        // Make Protobuf the default serializer throughout this application
        opts.UseProtobufSerialization();
    }).StartAsync();
```
<sup><a href='https://github.com/JasperFx/wolverine/blob/main/src/Extensions/Wolverine.Protobuf.Tests/Samples.cs#L10-L18' title='Snippet source file'>snippet source</a> | <a href='#snippet-sample_using_protobuf_for_the_default_for_the_app' title='Start of snippet'>anchor</a></sup>
<!-- endSnippet -->

::: warning
Don't send a class generated by `protoc` with the default JSON serializer. System.Text.Json reads it back without its
`repeated` and `map` fields, and can set the wrong side of a `oneof`, all without an error. Wolverine logs a warning the
first time that it sends such a class as JSON.
:::

Likewise, you can use Protobuf on selected endpoints like this:

<!-- snippet: sample_using_protobuf_on_selected_endpoints -->
<a id='snippet-sample_using_protobuf_on_selected_endpoints'></a>
```cs
using var host = await Host.CreateDefaultBuilder()
    .UseWolverine(opts =>
    {
        // Use Protobuf on a local queue
        opts.LocalQueue("one").UseProtobufSerialization();

        // Use Protobuf on a listening endpoint
        opts.ListenAtPort(2223).UseProtobufSerialization();

        // Use Protobuf on one subscriber
        opts.PublishAllMessages().ToPort(2222).UseProtobufSerialization();
    }).StartAsync();
```
<sup><a href='https://github.com/JasperFx/wolverine/blob/main/src/Extensions/Wolverine.Protobuf.Tests/Samples.cs#L23-L37' title='Snippet source file'>snippet source</a> | <a href='#snippet-sample_using_protobuf_on_selected_endpoints' title='Start of snippet'>anchor</a></sup>
<!-- endSnippet -->




## Versioned Message Forwarding

If you make breaking changes to an incoming message in a later version, you can simply handle both versions of that message separately:

<!-- snippet: sample_personcreatedhandler -->
<a id='snippet-sample_personcreatedhandler'></a>
```cs
public class PersonCreatedHandler
{
    public static void Handle(PersonBorn person)
    {
        // do something w/ the message
    }

    public static void Handle(PersonBornV2 person)
    {
        // do something w/ the message
    }
}
```
<sup><a href='https://github.com/JasperFx/wolverine/blob/main/src/Samples/DocumentationSamples/MessageVersioning.cs#L108-L122' title='Snippet source file'>snippet source</a> | <a href='#snippet-sample_personcreatedhandler' title='Start of snippet'>anchor</a></sup>
<!-- endSnippet -->

Or you could use a custom `IMessageDeserializer` to read incoming messages from V1 into the new V2 message type, or you can take advantage of message forwarding
so you only need to handle one message type using the `IForwardsTo<T>` interface as shown below:

<!-- snippet: sample_iforwardsto_personbornv2 -->
<a id='snippet-sample_iforwardsto_personbornv2'></a>
```cs
public class PersonBorn : IForwardsTo<PersonBornV2>
{
    public string FirstName { get; set; } = null!;
    public string LastName { get; set; } = null!;
    public int Day { get; set; }
    public int Month { get; set; }
    public int Year { get; set; }

    public PersonBornV2 Transform()
    {
        return new PersonBornV2
        {
            FirstName = FirstName,
            LastName = LastName,
            Birthday = new DateTime(Year, Month, Day)
        };
    }
}
```
<sup><a href='https://github.com/JasperFx/wolverine/blob/main/src/Samples/DocumentationSamples/MessageVersioning.cs#L86-L106' title='Snippet source file'>snippet source</a> | <a href='#snippet-sample_iforwardsto_personbornv2' title='Start of snippet'>anchor</a></sup>
<!-- endSnippet -->

Which forwards to the current message type:

<!-- snippet: sample_personborn_v2 -->
<a id='snippet-sample_personborn_v2'></a>
```cs
[MessageIdentity("person-born", Version = 2)]
public class PersonBornV2
{
    public string FirstName { get; set; } = null!;
    public string LastName { get; set; } = null!;
    public DateTime Birthday { get; set; }
}
```
<sup><a href='https://github.com/JasperFx/wolverine/blob/main/src/Samples/DocumentationSamples/MessageVersioning.cs#L75-L84' title='Snippet source file'>snippet source</a> | <a href='#snippet-sample_personborn_v2' title='Start of snippet'>anchor</a></sup>
<!-- endSnippet -->

Using this strategy, other systems could still send your system the original `application/vnd.person-born.v1+json` formatted
message, and on the receiving end, Wolverine would know to deserialize the Json data into the `PersonBorn` object, then call its
`Transform()` method to build out the `PersonBornV2` type that matches up with your message handler.

::: warning Wolverine 6.0 breaking change
Prior to 6.0, Wolverine scanned the application assembly at startup for `IForwardsTo<T>` implementations and registered them
automatically. That scan is gone in 6.0 because it is not trim/AOT-clean. Register your forwarders explicitly:

```csharp
opts.RegisterMessageForwarder<PersonBorn, PersonBornV2>();
```

The 6.x `opts.UseAutomaticForwarderDiscovery()` opt-in back into the assembly scan was removed in 7.0, so register
each forwarder with `RegisterMessageForwarder<TFrom, TTo>()`. See the [migration guide](/guide/migration) and issue [#2757](https://github.com/JasperFx/wolverine/issues/2757).
:::

## "Self Serializing" Messages

::: info
This was originally built for an unusual MQTT requirement, but is going to be used extensively by Wolverine
internals as a tiny optimization
:::

This is admittedly an oddball use case for micro-optimization, but you may embed the serialization logic for a message type right into the 
message type itself through Wolverine's `ISerializable` interface as shown below:

<!-- snippet: sample_intrinsic_serialization -->
<a id='snippet-sample_intrinsic_serialization'></a>
```cs
public class SerializedMessage : ISerializable
{
    public string Name { get; set; } = "Bob Schneider";

    public byte[] Write()
    {
        return Encoding.UTF8.GetBytes(Name);
    }

    // You'll need at least C# 11 for static methods
    // on interfaces!
    public static object Read(byte[] bytes)
    {
        var name = Encoding.UTF8.GetString(bytes);
        return new SerializedMessage { Name = name };
    }
}
```
<sup><a href='https://github.com/JasperFx/wolverine/blob/main/src/Testing/CoreTests/Serialization/intrinsic_serialization.cs#L21-L40' title='Snippet source file'>snippet source</a> | <a href='#snippet-sample_intrinsic_serialization' title='Start of snippet'>anchor</a></sup>
<!-- endSnippet -->

Wolverine will see the interface implementation of the message type, and automatically opt into using this "intrinsic"
serialization.

## Envelope ID Generation <Badge type="tip" text="5.26" />

Every message envelope in Wolverine is assigned a unique `Guid` identifier. By default, Wolverine uses JasperFx's `SequentialGuid`, which keeps [MassTransit's NewId](https://masstransit.io/documentation/patterns/newid) layout: a 100 ns timestamp, a worker id, and a sequence. Those ids sort in time order the way .NET and PostgreSQL compare GUIDs, which keeps the PostgreSQL inbox and outbox indexes compact. SQL Server is a different story, and Wolverine picks a different layout for it [automatically](#envelope-ids-for-sql-server).

Before Wolverine 7.0, the worker id came from the machine's network identity, so containers or serverless instances that shared one could draw the same ids. The worker id is now 6 random bytes drawn once per process, so that is no longer a reason to switch.

You can still use `Guid.CreateVersion7()` if you want:

```csharp
using var host = await Host.CreateDefaultBuilder()
    .UseWolverine(opts =>
    {
        opts.EnvelopeIdGeneration = EnvelopeIdGeneration.GuidV7;
    }).StartAsync();
```

`GuidV7` uses `Guid.CreateVersion7()` per [RFC 9562](https://www.rfc-editor.org/rfc/rfc9562), which produces GUIDs with a millisecond timestamp and cryptographically strong random bits. Just know that ids created within the same millisecond are in random order, so under a heavy message load they index about like random GUIDs, and SQL Server doesn't sort them by time at all.

| Strategy | Uniqueness Source | Sorted in time order by | Best For |
|----------|------------------|-------------|----------|
| `NewId` (default) | Random worker id per process + timestamp + sequence | .NET and PostgreSQL | Most applications, and PostgreSQL message storage |
| `GuidV7` | Cryptographic randomness + timestamp | .NET and PostgreSQL, to the millisecond | Applications that want RFC 9562 ids |
| `NewIdSqlServerOrder` | Random worker id per process + timestamp + sequence | SQL Server | Applications whose envelopes are stored in SQL Server (automatic when every message store is SQL Server) |

### Envelope IDs for SQL Server <Badge type="tip" text="6.49" />

SQL Server compares a `uniqueidentifier` starting from its *last* six bytes, so the default `NewId` ids -- and the
`GuidV7` ids, for that matter -- arrive in effectively random order as far as SQL Server is concerned. Wolverine's
SQL Server inbox, outbox, and dead letter tables are clustered on the envelope id, so a busy system keeps splitting
pages. One user [measured](https://github.com/JasperFx/wolverine/issues/4902) a production inbox that was 99%
fragmented with its pages half full, which means every scan of that table reads about twice the pages it should.

`EnvelopeIdGeneration.NewIdSqlServerOrder` uses the same generator with the timestamp laid out where SQL Server
looks for it, and **Wolverine switches to it automatically at startup when every message store in your application is
SQL Server** -- plain SQL Server persistence, the SQL Server transport, EF Core on SQL Server, or Polecat -- and you
haven't set `EnvelopeIdGeneration` yourself. If any message store disagrees, Wolverine keeps the default. You can
also set it directly:

<!-- snippet: sample_envelope_ids_in_sql_server_order -->
<a id='snippet-sample_envelope_ids_in_sql_server_order'></a>
```cs
// Wolverine picks this on its own when every message store is SQL Server;
// setting it explicitly forces it no matter what the message stores prefer
opts.EnvelopeIdGeneration = EnvelopeIdGeneration.NewIdSqlServerOrder;
```
<sup><a href='https://github.com/JasperFx/wolverine/blob/main/src/Testing/CoreTests/envelope_id_generation.cs#L111-L117' title='Snippet source file'>snippet source</a> | <a href='#snippet-sample_envelope_ids_in_sql_server_order' title='Start of snippet'>anchor</a></sup>
<!-- endSnippet -->

::: warning
The envelope id travels with the message, and the *receiving* application uses that same id as the key in its own
inbox. If a SQL Server-only application publishes to other Wolverine services that store their envelopes in
PostgreSQL, these ids will bloat *their* inbox indexes -- on PostgreSQL this layout indexes even worse than completely
random GUIDs. Opt out in that case by setting `opts.EnvelopeIdGeneration = EnvelopeIdGeneration.NewId` explicitly, or
see the [SQL Server](/guide/durability/sqlserver#optimized-envelope-ids-for-sql-server) and
[Polecat](/guide/durability/polecat/#optimized-envelope-ids-for-sql-server) pages for the registration overloads.
Likewise, an inbox only stays in order for messages whose senders use these ids too.
:::

