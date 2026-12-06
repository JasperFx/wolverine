# WolverineSqsTransportException

`Wolverine.AmazonSqs.WolverineSqsTransportException` in the `WolverineFx.AmazonSqs` package.

Wolverine could not initialize an Amazon SQS queue. The message names the queue, and the inner exception is the AWS SDK's own error, which is where the real cause is. Initializing a queue means creating it when `AutoProvision()` is on, looking up its URL, and purging it if you asked for that. The usual causes:

- **The SQS client is not configured.** Missing or wrong credentials, the wrong region, or a LocalStack endpoint that is not running.
- **The queue does not exist and `AutoProvision()` is off.** Wolverine cannot look up the URL of a queue that is not there.
- **Missing IAM permissions** to create, look up or purge the queue.

## What to do

- Read the inner exception first. It names what AWS refused, for example a missing queue or an access denied error.
- Create the queue ahead of time, or let Wolverine create it with `AutoProvision()`:

```cs
opts.UseAmazonSqsTransport()
    .AutoProvision();
```

- If you connect through Aspire or a named connection string, check that the connection string resolves and points at the right endpoint.
- Grant the deployment identity the SQS permissions it needs, or provision the queues as a separate deployment step.

This type is also the base class of [SqsMessageTooLargeException](./sqs-message-too-large-exception), so a `catch` block or error policy for `WolverineSqsTransportException` catches that one too.

## Related

- [Using Amazon SQS](/guide/messaging/transports/sqs/)
- [WolverineSnsTransportException](./wolverine-sns-transport-exception)

<AiSkillCallout covers="Wolverine.AmazonSqs.WolverineSqsTransportException" />
