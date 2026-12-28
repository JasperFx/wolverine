using JasperFx.Core;

namespace Wolverine.Runtime.Agents;

public partial class AssignmentGrid
{
    /// <summary>
    ///     GH-7059. Distribute the agents of <paramref name="scheme" /> that match <paramref name="filter" /> evenly over the
    ///     nodes carrying every one of <paramref name="labels" /> (<see cref="DurabilitySettings.NodeLabels" />), and only
    ///     over them. The labels are a hard requirement, like a workload: an agent of the pass on a node without them is
    ///     moved, unless an operator pinned it there, and when no live node carries them nothing of the pass is placed and
    ///     each agent says why (<see cref="UnplacedReason.NoNodeWithLabels" />). With no labels this is
    ///     <see cref="DistributeEvenly(string, Func{Uri, bool})" />.
    /// </summary>
    public void DistributeEvenlyOnNodesWith(string scheme, Func<Uri, bool> filter, IReadOnlyCollection<string> labels)
    {
        if (labels.Count == 0)
        {
            DistributeEvenly(scheme, filter);
            return;
        }

        if (_nodes.Count == 0)
        {
            throw new InvalidOperationException("There are no active nodes");
        }

        var required = labels.Select(NodeAgentController.NormalizeLabel).Distinct().OrderBy(x => x, StringComparer.Ordinal)
            .ToArray();

        foreach (var agent in AvailableAgentsForScheme(scheme, filter))
        {
            agent.RequiredNodeLabels = required;
        }

        // The workload narrows first (GH-5601), then the labels narrow what is left
        withinWorkload(scheme, filter, () =>
        {
            var labelled = pool.Where(x => x.HasLabels(required)).ToList();

            foreach (var agent in AvailableAgentsForScheme(scheme, filter))
            {
                // An operator's pin outranks the topology's labels: detaching it would only have ApplyRestrictions pin it
                // straight back on the next evaluation, a churn loop (GH-4591)
                if (agent.AssignedNode != null && !agent.IsPinned && !labelled.Contains(agent.AssignedNode))
                {
                    agent.Detach();
                }
            }

            if (labelled.Count == 0)
            {
                foreach (var agent in AvailableAgentsForScheme(scheme, filter))
                {
                    if (agent.AssignedNode == null) agent.UnplacedReason = UnplacedReason.NoNodeWithLabels;
                }

                return;
            }

            // A pinned agent left on a node without the labels sits out the pass, which would otherwise count it, or with
            // one labelled node, place it there
            var pinnedElsewhere = AvailableAgentsForScheme(scheme, filter)
                .Where(x => x.IsPinned && x.AssignedNode != null && !labelled.Contains(x.AssignedNode))
                .Select(x => x.Uri)
                .ToHashSet();

            var previous = _pool;
            _pool = labelled;
            try
            {
                distributeEvenly(scheme, pinnedElsewhere.Count == 0 ? filter : uri => filter(uri) && !pinnedElsewhere.Contains(uri));
            }
            finally
            {
                _pool = previous;
            }
        });
    }

    /// <summary>
    ///     GH-7059. Apply the pins that name a node label (<see cref="AgentRestrictions.PinAgentToNodeLabel" />): the agent
    ///     stays where it is when that node carries the label, and otherwise goes to the labelled node running the fewest
    ///     agents. With no live labelled node able to run it, the pin waits: the agent is placed nowhere else
    ///     (<see cref="UnplacedReason.NoNodeWithLabels" />) and the pin is kept, so it applies again as soon as a node with
    ///     the label joins, whatever its node number. A pin to a node number on the same agent wins.
    /// </summary>
    private void applyLabelPins(AgentRestrictions restrictions)
    {
        foreach (var pin in restrictions.LabelPins())
        {
            if (!_agents.TryGetValue(pin.AgentUri, out var agent)) continue;
            if (agent.IsPinned) continue;

            var label = NodeAgentController.NormalizeLabel(pin.Label);
            agent.RequiredNodeLabels = [label];

            var required = RequiredWorkloadFor(agent.Uri.Scheme);
            var candidates = _nodes
                .Where(x => x.Labels.Contains(label) && !x.IsLeaving && !x.IsWarmup && x.Runs(required) &&
                            x.Declares(agent.Uri))
                .ToList();

            if (agent.AssignedNode != null && candidates.Contains(agent.AssignedNode))
            {
                agent.IsPinned = true;
                continue;
            }

            var target = candidates
                .OrderBy(x => x.Agents.Count)
                .ThenBy(x => x.AssignedId)
                .FirstOrDefault();

            if (target != null)
            {
                target.Assign(agent);
                agent.IsPinned = true;
                continue;
            }

            if (agent.AssignedNode != null)
            {
                agent.Detach();
            }

            agent.WaitsForLabelledNode = true;
            agent.UnplacedReason = UnplacedReason.NoNodeWithLabels;
        }
    }
}
