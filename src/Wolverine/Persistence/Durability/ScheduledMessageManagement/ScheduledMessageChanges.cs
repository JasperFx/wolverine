namespace Wolverine.Persistence.Durability.ScheduledMessageManagement;

/// <summary>
/// GH-6187. Shared pieces of cancelling and rescheduling scheduled messages, used by the message stores. The
/// "each" methods are the fallback for a store that cannot do the work in one statement: they read the matches,
/// then change the waiting ones by id
/// </summary>
public static class ScheduledMessageChanges
{
    /// <summary>
    /// Is this scheduled message still waiting for its time at <paramref name="now"/>? A message with no execution
    /// time is never picked up by the scheduler, so it is treated as waiting
    /// </summary>
    public static bool IsWaiting(DateTimeOffset? executionTime, DateTimeOffset now)
    {
        return executionTime == null || executionTime.Value > now;
    }

    /// <summary>
    /// A copy of the query with every filter and no paging, for reading every match
    /// </summary>
    public static ScheduledMessageQuery Unpaged(ScheduledMessageQuery query)
    {
        return new ScheduledMessageQuery
        {
            MessageType = query.MessageType,
            ExecutionTimeFrom = query.ExecutionTimeFrom,
            ExecutionTimeTo = query.ExecutionTimeTo,
            MessageIds = query.MessageIds,
            SagaId = query.SagaId,
            GroupId = query.GroupId,
            TenantId = query.TenantId,
            QueryId = query.QueryId,
            PageNumber = 1,
            PageSize = 0
        };
    }

    /// <summary>
    /// Read every match, cancel the ones still waiting by id, and count the rest as too late
    /// </summary>
    public static async Task<ScheduledMessageChangeResult> CancelEachAsync(IScheduledMessages store,
        ScheduledMessageQuery query, DateTimeOffset now, CancellationToken token)
    {
        ScheduledMessageSagaFilter.AssertHasCriteria(query);

        var matched = await store.QueryAsync(Unpaged(query), token).ConfigureAwait(false);
        var waiting = matched.Messages.Where(x => IsWaiting(x.ScheduledTime, now)).Select(x => x.Id).ToArray();
        var tooLate = matched.Messages.Count - waiting.Length;

        if (waiting.Length > 0)
        {
            await store.CancelAsync(new ScheduledMessageQuery { MessageIds = waiting, PageSize = 0 }, token)
                .ConfigureAwait(false);
        }

        return new ScheduledMessageChangeResult { Cancelled = waiting.Length, TooLate = tooLate };
    }

    /// <summary>
    /// Read every match, move the ones still waiting one id at a time, and count the rest as too late
    /// </summary>
    public static async Task<ScheduledMessageChangeResult> RescheduleEachAsync(IScheduledMessages store,
        ScheduledMessageQuery query, DateTimeOffset newExecutionTime, DateTimeOffset now, CancellationToken token)
    {
        ScheduledMessageSagaFilter.AssertHasCriteria(query);

        var matched = await store.QueryAsync(Unpaged(query), token).ConfigureAwait(false);
        var waiting = matched.Messages.Where(x => IsWaiting(x.ScheduledTime, now)).Select(x => x.Id).ToArray();
        var tooLate = matched.Messages.Count - waiting.Length;

        foreach (var id in waiting)
        {
            await store.RescheduleAsync(id, newExecutionTime, token).ConfigureAwait(false);
        }

        return new ScheduledMessageChangeResult { Rescheduled = waiting.Length, TooLate = tooLate };
    }
}
