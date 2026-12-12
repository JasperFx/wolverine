namespace Wolverine.Actors;

// GH-6284. In core (forwarded from WolverineFx.Actors) so the generated HTTP status endpoint of an actor can report it
// without Wolverine.Http referencing the actor runtime

/// <summary>
///     GH-6259. What an actor is doing in a long-running step, as one serializable snapshot: the progress contract a
///     console such as CritterWatch reads
/// </summary>
public sealed record ActorProgress
{
    public required string ActorUri { get; init; }

    /// <summary>The message type of the step</summary>
    public string? MessageType { get; init; }

    /// <summary>How much has been processed, X of <see cref="Total" /></summary>
    public long Processed { get; init; }

    /// <summary>How much there is to process over the whole run, when known</summary>
    public long? Total { get; init; }

    public long Skipped { get; init; }
    public long Failed { get; init; }

    /// <summary>A name for where the step is, such as a file or a page</summary>
    public string? Step { get; init; }

    public string? Message { get; init; }

    /// <summary>Named counters, separate from the actor's own state</summary>
    public IReadOnlyDictionary<string, long> Counters { get; init; } = new Dictionary<string, long>();

    /// <summary>When progress was last reported, as opposed to when the actor last wrote anything</summary>
    public DateTimeOffset LastProgressAt { get; init; }

    public DateTimeOffset StartedAt { get; init; }

    /// <summary>The attempt of the message running the step, so a late report from an earlier attempt can be dropped</summary>
    public int Attempt { get; init; }

    /// <summary>The node running the step</summary>
    public int NodeNumber { get; init; }

    public ActorProgressTransition Transition { get; init; }

    /// <summary>The failure of a step that failed</summary>
    public string? ExceptionType { get; init; }

    public string? ExceptionMessage { get; init; }

    /// <summary>
    ///     GH-6338. How long the step may go without reporting progress before a reader should suspect it is stuck, as
    ///     the step declared with <c>ActorStep.ExpectProgressWithin</c> or its actor type's default. Null when
    ///     nothing was declared, and a reader falls back to a default of its own
    /// </summary>
    public TimeSpan? ExpectedProgressWithin { get; init; }
}

/// <summary>
///     GH-6259. What happened to a long-running step
/// </summary>
public enum ActorProgressTransition
{
    Started,
    Progressed,
    Completed,
    Failed,

    /// <summary>Cancelled from outside with <c>IActorRegistry.CancelStepAsync()</c>: the step is over</summary>
    Cancelled,

    /// <summary>
    ///     GH-6334. Ended because its token was cancelled by something other than
    ///     <c>IActorRegistry.CancelStepAsync()</c>: the application stopping, or this node giving the actor's slot
    ///     up while the step was still running. GH-6454: the actor runtime never completes an interrupted step's message,
    ///     whether its handler threw or returned quietly, and nothing the message did is committed. The message runs again
    ///     on the slot's next owner without counting an attempt, and the step resumes from its own checkpoints. GH-6452:
    ///     never the execution timeout; a step that runs past an explicit <c>[MessageTimeout]</c> on its handler ends
    ///     <see cref="Failed" /> with a <see cref="TimeoutException" />
    /// </summary>
    Interrupted
}
