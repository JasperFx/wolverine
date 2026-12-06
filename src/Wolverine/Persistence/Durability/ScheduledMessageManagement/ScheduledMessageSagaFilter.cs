using Wolverine.Runtime.Serialization;
using Wolverine.Transports;

namespace Wolverine.Persistence.Durability.ScheduledMessageManagement;

/// <summary>
/// The <see cref="ScheduledMessageQuery.SagaId"/> and <see cref="ScheduledMessageQuery.TenantId"/> filters,
/// shared by the message stores. No store has a saga id or tenant id column on its scheduled messages, so the
/// filter reads every scheduled message matching the rest of the query and applies those ids and the paging
/// in memory.
/// </summary>
public static class ScheduledMessageSagaFilter
{
    /// <summary>
    /// Does this query name a saga or tenant id, which the stores can only apply in memory? Or, GH-6191, a message
    /// type, which a scheduled send held for an endpoint without native scheduling carries only in its stored body?
    /// </summary>
    public static bool AppliesTo(ScheduledMessageQuery query)
    {
        return !string.IsNullOrEmpty(query.SagaId) || !string.IsNullOrEmpty(query.TenantId) ||
               matchesWrappedMessageType(query);
    }

    // GH-6191. A scheduled send held for an endpoint without native scheduling is stored as a wrapper whose message
    // type column is "scheduled-envelope"; the real message type is only in its body
    private static bool matchesWrappedMessageType(ScheduledMessageQuery query)
    {
        return query is { MatchStoredMessageTypeOnly: false, MessageType: not null } &&
               query.MessageType != TransportConstants.ScheduledEnvelope;
    }

    /// <summary>
    /// GH-6191. Does the query need the in-memory filter only because it names a message type, which a scheduled send
    /// held as a wrapper carries only in its stored body? A relational store then changes the rows of that stored
    /// message type in one statement (<see cref="ByStoredMessageType"/>), and the matching wrappers by id
    /// (<see cref="ResolveWrappedAsync"/>), rather than turning every match into an id.
    /// </summary>
    public static bool MatchesWrappedMessageTypeOnly(ScheduledMessageQuery query)
    {
        return matchesWrappedMessageType(query) && string.IsNullOrEmpty(query.SagaId) &&
               string.IsNullOrEmpty(query.TenantId);
    }

    /// <summary>
    /// GH-6191. The same query, matching its message type against the stored message type column alone
    /// </summary>
    public static ScheduledMessageQuery ByStoredMessageType(ScheduledMessageQuery query)
    {
        var copy = withoutSagaOrPaging(query);
        copy.SagaId = query.SagaId;
        copy.TenantId = query.TenantId;
        copy.PageNumber = query.PageNumber;
        copy.PageSize = query.PageSize;
        return copy;
    }

    /// <summary>
    /// GH-6191. The scheduled sends held as wrappers whose real message type is the query's, as a query by their
    /// ids, or null when there are none (an empty id list would mean "no id filter" to the stores)
    /// </summary>
    public static async Task<ScheduledMessageQuery?> ResolveWrappedAsync(IScheduledMessages store,
        ScheduledMessageQuery query, CancellationToken token)
    {
        if (!matchesWrappedMessageType(query)) return null;

        var wrapperQuery = withoutSagaOrPaging(query);
        wrapperQuery.MessageType = TransportConstants.ScheduledEnvelope;
        var wrappers = await store.QueryAsync(wrapperQuery, token);

        var ids = wrappers.Messages
            .Where(x => x.MessageType == query.MessageType)
            .Where(x => string.IsNullOrEmpty(query.SagaId) || x.SagaId == query.SagaId)
            .Where(x => string.IsNullOrEmpty(query.TenantId) || x.TenantId == query.TenantId)
            .Select(x => x.Id)
            .ToArray();

        return ids.Length == 0
            ? null
            : new ScheduledMessageQuery { MessageIds = ids, MatchStoredMessageTypeOnly = true, PageSize = 0 };
    }

    /// <summary>
    /// Fill in the tenant and saga ids a summary carries from its stored envelope body, and GH-6191, the real
    /// message type of a scheduled send held as a wrapper
    /// </summary>
    public static void ReadEnvelopeIdentity(this ScheduledMessageSummary summary, byte[]? body)
    {
        var (tenantId, sagaId, wrappedMessageType) = EnvelopeSerializer.TryReadStoredIdentity(body);
        summary.TenantId = tenantId;
        summary.SagaId = sagaId;
        if (wrappedMessageType != null)
        {
            summary.MessageType = wrappedMessageType;
        }
    }

    /// <summary>
    /// GH-6191. Report the scheduled sends a store counted under the wrapper's "scheduled-envelope" message type by
    /// their real message types, read from the stored bodies.
    /// </summary>
    public static async Task<IReadOnlyList<ScheduledMessageCount>> CountWrappedByMessageTypeAsync(
        IScheduledMessages store, IReadOnlyList<ScheduledMessageCount> counts, CancellationToken token)
    {
        var wrapped = counts.FirstOrDefault(x => x.MessageType == TransportConstants.ScheduledEnvelope);
        if (wrapped == null) return counts;

        var wrappers = await store.QueryAsync(new ScheduledMessageQuery
        {
            MessageType = TransportConstants.ScheduledEnvelope,
            MatchStoredMessageTypeOnly = true,
            PageSize = 0
        }, token);

        var byType = counts.Where(x => x != wrapped).ToDictionary(x => x.MessageType, x => x.Count);
        foreach (var message in wrappers.Messages)
        {
            var type = message.MessageType ?? TransportConstants.ScheduledEnvelope;
            byType[type] = byType.GetValueOrDefault(type) + 1;
        }

        return byType.Select(x => wrapped with { MessageType = x.Key, Count = x.Value }).ToList();
    }

