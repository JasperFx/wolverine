using JasperFx.Core;
using Wolverine;
using Wolverine.Persistence.Durability.ScheduledMessageManagement;

namespace JsonFileMessageStore;

#region sample_json_file_scheduled_messages

// Looking at, cancelling and moving scheduled messages. Running them is up to the durability agent
public partial class JsonFileMessageStore : IScheduledMessages
{
    // Explicit, because IDeadLetters has a QueryAsync() too
    async Task<ScheduledMessageResults> IScheduledMessages.QueryAsync(ScheduledMessageQuery query,
        CancellationToken token)
    {
        // The saga and tenant are inside the serialized body. This does those in memory for a store that cannot query them,
        // calling back here with the criteria it can
        if (ScheduledMessageSagaFilter.AppliesTo(query))
        {
            return await ScheduledMessageSagaFilter.QueryAsync(this, query, token);
        }

        if (query.PageNumber <= 0) query.PageNumber = 1;

        return await _database.ReadAsync(data =>
        {
            var matches = findScheduled(data, query).OrderBy(x => x.ExecutionTime).ToArray();

            // A page size of 0 means all of them
            var page = query.PageSize > 0
                ? matches.Skip((query.PageNumber - 1) * query.PageSize).Take(query.PageSize)
                : matches;

            return new ScheduledMessageResults
            {
                PageNumber = query.PageNumber,
                TotalCount = matches.Length,
                DatabaseUri = Uri,
                Messages = page.Select(toSummary).ToList()
            };
        }, token);
    }

    private static IEnumerable<IncomingRow> findScheduled(StoredData data, ScheduledMessageQuery query)
    {
        return data.Incoming
            .Where(x => x.Status == EnvelopeStatus.Scheduled)
            .Where(x => query.MessageIds.Length == 0 || query.MessageIds.Contains(x.EnvelopeId))
            .Where(x => query.MessageType.IsEmpty() || x.MessageType == query.MessageType)
            .Where(x => query.GroupId == null || x.GroupId == query.GroupId)
            .Where(x => query.ExecutionTimeFrom == null || x.ExecutionTime >= query.ExecutionTimeFrom)
            .Where(x => query.ExecutionTimeTo == null || x.ExecutionTime <= query.ExecutionTimeTo);
    }

    private static ScheduledMessageSummary toSummary(IncomingRow row)
    {
        var summary = new ScheduledMessageSummary
        {
            Id = row.EnvelopeId,
            MessageType = row.MessageType,
            ScheduledTime = row.ExecutionTime,
            Destination = row.ReceivedAt?.ToString(),
            Attempts = row.Attempts,
            GroupId = row.GroupId
        };

        // The tenant, the saga, and the message type inside a scheduled message to another application
        summary.ReadEnvelopeIdentity(row.Body);
        return summary;
    }

    async Task IScheduledMessages.CancelAsync(ScheduledMessageQuery query, CancellationToken token)
    {
        if (ScheduledMessageSagaFilter.AppliesTo(query))
        {
            var byIds = await ScheduledMessageSagaFilter.ResolveCancellationAsync(this, query, token);
            if (byIds == null) return;
            query = byIds;
        }

        await _database.TransactAsync(data =>
        {
            var cancelled = findScheduled(data, query).ToHashSet();
            data.Incoming.RemoveAll(cancelled.Contains);
        }, token);
    }

    public Task RescheduleAsync(Guid envelopeId, DateTimeOffset newExecutionTime, CancellationToken token)
    {
        return _database.TransactAsync(data =>
        {
            foreach (var row in findScheduled(data, new ScheduledMessageQuery { MessageIds = [envelopeId] }))
            {
                row.ExecutionTime = newExecutionTime.ToUniversalTime();
            }
        }, token);
    }

    async Task<IReadOnlyList<ScheduledMessageCount>> IScheduledMessages.SummarizeAsync(string serviceName,
        CancellationToken token)
    {
        var counts = await _database.ReadAsync(data => data.Incoming
            .Where(x => x.Status == EnvelopeStatus.Scheduled)
            .GroupBy(x => x.MessageType ?? "")
            .Select(g => new ScheduledMessageCount(serviceName, g.Key, Uri, g.Count()))
            .ToArray(), token);

        return await ScheduledMessageSagaFilter.CountWrappedByMessageTypeAsync(this, counts, token);
    }
}

#endregion
