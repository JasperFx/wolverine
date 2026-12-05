namespace Wolverine.Persistence.Durability.ScheduledMessageManagement;

/// <summary>
/// GH-6187. What cancelling or rescheduling scheduled messages did. A message is either changed, too late, or
/// not cancellable, and never half changed: Wolverine only touches a message that is still waiting for its time
/// </summary>
public sealed record ScheduledMessageChangeResult
{
    public static ScheduledMessageChangeResult None { get; } = new();

    /// <summary>
    /// How many waiting scheduled messages were cancelled. They will not run
    /// </summary>
    public int Cancelled { get; init; }

    /// <summary>
    /// How many waiting scheduled messages were moved to the new execution time
    /// </summary>
    public int Rescheduled { get; init; }

    /// <summary>
    /// How many matching messages were already due, or already handed off for execution, so they were left alone and
    /// may still run. When you name messages by id, an id Wolverine no longer has waiting counts here too, including
    /// a message that has already run
    /// </summary>
    public int TooLate { get; init; }

    /// <summary>
    /// How many matching messages were scheduled natively in a message broker (Azure Service Bus, Amazon SQS and the
    /// like) that Wolverine cannot cancel or reschedule there. They will still be delivered at their scheduled time
    /// </summary>
    public int NotCancellable { get; init; }

    /// <summary>
    /// Did this change any scheduled message at all?
    /// </summary>
    public bool AnyChanged => Cancelled > 0 || Rescheduled > 0;

    public static ScheduledMessageChangeResult operator +(ScheduledMessageChangeResult left,
        ScheduledMessageChangeResult right)
    {
        return new ScheduledMessageChangeResult
        {
            Cancelled = left.Cancelled + right.Cancelled,
            Rescheduled = left.Rescheduled + right.Rescheduled,
            TooLate = left.TooLate + right.TooLate,
            NotCancellable = left.NotCancellable + right.NotCancellable
        };
    }

    public override string ToString()
    {
        return
            $"Cancelled: {Cancelled}, Rescheduled: {Rescheduled}, TooLate: {TooLate}, NotCancellable: {NotCancellable}";
    }
}
