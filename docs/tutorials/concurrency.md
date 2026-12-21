# Dealing with Concurrency

![Lions and tigers and bears, oh my!](/wolverines-wizard-of-oz.png)

With a little bit of research today -- and unfortunately my own experience -- here's a list of *some* of the problems that
can be caused by concurrent message processing in your system trying to access or modify the same resources or data:

* Race conditions
* [Deadlocks](https://en.wikipedia.org/wiki/Deadlock)
* Consistency errors when multiple threads may be overwriting the same data and some changes get lost
* Out of order processing that may lead to erroneous results
* Exceptions from tools like Marten that helpfully try to stop concurrent changes through [optimistic concurrency](https://en.wikipedia.org/wiki/Optimistic_concurrency_control)

Because these issues are so common in the kind of systems you would want to use a tool like Wolverine on in the first place,
the Wolverine community has invested quite heavily in features to help you manage concurrent access in your system. 

## Error Retries on Concurrency Errors

If you don't expect many concurrency exceptions, you can probably get away with some kind of optimistic concurrency. Using
the [aggregate handler workflow](/guide/durability/marten/event-sourcing) integration with Marten as an example, there is some built in optimistic concurrency
in Marten just to protect your system from simultaneous writes to the same event stream. In the case when Marten determines
that *something* else has written to an event stream between your command handling starting and it trying to commit changes,
Marten will throw the `JasperFx.ConcurrencyException`.

If we're doing simplistic optimistic checks, we might be perfectly fine with a global error handler that simply [retries
any failure](/guide/handlers/error-handling) due to this exception a few times:

<!-- snippet: sample_simple_retries_on_concurrency_exception -->
<a id='snippet-sample_simple_retries_on_concurrency_exception'></a>
```cs
var builder = Host.CreateApplicationBuilder();
builder.UseWolverine(opts =>
{
    opts
        // On optimistic concurrency failures from Marten
        .OnException<ConcurrencyException>()
        .RetryWithCooldown(100.Milliseconds(), 250.Milliseconds(), 500.Milliseconds())
        .Then.MoveToErrorQueue();
});
```
<sup><a href='https://github.com/JasperFx/wolverine/blob/main/src/Samples/DocumentationSamples/ExceptionHandling.cs#L15-L26' title='Snippet source file'>snippet source</a> | <a href='#snippet-sample_simple_retries_on_concurrency_exception' title='Start of snippet'>anchor</a></sup>
<!-- endSnippet -->

Of course though, sometimes you are opting into a more stringent form of optimistic concurrency where the handler should
fail fast if an event stream has advanced beyond a specific version number. In the command below, `Version` is the version of the order that the
user was looking at. If the order has changed since then, there's absolutely no value in retrying the message, so use a different policy for that one handler:

<!-- snippet: sample_concurrency_stale_version_to_dead_letter_queue -->
<a id='snippet-sample_concurrency_stale_version_to_dead_letter_queue'></a>
```cs
public record MarkItemReady(Guid OrderId, string ItemName, int Version);

public static class MarkItemReadyHandler
{
    // Error handling policies for only this message handler
    public static void Configure(HandlerChain chain)
    {
        // The order has moved on, so trying again can't ever work.
        // Send the message straight to the dead letter queue,
        // or use Discard() to just throw it away
        chain.OnException<ConcurrencyException>().MoveToErrorQueue();
    }

    public static ItemReady Handle(
        MarkItemReady command,

        // Wolverine + Marten will assert that the Order stream
        // in question has not advanced from command.Version
        [WriteAggregate] Order order)
        => new(command.ItemName);
}
```
<sup><a href='https://github.com/JasperFx/wolverine/blob/main/src/Samples/TutorialSamples/Concurrency/MarkItemReady.cs#L21-L43' title='Snippet source file'>snippet source</a> | <a href='#snippet-sample_concurrency_stale_version_to_dead_letter_queue' title='Start of snippet'>anchor</a></sup>
<!-- endSnippet -->

### In HTTP Endpoints

The same exception in an HTTP endpoint is a `409 Conflict` with a `ProblemDetails` body, with no code from you. See [Concurrency Conflicts as 409](/guide/http/exception-handling#concurrency-conflicts-as-409).

As of Wolverine 7.2, [error policies also apply to HTTP endpoints](/guide/http/exception-handling#error-policies-on-http-endpoints). With a retry policy, the endpoint
runs again on fresh data, and only answers with a 409 when the retries run out.

### Other Persistence Tools

The other integrations work the same way, but the exceptions have different names. Retry these too if you use them:

| Persistence | Exception |
| --- | --- |
| Marten, Polecat, Fisher | `JasperFx.ConcurrencyException` |
| EF Core | `DbUpdateConcurrencyException`, if the entity has a concurrency token |
| Wolverine sagas in lightweight storage | `SagaConcurrencyException`, which is a `ConcurrencyException` too |

## Exclusive Locks or Serializable Transactions

You can also use the locks or serializable transactions of your database. With Marten, Polecat, or Fisher the aggregate handler workflow has
[an option for that](/guide/durability/marten/event-sourcing#exclusive-loads):

```csharp
public static ItemReady Handle(
    MarkItemReady command,
    [WriteAggregate(LoadStyle = ConcurrencyStyle.Exclusive)] Order order)
```

The stream is locked from the time it's loaded until the transaction is finished, so a second command for the same order waits instead of failing. With EF Core, you can start
your own serializable transaction.

The price is that waiting commands hold on to a database connection, and that the wrong order of locks is a deadlock. The Wolverine team would
probably recommend in most cases that you protect your system from concurrent access through selective queueing as much as
possible, as discussed in the next section.

## Using Queueing

In many cases you can use queueing of some sort to reduce concurrent access to sensitive resources within your system.
The most draconian way to do this is to say that all messages in a given queue will be executed single file in strict
order on one single node within your application like so:

<!-- snippet: sample_using_strict_ordering_for_control_queue -->
<a id='snippet-sample_using_strict_ordering_for_control_queue'></a>
```cs
var builder = Host.CreateApplicationBuilder()
    .UseWolverine(opts =>
    {
        opts.UseRabbitMq();

        // Wolverine will *only* listen to this queue
        // on one single node and process messages in strict
        // order
        opts.ListenToRabbitQueue("control").ListenWithStrictOrdering();

        opts.Publish(x =>
        {
            // Just keying off a made up marker interface
            x.MessagesImplementing<IControlMessage>();
            x.ToRabbitQueue("control");
        });
    });
```
<sup><a href='https://github.com/JasperFx/wolverine/blob/main/src/Samples/DocumentationSamples/ConcurrencyExamples.cs#L13-L32' title='Snippet source file'>snippet source</a> | <a href='#snippet-sample_using_strict_ordering_for_control_queue' title='Start of snippet'>anchor</a></sup>
<!-- endSnippet -->

The strict ordering usage definitely limits the throughput in your system while largely eliminating issues due to concurrency.
This option is useful for fast processing messages where you may be coordinating long running work throughout the rest of 
your system. This has proven useful in file ingestion processes or systems that have to manage long running processes
in other nodes.

More likely though, to both protect against concurrent access against resources that are prone to issues with concurrent access
*and* allow for greater throughput, you may want to reach for either:

* [Session Identifier and FIFO queue support for Azure Service Bus](/guide/messaging/transports/azureservicebus/session-identifiers)
* Wolverine's [Partitioned Sequential Messaging](/guide/messaging/partitioning) feature that was designed specifically to alleviate problems with concurrency within
  Wolverine systems. Messages with the same group id, such as an order number, are handled one at a time and in order, while different groups run in parallel

If you are on **Kafka**, the idiomatic way to scale out concurrency is to run more nodes in the same
consumer group and let Kafka assign partitions across them (one consumer per partition at a time), rather
than reaching for in-process parallelism. See [Kafka -- Scaling Out / Concurrency](/guide/messaging/transports/kafka#scaling-out-concurrency)
for the recommended cooperative-sticky + static-membership configuration.

## Sagas and Actors

A [saga](/guide/durability/sagas) is a common place for concurrency problems, because the answers to several messages it sent may all come back at the same time.
Wolverine's saga storage has optimistic concurrency checks, and you can have Wolverine handle
[one message at a time per saga](/guide/durability/sagas#one-message-at-a-time-per-saga). See [Saga Concurrency](/guide/durability/sagas#saga-concurrency).

An [actor](/guide/durability/actors) goes one step further. Each actor lives on one node of the cluster at a time, and handles
its messages one by one, so there's nothing to retry. Consider that for things with a lot of messages each, like a device, a game, or a bidding process.

## Choosing

| Your situation | Try |
| --- | --- |
| Conflicts are rare | Optimistic concurrency with a few retries |
| The user decided based on a certain version | Optimistic concurrency with that version, and no retries |
| Conflicts are common, for the same id | [Partitioned Sequential Messaging](/guide/messaging/partitioning) |
| One long-lived thing with a lot of messages | [Actors](/guide/durability/actors) |
| Everything has to be in strict order | A strictly ordered queue on a single node |
| A conflict is expensive, and you can't use a queue | An exclusive lock |

## Next Steps

* [Error Handling](/guide/handlers/error-handling) for all of the retry options
* [Idempotency in Messaging](/tutorials/idempotency), for the same message arriving twice
* [Leader Election and Agents](/tutorials/leader-election), for work that must run on only one node
