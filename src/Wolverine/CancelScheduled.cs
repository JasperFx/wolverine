using Microsoft.Extensions.Logging;
using Wolverine.Persistence.Durability.ScheduledMessageManagement;
using Wolverine.Runtime;

namespace Wolverine;

/// <summary>
/// GH-6187. A side effect, returned from a message handler or an HTTP endpoint, that cancels scheduled messages that
/// are still waiting for their time. When the handler runs in a transaction (Marten, EF Core, or any other
/// transactional middleware) the cancellation happens once that transaction commits, along with the outgoing
/// messages; otherwise right after the handler. It uses <see cref="IMessageBus.CancelScheduledAsync" />, so it
/// reaches the same stores and the handler's tenant
/// </summary>
public sealed class CancelScheduled : ISideEffect
{
    public CancelScheduled(ScheduledMessageQuery query)
    {
        ArgumentNullException.ThrowIfNull(query);
        ScheduledMessageSagaFilter.AssertHasCriteria(query);
        Query = query;
    }

    /// <summary>
    /// What gets cancelled
    /// </summary>
    public ScheduledMessageQuery Query { get; }

    /// <summary>
    /// Cancel every waiting message scheduled with this <see cref="DeliveryOptions.GroupId" />
    /// </summary>
    public static CancelScheduled ForGroup(string groupId)
    {
        ArgumentException.ThrowIfNullOrEmpty(groupId);
        return new CancelScheduled(new ScheduledMessageQuery { GroupId = groupId });
    }

    /// <summary>
    /// Cancel these scheduled messages by envelope id
    /// </summary>
    public static CancelScheduled ForMessages(params Guid[] envelopeIds)
    {
        return new CancelScheduled(new ScheduledMessageQuery { MessageIds = envelopeIds });
    }

    /// <summary>
    /// Cancel every waiting message matching the query
    /// </summary>
    public static CancelScheduled Matching(ScheduledMessageQuery query) => new(query);

    public Task ExecuteAsync(IMessageContext context)
    {
        return ScheduledMessageSideEffects.ApplyAsync(context,
            token => context.CancelScheduledAsync(Query, token), "cancel");
    }
}

/// <summary>
/// GH-6187. A side effect, returned from a message handler or an HTTP endpoint, that moves scheduled messages that
/// are still waiting for their time to a new execution time. Applied after the handler's transaction commits when
/// it has one, otherwise right after the handler
/// </summary>
public sealed class RescheduleScheduled : ISideEffect
{
    public RescheduleScheduled(ScheduledMessageQuery query, DateTimeOffset newExecutionTime)
    {
        ArgumentNullException.ThrowIfNull(query);
        ScheduledMessageSagaFilter.AssertHasCriteria(query);
        Query = query;
        NewExecutionTime = newExecutionTime;
    }

    /// <summary>
    /// What gets moved
    /// </summary>
    public ScheduledMessageQuery Query { get; }

    /// <summary>
    /// When the messages should run instead
    /// </summary>
    public DateTimeOffset NewExecutionTime { get; }

    /// <summary>
    /// Move every waiting message scheduled with this <see cref="DeliveryOptions.GroupId" />
    /// </summary>
    public static RescheduleScheduled ForGroup(string groupId, DateTimeOffset newExecutionTime)
    {
        ArgumentException.ThrowIfNullOrEmpty(groupId);
        return new RescheduleScheduled(new ScheduledMessageQuery { GroupId = groupId }, newExecutionTime);
    }

    /// <summary>
    /// Move these scheduled messages by envelope id
    /// </summary>
    public static RescheduleScheduled ForMessages(DateTimeOffset newExecutionTime, params Guid[] envelopeIds)
    {
        return new RescheduleScheduled(new ScheduledMessageQuery { MessageIds = envelopeIds }, newExecutionTime);
    }

    /// <summary>
    /// Move every waiting message matching the query
    /// </summary>
    public static RescheduleScheduled Matching(ScheduledMessageQuery query, DateTimeOffset newExecutionTime) =>
        new(query, newExecutionTime);

    public Task ExecuteAsync(IMessageContext context)
    {
        return ScheduledMessageSideEffects.ApplyAsync(context,
            token => context.RescheduleScheduledAsync(Query, NewExecutionTime, token), "reschedule");
    }
}

internal static class ScheduledMessageSideEffects
{
    public static async Task ApplyAsync(IMessageContext context,
        Func<CancellationToken, Task<ScheduledMessageChangeResult>> change, string action)
    {
        if (context is MessageContext messageContext)
        {
            if (messageContext.IsInExternalTransaction)
            {
                messageContext.ApplyScheduledChangeAfterCommit(async token =>
                    log(messageContext, action, await change(token).ConfigureAwait(false)));
                return;
            }

            log(messageContext, action, await change(messageContext.Runtime.Cancellation).ConfigureAwait(false));
            return;
        }

        await change(CancellationToken.None).ConfigureAwait(false);
    }

    private static void log(MessageContext context, string action, ScheduledMessageChangeResult result)
    {
        context.Runtime.Logger.LogDebug("Scheduled message {Action} side effect for {MessageType}: {Result}", action,
            context.Envelope?.MessageType, result);
    }
}
