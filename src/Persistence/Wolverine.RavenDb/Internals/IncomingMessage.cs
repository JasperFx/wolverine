using Wolverine.Runtime.Serialization;

namespace Wolverine.RavenDb.Internals;

public class IncomingMessage
{
    public IncomingMessage()
    {
    }

    public IncomingMessage(Envelope envelope, RavenDbMessageStore store)
    {
        Id = store.IdentityFor(envelope);
        EnvelopeId = envelope.Id;
        Status = envelope.Status;
        Assign(envelope.OwnerId, store.Clock.GetUtcNow());
        ExecutionTime = envelope.ScheduledTime?.ToUniversalTime();
        Attempts = envelope.Attempts;
        // When storing as Handled, don't persist the body - it's just for idempotency checks
        Body = envelope.Status == EnvelopeStatus.Handled ? [] : EnvelopeSerializer.Serialize(envelope);
        MessageType = envelope.MessageType!;
        ReceivedAt = envelope.Destination;
        GroupId = envelope.StoredGroupId;

        // GH-5036. A document stored already Handled is kept only for idempotency, and a durability pass
        // deletes it once this has passed
        if (envelope.Status == EnvelopeStatus.Handled)
        {
            KeepUntil = (envelope.KeepUntil ?? store.Clock.GetUtcNow().Add(store.KeepAfterMessageHandling))
                .ToUniversalTime();
        }
    }

    public Guid EnvelopeId { get; set; }

    public string Id { get; set; } = null!;
    public EnvelopeStatus Status { get; set; } = EnvelopeStatus.Incoming;
    public int OwnerId { get; set; }
    /// <summary>
    /// When a node last took or kept ownership of this Incoming document, on the RavenDB server's clock. The stale
    /// inbox sweep releases an owned document once this is older than <see cref="DurabilitySettings.InboxStaleTime" />
    /// </summary>
    public DateTimeOffset? LastOwnershipAt { get; set; }

    // The application's clock here is only a placeholder: the first save replaces it with the server's clock
    // (RavenDbMessageStore.StartOwnershipClockOnSave), and every later change of ownership is a patch on that clock
    internal void Assign(int owner, DateTimeOffset now)
    {
        OwnerId = owner;
        LastOwnershipAt = owner != 0 && Status == EnvelopeStatus.Incoming ? now : null;
    }

    public DateTimeOffset? ExecutionTime { get; set; }
    public int Attempts { get; set; }
    public byte[] Body { get; set; } = [];
    public string MessageType { get; set; } = string.Empty;
    public Uri? ReceivedAt { get; set; }
    public DateTimeOffset? KeepUntil { get; set; }

    /// <summary>
    /// GH-5167. The envelope's group id, for scheduled message management to query by
    /// </summary>
    public string? GroupId { get; set; }

    public Envelope Read()
    {
        Envelope envelope;
        if (Body == null || Body.Length == 0)
        {
            // For handled envelopes, body is not stored - create a minimal envelope
            envelope = new Envelope
            {
                Id = EnvelopeId,
                MessageType = MessageType,
                Destination = ReceivedAt,
                Data = []
            };
        }
        else
        {
            envelope = EnvelopeSerializer.Deserialize(Body);
        }

        envelope.Id = EnvelopeId;
        envelope.OwnerId = OwnerId;
        envelope.Status = Status;
        envelope.Attempts = Attempts;
        envelope.ScheduledTime = ExecutionTime;

        // GH-6754 / GH-6755: how long a Handled document is kept, which the admin reads reported as null
        if (KeepUntil.HasValue) envelope.KeepUntil = KeepUntil;

        return envelope;
    }
}