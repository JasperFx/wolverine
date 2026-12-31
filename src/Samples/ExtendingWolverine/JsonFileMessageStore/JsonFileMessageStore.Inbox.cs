using Wolverine;
using Wolverine.Persistence.Durability;
using Wolverine.Runtime.Serialization;
using Wolverine.Transports;

namespace JsonFileMessageStore;

#region sample_json_file_inbox

public partial class JsonFileMessageStore : IMessageInbox
{
    // A durable listener calls this BEFORE it acknowledges the message to the broker
    public Task StoreIncomingAsync(Envelope envelope) => StoreIncomingAsync([envelope]);

    public Task StoreIncomingAsync(IReadOnlyList<Envelope> envelopes)
    {
        return _database.TransactAsync(data => insertIncoming(data, envelopes));
    }

    private void insertIncoming(StoredData data, IReadOnlyList<Envelope> envelopes)
    {
        // This is where "the broker delivered it twice" is found out. The exception makes Wolverine acknowledge the
        // duplicate and drop it. In a database, let the primary key find it, not a query
        var known = data.Incoming.Select(x => x.Key).ToHashSet();
        var duplicates = envelopes.Where(x => !known.Add(keyFor(x))).ToArray();

        // All or nothing: the caller retries the envelopes that are not duplicates one at a time
        if (duplicates.Length > 0) throw new DuplicateIncomingEnvelopeException(duplicates);

        data.Incoming.AddRange(envelopes.Select(toIncomingRow));
    }

    public Task MarkIncomingEnvelopeAsHandledAsync(Envelope envelope) => MarkIncomingEnvelopeAsHandledAsync([envelope]);

    public Task MarkIncomingEnvelopeAsHandledAsync(IReadOnlyList<Envelope> envelopes)
    {
        return updateIncomingAsync(envelopes, (row, _) =>
        {
            row.Status = EnvelopeStatus.Handled;
            row.OwnerId = TransportConstants.AnyNode;
            row.KeepUntil = keepHandledUntil();
            row.Body = [];
        });
    }

    // A handler failed, and its error policy says to try again later
    public Task ScheduleExecutionAsync(Envelope envelope)
    {
        return updateIncomingAsync([envelope], schedule);
    }

    private static void schedule(IncomingRow row, Envelope envelope)
    {
        row.Status = EnvelopeStatus.Scheduled;
        row.OwnerId = TransportConstants.AnyNode;
        row.ExecutionTime = envelope.ScheduledTime?.ToUniversalTime();
        row.Attempts = envelope.Attempts;
        row.Body = EnvelopeSerializer.Serialize(envelope);
    }

    // The same, for an envelope that may not be in the inbox yet because its listener is not a durable one
    public Task RescheduleExistingEnvelopeForRetryAsync(Envelope envelope)
    {
        envelope.Status = EnvelopeStatus.Scheduled;
        envelope.OwnerId = TransportConstants.AnyNode;

        return _database.TransactAsync(data =>
        {
            var existing = data.Incoming.FirstOrDefault(x => x.Key == keyFor(envelope));
            if (existing == null)
            {
                data.Incoming.Add(toIncomingRow(envelope));
            }
            else if (existing.Status != EnvelopeStatus.Handled)
            {
                schedule(existing, envelope);
            }
        });
    }

    public Task IncrementIncomingEnvelopeAttemptsAsync(Envelope envelope)
    {
        return updateIncomingAsync([envelope], (row, e) => row.Attempts = e.Attempts);
    }

    // Handled is final. Whatever arrives late must not bring a message back to life
    private Task updateIncomingAsync(IReadOnlyList<Envelope> envelopes, Action<IncomingRow, Envelope> change)
    {
        return _database.TransactAsync(data =>
        {
            foreach (var envelope in envelopes)
            {
                var row = data.Incoming.FirstOrDefault(x => x.Key == keyFor(envelope));
                if (row != null && row.Status != EnvelopeStatus.Handled) change(row, envelope);
            }
        });
    }

    public Task DeleteIncomingEnvelopeAsync(Envelope envelope)
    {
        return _database.TransactAsync(data => { data.Incoming.RemoveAll(x => x.Key == keyFor(envelope)); });
    }

    public Task<bool> ExistsAsync(Envelope envelope, CancellationToken cancellation)
    {
        return _database.ReadAsync(data => data.Incoming.Any(x => x.Key == keyFor(envelope)), cancellation);
    }

