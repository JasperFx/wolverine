using System.Collections.Concurrent;
using JasperFx.Events.Daemon;
using Microsoft.Extensions.Logging;

namespace Wolverine.Runtime.Agents;

public partial class NodeAgentController
{
    // Shards of this node that their store refuses to start (IEventSubscriptionAgent.StartRefusal), with what was last
    // reported and when the start was last tried. The agent itself is in Agents like any other and keeps its assignment
    // row, so the leader has nothing to place again.
    private readonly ConcurrentDictionary<Uri, RefusedStart> _refusedStarts = new();

    private sealed record RefusedStart(ShardStartFailureReason Reason, string Message, DateTimeOffset LastTriedAt);

    /// <summary>
    ///     Say that the store refuses to start a shard, once for each refusal and once more when its reason or message
    ///     changes, such as an unfinished rebuild that was abandoned. A Warning, because nothing is broken: the shard
    ///     waits for somebody to act on its projection.
    /// </summary>
    private async Task reportRefusedStartAsync(Uri agentUri, ShardStartException refusal)
    {
        var isKnown = _refusedStarts.TryGetValue(agentUri, out var reported)
                      && reported.Reason == refusal.Reason && reported.Message == refusal.Message;

        _refusedStarts[agentUri] = new RefusedStart(refusal.Reason, refusal.Message, TimeProvider.GetUtcNow());

        if (isKnown)
        {
            return;
        }

        _logger.LogWarning(
            "Agent {AgentUri} is assigned to node {NodeNumber}, but its store refuses to start the shard: {Reason}. The agent stays on this node, which tries again every {Period}. {Message} {WhatEndsIt}",
            agentUri, _runtime.Options.Durability.AssignedNodeNumber, refusal.Reason,
            _runtime.Options.Durability.CheckAssignmentPeriod, refusal.Message,
            ShardStartRefusals.WhatEndsIt(refusal.Reason));

        try
        {
            await _observer.AgentStartFailed(agentUri, refusal.Reason, refusal);
        }
        catch (Exception e)
        {
            _logger.LogError(e, "Error notifying observers that the store refuses to start agent {AgentUri}", agentUri);
        }
    }

    /// <summary>
    ///     The other half of <see cref="reportRefusedStartAsync" />: a shard that was refused is running after all. Does
    ///     nothing for any other agent.
    /// </summary>
    private async Task reportRefusalIsOverAsync(Uri agentUri)
    {
        if (!_refusedStarts.TryRemove(agentUri, out _))
        {
            return;
        }

        _logger.LogInformation("Agent {AgentUri} on node {NodeNumber} is running now that its store no longer refuses the shard",
            agentUri, _runtime.Options.Durability.AssignedNodeNumber);

        try
        {
            await _observer.AgentStarted(agentUri);
        }
        catch (Exception e)
        {
            _logger.LogError(e, "Error notifying observers that agent {AgentUri} started", agentUri);
        }
    }

    /// <summary>
    ///     Ask the store again for the shards it refused, each at most once every
    ///     <see cref="DurabilitySettings.CheckAssignmentPeriod" />. That is how a node learns that a rebuild was resumed
    ///     or finished, which may have happened on another node. A shard that is still refused costs the daemon's read of
    ///     the stored rebuild and nothing else: no log line, no node record and no change of assignment.
    /// </summary>
    private async Task retryRefusedStartsAsync(List<(Uri Uri, IEventSubscriptionAgent Agent)> refused, long sweepSequence)
    {
        var cutoff = TimeProvider.GetUtcNow().Subtract(_runtime.Options.Durability.CheckAssignmentPeriod);
        var due = refused.Where(x => !_refusedStarts.TryGetValue(x.Uri, out var last) || last.LastTriedAt <= cutoff)
            .ToArray();

        // With tenant partitioned events, one rebuild can leave a refused shard for every tenant
        var options = new ParallelOptions
        {
            MaxDegreeOfParallelism = Math.Max(1, _runtime.Options.Durability.MaxAgentStartParallelism)
        };

        await Parallel.ForEachAsync(due, options, async (entry, _) =>
        {
            // A stop that landed since the sweep took its snapshot wins
            if (isRevokedSince(entry.Uri, sweepSequence))
            {
                return;
            }

            try
            {
                await withinTimeLimitAsync(entry.Uri, _overdueStarts, "start",
                    () => retryRefusedStartAsync(entry.Uri, entry.Agent));
            }
            catch (Exception e)
            {
                _logger.LogError(e, "Error starting agent {AgentUri}, whose shard its store refused before", entry.Uri);
            }
        });
    }

    private async Task retryRefusedStartAsync(Uri agentUri, IEventSubscriptionAgent agent)
    {
        try
        {
            await agent.RetryRefusedStartAsync(_cancellation.Token);
        }
        catch (Exception) when (!isRegistered(agentUri, agent))
        {
            // Stopped here while the start was out, so its failure is of no interest
            return;
        }
        catch (ShardStartException e) when (e.IsTransient)
        {
            // Most likely the rebuild it waits for, running on this node right now. Still waiting.
            _logger.LogDebug(e, "The shard of agent {AgentUri} cannot start yet", agentUri);
            if (agent.StartRefusal is { } waiting) await reportRefusedStartAsync(agentUri, waiting);
            return;
        }
        catch (Exception e)
        {
            // Not refused any more, but failing. From here on it is an agent that does not start, like any other: counted,
            // started again by the reconciliation sweep, and released to a peer when it keeps failing.
            _refusedStarts.TryRemove(agentUri, out _);
            await evictForRestartAsync(agentUri, agent);
            _startingAgents.TryRemove(agentUri, out _);
            _failedStarts.AddOrUpdate(agentUri, _ => new FailedStartRecord(1, e), (_, existing) => existing.Next(e));
            throw new AgentStartingException(agentUri, _runtime.Options.UniqueNodeId, e);
        }

        // Stopped here while the start was out. The agent has undone the start itself.
        if (!isRegistered(agentUri, agent))
        {
            return;
        }

        if (agent.StartRefusal is { } refusal)
        {
            await reportRefusedStartAsync(agentUri, refusal);
        }
        else
        {
            await reportRefusalIsOverAsync(agentUri);
        }
    }

    private bool isRegistered(Uri agentUri, IAgent agent)
        => Agents.TryGetValue(agentUri, out var registered) && ReferenceEquals(registered, agent);
}
