# FIFO Queues

[Amazon SQS FIFO queues](https://docs.aws.amazon.com/AWSSimpleQueueService/latest/SQSDeveloperGuide/FIFO-queues.html) guarantee that messages are processed exactly once, in the exact order they are sent. Wolverine has built-in support for SQS FIFO queues.

## Naming Convention

Wolverine detects FIFO queues by the `.fifo` suffix on the queue name -- this follows the AWS naming requirement. Only a *trailing* `.fifo` counts as the suffix. A name with `.fifo` anywhere else, such as one derived from a message type named `My.App.FifoOrderPlaced`, is a standard queue name, and its dots become hyphens like any other. The SNS transport treats topic names the same way. <Badge type="tip" text="7.0" /> <!-- Jeremy to review -->

Simply use a queue name ending in `.fifo` when configuring your endpoints:

```cs
using var host = await Host.CreateDefaultBuilder()
    .UseWolverine(opts =>
    {
        opts.UseAmazonSqsTransportLocally()
            .AutoProvision();

        opts.PublishMessage<OrderPlaced>()
            .ToSqsQueue("orders.fifo")
            .ConfigureQueueCreation(request =>
            {
                // Required for FIFO queues
                request.Attributes[QueueAttributeName.FifoQueue] = "true";

                // Enable content-based deduplication so you don't have to
                // supply a DeduplicationId on every message
                request.Attributes[QueueAttributeName.ContentBasedDeduplication] = "true";
            });

        opts.ListenToSqsQueue("orders.fifo", queue =>
        {
            queue.Configuration.Attributes[QueueAttributeName.FifoQueue] = "true";
            queue.Configuration.Attributes[QueueAttributeName.ContentBasedDeduplication] = "true";
        });
    }).StartAsync();
```

## Message Group Id and Deduplication Id

SQS FIFO queues use a **Message Group Id** to determine ordering -- messages within the same group are delivered in order. Optionally, a **Message Deduplication Id** prevents duplicate delivery within a 5-minute window.

When Wolverine sends messages to a FIFO queue, it automatically maps:

- `Envelope.GroupId` &rarr; SQS `MessageGroupId`
- `Envelope.DeduplicationId` &rarr; SQS `MessageDeduplicationId`

You can set these values using `DeliveryOptions` when publishing:

```cs
await messageBus.PublishAsync(new OrderPlaced(orderId), new DeliveryOptions
{
    GroupId = orderId.ToString(),
    DeduplicationId = $"order-placed-{orderId}"
});
```

If you enable `ContentBasedDeduplication` on the queue (as shown above), you can omit the `DeduplicationId` and SQS will generate one based on the message body.

## Scheduled Messages and FIFO Queues

SQS does not allow per-message delays (`DelaySeconds`) on FIFO queues -- only a queue-level delay
that applies to every message. For that reason, Wolverine never uses native SQS delays for
scheduled sends to a FIFO queue and always falls back to its own message scheduling instead. See
[Scheduled Delivery](/guide/messaging/transports/sqs/scheduled) for the details.

## Dead Letter Queues for FIFO

When using dead letter queues with FIFO queues, the dead letter queue must also be a FIFO queue. Make sure to name it with a `.fifo` suffix:

```cs
opts.ListenToSqsQueue("orders.fifo", queue =>
{
    queue.Configuration.Attributes[QueueAttributeName.FifoQueue] = "true";
    queue.Configuration.Attributes[QueueAttributeName.ContentBasedDeduplication] = "true";
}).ConfigureDeadLetterQueue("orders-errors.fifo", dlq =>
{
    dlq.Configuration.Attributes[QueueAttributeName.FifoQueue] = "true";
    dlq.Configuration.Attributes[QueueAttributeName.ContentBasedDeduplication] = "true";
});
```

## FIFO Queues and Endpoint Modes

A FIFO queue can be listened to with `BufferedInMemory` (the default), `UseDurableInbox()` or
`ProcessInline()`. Only `ProcessInline()` actually preserves the ordering the queue guarantees -- 
the other two hand messages to Wolverine's local execution block, which runs them in parallel.

`ProcessInParallelWithNativeAcks()` is **refused at bootstrap** on a `.fifo` queue, rather than
silently voiding the guarantee you are paying for. Native-ack lanes do not preserve delivery
order, and partitioning by group id does not rescue it -- SQS blocks a message group behind its
own in-flight head, so under that mode every group would be stalled at the broker for as long as
unrelated messages sat ahead of it in a Wolverine lane. See
[Native Ack Processing](/guide/messaging/transports/sqs/listening#fifo-queues-do-not-support-native-acks)
for the full reasoning. For ordered processing with throughput, use the sharded topology below.

## Requeue on FIFO Queues

SQS has no way to put a received message back at the head of its queue, so `Requeue()` sends a copy of
the message and then deletes the original. The copy is sent first: if the send fails, the original stays
on the queue and SQS redelivers it after the visibility timeout. On a FIFO queue the copy gets a
deduplication id of its own and keeps the message group it was received under, including for raw JSON
messages. Like any new message, the copy goes to the back of its message group.

## Partitioned Publishing with FIFO Queues

For high-throughput scenarios where you need ordered processing *per group* but want parallelism *across groups*, consider using Wolverine's [partitioned sequential messaging](/guide/messaging/partitioning) with sharded SQS FIFO queues. This distributes messages across multiple queues based on their group id, giving you the best of both worlds -- strict ordering within a group and horizontal scaling across groups.
