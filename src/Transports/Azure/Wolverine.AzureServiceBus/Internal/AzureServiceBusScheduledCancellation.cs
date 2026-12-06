using System.Globalization;
using Azure.Messaging.ServiceBus;
using Microsoft.Extensions.Logging;
using Wolverine.Runtime.Scheduled;
using Wolverine.Transports;
using Wolverine.Transports.Sending;

namespace Wolverine.AzureServiceBus.Internal;

/// <summary>
/// GH-3475. Scheduling, cancelling and rescheduling a message Azure Service Bus schedules natively, by the sequence
/// number <c>ScheduleMessageAsync</c> answers with. Shared by the inline sender and the batched sender protocol
/// </summary>
internal static class AzureServiceBusScheduledCancellation
{
    /// <summary>
    /// Schedule through <c>ScheduleMessageAsync</c> and bind the sequence number to the envelope, in this process
    /// and in the message store when it keeps handles
    /// </summary>
    public static async Task ScheduleAsync(ServiceBusSender sender, NativeScheduledMessages registry,
        ISupportNativeScheduledCancellation canceller, Envelope envelope, ServiceBusMessage message,
        CancellationToken token)
    {
        var sequenceNumber = await sender.ScheduleMessageAsync(message, message.ScheduledEnqueueTime, token);
        await registry.BindAsync(envelope, sequenceNumber, canceller, token);
    }

    public static async Task<bool> TryCancelAsync(ServiceBusSender sender, NativeScheduledMessage message,
        ILogger logger, CancellationToken token)
    {
        if (!TryReadSequenceNumber(message.NativeHandle, out var sequenceNumber)) return false;

        try
        {
            await sender.CancelScheduledMessageAsync(sequenceNumber, token);
            return true;
        }
        catch (ServiceBusException e) when (e.Reason == ServiceBusFailureReason.MessageNotFound)
        {
            // Already enqueued for delivery, or cancelled before
            logger.LogDebug(e,
                "Scheduled message {EnvelopeId} (sequence number {SequenceNumber}) is no longer scheduled in Azure Service Bus",
                message.EnvelopeId, sequenceNumber);
            return false;
        }
    }

    /// <summary>
    /// Azure Service Bus can't move a scheduled message, so the copy is scheduled for the new time FIRST, and the
    /// original is cancelled only once Azure Service Bus has the copy. Cancelling first would lose the message
    /// whenever scheduling the copy failed. If the original turns out to be too late, the copy is cancelled again, so
    /// the worst case is a message delivered twice (a failure cancelling the copy), never a lost one
    /// </summary>
    public static async Task<NativeRescheduleResult> TryRescheduleAsync(ServiceBusSender sender,
        IOutgoingMapper<ServiceBusMessage> mapper, NativeScheduledMessage message, Envelope envelope,
        DateTimeOffset newExecutionTime, ILogger logger, CancellationToken token)
    {
        if (!TryReadSequenceNumber(message.NativeHandle, out var original)) return NativeRescheduleResult.NotRescheduled;

        var copy = new ServiceBusMessage();
        mapper.MapEnvelopeToOutgoing(envelope, copy);

        // GH-5767's rule for a copy: a MessageId of its own, so an entity with duplicate detection doesn't silently
        // drop it as a repeat of the original, and the envelope id beside it for the receiving side
        copy.ApplicationProperties[AzureServiceBusRequeue.EnvelopeIdKey] = envelope.Id.ToString();
        copy.MessageId = Guid.NewGuid().ToString();

        var replacement = await sender.ScheduleMessageAsync(copy, newExecutionTime, token);

        try
        {
            await sender.CancelScheduledMessageAsync(original, token);
        }
        catch (ServiceBusException e) when (e.Reason == ServiceBusFailureReason.MessageNotFound)
        {
            logger.LogDebug(e,
                "Scheduled message {EnvelopeId} (sequence number {SequenceNumber}) is no longer scheduled in Azure Service Bus, so it is not rescheduled",
                message.EnvelopeId, original);

            await takeBackAsync(sender, envelope, replacement, logger, token);
            return NativeRescheduleResult.TooLate;
        }
        catch (Exception)
        {
            // Whether the original was cancelled is unknown, so the copy goes too rather than risk two deliveries
            await takeBackAsync(sender, envelope, replacement, logger, token);
            throw;
        }

        return NativeRescheduleResult.Rescheduled(replacement);
    }

    private static async Task takeBackAsync(ServiceBusSender sender, Envelope envelope, long replacement,
        ILogger logger, CancellationToken token)
    {
        try
        {
            await sender.CancelScheduledMessageAsync(replacement, token);
        }
        catch (Exception e)
        {
            logger.LogError(e,
                "Unable to cancel the rescheduled copy of message {EnvelopeId} (sequence number {SequenceNumber}) after the original could not be cancelled. The message may be delivered twice",
                envelope.Id, replacement);
        }
    }

    /// <summary>
    /// The sequence number as Azure Service Bus answered it, or as the message store gives it back
    /// </summary>
    public static bool TryReadSequenceNumber(object? handle, out long sequenceNumber)
    {
        switch (handle)
        {
            case long number:
                sequenceNumber = number;
                return true;

            case string text when long.TryParse(text, NumberStyles.Integer, CultureInfo.InvariantCulture,
                out var parsed):
                sequenceNumber = parsed;
                return true;

            default:
                sequenceNumber = default;
                return false;
        }
    }
}
