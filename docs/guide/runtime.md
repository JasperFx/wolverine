# Runtime Architecture

::: info
Wolverine makes absolutely no differentiation between logical [events and commands](https://codeopinion.com/commands-events-whats-the-difference) within your system. To Wolverine,
everything is just a message.
:::

::: tip
This page is the overview. [Wolverine Internals](/guide/extending/) goes one level deeper, into the types that do this work and
how they fit together, and leads to complete examples of [building a transport](/guide/extending/transports) and
[building a message store](/guide/extending/message-stores).
:::

The two key parts of a Wolverine application are messages:

<!-- snippet: sample_debutaccount_command -->
<a id='snippet-sample_debutaccount_command'></a>
```cs
// A "command" message
public record DebitAccount(long AccountId, decimal Amount);

// An "event" message
public record AccountOverdrawn(long AccountId);
```
<sup><a href='https://github.com/JasperFx/wolverine/blob/main/src/Samples/DocumentationSamples/MessageBusBasics.cs#L72-L79' title='Snippet source file'>snippet source</a> | <a href='#snippet-sample_debutaccount_command' title='Start of snippet'>anchor</a></sup>
<!-- endSnippet -->

And the message handling code for the messages, which in Wolverine's case just means a function or method that accepts the message type as its first argument like so:

<!-- snippet: sample_debitaccounthandler -->
<a id='snippet-sample_debitaccounthandler'></a>
```cs
public static class DebitAccountHandler
{
    public static void Handle(DebitAccount account)
    {
        Console.WriteLine($"I'm supposed to debit {account.Amount} from account {account.AccountId}");
    }
}
```
<sup><a href='https://github.com/JasperFx/wolverine/blob/main/src/Samples/DocumentationSamples/MessageBusBasics.cs#L61-L70' title='Snippet source file'>snippet source</a> | <a href='#snippet-sample_debitaccounthandler' title='Start of snippet'>anchor</a></sup>
<!-- endSnippet -->

## Invoking a Message Inline

At runtime, you can use Wolverine to invoke the message handling for a message *inline* in the current executing thread with Wolverine effectively acting as a mediator:

![Invoke Wolverine Handler](/invoke-handler.png)

It's a bit more complicated than that though, as the inline invocation looks like this simplified sequence diagram:

```mermaid
sequenceDiagram
    participant App as Application Code
    participant Bus as MessageBus
    participant Runtime as IWolverineRuntime
    participant Executor as IExecutor
    participant Handler as MessageHandler (generated)

    App->>Bus: InvokeAsync(message)
    Bus->>Runtime: FindInvoker(message type)
    Note over Runtime: Finds or creates the execution strategy for the<br/>message type, error handling policies included
    Runtime-->>Bus: IExecutor
    Bus->>Executor: InvokeAsync(message, bus)
    Note over Executor: Open Telemetry tracing and correlation
    loop Until it succeeds, or the error policies give up
        Executor->>Handler: HandleAsync(MessageContext)
    end
    Executor->>Bus: FlushOutgoingMessagesAsync()
    Note over Bus: Sends the cascading messages
    Bus-->>App: 
```

As you can hopefully see, even the inline invocation is adding some value beyond merely "mediating" between the caller
and the actual message handler by:

1. Wrapping Open Telemetry tracing and execution metrics around the execution
2. Correlating the execution in logs to the original calling activity
3. Providing some inline retry [error handling policies](/guide/handlers/error-handling) for transient errors
4. Publishing [cascading messages](/guide/handlers/cascading) from the message execution only *after* the execution succeeds as an in memory outbox


## Asynchronous Messaging

::: info
You can, of course, happily publish messages to an external queue and consume those very same messages later in the
same process.
:::

Wolverine supports asynchronous messaging through both its [local, in-process queueing](/guide/messaging/transports/local) mechanism and through external
messaging brokers like Kafka, Rabbit MQ, Azure Service Bus, or Amazon SQS. The local queueing is a valuable way to add
background processing to a system, and can even be durably backed by a database with full-blown transactional inbox/outbox
support to retain in process work across unexpected system shutdowns or restarts. What the local queue cannot do is share
work across a cluster of running nodes. In other words, you will have to use external messaging brokers to achieve any
kind of [competing consumer](https://www.enterpriseintegrationpatterns.com/patterns/messaging/CompetingConsumers.html) work sharing for better scalability. 

::: info
Wolverine listening agents all support competing consumers out of the box for work distribution across a node cluster -- unless you are purposely opting into [strictly ordered listeners](/guide/messaging/listeners.html#strictly-ordered-listeners) where only one
node is allowed to handle messages from a given queue or subscription.
:::

The other main usage of Wolverine is to send messages from your current process to another process through some kind of external transport like a Rabbit MQ/Azure Service Bus/Amazon SQS queue and
have Wolverine execute that message in another process (or back to the original process):

![Send a Message](/sending-message.png)

The internals of publishing a message are shown in this simplified sequence diagram:

```mermaid
sequenceDiagram
    participant App as Application Code
    participant Bus as MessageBus
    participant Runtime as IWolverineRuntime
    participant Router as IMessageRouter
    participant Agent as ISendingAgent

    App->>Bus: PublishAsync(message, options)
    Bus->>Runtime: RoutingFor(message type)
    Runtime-->>Bus: IMessageRouter
    Bus->>Router: RouteForPublish(message, options)
    Router-->>Bus: Envelope[], one for each subscriber
    Note over Bus: Stamps correlation, tenant and Open Telemetry data
    Bus->>Agent: StoreAndForwardAsync(envelope)
    Note over Agent: Serializes the message, and writes the body and<br/>the metadata to the outgoing transport
```

Along the way, Wolverine has to:

1. Serialize the message body
2. Route the outgoing message to the proper subscriber(s)
3. Utilize any publishing rules like "this message should be discarded after 10 seconds"
4. Map the outgoing Wolverine `Envelope` representation of the message into whatever the underlying transport (Azure Service Bus et al.) uses
5. Actually invoke the actual messaging infrastructure to send out the message

On the flip side, listening for a message follows this sequence shown for the "happy path" of receiving a message through Rabbit MQ:

```mermaid
sequenceDiagram
    participant Broker as Rabbit MQ
    participant Listener as RabbitMqListener
    participant Mapper as EnvelopeMapper
    participant Receiver as IReceiver
    participant Pipeline as IHandlerPipeline
    participant Executor as IExecutor
    participant Handler as MessageHandler (generated)

    Broker->>Listener: Incoming message
    Listener->>Mapper: Map Rabbit MQ's model to an Envelope
    Listener->>Receiver: ReceivedAsync(listener, envelope)
    Receiver->>Pipeline: InvokeAsync(envelope, channel)
    Note over Pipeline: Finds the message type,<br/>and deserializes the body
    Pipeline->>Executor: ExecuteAsync(MessageContext)
    Executor->>Handler: HandleAsync(MessageContext)
    Handler-->>Executor: Success, or an exception
    Executor-->>Pipeline: IContinuation, what to do next
    Pipeline->>Listener: CompleteAsync(envelope)
    Listener->>Broker: Ack
```

That is an `Inline` endpoint. The other [endpoint types](#endpoint-types) acknowledge the message at another moment.

During the listening process, Wolverine has to:

1. Map the incoming Rabbit MQ message to Wolverine's own `Envelope` structure
2. Determine what the actual message type is based on the `Envelope` data
3. Find the correct executor strategy for the message type
4. Deserialize the raw message data to the actual message body
5. Call the inner message executor for that message type
6. Carry out quite a bit of Open Telemetry activity tracing, report metrics, and just plain logging
7. Evaluate any errors against the error handling policies of the application or the specific message type

## Endpoint Types

::: info
Not all transports support every endpoint mode, and will helpfully assert when you try to choose
an invalid option.
:::

### Inline Endpoints

Wolverine endpoints come in four basic flavors, with the first being **Inline** endpoints:

<!-- snippet: sample_using_process_inline -->
<a id='snippet-sample_using_process_inline'></a>
```cs
// Configuring a Wolverine application to listen to
// an Azure Service Bus queue with the "Inline" mode
opts.ListenToAzureServiceBusQueue(queueName, q => q.Options.AutoDeleteOnIdle = 5.Minutes()).ProcessInline();
```
<sup><a href='https://github.com/JasperFx/wolverine/blob/main/src/Transports/Azure/Wolverine.AzureServiceBus.Tests/InlineSendingAndReceivingCompliance.cs#L31-L36' title='Snippet source file'>snippet source</a> | <a href='#snippet-sample_using_process_inline' title='Start of snippet'>anchor</a></sup>
<!-- endSnippet -->

With inline endpoints, as the name implies, calling `IMessageBus.SendAsync()` immediately sends the message to the external
message broker. Likewise, messages received from an external message queue are processed inline before Wolverine acknowledges
to the message broker that the message is received.

![Inline Endpoints](/inline-endpoint.png)

In the absence of a durable inbox/outbox, using inline endpoints is "safer" in terms of guaranteed delivery. As you might 
think, using inline agents can bottle neck the message processing, but that can be alleviated by opting into parallel listeners.

::: warning
An inline *sender* is only safer while the receiver is up. When a send fails, Wolverine retries it three times, after
50, 100 and 250 milliseconds, and then discards the message with an `Information` level log message. The handler that
sent it has already returned successfully by then. A buffered sender keeps the message in memory and keeps trying until
the destination comes back. Brokers rarely go away for half a second, but a point to point transport like the
[gRPC transport](/guide/messaging/transports/grpc) can.
:::

### Buffered Endpoints

In the second **Buffered** option, messages are queued locally between the actual external broker and the Wolverine handlers or senders.

To opt into buffering, you use this syntax:

<!-- snippet: sample_buffered_in_memory -->
<a id='snippet-sample_buffered_in_memory'></a>
```cs
// I overrode the buffering limits just to show
// that they exist for "back pressure"
opts.ListenToAzureServiceBusQueue("incoming")
    .BufferedInMemory(new BufferingLimits(1000, 200));
```
<sup><a href='https://github.com/JasperFx/wolverine/blob/main/src/Transports/Azure/Wolverine.AzureServiceBus.Tests/DocumentationSamples.cs#L448-L454' title='Snippet source file'>snippet source</a> | <a href='#snippet-sample_buffered_in_memory' title='Start of snippet'>anchor</a></sup>
<!-- endSnippet -->

At runtime, you have a local, in memory queue (built on [System.Threading.Channels](https://learn.microsoft.com/en-us/dotnet/core/extensions/channels)) between the Wolverine callers and the broker:

![Buffered Endpoints](/buffered-endpoint.png)

On the listening side, buffered endpoints do support [back pressure](https://www.educative.io/answers/techniques-to-exert-back-pressure-in-distributed-systems) (of sorts) where Wolverine will stop the actual message 
listener if too many messages are queued in memory to avoid chewing up your application memory. In transports like Amazon SQS that only support batched
message sending or receiving, `Buffered` is the default mode as that facilitates message batching.

`Buffered` message sending and receiving can lead to higher throughput, and should be considered for cases where messages
are ephemeral or expire and throughput is more important than delivery guarantees. The downside is that messages in the 
in memory queues can be lost in the case of the application shutting down unexpectedly -- but Wolverine tries to "drain"
the in memory queues on normal application shutdown.

#### What a Shutdown Does with Waiting Outgoing Messages <Badge type="tip" text="7.5" />

<!-- Jeremy to review -->

On a normal shutdown Wolverine first lets the handlers finish. Then it waits until its buffered senders have sent what
they still hold in memory. A batch that isn't full yet goes out right away. All senders do this at the same time, and
messages keep their order. If a send fails during the shutdown, Wolverine tries it again as usual, behind the messages
that were already on their way.

The wait has a limit: `opts.Durability.DrainTimeout`, 30 seconds by default, for all senders together. It comes after the
time the handlers get, which has the same limit. When nothing is waiting, the shutdown takes no longer.

The host has a limit of its own, `HostOptions.ShutdownTimeout`, and that one always ends the wait. It covers the whole
shutdown and is 30 seconds by default as well. So a single handler that runs for 30 seconds uses up all the time, and the
senders get none. Make the host's limit longer than `DrainTimeout` plus the time your senders need:

```csharp
builder.Services.Configure<HostOptions>(o => o.ShutdownTimeout = TimeSpan.FromSeconds(90));
```

Whatever stops your process has to allow for that too, like `terminationGracePeriodSeconds` in Kubernetes.

When sending is [paused](/guide/messaging/sending-error-handling#pausing-the-sender), or when messages wait for a
[scheduled retry](/guide/messaging/sending-error-handling#scheduling-a-retry), Wolverine makes one last attempt with the
messages it holds, for 5 seconds at most. The broker may be back by now, and the messages would be lost otherwise.
There is no such attempt when the [sending circuit](/guide/messaging/sending-error-handling#sending-circuit-breaker) is
open, because then Wolverine already knows that the broker doesn't answer.

You can still lose outgoing messages of a buffered endpoint when:

* the broker is down, or the sending circuit is open.
* the broker is so slow that the time runs out.
* the process is killed or crashes, or the machine goes down.

In the first two cases Wolverine logs one warning for each endpoint, with the number of messages, their types and the
first ids. A message that was on its way when the time ran out is in that warning too, although it may have arrived.
Nothing can log the last case.

MQTT endpoints with `SendInline()` are a special case, because they have a queue of their own in memory. See
[Sending Inline](/guide/messaging/transports/mqtt#sending-inline).

If you can't afford to lose these messages, a [durable endpoint](#durable-endpoints) is the way to go. It writes each
message to the outbox in your database before it sends it, and what wasn't sent is sent after the restart. That costs
you database work for every message, so it's your choice for each endpoint. It isn't the default.

### Durable Endpoints

**Durable** endpoints behave like **buffered** endpoints, but also use the [durable inbox/outbox message storage](/guide/durability/) to create much
stronger guarantees about message delivery and processing. You will need to use `Durable` endpoints in order to truly
take advantage of the persistent outbox mechanism in Wolverine. To opt into making an endpoint durable, use this syntax:

<!-- snippet: sample_durable_endpoint -->
<a id='snippet-sample_durable_endpoint'></a>
```cs
// I overrode the buffering limits just to show
// that they exist for "back pressure"
opts.ListenToAzureServiceBusQueue("incoming")
.UseDurableInbox(new BufferingLimits(1000, 200));

opts.PublishAllMessages().ToAzureServiceBusQueue("outgoing")
    .UseDurableOutbox();
```
<sup><a href='https://github.com/JasperFx/wolverine/blob/main/src/Transports/Azure/Wolverine.AzureServiceBus.Tests/DocumentationSamples.cs#L541-L550' title='Snippet source file'>snippet source</a> | <a href='#snippet-sample_durable_endpoint' title='Start of snippet'>anchor</a></sup>
<!-- endSnippet -->

Or use policies to do this in one fell swoop (which may not be what you actually want, but you could do this!):

<!-- snippet: sample_all_outgoing_are_durable -->
<a id='snippet-sample_all_outgoing_are_durable'></a>
```cs
opts.Policies.UseDurableOutboxOnAllSendingEndpoints();
```
<sup><a href='https://github.com/JasperFx/wolverine/blob/main/src/Transports/Azure/Wolverine.AzureServiceBus.Tests/DocumentationSamples.cs#L457-L460' title='Snippet source file'>snippet source</a> | <a href='#snippet-sample_all_outgoing_are_durable' title='Start of snippet'>anchor</a></sup>
<!-- endSnippet -->

As shown below, the `Durable` endpoint option adds an extra step to the `Buffered` behavior to add database storage of the 
incoming and outgoing messages:

![Durable Endpoints](/durable-endpoints.png)

Outgoing messages are deleted in the durable outbox upon successful sending acknowledgements from the external broker. Incoming
messages are marked as *handled* in the durable inbox upon successful message execution, and deleted a while later. Until then (five minutes by default,
see `DurabilitySettings.KeepAfterMessageHandling`) Wolverine recognizes a second delivery of the same message, and discards it.

The `Durable` endpoint option makes Wolverine's [local queueing](/guide/messaging/transports/local) robust enough to use for cases where you need 
guaranteed processing of messages, but don't want to use an external broker.

### Native Ack Endpoints <Badge type="tip" text="6.30" />

The fourth option, `EndpointMode.NativeAck`, processes messages in memory like **Buffered** endpoints, but holds the broker
delivery unacknowledged until the handler finishes. The broker message is then acked on success, or nacked or dead lettered
natively on a terminal failure. That's Buffered's throughput with Inline's no-loss guarantee and no database involved.
Only some transports opt into this mode. See [Native Ack Endpoints](/guide/messaging/listeners#native-ack-endpoints) for the details.

### When Is a Message Acknowledged?

The endpoint type comes down to when Wolverine tells the broker that it is done with a message, and so to what happens to the
message when the process crashes:

| Mode | Acknowledged | After a crash |
|------|--------------|---------------|
| `Inline` | After the handler finished | The broker delivers it again |
| `Buffered` | When it is in the in memory queue | It is lost |
| `Durable` | When it is in the inbox | Another node recovers it from the inbox |
| `NativeAck` | After the handler finished, while other messages are handled at the same time | The broker delivers it again |

## How Wolverine Calls Your Message Handlers

![A real wolverine](/real_wolverine.jpeg)

Wolverine is a little different animal from the tools with similar features in the .NET ecosystem (pun intended:). Instead of the typical strategy of
requiring you to implement an adapter interface of some sort in *your* code, Wolverine uses [dynamically generated code](./codegen) to "weave" its internal adapter code and 
even middleware around your message handler code. 

In ideal circumstances, Wolverine is able to completely remove the runtime usage of an IoC container for even better performance. The
end result is a runtime pipeline that is able to accomplish its tasks with potentially much less performance overhead than comparable .NET frameworks 
that depend on adapter interfaces and copious runtime usage of IoC containers.

See [Code Generation in Wolverine](/guide/codegen) for much more information about this model and how it relates to the execution pipeline.

## Nodes and Agents

![Nodes and Agents](/nodes-and-agents.png)

Wolverine has some ability to distribute "sticky" or stateful work across running nodes in your application. To do so, 
Wolverine tracks the running "nodes" (just means an executing instance of your Wolverine application) and elects a 
single leader to distribute and assign "agents" to the running "nodes". Wolverine has built in health monitoring that
can detect when any node is offline to redistribute working agents to other nodes. Wolverine is also able to "fail over" the
leader assignment to a different node if the original leader is determined to be down. Likewise, Wolverine will redistribute
running agent assignments when new nodes are brought online.

::: info
You will have to have some kind of durable message storage configured for your application for the leader election
and agent assignments to function.
:::

The stateful, running "agents" are exposed through an `IAgent`
interface like so:

<!-- snippet: sample_iagent -->
<a id='snippet-sample_iagent'></a>
```cs
/// <summary>
///     Models a constantly running background process within a Wolverine
///     node cluster
/// </summary>
public interface IAgent : IHostedService, IHealthCheck
{
    /// <summary>
    ///     Unique identification for this agent within the Wolverine system
    /// </summary>
    Uri Uri { get; }

    /// <summary>
    ///     Current status of this agent
    /// </summary>
    AgentStatus Status { get; }

    /// <summary>
    ///     Human-readable description of what this agent does on a given
    ///     node. Surfaced in monitoring tools (e.g. CritterWatch) so
    ///     operators don't have to recognise an agent purely by its URI
    ///     scheme. The default implementation returns a generic
    ///     "{scheme} agent: {Uri}" string; override in concrete agent
    ///     types to provide more specific text. Kept as a default
    ///     interface member so existing <see cref="IAgent"/>
    ///     implementations stay source-compatible.
    /// </summary>
    string Description => $"{Uri.Scheme} agent: {Uri}";

    /// <summary>
    ///     Default health check implementation based on agent status.
    ///     Override in implementations for more specific health reporting.
    /// </summary>
    Task<HealthCheckResult> IHealthCheck.CheckHealthAsync(
        HealthCheckContext context,
        CancellationToken cancellationToken)
    {
        return Task.FromResult(Status == AgentStatus.Running
            ? HealthCheckResult.Healthy()
            : HealthCheckResult.Unhealthy($"Agent {Uri} is {Status}"));
    }
}
```
<sup><a href='https://github.com/JasperFx/wolverine/blob/main/src/Wolverine/Runtime/Agents/IAgent.cs#L8-L51' title='Snippet source file'>snippet source</a> | <a href='#snippet-sample_iagent' title='Start of snippet'>anchor</a></sup>
<!-- endSnippet -->

With related groups of agents built and assigned by IoC-registered implementations of this interface:

<!-- snippet: sample_iagentfamily -->
<a id='snippet-sample_iagentfamily'></a>
```cs
/// <summary>
///     Pluggable model for managing the assignment and execution of stateful, "sticky"
///     background agents on the various nodes of a running Wolverine cluster
/// </summary>
public interface IAgentFamily
{
    /// <summary>
    ///     Uri scheme for this family of agents
    /// </summary>
    string Scheme { get; }

    /// <summary>
    ///     List of all the possible agents by their identity for this family of agents
    /// </summary>
    /// <returns></returns>
    ValueTask<IReadOnlyList<Uri>> AllKnownAgentsAsync();

    /// <summary>
    ///     Create or resolve the agent for this family
    /// </summary>
    /// <param name="uri"></param>
    /// <param name="wolverineRuntime"></param>
    /// <returns></returns>
    ValueTask<IAgent> BuildAgentAsync(Uri uri, IWolverineRuntime wolverineRuntime);

    /// <summary>
    ///     All supported agent uris by this node instance
    /// </summary>
    /// <returns></returns>
    ValueTask<IReadOnlyList<Uri>> SupportedAgentsAsync();

    /// <summary>
    ///     Assign agents to the currently running nodes when new nodes are detected or existing
    ///     nodes are deactivated
    /// </summary>
    /// <param name="assignments"></param>
    /// <returns></returns>
    ValueTask EvaluateAssignmentsAsync(AssignmentGrid assignments);

    /// <summary>
    ///     GH-5601. The workload a node has to run (<see cref="DurabilitySettings.Workloads" />) to be given this
    ///     family's agents. The default is <see cref="NodeWorkloads.Messaging" />, so a custom family is treated as
    ///     messaging work unless it says otherwise
    /// </summary>
    NodeWorkloads RequiredWorkload => NodeWorkloads.Messaging;
}
```
<sup><a href='https://github.com/JasperFx/wolverine/blob/main/src/Wolverine/Runtime/Agents/IAgentFamily.cs#L23-L71' title='Snippet source file'>snippet source</a> | <a href='#snippet-sample_iagentfamily' title='Start of snippet'>anchor</a></sup>
<!-- endSnippet -->

Built in examples of the agent and agent family are:

* Wolverine's built-in durability agent to recover orphaned messages from nodes that are detected to be offline, with one agent per tenant database
* Wolverine uses the agent assignment for "exclusive" message listeners like the strictly ordered listener option
* The integrated Marten projection and subscription load distribution

<Badge type="tip" text="7.0" /> Each node can be told which of these kinds of work it takes on, so one application can run
HTTP-only, messaging and durability nodes. See [Node Roles](/guide/durability/node-roles). A custom `IAgentFamily` declares
the workload its agents need through `RequiredWorkload`. <!-- Jeremy to review -->

See [Nodes, Agents and Leader Election](/guide/extending/#nodes-agents-and-leader-election) for how that works inside.

## IoC Container Integration

::: info
Wolverine uses the built in .NET `ServiceProvider` as its IoC container. It's theoretically possible to use
other conforming containers, but only the built in `ServiceProvider` is tested by the Wolverine team.
:::

Wolverine is a significantly different animal than other .NET frameworks, and uses the IoC container quite differently than most
.NET application frameworks. For the most part, Wolverine is looking at the IoC container registrations and trying to generate code
to mimic the IoC behavior in the message handler and HTTP endpoint adapters that Wolverine generates internally. The benefits of this model are:

* The pre-generated code can tell you a lot about how Wolverine is handling your code, including any registered middleware
* The fastest IoC container is no IoC container
* Less conditional logic at runtime 
* Much slimmer exception stack traces when things inevitably go wrong. Wolverine's predecessor tool ([FubuMVC](https://fubumvc.github.io)) use nested objects created on every request or message for its middleware strategy, and the exception messages coming out of handler code could be *epic* with a lot of middleware active.

The downside is that Wolverine does not play well with the kind of runtime IoC tricks
other frameworks rely on for passing state. For example, because Wolverine.HTTP does not use the ASP.Net Core request services
to build endpoint types and its dependencies at runtime, it's a little clumsier to pass state from ASP.Net Core middleware
written into scoped IoC services, with custom multi-tenancy approaches being the usual cause of this. Wolverine certainly has its
own multi-tenancy support, and we don't think this is really a serious problem for most usages, but it has caused friction for
some Wolverine users converting from other frameworks.
