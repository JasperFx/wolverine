using System.Collections.Concurrent;
using Microsoft.Extensions.Logging;

namespace Wolverine.Runtime.Agents;

public partial class NodeAgentController
{
    // Starts and stops that did not return within the time limit and are still out. Such a start has thrown nothing, so
    // _failedStarts knows nothing about it, and without this the node would neither say so nor ever let go of the agent.
    private readonly ConcurrentDictionary<Uri, OverdueWork> _overdueStarts = new();
    private readonly ConcurrentDictionary<Uri, OverdueWork> _overdueStops = new();

    /// <param name="StartedAt">When the start or stop began</param>
    /// <param name="CountsFrom">
    ///     From when it counts against <see cref="DurabilitySettings.MaxAgentStartFailuresBeforeRelease" />. Moves up when
    ///     there was no node to release the agent to.
    /// </param>
    internal sealed record OverdueWork(DateTimeOffset StartedAt, DateTimeOffset CountsFrom);

    /// <summary>
    ///     Wait for the start or stop of one agent, but no longer than
    ///     <see cref="DurabilitySettings.AgentProgressStallTimeout" />, after which the leader has given up on it as well.
    ///     Batches run one at a time and the health check restarts agents inline, so without a limit one agent that never
    ///     answers holds up every later start and stop on this node.
    ///
    ///     <para>The work itself is left alone. It may only be slow, and then it finishes as it always did: a start registers
    ///     its agent, or reverts when a stop came in the meantime (GH-5747). Until then the same work is refused instead of
    ///     done a second time next to it.</para>
    /// </summary>
    private async Task withinTimeLimitAsync(Uri agentUri, ConcurrentDictionary<Uri, OverdueWork> overdue, string action,
        Func<Task> work)
    {
        if (overdue.TryGetValue(agentUri, out var earlier))
        {
            throw new TimeoutException(
                $"The {action} of agent {agentUri} that began at {earlier.StartedAt:u} has still not returned");
        }

        var startedAt = TimeProvider.GetUtcNow();
        var limit = _runtime.Options.Durability.AgentWorkTimeLimit;
        var task = work();

        try
        {
            await task.WaitAsync(limit, TimeProvider);
            return;
        }
        catch (TimeoutException)
        {
            // Its own timeout, or it returned at the last moment
            if (task.IsCompleted)
            {
                await task;
                return;
            }
        }

        overdue[agentUri] = new OverdueWork(startedAt, startedAt);
        _ = forgetOnceReturnedAsync(agentUri, overdue, action, task, startedAt);

        throw new TimeoutException(
            $"The {action} of agent {agentUri} has not returned after {limit}. It is left running, and the other agents of this node go on without it");
    }

    private async Task forgetOnceReturnedAsync(Uri agentUri, ConcurrentDictionary<Uri, OverdueWork> overdue, string action,
        Task task, DateTimeOffset startedAt)
    {
        try
        {
#pragma warning disable VSTHRD003 // Started by withinTimeLimitAsync, and nothing else waits for it any more
            await task;
#pragma warning restore VSTHRD003
            _logger.LogInformation("The {Action} of agent {AgentUri} on node {NodeNumber} returned after all, after {Elapsed}",
                action, agentUri, _runtime.Options.Durability.AssignedNodeNumber, TimeProvider.GetUtcNow() - startedAt);
        }
        catch (Exception e)
        {
            _logger.LogWarning(e, "The {Action} of agent {AgentUri} on node {NodeNumber} failed after {Elapsed}",
                action, agentUri, _runtime.Options.Durability.AssignedNodeNumber, TimeProvider.GetUtcNow() - startedAt);
        }
        finally
        {
            overdue.TryRemove(agentUri, out _);
        }
    }

    // A start that is out for as long as the failed starts that this node allows an agent could have taken
    private IEnumerable<ReleaseCandidate> overdueStartsToRelease(int startBudget)
    {
        var allowed = _runtime.Options.Durability.AgentWorkTimeLimit * startBudget;
        var now = TimeProvider.GetUtcNow();

        return _overdueStarts
            .Where(x => now - x.Value.CountsFrom >= allowed && !_releasedAgents.ContainsKey(x.Key))
            .Select(x => new ReleaseCandidate(x.Key, null,
                new TimeoutException($"The start that began at {x.Value.StartedAt:u} has still not returned")));
    }

    private void refundOverdueStart(Uri agentUri)
    {
        if (_overdueStarts.TryGetValue(agentUri, out var start))
        {
            // Not when it returned in the meantime
            _overdueStarts.TryUpdate(agentUri, start with { CountsFrom = TimeProvider.GetUtcNow() }, start);
        }
    }
}
