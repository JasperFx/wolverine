# Scheduled Delivery

::: info
This functionality was introduced in Wolverine 1.6.0
:::

WolverineFx.AzureServiceBus now supports [native Azure Service Bus scheduled delivery](https://learn.microsoft.com/en-us/azure/service-bus-messaging/message-sequencing).
There's absolutely nothing you need to do explicitly to enable this functionality. 

So for message types that are routed to Azure Service Bus queues or topics, you can use this functionality:

<!-- snippet: sample_send_delayed_message -->
<a id='snippet-sample_send_delayed_message'></a>
```cs
private async Task SendScheduledMessage(IMessageContext bus, Guid invoiceId)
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
<sup><a href='https://github.com/JasperFx/wolverine/blob/main/src/Samples/DocumentationSamples/PublishingSamples.cs#L152-L168' title='Snippet source file'>snippet source</a> | <a href='#snippet-sample_send_delayed_message' title='Start of snippet'>anchor</a></sup>
<!-- endSnippet -->

And also use Azure Service Bus scheduled delivery for scheduled retries (assuming that the listening endpoint was an **inline** or [native ack](/guide/messaging/listeners#native-ack-endpoints) Azure Service Bus listener):

<!-- snippet: sample_using_scheduled_retry -->
<a id='snippet-sample_using_scheduled_retry'></a>
```cs
using var host = Host.CreateDefaultBuilder()
    .UseWolverine(opts =>
    {
        opts.Policies.OnException<TimeoutException>()
            // Just retry the message again on the
            // first failure
            .RetryOnce()

            // On the 2nd failure, put the message back into the
            // incoming queue to be retried later
            .Then.Requeue()

            // On the 3rd failure, retry the message again after a configurable
            // cool-off period. This schedules the message
            .Then.ScheduleRetry(15.Seconds())

            // On the next failure, move the message to the dead letter queue
            .Then.MoveToErrorQueue();

    }).StartAsync();
```
<sup><a href='https://github.com/JasperFx/wolverine/blob/main/src/Samples/DocumentationSamples/ExceptionHandling.cs#L85-L107' title='Snippet source file'>snippet source</a> | <a href='#snippet-sample_using_scheduled_retry' title='Start of snippet'>anchor</a></sup>
<!-- endSnippet -->

## Cancelling natively scheduled messages <Badge type="tip" text="7.0" />

A message Azure Service Bus scheduled natively lives in Azure Service Bus until it's due. Out of the box, Wolverine
doesn't keep anything it could cancel it by, so `IMessageBus.CancelScheduledAsync()` and friends report it as
`NotCancellable` instead of pretending.

Opt in, and Wolverine keeps the sequence number Azure Service Bus answers with for every scheduled message, so you can
cancel and reschedule those messages through Wolverine:

```cs
opts.UseAzureServiceBus(connectionString)
    .EnableNativeScheduledCancellation();

opts.PublishMessage<PaymentReminder>().ToAzureServiceBusQueue("reminders");

// Leave out a queue that schedules lots of messages you'll never cancel
opts.PublishMessage<RetryCheck>()
    .ToAzureServiceBusQueue("retry-checks")
    .DisableNativeScheduledCancellation();
```

A few things to know:

* Every scheduled message then costs its own round trip to Azure Service Bus (`ScheduleMessageAsync()`) instead of
  joining a batch, which is why this is opt-in.
* With a relational message store, the sequence numbers are kept in a `wolverine_native_scheduled` table in the main
  store, so any node can cancel or reschedule the message, also after a restart. Without one they only live in the
  memory of the process that scheduled the message.
* It works with a namespace per tenant (`AddTenantByConnectionString()`): a tenant's message is cancelled in the
  tenant's own namespace.
* Rescheduling schedules a copy at the new time, then cancels the original. The copy carries the same Wolverine envelope
  id, but an Azure Service Bus `MessageId` of its own so that duplicate detection doesn't drop it.
* The Azure Service Bus emulator still delivers a cancelled scheduled message when its time comes. Azure itself
  doesn't.

The other way to keep these messages cancellable is `DisableNativeScheduledSend()` on the subscriber, so Wolverine
holds them in its own message store until they're due and only then sends them. See
[Cancelling and Rescheduling Scheduled Messages](/guide/messaging/scheduled-cancellation#azure-service-bus) for the
whole story.
