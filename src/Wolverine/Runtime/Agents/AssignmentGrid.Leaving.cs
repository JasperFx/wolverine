using JasperFx.Core;

namespace Wolverine.Runtime.Agents;

public partial class AssignmentGrid
{
    /// <summary>
    ///     GH-6925. How many agents that belong to no group go in one step of a hand-over.
    /// </summary>
    internal const int UngroupedHandOverSize = 10;

    /// <summary>
    ///     GH-6925. Mark the agents of <paramref name="scheme" /> on a leaving node that nothing else in the cluster can
    ///     run: the previous release's projection versions, on the last node of that release. They keep running until the
    ///     node stops. <paramref name="known" /> is what the family of this node, the leader, knows.
    /// </summary>
    internal void KeepWhatOnlyLeavingNodesRun(string scheme, IReadOnlyList<Uri> known)
    {
        if (!_nodes.Any(x => x.IsLeaving)) return;

        var staying = _nodes.Where(x => !x.IsLeaving).ToArray();
        HashSet<Uri>? lookup = null;

        foreach (var agent in _agents.Values)
        {
            if (agent.OriginalNode is not { IsLeaving: true } || !agent.Uri.Scheme.EqualsIgnoreCase(scheme)) continue;

            lookup ??= known.ToHashSet();
            agent.StaysOnLeavingNode = !lookup.Contains(agent.Uri) && !staying.Any(x => x.Declares(agent.Uri));
        }
    }

    /// <summary>
    ///     GH-6925. An agent of a leaving node that got no other node keeps running where it is: no node runs its
    ///     workload, or none has capacity. Stopping it would only make its pause longer. Agents that were taken off on
    ///     purpose stay off.
    /// </summary>
    internal void ReturnUnplacedToLeavingNodes()
    {
        foreach (var agent in _agents.Values)
        {
            if (agent.AssignedNode != null || agent.OriginalNode is not { IsLeaving: true } node) continue;
            if (agent.IsPaused || agent.UnplacedReason is Agents.UnplacedReason.Superseded) continue;

            node.Assign(agent);
        }
    }

    /// <summary>
    ///     GH-6925. The steps in which <paramref name="agentUris" /> are handed over: whole groups, and the agents
    ///     without one a few at a time.
    /// </summary>
    internal IEnumerable<Uri[]> HandOverGroupsOf(IEnumerable<Uri> agentUris)
    {
        foreach (var group in agentUris.GroupBy(x => _agents.TryGetValue(x, out var agent) ? agent.Group : null))
        {
            if (group.Key != null)
            {
                yield return group.ToArray();
                continue;
            }

            foreach (var chunk in group.Chunk(UngroupedHandOverSize)) yield return chunk;
        }
    }
}
