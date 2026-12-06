# SqsMessageTooLargeException

`Wolverine.AmazonSqs.SqsMessageTooLargeException` in the `WolverineFx.AmazonSqs` package.

A message was too large to send to an Amazon SQS queue. SQS caps a message at 256KB, body and message attributes together, and refuses anything bigger with a permanent `SenderFault`. The same message fails the same way every time, so Wolverine does not retry it: the message is logged and moved to dead letter storage when the application has a message store, and only logged when it does not.

It is thrown in two cases:

- **The serialized body is over the limit**, and the endpoint has not opted into fragmentation.
- **The endpoint fragments oversized messages, but this message would need more fragments than the maximum.** A message that large belongs in a claim check.

## What to do

Keep the payload out of the message with a claim check. This is the right answer for almost everyone:

```cs
opts.UseClaimCheck(claimCheck =>
{
    claimCheck.UseAmazonS3FromServices(bucketName: "wolverine-claim-checks");

    // Off-load any serialized body larger than 200KB to S3
    claimCheck.AutoOffloadPayloadsLargerThan(200 * 1024);
});
```

If adding an S3 bucket is not an option, opt both sides of the endpoint into fragmentation instead. Read its constraints first: reassembly happens in memory, on one listener.

```cs
opts.PublishMessage<BigDocumentReceived>()
    .ToSqsQueue("documents")
    .FragmentOversizedMessages();

opts.ListenToSqsQueue("documents")
    .FragmentOversizedMessages();
```

## Related

- [Large messages on Amazon SQS](/guide/messaging/transports/sqs/large-messages)
- [Claim checks](/guide/durability/claim-checks)
- [WolverineSqsTransportException](./wolverine-sqs-transport-exception)
- [MessageTooLargeException](./message-too-large-exception)

<AiSkillCallout covers="Wolverine.AmazonSqs.SqsMessageTooLargeException" />
