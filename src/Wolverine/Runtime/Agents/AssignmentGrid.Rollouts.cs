namespace Wolverine.Runtime.Agents;

public partial class AssignmentGrid
{
    /// <summary>
    ///     marten#6420. A release that keeps the prior version of a projection, while it is being rolled out: some nodes
    ///     of the pool know the new version, others don't yet. Null at any other moment, which is also always the case
    ///     without <c>KeepPriorVersion()</c>.
    /// </summary>
    /// <param name="Builds">The agents of the new versions that some nodes of the pool can't run</param>
    /// <param name="Staying">
    ///     The nodes of the release that is being rolled out, which are the ones that stay. They know the new version, or
    ///     when a release is rolled back they are the ones that don't.
    /// </param>
    private sealed record Rollout(IReadOnlyList<Agent> Builds, IReadOnlyList<Node> Staying)
    {
        /// <summary>
        ///     Whether an overloaded node can be relieved by moving a build, which always goes before moving what is served
        /// </summary>
        public bool CanMoveABuildFrom(Node node) => Builds.Any(x =>
            ReferenceEquals(x.AssignedNode, node) && !x.IsPinned &&
            x.CandidateNodes.Any(n => !ReferenceEquals(n, node) && n.IsAcceptingAgents));

        /// <summary>
        ///     The node for something that is served and lost its own: one that stays, so that it moves once. On any other
        ///     node it would have to move again as soon as that one is replaced. Null once the nodes that stay carry their
        ///     share.
        /// </summary>
        public Node? HostFor(IEnumerable<Node> placeable, IReadOnlyList<Node> buildingIt, Func<Node, int> load, int maximum)
        {
            var open = placeable.Where(n => Staying.Contains(n) && n.IsAcceptingAgents && load(n) < maximum).ToList();

            return InCapacityOrder(open.Where(buildingIt.Contains), load).FirstOrDefault() ??
                   InCapacityOrder(open, load).FirstOrDefault();
        }
    }

    /// <summary>
    ///     marten#6420: whether an agent builds a version next to the one that is served, so that it can wait for
    ///     everything else.
    /// </summary>
    internal bool IsBuilding(Uri agentUri) => _agents.TryGetValue(agentUri, out var agent) && agent.IsBuilding;

    // marten#6420: which of these agents build a version next to the one that is served. The nodes say so with a marker
    private void markBuilds(IReadOnlyList<Agent> agents)
    {
        var building = pool.SelectMany(x => x.BuildingVersions).Distinct().ToArray();
        if (building.Length == 0) return;

        foreach (var agent in agents)
        {
            agent.IsBuilding = building.Any(x => x.Matches(agent.Uri));
        }
    }

    private static Rollout? findRollout(IReadOnlyList<Agent> agents, IReadOnlyList<Node> nodes)
    {
        var builds = agents.Where(x => x.IsBuilding && x.CandidateNodes.Count > 0 && nodes.Any(n => !x.CandidateNodes.Contains(n)))
            .ToList();

        if (builds.Count == 0) return null;

        // Node numbers only go up, so the last node to join has the release that is on its way in. That is wrong when a node
        // of the old release restarts halfway, which looks the same as the first node of a release that is put back. Then
        // what is served can move once more than needed, until the next new node joins. Nothing else depends on it
        var building = builds.SelectMany(x => x.CandidateNodes).ToHashSet();
        var arriving = building.Contains(nodes.MaxBy(x => x.AssignedId)!);

        return new Rollout(builds, nodes.Where(x => building.Contains(x) == arriving).ToList());
    }

    /// <summary>
    ///     marten#6420. Place the new versions while the release that brings them is still being rolled out. No node gets
    ///     more of them than its share once every node runs the release. Without that limit the first new node was given
    ///     the whole build -- every database of the store -- and lost most of it again to each node that came after. The
    ///     rest waits, which costs nobody anything: readers are served from the prior version.
    /// </summary>
    private void placeBuilds(Rollout rollout, IReadOnlyList<Node> nodes, Func<Uri, string> groupKey,
        ILookup<string, Node> servedOn)
    {
        var share = (int)Math.Ceiling((double)rollout.Builds.Count / nodes.Count);
        var load = nodes.ToDictionary(n => n, _ => 0);
        var shedsRemaining = Math.Max(1, OverloadShedBatchSize);

        var partitions = rollout.Builds
            .GroupBy(x => (Group: groupKey(x.Uri), Capability: capabilityKey(x)))
            .OrderByDescending(x => x.Count())
            .ThenBy(x => x.Key.Group, StringComparer.Ordinal)
            .ThenBy(x => x.Key.Capability, StringComparer.Ordinal)
            .Select(x => (x.Key.Group, Members: x.ToList(), Incumbent: hostFor(x.ToList(), x.First().CandidateNodes)))
            .ToList();

        // A build that runs stays where it is, also when the share gets smaller because a node joins
        foreach (var (_, members, incumbent) in partitions)
        {
            if (incumbent == null) continue;

            var host = incumbent;
            if (incumbent.IsOverloaded && shedsRemaining > 0 && !members.Any(x => x.IsPinned))
            {
                var other = InCapacityOrder(
                    members[0].CandidateNodes.Where(n => !ReferenceEquals(n, incumbent) && n.IsAcceptingAgents),
                    n => load[n]).FirstOrDefault();

                if (other != null)
                {
                    host = other;
                    shedsRemaining--;
                }
            }

            assignTo(host, members);
        }

        // Next to the served version of the same database where that is possible, because every node that works on a
        // database has its own connections to it
        var waiting = partitions.Where(x => x.Incumbent == null)
            .OrderBy(x => servedOn[x.Group].Any(x.Members[0].CandidateNodes.Contains) ? 0 : 1);

        foreach (var (group, members, _) in waiting)
        {
            var candidates = members[0].CandidateNodes;
            var open = candidates
                .Where(n => n.IsAcceptingAgents && (load[n] == 0 || load[n] + members.Count <= share))
                .ToList();

            var host = InCapacityOrder(open.Where(servedOn[group].Contains), n => load[n]).FirstOrDefault() ??
                       InCapacityOrder(open, n => load[n]).FirstOrDefault();

            if (host != null)
            {
                assignTo(host, members);
                continue;
            }

            var reason = candidates.Any(n => n.IsAcceptingAgents)
                ? UnplacedReason.AwaitingRollout
                : UnplacedReason.AwaitingCapacity;

            foreach (var member in members.Where(x => x.AssignedNode == null))
            {
                member.UnplacedReason = reason;
            }
        }

        void assignTo(Node host, List<Agent> members)
        {
            foreach (var member in members)
            {
                var pinnedElsewhere = member is { IsPinned: true, AssignedNode: not null };
                if (!pinnedElsewhere && !ReferenceEquals(member.AssignedNode, host)) host.Assign(member);

                load[member.AssignedNode!] = load.GetValueOrDefault(member.AssignedNode!) + 1;
            }
        }
    }
}
