# Using Local Queueing

Using the `Wolverine.IMessageBus` service that is automatically registered in your system through 
the `IHostBuilder.UseWolverine()` extensions, you can either invoke message handlers inline, enqueue 
messages to local, in process queues, or schedule message execution within the system. All known message
handlers within a Wolverine application can be used from `IMessageBus` without any additional
explicit configuration.


[Wolverine's Production-Capable In-Memory Queues](https://jasperfx.net/news/wolverine-local-queues-modular-monoliths) makes the case for local queues in a modular monolith.

## Publishing Messages Locally

The queueing is all built on the [System.Threading.Channels](https://learn.microsoft.com/en-us/dotnet/core/extensions/channels) library
(Wolverine used TPL Dataflow for this before 5.0). You have a fair amount of control over parallelization and even some back pressure. These local queues can be used directly, or as a transport to accept messages sent through
`IMessageBus.SendAsync()` or `IMessageBus.PublishAsync()`. using the application's [message routing rules](/guide/messaging/subscriptions.html#routing-rules).


This feature is useful for asynchronous processing in web applications or really any kind of application where you need some parallelization or concurrency.

Some things to know about the local queues:

* Local worker queues can be durable, meaning that the enqueued messages are persisted first so that they aren't lost if the application is shut down before they're processed. More on that below.
* You can use any number of named local queues, and they don't even have to be declared upfront (might want to be careful with that though)
* Local worker queues utilize Wolverine's [error handling](/guide/handlers/error-handling) policies to selectively handle any detected exceptions from the [message handlers](/guide/handlers/).
* You can control the priority and parallelization of each individual local queue
* Message types can be routed to particular queues, **but by default Wolverine will route messages to an individual local queue for each message type that is named for the message type name**
* [Cascading messages](/guide/handlers/cascading) can be used with the local queues
* The local queues can be used like any other message transport and be the target of routing rules


## Explicitly Publish to a Specific Local Queue

If you want to enqueue a message locally to a specific worker queue, you can use this syntax:

<!-- snippet: sample_IServiceBus.Enqueue_to_specific_worker_queue -->
<a id='snippet-sample_IServiceBus.Enqueue_to_specific_worker_queue'></a>
```cs
public ValueTask EnqueueToQueue(IMessageContext bus)
{
    var @event = new InvoiceCreated
    {
        Time = DateTimeOffset.Now,
        Purchaser = "Guy Fieri",
        Amount = 112.34,
        Item = "Cookbook"
    };

    // Put this message in a local worker
    // queue named 'highpriority'
    return bus.EndpointFor("highpriority").SendAsync(@event);
}
```
<sup><a href='https://github.com/JasperFx/wolverine/blob/main/src/Samples/DocumentationSamples/PublishingSamples.cs#L133-L150' title='Snippet source file'>snippet source</a> | <a href='#snippet-sample_IServiceBus.Enqueue_to_specific_worker_queue' title='Start of snippet'>anchor</a></sup>
<!-- endSnippet -->

## Scheduling Local Execution

:::tip
If you need the command scheduling to be persistent or be persisted across service restarts, you'll need to enable the [message persistence](/guide/durability/) within Wolverine.
Since 7.0, once a message store is configured, a message scheduled to a buffered (non-durable) local queue is kept in
the message store and run by the scheduled message poller, so it survives a restart and can be cancelled from any node.
`opts.Durability.AlwaysMakeScheduledMessagesDurable = false`, or `RestoreV6Defaults()`, keeps it in memory as in 6.x.
See [Cancelling and Rescheduling Scheduled Messages](/guide/messaging/scheduled-cancellation). <!-- Jeremy to review -->
:::

The "scheduled execution" feature can be used with local execution within the same application. See [Scheduled Messages](/guide/messaging/message-bus.html#scheduling-message-delivery-or-execution) for more information. Use the `IMessageBus.ScheduleAsync()` extension methods like this:

<!-- snippet: sample_schedule_job_locally -->
<a id='snippet-sample_schedule_job_locally'></a>
```cs
private async Task ScheduleLocally(IMessageContext bus, Guid invoiceId)
{
    var message = new ValidateInvoiceIsNotLate
    {
        InvoiceId = invoiceId
    };

    // Schedule the message to be processed in a certain amount
    // of time
    await bus.ScheduleAsync(message, 30.Days());

    // Schedule the message to be processed at a certain time
    await bus.ScheduleAsync(message, DateTimeOffset.Now.AddDays(30));
}
```
<sup><a href='https://github.com/JasperFx/wolverine/blob/main/src/Samples/DocumentationSamples/PublishingSamples.cs#L170-L186' title='Snippet source file'>snippet source</a> | <a href='#snippet-sample_schedule_job_locally' title='Start of snippet'>anchor</a></sup>
<!-- endSnippet -->



## Explicit Local Message Routing

In the absence of any kind of routing rules, any message enqueued with `IMessageBus.PublishAsync()` will just be handled by a
local queue with the message type name. To override that choice on a message type by message type basis, you can use the `[LocalQueue]` attribute
on a message type:

<!-- snippet: sample_local_queue_routed_message -->
<a id='snippet-sample_local_queue_routed_message'></a>
```cs
[LocalQueue("important")]
public class ImportanceMessage;
```
<sup><a href='https://github.com/JasperFx/wolverine/blob/main/src/Samples/DocumentationSamples/LocalQueueMessage.cs#L7-L11' title='Snippet source file'>snippet source</a> | <a href='#snippet-sample_local_queue_routed_message' title='Start of snippet'>anchor</a></sup>
<!-- endSnippet -->

Otherwise, you can take advantage of Wolverine's message routing rules like this:

<!-- snippet: sample_localtransportapp -->
<a id='snippet-sample_localtransportapp'></a>
```cs
using var host = await Host.CreateDefaultBuilder()
    .UseWolverine(opts =>
    {
        // Publish Message2 messages to the "important"
        // local queue
        opts.PublishMessage<Message2>()
            .ToLocalQueue("important");
    }).StartAsync();
```
<sup><a href='https://github.com/JasperFx/wolverine/blob/main/src/Samples/DocumentationSamples/MessagingConfigurationExamples.cs#L100-L110' title='Snippet source file'>snippet source</a> | <a href='#snippet-sample_localtransportapp' title='Start of snippet'>anchor</a></sup>
<!-- endSnippet -->

The routing rules and/or `[LocalQueue]` routing is also honored for cascading messages, meaning that any message that is handled inside a Wolverine system could publish cascading messages to the local worker queues.

See [message routing rules](/guide/messaging/subscriptions.html#routing-rules) for more information.

## Conventional Local Messaging

Conventional local message routing is applied to every message type handled by the system that does not have some kind
of explicit message type routing rule. You can override the message type to local queue configuration with this syntax:

<!-- snippet: sample_local_queue_conventions -->
<a id='snippet-sample_local_queue_conventions'></a>
```cs
using var host = await Host.CreateDefaultBuilder()
    .UseWolverine(opts =>
    {
        // Out of the box, this uses a separate local queue
        // for each message based on the message type name
        opts.Policies.ConfigureConventionalLocalRouting()

            // Or you can customize the usage of queues
            // per message type
            .Named(type => type.Namespace!)

            // Optionally configure the local queues
            .CustomizeQueues((type, listener) => { listener.Sequential(); });
    }).StartAsync();
```
<sup><a href='https://github.com/JasperFx/wolverine/blob/main/src/Samples/DocumentationSamples/EnqueueSamples.cs#L53-L69' title='Snippet source file'>snippet source</a> | <a href='#snippet-sample_local_queue_conventions' title='Start of snippet'>anchor</a></sup>
<!-- endSnippet -->

### Naming Local Queues by Handler Type <Badge type="tip" text="7.0" />

When a message type has more than one handler type, Wolverine gives each handler type that isn't sticky its own local
queue named `local://{handler type's full name, lower case}`. A message type with one handler type uses the message
type's queue instead, so adding a second handler type later moves that message to new queues. To name every local
queue by its handler type from the start, opt in with `NameQueuesByHandlerType()`:

<!-- snippet: sample_name_local_queues_by_handler_type -->
<a id='snippet-sample_name_local_queues_by_handler_type'></a>
```cs
// Name the local queue of every handler type that is not sticky
// for the handler type, even when it's the only handler of its message type
opts.Policies.ConfigureConventionalLocalRouting().NameQueuesByHandlerType();
```
<sup><a href='https://github.com/JasperFx/wolverine/blob/main/src/Testing/CoreTests/Transports/Local/naming_local_queues_by_handler_type_5518.cs#L31-L37' title='Snippet source file'>snippet source</a> | <a href='#snippet-sample_name_local_queues_by_handler_type' title='Start of snippet'>anchor</a></sup>
<!-- endSnippet -->

A few notes:

* This only changes local queue names. Conventional broker routing names its queues and listeners the same way it does
  without this setting.
* Sticky handlers still run only on their own endpoints.
* `[LocalQueue]` on a message type still names that message type's queue.
* `LocalQueueFor<T>()` configures the handler type's queue.
* Messages already persisted to the message type's queue, like durable local queue rows from before you turned this
  on, are still handled.

## Disable Conventional Local Routing

Sometimes you'll want to disable the conventional routing to local queues, especially if you want to evenly distribute work across active
nodes in an application. To do so, use this syntax:

<!-- snippet: sample_disable_local_queue_routing -->
<a id='snippet-sample_disable_local_queue_routing'></a>
```cs
public static async Task disable_queue_routing()
{
    using var host = await Host.CreateDefaultBuilder()
        .UseWolverine(opts =>
        {
            // This will disable the conventional local queue
            // routing that would take precedence over other conventional
            // routing
            opts.Policies.DisableConventionalLocalRouting();

            // Other routing conventions. Rabbit MQ? SQS?
        }).StartAsync();
```
<sup><a href='https://github.com/JasperFx/wolverine/blob/main/src/Samples/DocumentationSamples/LocalQueueMessage.cs#L15-L29' title='Snippet source file'>snippet source</a> | <a href='#snippet-sample_disable_local_queue_routing' title='Start of snippet'>anchor</a></sup>
<!-- endSnippet -->

## Configuring Local Queues

::: warning
The current default is for local queues to allow for parallel processing with the maximum number of parallel threads
set at the number of processors for the current machine or 5, whichever is greater. Likewise, the queues are unordered by default.
:::

You can configure durability or parallelization rules on single queues or conventional
configuration for queues with this usage:

<!-- snippet: sample_configuring_local_queues -->
<a id='snippet-sample_configuring_local_queues'></a>
```cs
using var host = await Host.CreateDefaultBuilder()
    .UseWolverine(opts =>
    {
        // Explicit configuration for the local queue
        // by the message type it handles:
        opts.LocalQueueFor<Message1>()
            .UseDurableInbox()
            .Sequential();

        // Explicit configuration by queue name
        opts.LocalQueue("one")
            .Sequential();

        opts.LocalQueue("two")
            .MaximumParallelMessages(10)
            .UseDurableInbox();

        // Apply configuration options to all local queues,
        // but explicit changes to specific local queues take precedence
        opts.Policies.AllLocalQueues(x => x.UseDurableInbox());
    }).StartAsync();
```
<sup><a href='https://github.com/JasperFx/wolverine/blob/main/src/Samples/DocumentationSamples/EnqueueSamples.cs#L25-L48' title='Snippet source file'>snippet source</a> | <a href='#snippet-sample_configuring_local_queues' title='Start of snippet'>anchor</a></sup>
<!-- endSnippet -->

::: warning
A local queue can only be `BufferedInMemory` (the default) or `Durable`. `ProcessInline()` means "execute
the message on the transport's own listening callback instead of queueing it", and a local queue has no
transport listener -- the queue itself *is* Wolverine's local execution block, so there would be nothing
left to run the message. As of Wolverine 6.30 `ProcessInline()` throws a `NotSupportedException` right
where you call it on a local queue, and a local queue that reaches `Inline` some other way (through
`LocalQueueFor<T>()` or `IConfigureLocalQueue`, whose queues resolve lazily) stops the host from starting
with an `InvalidListenerConfigurationException`. Earlier versions accepted the configuration and then threw
a bare, message-less `NotSupportedException` the first time anything sent to the queue.

If what you wanted was one message at a time, use `Sequential()`.
:::

## Using IConfigureLocalQueue to Configure Local Queues <Badge type="tip" text="3.7" />

::: info
This feature was added in reaction to the newer "sticky" handler to local queue usage, but it's perfectly usable for
message types that are happily handled without any "sticky" handler configuration.
:::

The advent of ["sticky handlers"](/guide/handlers/sticky) or [one handler chain per handler type](/guide/handlers/#multiple-handlers-for-the-same-message-type) for better Wolverine usage in modular monoliths admittedly
made it a little harder to fine tune the local queue behavior for different message types or message handlers without understanding
the Wolverine naming conventions. To get back to leaning more on the type system, Wolverine introduced the static `IConfigureLocalQueue`
interface that can be implemented on any handler type to configure the local queue where that handler would run:

<!-- snippet: sample_iconfigurelocalqueue -->
<a id='snippet-sample_iconfigurelocalqueue'></a>
```cs
/// <summary>
/// Helps mark a handler to configure the local queue that its messages
/// would be routed to. It's probably only useful to use this with "sticky" handlers
/// that run on an isolated local queue
/// </summary>
public interface IConfigureLocalQueue
{
    static abstract void Configure(LocalQueueConfiguration configuration);
}
```
<sup><a href='https://github.com/JasperFx/wolverine/blob/main/src/Wolverine/Configuration/IConfigureLocalQueue.cs#L5-L16' title='Snippet source file'>snippet source</a> | <a href='#snippet-sample_iconfigurelocalqueue' title='Start of snippet'>anchor</a></sup>
<!-- endSnippet -->

::: tip
Static interfaces can only be used on non-static types, so even if all your message handler *methods* are static, the 
handler type itself cannot be static. Just a .NET quirk.
:::

To use this, just implement that interface on any message handler type:

<!-- snippet: sample_using_iconfigurelocalqueue -->
<a id='snippet-sample_using_iconfigurelocalqueue'></a>
```cs
public class MultipleMessage1Handler : IConfigureLocalQueue
{
    public static void Handle(MultipleMessage message)
    {
        
    }

    // This method is configuring the local queue that executes this
    // handler to be strictly ordered
    public static void Configure(LocalQueueConfiguration configuration)
    {
        configuration.Sequential();
    }
}
```
<sup><a href='https://github.com/JasperFx/wolverine/blob/main/src/Testing/CoreTests/Acceptance/configuring_local_queues.cs#L101-L117' title='Snippet source file'>snippet source</a> | <a href='#snippet-sample_using_iconfigurelocalqueue' title='Start of snippet'>anchor</a></sup>
<!-- endSnippet -->

## Durable Local Messages

The local worker queues can optionally be designated as "durable," meaning that local messages would be persisted until they can be successfully processed to provide a guarantee that the message will be successfully processed in the case of the running application faulting or having been shut down prematurely (assuming that other nodes are running or it's restarted later of course).

Here is an example of configuring a local queue to be durable:

<!-- snippet: sample_localdurabletransportapp -->
<a id='snippet-sample_localdurabletransportapp'></a>
```cs
using var host = await Host.CreateDefaultBuilder()
    .UseWolverine(opts =>
    {
        // Make the default local queue durable
        opts.DefaultLocalQueue.UseDurableInbox();

        // Or do just this by name
        opts.LocalQueue("important")
            .UseDurableInbox();
    }).StartAsync();
```
<sup><a href='https://github.com/JasperFx/wolverine/blob/main/src/Samples/DocumentationSamples/MessagingConfigurationExamples.cs#L118-L130' title='Snippet source file'>snippet source</a> | <a href='#snippet-sample_localdurabletransportapp' title='Start of snippet'>anchor</a></sup>
<!-- endSnippet -->


See [Durable Inbox and Outbox Messaging](/guide/durability/) for more information.

### When a durable local queue is full <Badge type="tip" text="7.0" />

A durable local queue keeps up to 10,000 messages in memory. Publishing to it never waits for room, including the
flush after a transaction commits. Once the queue is full, a new message is written to the inbox owned by any node and
left there, and the durability agent moves it into the queue as the queue drains below its `BufferingLimits`. The queue
takes messages directly again once it has drained to `BufferingLimits.Restart`.

A message that waited in the inbox can run after messages that were published later. Before 7.0, the publisher waited
for room in the queue instead, which could hold an HTTP request open after its transaction had committed.

## Circuit Breakers on Local Queues

You can put a [circuit breaker](/guide/handlers/error-handling#circuit-breaker) on a local queue, but only on a
durable one:

```cs
opts.LocalQueueFor<ProcessPayment>()
    .UseDurableInbox()
    .CircuitBreaker(cb =>
    {
        cb.MinimumThreshold = 10;
        cb.FailurePercentageThreshold = 20;
        cb.PauseTime = 5.Minutes();
    });
```

::: warning
A buffered local queue can't pause. As of Wolverine 6.36, `CircuitBreaker()` on a local queue that isn't
durable stops the host from starting with an `InvalidListenerConfigurationException`. Earlier versions accepted
the configuration and then ignored it, so the queue just kept processing -- and failing -- every message. Add
`UseDurableInbox()` to the queue, or `opts.Policies.UseDurableLocalQueues()` for all of them.
:::


## Configuring Parallelization and Execution Properties

The queues are built on top of [System.Threading.Channels](https://learn.microsoft.com/en-us/dotnet/core/extensions/channels), and it's pretty easy to configure parallelization (how many concurrent messages could be handled by a queue). Here's an example of how to establish this:

<!-- snippet: sample_localqueuesapp -->
<a id='snippet-sample_localqueuesapp'></a>
```cs
using var host = await Host.CreateDefaultBuilder()
    .UseWolverine(opts =>
    {
        // Force a local queue to be
        // strictly first in, first out
        // with no more than a single
        // thread handling messages enqueued
        // here

        // Use this option if message ordering is
        // important
        opts.LocalQueue("one")
            .Sequential();

        // Specify the maximum number of parallel threads
        opts.LocalQueue("two")
            .MaximumParallelMessages(5);

        // And finally, this enrolls a queue into the persistent inbox
        // so that messages can happily be retained and processed
        // after the service is restarted
        opts.LocalQueue("four").UseDurableInbox();
    }).StartAsync();
```
<sup><a href='https://github.com/JasperFx/wolverine/blob/main/src/Samples/DocumentationSamples/PublishingSamples.cs#L16-L41' title='Snippet source file'>snippet source</a> | <a href='#snippet-sample_localqueuesapp' title='Start of snippet'>anchor</a></sup>
<!-- endSnippet -->


## Local Queues as a Messaging Transport

::: tip warning
The local transport is used underneath the covers by Wolverine for retrying
locally enqueued messages or scheduled messages that may have initially failed.
:::

In the sample Wolverine configuration shown below:

<!-- snippet: sample_localtransportapp -->
<a id='snippet-sample_localtransportapp'></a>
```cs
using var host = await Host.CreateDefaultBuilder()
    .UseWolverine(opts =>
    {
        // Publish Message2 messages to the "important"
        // local queue
        opts.PublishMessage<Message2>()
            .ToLocalQueue("important");
    }).StartAsync();
```
<sup><a href='https://github.com/JasperFx/wolverine/blob/main/src/Samples/DocumentationSamples/MessagingConfigurationExamples.cs#L100-L110' title='Snippet source file'>snippet source</a> | <a href='#snippet-sample_localtransportapp' title='Start of snippet'>anchor</a></sup>
<!-- endSnippet -->

Calling `IMessageBus.SendAsync(new Message2())` would publish the message to the local "important" queue.
