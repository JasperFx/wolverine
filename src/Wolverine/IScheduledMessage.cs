using Wolverine.Persistence.Durability.ScheduledMessageManagement;

namespace Wolverine;

/// <summary>
/// GH-3475 / GH-6187. A handle on a message scheduled through
/// <see cref="IMessageBus.ScheduleWithCancellationAsync{T}(T, DateTimeOffset, DeliveryOptions?)" />. It only carries
/// the envelope ids, so you can keep the ids anywhere and cancel through
/// <see cref="IMessageBus.CancelScheduledAsync" /> later just as well
/// </summary>
public interface IScheduledMessage
{
    /// <summary>
    /// The id of every envelope the message was scheduled as, one per destination it was routed to
    /// </summary>
    IReadOnlyList<Guid> EnvelopeIds { get; }

    /// <summary>
    /// When the message was scheduled to run
    /// </summary>
    DateTimeOffset ScheduledTime { get; }

    /// <summary>
    /// The tenant the message was scheduled for, if any
    /// </summary>
    string? TenantId { get; }

    /// <summary>
    /// A query that finds this message, for <see cref="IMessageBus.CancelScheduledAsync" /> and friends
    /// </summary>
    ScheduledMessageQuery ToQuery();

    /// <summary>
    /// Cancel the message if it is still waiting for its time
    /// </summary>
    Task<ScheduledMessageChangeResult> CancelAsync(CancellationToken token = default);

    /// <summary>
    /// Move the message to a new execution time if it is still waiting
    /// </summary>
    Task<ScheduledMessageChangeResult> RescheduleAsync(DateTimeOffset newExecutionTime,
        CancellationToken token = default);
}
