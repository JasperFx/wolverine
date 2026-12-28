using Microsoft.Extensions.Diagnostics.HealthChecks;

namespace Wolverine.Transports;

/// <summary>
/// GH-6331. Whether a listener that may only run on one node at a time holds the lock its database enforces
/// for that, see <see cref="DurabilitySettings.FenceExclusiveDatabaseQueueListeners"/>.
/// </summary>
public enum ListenerFenceStatus
{
    /// <summary>
    /// The listener has no database fence: a competing consumer, a broker listener, or fencing is off.
    /// </summary>
    NotFenced,

    /// <summary>
    /// The listener does not hold the lock yet, usually because another session holds it, and does not poll.
    /// </summary>
    Waiting,

    /// <summary>
    /// The listener holds the lock and polls.
    /// </summary>
    Held,

    /// <summary>
    /// The listener held the lock and lost it, because the connection that held it failed. It does not poll
    /// until it gets the lock back.
    /// </summary>
    Lost
}

/// <summary>
/// GH-6331. A listener that only polls while it holds a lock its database enforces, so a node that is hung or
/// cut off from the leader cannot go on reading an exclusive queue beside the node it was reassigned to.
/// </summary>
public interface IFencedListener
{
    ListenerFenceStatus FenceStatus { get; }

    /// <summary>
    /// Why the listener is not polling, for health checks and monitoring. Null while it holds the lock.
    /// </summary>
    string? FenceDescription { get; }

    /// <summary>
    /// GH-6945. While the listener waits for a lock another session holds, who holds it, as far as the database says:
    /// on PostgreSQL the holding session's <c>application_name</c> (a Wolverine fence names its node there), its
    /// process id and client address. Null when the lock is not held elsewhere, or when the database does not say
    /// (SQL Server, MySQL and Oracle: the holder is unknown).
    /// </summary>
    string? FenceHolder => null;
}

public static class ListenerFenceStatusExtensions
{
    /// <summary>
    /// GH-6945. The "holder" of a fence's health data when the database does not say who holds the lock.
    /// </summary>
    public const string UnknownHolder = "unknown";

    /// <summary>
    /// May this node do the work only the owner of an exclusive listener may do: poll its queue, recover its
    /// inbox, or take global partitioning's local shortcut to its slot?
    /// </summary>
    public static bool AllowsExclusiveWork(this ListenerFenceStatus status)
    {
        return status is ListenerFenceStatus.NotFenced or ListenerFenceStatus.Held;
    }

    /// <summary>
    /// The health of an exclusive listener's database fence, or null when the fence does not stop it polling.
    /// Lost is unhealthy: the connection that held the lock failed. Waiting is degraded: it is expected for a
    /// moment after the listener moves here, and means another session still holds the lock if it persists.
    /// </summary>
    internal static HealthCheckResult? FenceHealth(this IListeningAgent agent, string endpointName)
    {
        var fenced = agent.Listener() as IFencedListener;
        var description = fenced?.FenceDescription;

        // GH-6945: the health data says who holds the lock, so an operator or CritterWatch can act on a frozen owner
        var data = new Dictionary<string, object>
        {
            ["fence"] = agent.FenceStatus.ToString(),
            ["holder"] = fenced?.FenceHolder ?? UnknownHolder
        };

        return agent.FenceStatus switch
        {
            ListenerFenceStatus.Lost => HealthCheckResult.Unhealthy(
                description ?? $"Listener {endpointName} lost its database lock and is not polling", data: data),
            ListenerFenceStatus.Waiting => HealthCheckResult.Degraded(
                description ?? $"Listener {endpointName} is waiting for its database lock and is not polling", data: data),
            _ => null
        };
    }

    /// <summary>
    /// The fence status of a listener made of one listener per database: the least an owner could claim from any
    /// of them. A listener that is not fenced anywhere is <see cref="ListenerFenceStatus.NotFenced"/>.
    /// </summary>
    public static ListenerFenceStatus Combine(IEnumerable<ListenerFenceStatus> statuses)
    {
        var combined = ListenerFenceStatus.NotFenced;
        foreach (var status in statuses)
        {
            if (status == ListenerFenceStatus.Lost) return ListenerFenceStatus.Lost;
            if (status == ListenerFenceStatus.Waiting) combined = ListenerFenceStatus.Waiting;
            else if (status == ListenerFenceStatus.Held && combined == ListenerFenceStatus.NotFenced)
                combined = ListenerFenceStatus.Held;
        }

        return combined;
    }

    private static IListener? Listener(this IListeningAgent agent) => (agent as ListeningAgent)?.Listener;
}
