using System.Collections.Concurrent;
using Azure.Messaging.EventHubs;
using Wolverine.Transports;

namespace Wolverine.AzureEventHubs.Internal;

internal enum EventHubActivity
{
    /// <summary>
    /// Asking the hub for its partitions, which every balancing pass begins with
    /// </summary>
    ReadHub,

    /// <summary>
    /// Agreeing with the other nodes on who reads what, in the checkpoint store
    /// </summary>
    ShareOwnership,
    Receive,
    SaveCheckpoint,
    Send
}

internal enum EventHubProblemKind
{
    /// <summary>
    /// The hub does not exist. The emulator also reports a missing consumer group this way
    /// </summary>
    Missing,

    /// <summary>
    /// The credentials were refused. With a key for a single hub, a wrong hub name looks the same
    /// </summary>
    Refused,

    /// <summary>
    /// Anything else, which retrying may solve
    /// </summary>
    Failing
}

internal record EventHubProblem(EventHubActivity Activity, string? PartitionId, EventHubProblemKind Kind,
    Exception Exception, DateTimeOffset At)
{
    public static EventHubProblemKind KindOf(Exception exception)
    {
        return exception switch
        {
            EventHubsException { Reason: EventHubsException.FailureReason.ResourceNotFound } => EventHubProblemKind.Missing,
            UnauthorizedAccessException => EventHubProblemKind.Refused,
            _ => EventHubProblemKind.Failing
        };
    }

    public override string ToString()
    {
        var what = Activity switch
        {
            EventHubActivity.ReadHub => "read the event hub",
            EventHubActivity.ShareOwnership => "share its partitions through the checkpoint store",
            EventHubActivity.Receive => $"receive from partition {PartitionId}",
            EventHubActivity.SaveCheckpoint => $"save the checkpoint of partition {PartitionId}",
            _ => "send"
        };

        return $"could not {what}: {Exception.Message}";
    }
}

/// <summary>
/// What is failing right now. Every activity repeats by itself, so a success is what ends a problem, not the passing of
/// time
/// </summary>
internal sealed class EventHubProblems
{
    private readonly ConcurrentDictionary<(EventHubActivity Activity, string? PartitionId), EventHubProblem> _current = new();
    private readonly TimeProvider _clock;

    public EventHubProblems(TimeProvider clock)
    {
        _clock = clock;
    }

    public IReadOnlyCollection<EventHubProblem> Current => _current.Values.ToArray();

    public void Failed(EventHubActivity activity, string? partitionId, Exception exception)
    {
        // The SDK also reports what the processor has recorded already, under a more exact activity
        if (_current.Values.Any(x => ReferenceEquals(x.Exception, exception))) return;

        _current[(activity, partitionId)] = new EventHubProblem(activity, partitionId,
            EventHubProblem.KindOf(exception), exception, _clock.GetUtcNow());
    }

    public void Succeeded(EventHubActivity activity, string? partitionId = null)
    {
        // Called for every batch, when there is almost never anything to remove
        if (!_current.IsEmpty) _current.TryRemove((activity, partitionId), out _);
    }

    /// <summary>
    /// Forgets the problems of partitions that belong to another node now, because nothing here would ever end them
    /// </summary>
    public void KeepOnlyPartitions(IReadOnlySet<string> owned)
    {
        if (_current.IsEmpty) return;

        foreach (var key in _current.Keys)
        {
            if (key.PartitionId != null && !owned.Contains(key.PartitionId)) _current.TryRemove(key, out _);
        }
    }

    /// <summary>
    /// The state of the connection these problems leave. Only the hub counts: the checkpoint store is another service
    /// </summary>
    public TransportConnectionState ConnectionState
    {
        get
        {
            if (_current.IsEmpty) return TransportConnectionState.Connected;

            var state = TransportConnectionState.Connected;
            foreach (var problem in _current.Values)
            {
                if (problem.Activity is EventHubActivity.ShareOwnership or EventHubActivity.SaveCheckpoint) continue;
                if (problem.Kind != EventHubProblemKind.Failing) return TransportConnectionState.Disconnected;
                state = TransportConnectionState.Reconnecting;
            }

            return state;
        }
    }
}
