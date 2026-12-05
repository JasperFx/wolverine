using Wolverine.Persistence.Durability.ScheduledMessageManagement;
using Wolverine.Transports;

namespace Wolverine.Runtime.Scheduled;

/// <summary>
/// GH-6187. What a <see cref="ScheduledMessageQuery"/> can match on for a scheduled message Wolverine holds in
/// memory. A scheduled send to an endpoint without native scheduling is wrapped in an envelope of its own, so the
/// facts are the real message's, and either envelope id matches
/// </summary>
internal readonly record struct ScheduledMessageFacts(
    Guid Id,
    Guid? InnerId,
    string? MessageType,
    DateTimeOffset? ExecutionTime,
    string? GroupId,
    string? TenantId,
    string? SagaId,
    Uri? Destination)
{
    public static ScheduledMessageFacts For(Envelope envelope, DateTimeOffset? executionTime)
    {
        if (envelope.MessageType == TransportConstants.ScheduledEnvelope && envelope.Message is Envelope inner)
        {
            return new ScheduledMessageFacts(envelope.Id, inner.Id, inner.MessageType, executionTime,
                inner.GroupId ?? envelope.GroupId, inner.TenantId ?? envelope.TenantId, inner.SagaId,
                inner.Destination);
        }

        return new ScheduledMessageFacts(envelope.Id, null, envelope.MessageType, executionTime, envelope.GroupId,
            envelope.TenantId, envelope.SagaId, envelope.Destination);
    }

    public bool Matches(ScheduledMessageQuery query)
    {
        if (query.MessageIds.Length > 0 && !query.MessageIds.Contains(Id) &&
            !(InnerId.HasValue && query.MessageIds.Contains(InnerId.Value)))
        {
            return false;
        }

        if (query.MessageType != null && !string.Equals(query.MessageType, MessageType, StringComparison.Ordinal))
        {
            return false;
        }

        if (query.GroupId != null && !string.Equals(query.GroupId, GroupId, StringComparison.Ordinal)) return false;

        if (!string.IsNullOrEmpty(query.TenantId) &&
            !string.Equals(query.TenantId, TenantId, StringComparison.Ordinal))
        {
            return false;
        }

        if (!string.IsNullOrEmpty(query.SagaId) && !string.Equals(query.SagaId, SagaId, StringComparison.Ordinal))
        {
            return false;
        }

        if (query.ExecutionTimeFrom.HasValue && (ExecutionTime == null || ExecutionTime < query.ExecutionTimeFrom))
        {
            return false;
        }

        if (query.ExecutionTimeTo.HasValue && (ExecutionTime == null || ExecutionTime > query.ExecutionTimeTo))
        {
            return false;
        }

        return true;
    }

    public ScheduledMessageSummary ToSummary(DateTimeOffset sentAt, int attempts)
    {
        return new ScheduledMessageSummary
        {
            Id = Id,
            MessageType = MessageType,
            ScheduledTime = ExecutionTime,
            Destination = Destination?.ToString(),
            SentAt = sentAt,
            Attempts = attempts,
            GroupId = GroupId,
            TenantId = TenantId,
            SagaId = SagaId
        };
    }
}
