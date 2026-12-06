# MessageTooLargeException

`Wolverine.Transports.MessageTooLargeException` in the `WolverineFx` package.

An outgoing message is too large to fit in a transport batch, even in an empty one. Retrying cannot help, because retrying does not make the message smaller. The message names the envelope id, the message type and the size limit, and, when the transport knows its own remedies, what to do. The `EnvelopeId`, `MessageType`, `MaxSizeInBytes` and `Remedy` properties carry the same information.

Today the Azure Service Bus transport throws it. There the ceiling is set by the namespace tier: 256 KB on Standard, 1 MB on Premium. Amazon SQS has its own [SqsMessageTooLargeException](./sqs-message-too-large-exception).

## What to do

- Keep the payload out of the message with a claim check. For Azure Service Bus, that is `WolverineFx.AzureBlobStorage`:

```cs
opts.UseClaimCheck(claimCheck =>
{
    claimCheck.UseAzureBlobStorage(
        connectionString: builder.Configuration.GetConnectionString("AzureStorage")!,
        containerName: "wolverine-claim-checks");

    // Off-load any serialized body larger than 200KB
    claimCheck.AutoOffloadPayloadsLargerThan(200 * 1024);
});
```

- Or move the endpoint to a Service Bus namespace tier with a larger limit.
- Or make sending fail cleanly. With no sending failure policy, an oversized message goes through the endpoint's ordinary retry and circuit breaker handling. A sending failure policy can dead-letter or discard it at once instead:

```cs
opts.SendingFailure
    .OnException<MessageTooLargeException>()
    .MoveToErrorQueue();
```

## Related

- [Sending error handling](/guide/messaging/sending-error-handling)
- [Claim checks](/guide/durability/claim-checks)
- [Azure Service Bus](/guide/messaging/transports/azureservicebus/)

<AiSkillCallout covers="Wolverine.Transports.MessageTooLargeException" />
