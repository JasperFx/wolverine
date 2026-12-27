using Wolverine;
using Wolverine.Persistence.Durability;
using Wolverine.Runtime.Agents;
using Wolverine.Runtime.Serialization;
using Wolverine.Transports;

namespace JsonFileMessageStore;

#region sample_json_file_stored_data

/// <summary>
/// Everything a message store has to remember. In a relational database each of these is a table
/// </summary>
public class StoredData
{
    // The messages
    public List<IncomingRow> Incoming { get; set; } = [];
    public List<OutgoingRow> Outgoing { get; set; } = [];
    public List<DeadLetterRow> DeadLetters { get; set; } = [];

    // The cluster
    public int LastNodeNumber { get; set; }
    public List<WolverineNode> Nodes { get; set; } = [];
    public Dictionary<string, Guid> Assignments { get; set; } = [];
    public List<AgentRestriction> Restrictions { get; set; } = [];
    public List<NodeRecord> Records { get; set; } = [];
    public LeaderLease? Leader { get; set; }

    // Listeners registered at run time
    public List<Uri> Listeners { get; set; } = [];
}

public record LeaderLease(Guid NodeId, DateTimeOffset Expires);

/// <summary>
/// The durable inbox. A row is Incoming (to be handled as soon as possible), Scheduled (to be handled at ExecutionTime)
/// or Handled (kept for a while, to recognize a message that is delivered twice)
/// </summary>
public class IncomingRow
{
    public string Key { get; set; } = "";
    public Guid EnvelopeId { get; set; }
    public EnvelopeStatus Status { get; set; }

    // The number of the node that is working on the message, or 0 (TransportConstants.AnyNode) when nobody is
    public int OwnerId { get; set; }

    public DateTimeOffset? ExecutionTime { get; set; }
    public int Attempts { get; set; }
    public string? MessageType { get; set; }
    public string? GroupId { get; set; }

    // The address of the listener that received the message
    public Uri? ReceivedAt { get; set; }

    // Only for Handled rows: when to delete it
    public DateTimeOffset? KeepUntil { get; set; }

    // The whole envelope, headers and all, in Wolverine's own binary format
    public byte[] Body { get; set; } = [];

    public Envelope ToEnvelope()
    {
        var envelope = Body.Length > 0
            ? EnvelopeSerializer.Deserialize(Body)
            : new Envelope { Id = EnvelopeId, MessageType = MessageType, Destination = ReceivedAt, Data = [] };

        // The columns win over the body. They have been updated since
        envelope.Status = Status;
        envelope.OwnerId = OwnerId;
        envelope.Attempts = Attempts;
        envelope.ScheduledTime = ExecutionTime;
        if (KeepUntil.HasValue) envelope.KeepUntil = KeepUntil;

        return envelope;
    }
}

/// <summary>
/// The durable outbox. A row is deleted when its message has been sent
/// </summary>
public class OutgoingRow
{
    public Guid EnvelopeId { get; set; }
    public int OwnerId { get; set; }
    public Uri? Destination { get; set; }
    public DateTimeOffset? DeliverBy { get; set; }
    public byte[] Body { get; set; } = [];

    public Envelope ToEnvelope()
    {
        var envelope = EnvelopeSerializer.Deserialize(Body);
        envelope.OwnerId = OwnerId;
        return envelope;
    }
}

public class DeadLetterRow
{
    public string Key { get; set; } = "";
    public Guid EnvelopeId { get; set; }
    public byte[] Body { get; set; } = [];

    public string ExceptionType { get; set; } = "";
    public string ExceptionMessage { get; set; } = "";
    public string? FailureGroup { get; set; }
    public string? FailureTitle { get; set; }
    public DateTimeOffset FailedAt { get; set; }

    // Set by an operator. The durability agent moves replayable letters back to the inbox
    public bool Replayable { get; set; }
    public DateTimeOffset? ArchivedAt { get; set; }
    public DateTimeOffset ExpirationTime { get; set; }

    public DeadLetterEnvelope ToDeadLetter()
    {
        var envelope = EnvelopeSerializer.Deserialize(Body);

        return new DeadLetterEnvelope(EnvelopeId, envelope.ScheduledTime, envelope, envelope.MessageType ?? "",
            envelope.Destination?.ToString() ?? "", envelope.Source ?? "", ExceptionType, ExceptionMessage,
            envelope.SentAt, Replayable)
        {
            FailureGroup = FailureGroup,
            FailureTitle = FailureTitle,
            FailedAt = FailedAt,
            FirstFailedAt = FailedAt,
            ArchivedAt = ArchivedAt,
            SagaId = envelope.SagaId,
            Tag = DeadLetterQueueConstants.DeadLetterTagOf(envelope)
        };
    }
}

#endregion
