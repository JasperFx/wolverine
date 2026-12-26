using Wolverine;
using Wolverine.Persistence.Durability;
using Wolverine.Persistence.Durability.ScheduledMessageManagement;
using Wolverine.Runtime.Serialization;
using Wolverine.Transports;

namespace JsonFileMessageStore;

#region sample_json_file_outbox

public partial class JsonFileMessageStore : IMessageOutbox
{
    // Called BEFORE the message goes to the broker. The owner is this node, which is about to send it
    public Task StoreOutgoingAsync(Envelope envelope, int ownerId) => StoreOutgoingAsync([envelope], ownerId);

    public Task StoreOutgoingAsync(IReadOnlyList<Envelope> envelopes, int ownerId)
    {
        return StoreEnvelopesAsync([], envelopes, ownerId);
    }

    // Everything a handler published, in one transaction. The default implementation needs one per direction
    public async Task StoreEnvelopesAsync(IReadOnlyList<Envelope> incoming, IReadOnlyList<Envelope> outgoing,
        int outgoingOwnerId)
    {
        await _database.TransactAsync(data =>
        {
            insertIncoming(data, incoming);

            deleteOutgoing(data, outgoing);
            data.Outgoing.AddRange(outgoing.Select(x => toOutgoingRow(x, outgoingOwnerId)));
        });

        // Only once it is really committed
        foreach (var envelope in incoming) envelope.WasPersistedInInbox = true;
        foreach (var envelope in outgoing) envelope.WasPersistedInOutbox = true;
    }

    // The broker has it
    public Task DeleteOutgoingAsync(Envelope envelope) => DeleteOutgoingAsync([envelope]);

    public Task DeleteOutgoingAsync(Envelope[] envelopes)
    {
        return _database.TransactAsync(data => deleteOutgoing(data, envelopes));
    }

    private static void deleteOutgoing(StoredData data, IReadOnlyList<Envelope> envelopes)
    {
        var ids = envelopes.Select(x => x.Id).ToHashSet();
        data.Outgoing.RemoveAll(x => ids.Contains(x.EnvelopeId));
    }

    // Recovery again: messages nobody is sending
    public Task<IReadOnlyList<Envelope>> LoadOutgoingAsync(Uri destination)
    {
        return _database.ReadAsync<IReadOnlyList<Envelope>>(data => data.Outgoing
            .Where(x => x.OwnerId == TransportConstants.AnyNode && x.Destination == destination)
            .Take(_options.Durability.RecoveryBatchSize)
            .Select(x => x.ToEnvelope())
            .ToArray());
    }

    // Forget the expired ones, and claim the rest for a node or release them to any node
    public Task DiscardAndReassignOutgoingAsync(Envelope[] discards, Envelope[] reassigned, int nodeId)
    {
        return _database.TransactAsync(data =>
        {
            deleteOutgoing(data, discards);

            var ids = reassigned.Select(x => x.Id).ToHashSet();
            foreach (var row in data.Outgoing.Where(x => ids.Contains(x.EnvelopeId)))
            {
                // Releasing always works, but a claim must not take a message from another node that already has it
                if (nodeId == TransportConstants.AnyNode || row.OwnerId == TransportConstants.AnyNode)
                {
                    row.OwnerId = nodeId;
                }
            }
        });
    }
}

#endregion

#region sample_json_file_outbox_scheduled_messages

// Optional, but it makes the recovery safe with several nodes: with it, Wolverine reads back which rows it really got,
// and does not send what another node claimed a moment earlier. It also makes it possible to cancel a scheduled message
// that is still waiting for its broker. All of it is conditional on the owner of the row
public partial class JsonFileMessageStore : IOutboxScheduledMessages
{
    public Task<IReadOnlyList<Envelope>> LoadClaimedOutgoingAsync(Envelope[] claimed, int ownerId)
    {
        var ids = claimed.Select(x => x.Id).ToHashSet();

        return _database.ReadAsync<IReadOnlyList<Envelope>>(data => data.Outgoing
            .Where(x => ids.Contains(x.EnvelopeId) && x.OwnerId == ownerId)
            .Select(x => x.ToEnvelope())
            .ToArray());
    }

    // Wolverine matches the rest of the query against the envelopes
    public Task<IReadOnlyList<Envelope>> LoadOutgoingForScheduledChangesAsync(ScheduledMessageQuery query,
        CancellationToken token)
    {
        return _database.ReadAsync<IReadOnlyList<Envelope>>(data => data.Outgoing
            .Where(x => query.MessageIds.Length == 0 || query.MessageIds.Contains(x.EnvelopeId))
            .Select(x => x.ToEnvelope())
            .ToArray(), token);
    }

    public Task<bool> TryDeleteOutgoingAsync(Guid envelopeId, int ownerId, CancellationToken token)
    {
        return _database.TransactAsync(
            data => data.Outgoing.RemoveAll(x => x.EnvelopeId == envelopeId && x.OwnerId == ownerId) > 0, token);
    }

    public Task<bool> TryReplaceOutgoingAsync(Envelope envelope, int ownerId, CancellationToken token)
    {
        return _database.TransactAsync(data =>
        {
            var row = data.Outgoing.FirstOrDefault(x => x.EnvelopeId == envelope.Id && x.OwnerId == ownerId);
            if (row == null) return false;

            row.Body = EnvelopeSerializer.Serialize(envelope);
            return true;
        }, token);
    }
}

#endregion
