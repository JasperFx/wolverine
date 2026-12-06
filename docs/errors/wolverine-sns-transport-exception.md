# WolverineSnsTransportException

`Wolverine.AmazonSns.WolverineSnsTransportException` in the `WolverineFx.AmazonSns` package.

Wolverine could not initialize an Amazon SNS topic. The message names the topic, and the inner exception is the AWS SDK's own error, which is where the real cause is. Initializing a topic means creating it and its subscriptions when `AutoProvision()` is on, then looking up the topic ARN and its subscriptions. The usual causes:

- **The SNS client is not configured.** Missing or wrong credentials, the wrong region, or a LocalStack endpoint that is not running.
- **The topic does not exist and `AutoProvision()` is off.** Wolverine cannot look up the ARN of a topic that is not there.
- **Missing IAM permissions.** Creating or listing topics and subscriptions needs permissions your deployment identity may not have.

## What to do

- Read the inner exception first. It names what AWS refused.
- Create the topic ahead of time, or let Wolverine create it with `AutoProvision()`:

```cs
opts.UseAmazonSnsTransport()
    .AutoProvision();
```

- If you connect through Aspire or a named connection string, check that the connection string resolves and points at the right endpoint.
- Grant the deployment identity the SNS permissions it needs (and SQS permissions for topic subscriptions to SQS queues), or provision the objects as a separate deployment step.

## Related

- [Using Amazon SNS](/guide/messaging/transports/sns)
- [WolverineSqsTransportException](./wolverine-sqs-transport-exception)

<AiSkillCallout covers="Wolverine.AmazonSns.WolverineSnsTransportException" />