    public Task<bool> IsHandledAsync(Envelope envelope, CancellationToken cancellation)
    {
        return _database.ReadAsync(data => data.Incoming
            .Any(x => x.Key == keyFor(envelope) && x.Status == EnvelopeStatus.Handled), cancellation);
    }

    // ---- Ownership ----

    // A listener on this node stopped without finishing its work: let any node have it
    public Task ReleaseIncomingAsync(int ownerId, Uri receivedAt)
    {
        return _database.TransactAsync(data =>
        {
            foreach (var row in data.Incoming.Where(x => x.OwnerId == ownerId && x.ReceivedAt == receivedAt))
            {
                row.OwnerId = TransportConstants.AnyNode;
            }
        });
    }

    // Recovery looks for what nobody owns...
    public Task<IReadOnlyList<Envelope>> LoadPageOfGloballyOwnedIncomingAsync(Uri listenerAddress, int limit)
    {
        return _database.ReadAsync<IReadOnlyList<Envelope>>(data => data.Incoming
            .Where(x => isRecoverable(x) && x.ReceivedAt == listenerAddress)
            .Take(limit)
            .Select(x => x.ToEnvelope())
            .ToArray());
    }

    // A node that takes a global partition slot waits while another live node still owns rows at the slot's addresses.
    // There is a default implementation that finds no owner, so the node never waits for the old owner's hand-back
    public Task<IReadOnlyList<int>> FindOwnersOfIncomingAsync(Uri receivedAt, CancellationToken token)
    {
        return _database.ReadAsync<IReadOnlyList<int>>(data => data.Incoming
            .Where(x => x.Status == EnvelopeStatus.Incoming && x.OwnerId != TransportConstants.AnyNode &&
                        x.ReceivedAt == receivedAt)
            .Select(x => x.OwnerId)
            .Distinct()
            .ToArray(), token);
    }

    private static bool isRecoverable(IncomingRow row)
    {
        return row.Status == EnvelopeStatus.Incoming && row.OwnerId == TransportConstants.AnyNode;
    }

    // ...and then claims it. Another node may have been faster, so this returns only what this node really got.
    // There is a default implementation of this method, but it is not atomic. Always write your own
    public Task<IReadOnlyList<Envelope>> TryClaimIncomingAsync(int ownerId, IReadOnlyList<Envelope> incoming)
    {
        return _database.TransactAsync<IReadOnlyList<Envelope>>(data =>
        {
            var keys = incoming.Select(keyFor).ToHashSet();
            var claimed = data.Incoming.Where(x => keys.Contains(x.Key) && isRecoverable(x)).ToArray();

            foreach (var row in claimed) row.OwnerId = ownerId;

            return claimed.Select(x => x.ToEnvelope()).ToArray();
        });
    }

    public Task ReassignIncomingAsync(int ownerId, IReadOnlyList<Envelope> incoming)
    {
        return _database.TransactAsync(data =>
        {
            var keys = incoming.Select(keyFor).ToHashSet();
            foreach (var row in data.Incoming.Where(x => keys.Contains(x.Key) && x.Status == EnvelopeStatus.Incoming))
            {
                row.OwnerId = ownerId;
            }
        });
    }

    // Hands back what this node claimed and could not use, but only what it still owns: another node may have claimed a
    // message since. There is a default implementation of this method too, and it does not check the owner
    public Task ReleaseClaimedIncomingAsync(int ownerId, IReadOnlyList<Envelope> incoming)
    {
        return _database.TransactAsync(data =>
        {
            var keys = incoming.Select(keyFor).ToHashSet();
            foreach (var row in data.Incoming.Where(x => keys.Contains(x.Key) && x.OwnerId == ownerId))
            {
                row.OwnerId = TransportConstants.AnyNode;
            }
        });
    }

    // Gives the messages to another owner, but only those the first owner still owns. Wolverine uses it for the messages
    // still running when a node stops. There is a default implementation of this method too, and it does not check the owner
    public Task ReassignClaimedIncomingAsync(int fromOwnerId, int toOwnerId, IReadOnlyList<Envelope> incoming)
    {
        return _database.TransactAsync(data =>
        {
            var keys = incoming.Select(keyFor).ToHashSet();
            foreach (var row in data.Incoming.Where(x => keys.Contains(x.Key) && x.OwnerId == fromOwnerId))
            {
                row.OwnerId = toOwnerId;
            }
        });
    }
}

#endregion
