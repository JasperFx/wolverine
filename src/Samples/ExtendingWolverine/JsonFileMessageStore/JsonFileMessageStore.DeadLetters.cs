using JasperFx.Core;
using Wolverine;
using Wolverine.Persistence.Durability;
using Wolverine.Persistence.Durability.DeadLetterManagement;
using Wolverine.Runtime.Serialization;

namespace JsonFileMessageStore;

#region sample_json_file_dead_letters

public partial class JsonFileMessageStore : IDeadLetters
{
    // Part of IMessageInbox. Out of the inbox and into the dead letters, in ONE transaction
    public Task MoveToDeadLetterStorageAsync(Envelope envelope, Exception? exception)
    {
        // What makes two failures "the same", as far as reporting goes. Before the envelope is serialized, because this
        // leaves the answer in its headers
        var fingerprint =
            DeadLetterFingerprinting.Apply(_options.Durability.DeadLetterFingerprinter, envelope, exception);

        var row = new DeadLetterRow
        {
            Key = keyFor(envelope),
            EnvelopeId = envelope.Id,
            Body = EnvelopeSerializer.Serialize(envelope),
            ExceptionType = exception.DeadLetterExceptionType() ?? "",
            ExceptionMessage = exception.DeadLetterExceptionMessage() ?? "",
            FailureGroup = fingerprint.Group,
            FailureTitle = fingerprint.Title,
            FailedAt = _clock.GetUtcNow(),
            ExpirationTime = envelope.DeliverBy ??
                             _clock.GetUtcNow().Add(_options.Durability.DeadLetterQueueExpiration)
        };

        return _database.TransactAsync(data =>
        {
            data.Incoming.RemoveAll(x => x.Key == row.Key);
            data.DeadLetters.RemoveAll(x => x.Key == row.Key);
            data.DeadLetters.Add(row);
        });
    }

    // Tells monitoring tools which of the optional parts of IDeadLetters they can count on
    public DeadLetterCapabilities Capabilities => DeadLetterCapabilities.FailureGroups |
                                                  DeadLetterCapabilities.OperationCounts |
                                                  DeadLetterCapabilities.ArchiveAndRestore |
                                                  DeadLetterCapabilities.ExceptionMessageMatching |
                                                  DeadLetterCapabilities.SagaIds |
                                                  DeadLetterCapabilities.Tags;

    // ---- Finding them ----

    // The query object knows how to match most of its own criteria. A real store translates as many of these as it can
    // to its own query language
    private static IEnumerable<(DeadLetterRow Row, DeadLetterEnvelope Letter)> find(StoredData data,
        DeadLetterEnvelopeQuery query, DeadLetterArchiveFilter archived)
    {
        var letters = data.DeadLetters
            .Select(row => (Row: row, Letter: row.ToDeadLetter()))
            .Where(x => query.MatchesHeaders(x.Letter.Envelope) && matchesArchived(x.Row, archived));

        // Ids are used alone. The other criteria only apply without them
        if (query.MessageIds is { Length: > 0 }) return letters.Where(x => query.MessageIds.Contains(x.Row.EnvelopeId));

        return letters
            .Where(x => query.MessageType.IsEmpty() || x.Letter.MessageType == query.MessageType)
            .Where(x => query.ExceptionType.IsEmpty() || x.Letter.ExceptionType == query.ExceptionType)
            .Where(x => query.ReceivedAt.IsEmpty() || x.Letter.ReceivedAt == new Uri(query.ReceivedAt).ToString())
            .Where(x => !query.Replayable.HasValue || x.Letter.Replayable == query.Replayable)
            .Where(x => isWithin(query.Range,
                query.RangeOn == DeadLetterTimeField.FailedAt ? x.Row.FailedAt : x.Letter.SentAt))
            .Where(x => query.MatchesExceptionMessage(x.Letter.ExceptionMessage))
            .Where(x => query.MatchesFailureGroup(x.Letter.FailureGroup, x.Letter.ExceptionType))
            .Where(x => query.MatchesSagaId(x.Letter.SagaId))
            .Where(x => query.MatchesTag(x.Letter.Tag))
            .OrderBy(x => x.Letter.SentAt);
    }

    private static bool matchesArchived(DeadLetterRow row, DeadLetterArchiveFilter archived) => archived switch
    {
        DeadLetterArchiveFilter.Exclude => row.ArchivedAt == null,
        DeadLetterArchiveFilter.Only => row.ArchivedAt != null,
        _ => true
    };

    private static bool isWithin(TimeRange range, DateTimeOffset time)
    {
        return (range.From == null || time >= range.From) && (range.To == null || time <= range.To);
    }

