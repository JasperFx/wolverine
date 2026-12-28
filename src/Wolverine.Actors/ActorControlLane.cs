using Wolverine.Util;

namespace Wolverine.Actors;

/// <summary>GH-6942. What putting a message in an actor's mailbox came to</summary>
internal enum ActorEnqueued
{
    /// <summary>Waiting behind a running message, or held</summary>
    Queued,

    /// <summary>Waiting, and the caller must start the actor's mailbox runner</summary>
    Start,

    /// <summary>The activation was dropped meanwhile: activate the actor again and retry</summary>
    Dropped,

    /// <summary>GH-6939. An ask the paused or parked actor refuses at once</summary>
    Refused,

    /// <summary>GH-6942. The mailbox was full, and the actor type dead-letters or discards what arrives beyond it</summary>
    Overflowed,

    /// <summary>GH-6942 / GH-6943. The mailbox was full under the Park policy: the message is held, and the actor is now parked</summary>
    Parked
}

/// <summary>GH-6942. Whether a message goes in an actor's control lane, and whether it runs while the actor is paused</summary>
internal enum ActorControlLane
{
    None,
    RunsWhilePaused,
    WaitsForResume
}

internal static class ActorControlLanes
{
    private static readonly string Stop = typeof(StopActor).ToMessageTypeName();
    private static readonly string Reminder = typeof(ControlActorReminder).ToMessageTypeName();
    private static readonly string Passivate = typeof(PassivateActor).ToMessageTypeName();

    /// <summary>Only Wolverine's own controls use the lane (decision 5.2): never an application's message, nor an ask</summary>
    public static ActorControlLane Classify(Envelope envelope)
    {
        switch (envelope.Message)
        {
            case StopActor or ControlActorReminder:
                return ActorControlLane.RunsWhilePaused;
            case PassivateActor:
                return ActorControlLane.WaitsForResume;
            case not null:
                return ActorControlLane.None;
        }

        var type = envelope.MessageType;
        if (type == Stop || type == Reminder) return ActorControlLane.RunsWhilePaused;
        return type == Passivate ? ActorControlLane.WaitsForResume : ActorControlLane.None;
    }
}