    /// <summary>
    /// Answer a query that names a saga id: read the unpaged matches of everything else in the query,
    /// keep the saga's messages, then page those
    /// </summary>
    public static async Task<ScheduledMessageResults> QueryAsync(IScheduledMessages store,
        ScheduledMessageQuery query, CancellationToken token)
    {
        if (query.PageNumber <= 0) query.PageNumber = 1;

        var unpaged = await store.QueryAsync(withoutSagaOrPaging(query), token);
        var candidates = unpaged.Messages.ToList();

        if (matchesWrappedMessageType(query))
        {
            // GH-6191: the scheduled sends held as wrappers, kept when their real message type matches
            var wrapperQuery = withoutSagaOrPaging(query);
            wrapperQuery.MessageType = TransportConstants.ScheduledEnvelope;
            var wrappers = await store.QueryAsync(wrapperQuery, token);

            candidates.AddRange(wrappers.Messages.Where(x => x.MessageType == query.MessageType));
            candidates = candidates.OrderBy(x => x.ScheduledTime).ToList();
        }

        var matching = candidates
            .Where(x => string.IsNullOrEmpty(query.SagaId) || x.SagaId == query.SagaId)
            .Where(x => string.IsNullOrEmpty(query.TenantId) || x.TenantId == query.TenantId)
            .ToList();

        var messages = query.PageSize > 0
            ? matching.Skip((query.PageNumber - 1) * query.PageSize).Take(query.PageSize).ToList()
            : matching;

        return new ScheduledMessageResults
        {
            PageNumber = query.PageNumber,
            TotalCount = matching.Count,
            DatabaseUri = unpaged.DatabaseUri,
            Messages = messages
        };
    }

    /// <summary>
    /// Turn a cancellation that names a saga id into one by the ids of the saga's matching messages,
    /// or null when the saga has nothing scheduled that matches. An empty id list would mean "no id
    /// filter" to the stores, so a null must not fall through to a cancel.
    /// </summary>
    public static async Task<ScheduledMessageQuery?> ResolveCancellationAsync(IScheduledMessages store,
        ScheduledMessageQuery query, CancellationToken token)
    {
        var matched = await QueryAsync(store, new ScheduledMessageQuery
        {
            MessageType = query.MessageType,
            ExecutionTimeFrom = query.ExecutionTimeFrom,
            ExecutionTimeTo = query.ExecutionTimeTo,
            MessageIds = query.MessageIds,
            SagaId = query.SagaId,
            GroupId = query.GroupId,
            TenantId = query.TenantId,
            PageSize = 0
        }, token);

        if (matched.Messages.Count == 0) return null;

        return new ScheduledMessageQuery { MessageIds = matched.Messages.Select(x => x.Id).ToArray() };
    }

    /// <summary>
    /// GH-5167. Move every scheduled message matching the query to a new execution time, one envelope id at a
    /// time. The fallback for stores that cannot do it in one statement. Only messages still scheduled move: one
    /// already handed off for execution may still run.
    /// </summary>
    public static async Task RescheduleEachAsync(IScheduledMessages store, ScheduledMessageQuery query,
        DateTimeOffset newExecutionTime, CancellationToken token)
    {
        AssertHasCriteria(query);

        var matched = await store.QueryAsync(new ScheduledMessageQuery
        {
            MessageType = query.MessageType,
            ExecutionTimeFrom = query.ExecutionTimeFrom,
            ExecutionTimeTo = query.ExecutionTimeTo,
            MessageIds = query.MessageIds,
            SagaId = query.SagaId,
            GroupId = query.GroupId,
            TenantId = query.TenantId,
            PageSize = 0
        }, token);

        foreach (var message in matched.Messages)
        {
            await store.RescheduleAsync(message.Id, newExecutionTime, token);
        }
    }

    /// <summary>
    /// A reschedule by query has to name what it moves, so that an empty query cannot move every scheduled
    /// message in the database to the same time
    /// </summary>
    public static void AssertHasCriteria(ScheduledMessageQuery query)
    {
        if (!query.HasCriteria)
        {
            throw new ArgumentException(
                "Rescheduling by query requires at least one filter, such as GroupId, MessageIds, MessageType, SagaId, TenantId or an execution time window",
                nameof(query));
        }
    }

    private static ScheduledMessageQuery withoutSagaOrPaging(ScheduledMessageQuery query)
    {
        return new ScheduledMessageQuery
        {
            MessageType = query.MessageType,
            ExecutionTimeFrom = query.ExecutionTimeFrom,
            ExecutionTimeTo = query.ExecutionTimeTo,
            MessageIds = query.MessageIds,
            GroupId = query.GroupId,
            QueryId = query.QueryId,
            MatchStoredMessageTypeOnly = true,
            PageNumber = 1,
            PageSize = 0
        };
    }
}
