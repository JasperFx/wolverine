namespace Wolverine.CosmosDb.Internals;

public static class DocumentTypes
{
    public const string Incoming = "incoming";
    public const string Outgoing = "outgoing";
    public const string DeadLetter = "deadletter";
    public const string Node = "node";
    public const string AgentAssignment = "agent-assignment";
    public const string Lock = "lock";
    public const string NodeRecord = "node-record";
    public const string AgentRestriction = "agent-restriction";
    public const string NodeSequence = "node-sequence";

    // GH-6826: an Eager idempotency check's claim on a message while its handler runs
    public const string IdempotencyClaim = "idempotency-claim";

    // GH-6951: the actor registry and actor reminders, behind opts.UseActors()
    public const string Actor = "actor";
    public const string ActorReminder = "actor-reminder";

    // GH-6946: the recorded layout of each actor topology
    public const string ActorLayout = "actor-layout";

    public const string ContainerName = "wolverine";
    public const string PartitionKeyPath = "/partitionKey";
    public const string PartitionKeyProperty = "partitionKey";

    public const string ControlMessage = "control-message";
    public const string ControlPartitionPrefix = "control-";

    public const string SystemPartition = "system";
    public const string DeadLetterPartition = "deadletter";
}