    public Task<DeadLetterEnvelopeResults> QueryAsync(DeadLetterEnvelopeQuery query, CancellationToken token)
    {
        if (query.PageNumber <= 0) query.PageNumber = 1;

        return _database.ReadAsync(data =>
        {
            var matches = find(data, query, query.EffectiveArchiveFilter()).Select(x => x.Letter).ToArray();
            var paged = query.PageSize > 0 && query.MessageIds is not { Length: > 0 };

            return new DeadLetterEnvelopeResults
            {
                PageNumber = query.PageNumber,
                TotalCount = matches.Length,
                DatabaseUri = Uri,
                Envelopes = paged
                    ? matches.Skip((query.PageNumber - 1) * query.PageSize).Take(query.PageSize).ToList()
                    : matches.ToList()
            };
        }, token);
    }

    public Task<DeadLetterEnvelope?> DeadLetterEnvelopeByIdAsync(Guid id, string? tenantId = null)
    {
        return _database.ReadAsync(data => data.DeadLetters.FirstOrDefault(x => x.EnvelopeId == id)?.ToDeadLetter());
    }

    public Task<IReadOnlyList<DeadLetterQueueCount>> SummarizeAllAsync(string serviceName, TimeRange range,
        CancellationToken token)
    {
        var query = new DeadLetterEnvelopeQuery(range);

        return _database.ReadAsync<IReadOnlyList<DeadLetterQueueCount>>(
            data => find(data, query, DeadLetterArchiveFilter.Exclude)
                .GroupBy(x => (x.Letter.ReceivedAt, x.Letter.MessageType, x.Letter.ExceptionType))
                .Select(g => new DeadLetterQueueCount(serviceName,
                    g.Key.ReceivedAt.IsEmpty() ? Uri : new Uri(g.Key.ReceivedAt), g.Key.MessageType,
                    g.Key.ExceptionType, Uri, g.Count()))
                .ToArray(), token);
    }

    // ---- Doing something about them ----

    public Task DiscardAsync(DeadLetterEnvelopeQuery query, CancellationToken token) =>
        DiscardMatchingAsync(query, token);

    public Task ReplayAsync(DeadLetterEnvelopeQuery query, CancellationToken token) =>
        ReplayMatchingAsync(query, token);

    public Task<DeadLetterOperationResult> DiscardMatchingAsync(DeadLetterEnvelopeQuery query, CancellationToken token)
    {
        return changeAsync(query, query.EffectiveArchiveFilter(), (data, row) => data.DeadLetters.Remove(row), token);
    }

    // Only a flag. The durability agent does the rest
    public Task<DeadLetterOperationResult> ReplayMatchingAsync(DeadLetterEnvelopeQuery query, CancellationToken token)
    {
        return changeAsync(query, DeadLetterArchiveFilter.Exclude, (_, row) => row.Replayable = true, token);
    }

    public Task<DeadLetterOperationResult> ArchiveMatchingAsync(DeadLetterEnvelopeQuery query, CancellationToken token)
    {
        return changeAsync(query, DeadLetterArchiveFilter.Exclude, (_, row) =>
        {
            row.ArchivedAt = _clock.GetUtcNow();
            row.Replayable = false;
        }, token);
    }

    public Task<DeadLetterOperationResult> RestoreMatchingAsync(DeadLetterEnvelopeQuery query, CancellationToken token)
    {
        return changeAsync(query, DeadLetterArchiveFilter.Only, (_, row) => row.ArchivedAt = null, token);
    }

    private Task<DeadLetterOperationResult> changeAsync(DeadLetterEnvelopeQuery query,
        DeadLetterArchiveFilter archived, Action<StoredData, DeadLetterRow> change, CancellationToken token)
    {
        return _database.TransactAsync(data =>
        {
            var rows = find(data, query, archived).Select(x => x.Row).ToArray();
            foreach (var row in rows) change(data, row);

            return new DeadLetterOperationResult(rows.Length);
        }, token);
    }

    // The message itself was wrong, and somebody corrected it
    public Task EditAndReplayAsync(Guid envelopeId, byte[] newBody, CancellationToken token)
    {
        return _database.TransactAsync(data =>
        {
            foreach (var row in data.DeadLetters.Where(x => x.EnvelopeId == envelopeId))
            {
                var envelope = EnvelopeSerializer.Deserialize(row.Body);
                envelope.Data = newBody;

                row.Body = EnvelopeSerializer.Serialize(envelope);
                row.Replayable = true;
            }
        }, token);
    }
}

#endregion
