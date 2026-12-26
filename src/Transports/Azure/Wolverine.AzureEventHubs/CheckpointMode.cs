namespace Wolverine.AzureEventHubs;

/// <summary>
/// Controls when a listener saves its position in each partition. Whatever the mode, a checkpoint never passes an event
/// that is still queued or running, so a restart handles events again rather than losing them. A save that fails is tried
/// again, also when no more events arrive
/// </summary>
public enum CheckpointMode
{
    /// <summary>
    /// (Default) Save the position of every partition that advanced once per interval
    /// </summary>
    BatchInterval,

    /// <summary>
    /// Save a partition's position after every N events finished on that partition
    /// </summary>
    BatchCount,

    /// <summary>
    /// Save a partition's position each time it advances. The fewest events handled again after a crash, but every one
    /// costs a write to the checkpoint store, which is slow and billed by Blob Storage
    /// </summary>
    PerMessage
}
