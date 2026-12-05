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
}

/// <summary>
/// GH-6187. A message Wolverine handed to a message broker to deliver at a later time, remembered by this process
/// so that cancelling or rescheduling scheduled messages can say what happened to it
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
    /// a broker per tenant the endpoint's own sender is only a router, and only the tenant's sender can cancel
    /// </summary>
    public ISupportNativeScheduledCancellation? Canceller { get; set; }

    /// <summary>
    /// The broker's own handle on the scheduled message, such as the sequence number Azure Service Bus answers with.
    /// A transport that supports native cancellation sets it once the message has actually been sent. Null until
    /// then, and always null for a transport that cannot cancel
    /// </summary>
    public object? NativeHandle
    {
        get => Volatile.Read(ref _nativeHandle);
        set => Volatile.Write(ref _nativeHandle, value);
    }
}
