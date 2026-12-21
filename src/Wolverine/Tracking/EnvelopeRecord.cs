using System.Diagnostics;
using JasperFx.Core.Reflection;
using Wolverine.Transports;

namespace Wolverine.Tracking;

public class EnvelopeRecord
{
    private static long _sequence;

    public EnvelopeRecord(MessageEventType eventType, Envelope? envelope, long sessionTime, Exception? exception)
    {
        Sequence = Interlocked.Increment(ref _sequence);
        Envelope = envelope;
        SessionTime = sessionTime;
        Exception = exception;
        MessageEventType = eventType;
        AttemptNumber = envelope?.Attempts ?? 0;
        // GH-6673: read now, so only the records made after the handler stopped carry it
        StoppedBecause = envelope?.StoppedBecause;

        // GH-6821: the application's clock the runtime stamped on the envelope.
        // wall clock: only for an envelope the runtime never touched
        WasScheduled = envelope?.IsScheduledForLater(envelope.Clock?.GetUtcNow() ?? DateTimeOffset.UtcNow) ?? false;

        var activity = Activity.Current;
        if (activity != null)
        {
            RootId = activity.RootId;
            ParentId = activity.ParentId;
            ActivityId = activity.Id;
        }
    }
    
    public bool WasScheduled { get; set; }

    // GH-5664. When a scheduled envelope is due on the session's clock, worked out as it is recorded: the in-memory
    // scheduler clears the envelope's ScheduledTime as soon as it takes the envelope
    internal DateTimeOffset? DueAt { get; set; }

    // GH-6347. The envelope's error policy rescheduled it for a retry the session would have timed out waiting for. The
    // replay keeps its AttemptNumber, so the retries it has left still apply
    internal bool IsScheduledRetry { get; init; }

    public object? Message => Envelope?.Message;

    /// <summary>
    ///     If available, the open telemetry activity id when
    /// </summary>
    public string? ActivityId { get; init; }

    public string? ParentId { get; init; }
    public string? RootId { get; init; }

    public Envelope? Envelope { get; private set; }

    /// <summary>
    ///     A timestamp of the milliseconds since the tracked session was started before this event
    /// </summary>
    public long SessionTime { get; }

    /// <summary>
    ///     Globally monotonic ordinal assigned when this record was created. GH-3825: SessionTime is
    ///     only millisecond resolution, so every record from one receive batch lands on the same value
    ///     and sorting by it degenerates to the (unordered) enumeration of the envelope cache. This is
    ///     the tiebreaker that makes AllRecordsInOrder() actually report activity in the order it
    ///     happened.
    /// </summary>
    public long Sequence { get; }

    public Exception? Exception { get; }
    public MessageEventType MessageEventType { get; private set; }

    public int AttemptNumber { get; }

    /// <summary>
    /// GH-6673. Why the envelope's handler stopped before it ran -- a required entity it loads was not found -- when it
    /// had stopped by the time this record was made. A MessageSucceeded record that carries one was a stop, not a run
    /// </summary>
    internal string? StoppedBecause { get; }

    public bool IsComplete { get; internal set; }
    public string? ServiceName { get; set; }
    public Guid UniqueNodeId { get; set; }

    public override string ToString()
    {
        var prefix = $"{ServiceName} ({UniqueNodeId}) @{SessionTime}ms: ";
        var message = $"{Message?.GetType().FullNameInCode()} ({Envelope!.Id})";

        switch (MessageEventType)
        {
            case MessageEventType.Sent:
                return $"{prefix}Sent {message} to {Envelope.Destination}";
            
            case MessageEventType.Scheduled:
                return
                    $"{prefix}Scheduled {message} to {Envelope.Destination} at {Envelope.ScheduledTime?.ToString("O")}";

            case MessageEventType.Received:
                return $"{prefix}Received {message} at {Envelope.Destination}";

            case MessageEventType.ExecutionStarted:
                return $"{prefix}Started execution of {message}";

            case MessageEventType.ExecutionFinished:
                return $"{prefix}Finished execution of {message}";

            case MessageEventType.MessageFailed:
                return $"{prefix}{message} was marked as failed!";

            case MessageEventType.MessageSucceeded:
                return $"{prefix}{message} was marked as successful.";

            case MessageEventType.NoHandlers:
                return $"{prefix}{message} had no known handlers and was discarded";

            case MessageEventType.NoRoutes:
                return $"{prefix}Attempted to publish {message}, but there were no subscribers";

            case MessageEventType.MovedToErrorQueue:
                return $"{prefix}{message} was moved to the dead letter queue";

            case MessageEventType.AutoFaultPublished:
                return $"{prefix}Auto-published Fault for {message}";
        }

        var icon = IsComplete ? "+" : "-";
        return
            $"{icon} Service: {ServiceName}, Id: {Envelope.Id}, {nameof(SessionTime)}: {SessionTime}, {nameof(MessageEventType)}: {MessageEventType}, MessageType: {Envelope.MessageType} at node #{UniqueNodeId}";
    }

    internal void TryUseInnerFromScheduledEnvelope()
    {
        if (Envelope!.MessageType == TransportConstants.ScheduledEnvelope)
        {
            MessageEventType = MessageEventType.Scheduled;
            Envelope = (Envelope)Envelope.Message!;
        }
    }
}