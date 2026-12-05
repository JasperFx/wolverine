namespace Wolverine.Persistence.Durability.ScheduledMessageManagement;

public interface IScheduledMessages
{
    Task<ScheduledMessageResults> QueryAsync(ScheduledMessageQuery query, CancellationToken token);
    Task CancelAsync(ScheduledMessageQuery query, CancellationToken token);
    Task RescheduleAsync(Guid envelopeId, DateTimeOffset newExecutionTime, CancellationToken token);

    /// <summary>
    /// GH-5167. Move every scheduled message matching the query, such as every message scheduled with one
    /// <see cref="ScheduledMessageQuery.GroupId"/>, to a new execution time. The query must name at least one
    /// filter. Only messages still waiting move: a message already handed off for execution may still run.
    /// </summary>
    Task RescheduleAsync(ScheduledMessageQuery query, DateTimeOffset newExecutionTime, CancellationToken token)
    {
        return ScheduledMessageSagaFilter.RescheduleEachAsync(this, query, newExecutionTime, token);
    }
    Task<IReadOnlyList<ScheduledMessageCount>> SummarizeAsync(string serviceName, CancellationToken token);

    /// <summary>
    /// GH-6187. Cancel every scheduled message matching the query that is still waiting for its time, and say what
    /// happened. A matching message due at or before <paramref name="now"/> is left alone and counted as too late,
    /// because Wolverine may already be running it. The query must name at least one filter.
    /// </summary>
    /// <param name="query">What to cancel</param>
    /// <param name="now">The application's clock, <see cref="DurabilitySettings.Clock"/></param>
    /// <param name="token"></param>
    Task<ScheduledMessageChangeResult> TryCancelAsync(ScheduledMessageQuery query, DateTimeOffset now,
        CancellationToken token)
    {
        return ScheduledMessageChanges.CancelEachAsync(this, query, now, token);
    }

    /// <summary>
    /// GH-6187. Move every scheduled message matching the query that is still waiting for its time to
    /// <paramref name="newExecutionTime"/>, and say what happened. A matching message due at or before
    /// <paramref name="now"/> is left alone and counted as too late. The query must name at least one filter.
    /// </summary>
    /// <param name="query">What to reschedule</param>
    /// <param name="newExecutionTime">When the messages should run instead</param>
    /// <param name="now">The application's clock, <see cref="DurabilitySettings.Clock"/></param>
    /// <param name="token"></param>
    Task<ScheduledMessageChangeResult> TryRescheduleAsync(ScheduledMessageQuery query,
        DateTimeOffset newExecutionTime, DateTimeOffset now, CancellationToken token)
    {
        return ScheduledMessageChanges.RescheduleEachAsync(this, query, newExecutionTime, now, token);
    }
}
