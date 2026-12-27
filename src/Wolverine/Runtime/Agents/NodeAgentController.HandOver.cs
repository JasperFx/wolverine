using System.Collections.Concurrent;
using JasperFx.Core;
using Microsoft.Extensions.Logging;

namespace Wolverine.Runtime.Agents;

public partial class NodeAgentController
{
    /// <summary>
    ///     GH-6925. How many groups at a time a leaving node hands over to one destination. Each one is paused for its
    ///     own stop, one control message and its own start, and most of that is waiting. A few at a time keep a node with
    ///     a hundred databases within its shutdown window, and the rest keep running until their turn.
    /// </summary>
    internal const int HandOversPerDestination = 4;

    // GH-6925: the agents this node is handing over right now, or has handed over, and to which node. Asked again, it
    // sends an agent to that same node only: one that never confirmed may still be starting it, and a start elsewhere
    // would be a second copy
    private readonly ConcurrentDictionary<Uri, Guid> _handedOver = new();

    // GH-6925: groups between the first stop and the answer to their start. The shutdown waits for these
    private int _groupsInHandOver;

    // GH-6925: raised when the time to hand over is up; what has not been stopped by then stays here
    private volatile bool _handOverClosed;

    // GH-6925: how many times this node found its row deleted by its peers. A hand-over that began before the last of
    // those ends: the leader placed this node's agents afresh when it took the node for gone, quite possibly on another
    // node than the one the hand-over goes to, and starting them there as well would run them twice. What another node
    // took over is stopped here by the reconciliation (settleAgentsOwnedByOthersAsync), and what nobody took is claimed
    // again and handed over anew.
    private int _ejections;

    private void noteEjection() => Interlocked.Increment(ref _ejections);

    /// <summary>
    ///     GH-6925. Leaving node side of <see cref="HandOver" />: stop a group of agents here, start it on
    ///     <paramref name="destination" />, and go on to the next. Returns the agents the destination reported started.
    /// </summary>
    internal async Task<Uri[]> HandOverAsync(NodeDestination destination, Uri[][] groups, CancellationToken token)
    {
        var acceptedAt = CurrentCommandSequence;
        var ejections = Volatile.Read(ref _ejections);
        var started = new ConcurrentBag<Uri>();

        // Nothing stops here before the destination has shown that it answers
        if (!await answersAsync(destination, groups))
        {
            _logger.LogWarning(
                "Node {NodeNumber} is leaving, but node {Destination} does not answer, so no agents are handed over to it. The leader will place them again",
                _runtime.Options.Durability.AssignedNodeNumber, destination.NodeId);
            return [];
        }

        var refused = false;
        var options = new ParallelOptions
            { MaxDegreeOfParallelism = HandOversPerDestination, CancellationToken = token };

        await Parallel.ForEachAsync(groups, options, async (group, _) =>
        {
            if (Volatile.Read(ref refused)) return;

            // Counted before the check, so whoever closes the hand-over either sees this group or stops it here
            Interlocked.Increment(ref _groupsInHandOver);
            try
            {
                if (_handOverClosed) return;

                // Ends the groups after it as well, so it is said once or so, not once per group
                if (endedByEjection(ejections, destination))
                {
                    Volatile.Write(ref refused, true);
                    return;
                }

                var (sent, confirmed) = await handOverGroupAsync(destination, group, acceptedAt, ejections, token);
                foreach (var uri in confirmed) started.Add(uri);

                // A destination that starts nothing of what it was sent gets nothing more
                if (sent > 0 && confirmed.Length == 0) Volatile.Write(ref refused, true);
            }
            finally
            {
                Interlocked.Decrement(ref _groupsInHandOver);
            }
        });

        return started.ToArray();
    }

    private async Task<bool> answersAsync(NodeDestination destination, Uri[][] groups)
    {
        try
        {
            var report = await _runtime.Agents.InvokeAsync<AgentPresenceReport>(destination,
                new QueryAgentPresence([groups[0][0]]), 10.Seconds());
            return report != null;
        }
        catch (Exception e)
        {
            _logger.LogDebug(e, "Node {Destination} did not answer", destination.NodeId);
            return false;
        }
    }

    private bool endedByEjection(int ejections, NodeDestination destination)
    {
        if (Volatile.Read(ref _ejections) == ejections) return false;

        _logger.LogWarning(
            "Node {NodeNumber} was taken for gone by its peers while it was handing agents over to node {Destination}, so that hand-over ends. What another node took over in the meantime is stopped here",
            _runtime.Options.Durability.AssignedNodeNumber, destination.NodeId);
        return true;
    }

    private async Task<(int Sent, Uri[] Confirmed)> handOverGroupAsync(NodeDestination destination, Uri[] group,
        long acceptedAt, int ejections, CancellationToken token)
    {
        var claimed = group.Where(uri => _handedOver.GetOrAdd(uri, destination.NodeId) == destination.NodeId).ToArray();
        var stopped = new ConcurrentBag<Uri>();

        await Parallel.ForEachAsync(claimed,
            new ParallelOptions
            {
                MaxDegreeOfParallelism = Math.Max(1, _runtime.Options.Durability.MaxAgentStopParallelism),
                CancellationToken = token
            },
            async (uri, _) =>
            {
                // A start that was under way when this node began to leave runs to its end first. It was revoked then,
                // so it reverts itself once it returns, and the destination starts it. One given up on (GH-6929) is not
                // waited for at all: it may never return, and the time to hand over is the whole node's
                while (_startingAgents.ContainsKey(uri) && !_overdueStarts.ContainsKey(uri) && !_handOverClosed)
                {
                    await Task.Delay(50.Milliseconds(), token);
                }

                if (_startingAgents.ContainsKey(uri)) return;

                // Only a copy that still runs here. One the reconciliation stopped, because another node took it over
                // while this one was taken for gone, must not be started a second time elsewhere
                if (!Agents.ContainsKey(uri) || Volatile.Read(ref _ejections) != ejections) return;

                // Stopped here on purpose, a pause for instance, after the leader decided on this hand-over
                if (isRevokedSince(uri, acceptedAt)) return;

                try
                {
                    await StopAgentAsync(uri);
                    stopped.Add(uri);
                }
                catch (Exception e)
                {
                    _logger.LogError(e, "Agent {AgentUri} did not stop, so it is not handed over", uri);
                }
            });

        var ready = stopped.ToArray();
        foreach (var uri in claimed.Except(ready)) _handedOver.TryRemove(uri, out _);
        if (ready.Length == 0) return (0, []);

        try
        {
            var response = await _runtime.Agents.InvokeAsync<AgentsStarted>(destination, new StartAgents(ready),
                AgentBatchTimeouts.ReplyWindowFor(ready.Length));
            return (ready.Length, response?.AgentUris ?? []);
        }
        catch (Exception e) when (e is not OperationCanceledException || !token.IsCancellationRequested)
        {
            // The destination may still be starting them. The leader decides from what it sees running
            _logger.LogWarning(e, "Node {Destination} did not confirm the start of {Count} agents handed over to it",
                destination.NodeId, ready.Length);
            return (ready.Length, []);
        }
    }
}
