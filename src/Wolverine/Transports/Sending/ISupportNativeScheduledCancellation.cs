namespace Wolverine.Transports.Sending;

/// <summary>
/// GH-6187 / GH-3475. Implemented by a sender (or the sender protocol behind a batched sender) whose broker can
/// cancel a message it scheduled natively, such as Azure Service Bus with the sequence number it hands back for a
/// scheduled message. Without it, a message a broker scheduled natively is reported as
/// not cancellable when you cancel or reschedule scheduled messages
/// </summary>
public interface ISupportNativeScheduledCancellation
{
    /// <summary>
    /// Cancel a message this sender scheduled natively. Answer false when the broker no longer has it waiting, or
    /// when the message has not reached the broker yet and so has no <see cref="NativeScheduledMessage.NativeHandle"/>
    /// </summary>
    Task<bool> TryCancelScheduledAsync(NativeScheduledMessage message, CancellationToken token);

    /// <summary>
    /// GH-3475. Move a message this sender scheduled natively to <paramref name="newExecutionTime"/>. A broker that
    /// cannot move a scheduled message schedules <paramref name="envelope"/> (a copy of the original, already carrying
    /// the new time) again and cancels the original, and answers the new handle. Answer
    /// <see cref="NativeRescheduleStatus.TooLate"/> when the original can no longer be cancelled, and never leave the
    /// copy scheduled in that case. The default can't reschedule
    /// </summary>
    Task<NativeRescheduleResult> TryRescheduleScheduledAsync(NativeScheduledMessage message, Envelope envelope,
        DateTimeOffset newExecutionTime, CancellationToken token)
    {
        return Task.FromResult(NativeRescheduleResult.NotRescheduled);
    }
}

/// <summary>
/// GH-3475. What rescheduling a natively scheduled message did
/// </summary>
public enum NativeRescheduleStatus
{
    /// <summary>
    /// The message will be delivered at the new time instead, under <see cref="NativeRescheduleResult.NewHandle"/>
    /// </summary>
    Rescheduled,

    /// <summary>
    /// The broker no longer had the message waiting, so nothing was changed
    /// </summary>
    TooLate,

    /// <summary>
    /// Nothing was changed: this sender can't reschedule the message
    /// </summary>
    NotRescheduled
}

/// <summary>
/// GH-3475. The outcome of <see cref="ISupportNativeScheduledCancellation.TryRescheduleScheduledAsync"/>
/// </summary>
public readonly record struct NativeRescheduleResult(NativeRescheduleStatus Status, object? NewHandle = null)
{
    public static NativeRescheduleResult NotRescheduled { get; } = new(NativeRescheduleStatus.NotRescheduled);
    public static NativeRescheduleResult TooLate { get; } = new(NativeRescheduleStatus.TooLate);

    public static NativeRescheduleResult Rescheduled(object newHandle)
    {
        return new NativeRescheduleResult(NativeRescheduleStatus.Rescheduled, newHandle);
    }
}

/// <summary>
/// GH-6187. A message Wolverine handed to a message broker to deliver at a later time, remembered by this process
/// so that cancelling or rescheduling scheduled messages can say what happened to it. GH-3475: with a transport that
/// can cancel natively scheduled messages, it is also kept in the main message store once the broker has it
/// </summary>
public sealed class NativeScheduledMessage
{
    private object? _nativeHandle;

    public NativeScheduledMessage(Guid envelopeId, Uri destination, DateTimeOffset scheduledTime)
    {
        EnvelopeId = envelopeId;
        Destination = destination;
        ScheduledTime = scheduledTime;
    }

    public Guid EnvelopeId { get; }
    public Uri Destination { get; }
    public DateTimeOffset ScheduledTime { get; }
    public string? MessageType { get; init; }
    public string? GroupId { get; init; }
    public string? TenantId { get; init; }
    public string? SagaId { get; init; }

    /// <summary>
    /// GH-3475. The sender that actually scheduled the message, bound together with <see cref="NativeHandle"/>. With
    /// a broker per tenant the endpoint's own sender is only a router, and only the tenant's sender can cancel. Null
    /// for a message read back from the message store: the destination and <see cref="TenantId"/> find the sender
    /// </summary>
    public ISupportNativeScheduledCancellation? Canceller { get; set; }

    /// <summary>
    /// GH-3475. The envelope as it was scheduled, serialized, so that it can be scheduled again for a new time. Set
    /// together with <see cref="NativeHandle"/>, and kept with it in the message store
    /// </summary>
    public byte[]? SerializedEnvelope { get; set; }

    /// <summary>
    /// The broker's own handle on the scheduled message, such as the sequence number Azure Service Bus answers with.
    /// A transport that supports native cancellation sets it once the message has actually been sent. Null until
    /// then, and always null for a transport that cannot cancel. Read back from the message store it is the handle's
    /// invariant string form, so a transport has to accept that too
    /// </summary>
    public object? NativeHandle
    {
        get => Volatile.Read(ref _nativeHandle);
        set => Volatile.Write(ref _nativeHandle, value);
    }
}
