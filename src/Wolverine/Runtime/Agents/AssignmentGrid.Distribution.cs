using JasperFx.Core;

namespace Wolverine.Runtime.Agents;

public partial class AssignmentGrid
{
    /// <summary>
    ///     Attempts to redistribute agents for a given agent type evenly
    ///     across the known, executing nodes with minimal disruption
    /// </summary>
    /// <param name="scheme"></param>
    /// <exception cref="InvalidOperationException"></exception>
    public void DistributeEvenly(string scheme)
    {
        DistributeEvenly(scheme, _ => true);
    }

    /// <summary>
    ///     Attempts to redistribute the agents of a given agent type that match <paramref name="filter" />
    ///     evenly across the known, executing nodes with minimal disruption. Agents of the scheme outside the
    ///     filter are left completely untouched, so one scheme can be distributed in several independent
    ///     passes (e.g. per event store).
    /// </summary>
    /// <exception cref="InvalidOperationException"></exception>
    public void DistributeEvenly(string scheme, Func<Uri, bool> filter)
    {
        if (_nodes.Count == 0)
        {
            throw new InvalidOperationException("There are no active nodes");
        }

        // GH-5601: only the nodes running this scheme's workload take part
        withinWorkload(scheme, filter, () => distributeEvenly(scheme, filter));
    }

    private void distributeEvenly(string scheme, Func<Uri, bool> filter)
    {
        // Need to weed out agents that aren't "paused"
        var agents = AvailableAgentsForScheme(scheme, filter);
        if (agents.Count == 0)
        {
            return;
        }

        // Per-node counts must only consider the agents in this pass — otherwise a filtered pass
        // would detach or count agents that belong to a different pass of the same scheme.
        var agentSet = agents.ToHashSet();
        int countOn(Node node) => node.Agents.Count(agentSet.Contains);

        // Only nodes with headroom receive placements — and "headroom" sits a hysteresis band below
        // the shed line (see Node.IsAcceptingAgents), so a node hovering at the boundary doesn't have
        // this pass place agents that the next pass sheds. When capacity-aware assignment is off, no
        // node is ever flagged and this is exactly the full node list (today's behavior).
        //
        // GH-4569: a warm-up node never receives an evenly distributed agent -- the listener, recurring and
        // custom families that come through here are all messaging -- and gives back any it carries. The
        // detach comes after the early return, for the same reason as the shed pass: with no serving node to
        // move to, detaching would only stop the agent.
        var receiving = pool.Where(x => x.IsAcceptingAgents && !x.IsWarmup).ToList();
        if (receiving.Count == 0)
        {
            // No node has real headroom: leave the unassigned remainder waiting. The next evaluation
            // re-reads freshly advertised loads and places them as soon as anyone recovers.
            //
            // GH-4590: this returns BEFORE the shed pass, and the order matters. Shedding is only ever
            // a move, and with nowhere to move to, detaching would stop agents that nothing then
            // re-places -- one batch per evaluation until the scheme is running nowhere at all. On a
            // single-node cluster that is unconditional: one node over the line used to drain itself
            // to zero (3 -> 2 -> 1 -> 0) and stay there for as long as the pressure held, taking the
            // durability agents and daemon shards with it. An overloaded node still running its work
            // is strictly better than that.
            //
            // GH-5163: say why, so a monitor can tell "waiting on capacity" from "never started". With no
            // serving node at all -- only warm-up nodes, which never take this work whatever their load -- that
            // is not a capacity problem, and more headroom would not place anything.
            //
            // GH-5601: the pool here is already the nodes running this scheme's workload, so "no node runs the
            // workload" never reaches this line; it is NoNodeForWorkload, stamped before the pass.
            var reason = pool.Any(x => !x.IsWarmup) ? UnplacedReason.AwaitingCapacity : UnplacedReason.NoCapableNode;
            foreach (var agent in agents)
            {
                if (agent.AssignedNode == null) agent.UnplacedReason = reason;
            }

            return;
        }

        foreach (var node in pool.Where(x => x.IsWarmup))
        {
            foreach (var agent in node.Agents.Where(x => agentSet.Contains(x) && !x.IsPinned).ToArray())
            {
                agent.Detach();
            }
        }

        // GH-3959 shed pass: an overloaded node gives up a bounded number of this pass's agents per
        // evaluation — gradual on purpose, since pressure is re-sampled every heartbeat. The detached
        // agents join the missing queue below and land on a node with headroom, which the early return
        // above has already established exists. An operator's pin outranks the shed: detaching a
        // pinned agent just makes ApplyRestrictions pin it right back next evaluation, a permanent
        // shed/pin fight.
        foreach (var node in pool.Where(x => x.IsOverloaded))
        {
            foreach (var agent in node.Agents
                         .Where(x => agentSet.Contains(x) && !x.IsPinned)
                         .OrderByDescending(x => x.IsBuilding) // marten#6420: a build goes before anything served
                         .Take(OverloadShedBatchSize).ToArray())
            {
                agent.Detach();
            }
        }

        if (receiving.Count == 1 && pool.Count == 1)
        {
            var node = receiving.Single();
            foreach (var agent in agents)
            {
                node.Assign(agent);
            }

            return;
        }

        var spread = (double)agents.Count / receiving.Count;
        var minimum = (int)Math.Floor(spread);
        var maximum = (int)Math.Ceiling(spread); // this is helpful to reduce the number of assignments

        // GH-3877: every family distributes its own scheme in its own pass, so countOn() above is blind
        // to everything else a node is already carrying. A node holding two GlobalPartitioned slot
        // listeners looks exactly as empty as an idle node to the next family that distributes, and the
        // insertion-ordered passes below would happily stack more work onto it while the idle node sits
        // out. Order the nodes by the load they carry from *other* passes so the placements this pass is
        // free to make land on the least loaded nodes first.
        //
        // This is strictly a tie-break. The per-node count of *this* pass's agents is still floor/ceiling
        // balanced, and neither pass below moves an already-assigned agent — pass one only sheds above the
        // ceiling, passes two and three only place agents that are currently unassigned. So a steady grid
        // still produces zero commands and this cannot induce reassignment churn. The ordering is a
        // snapshot taken before any assignment, which keeps a single pass filling nodes in blocks rather
        // than round-robining, and AssignedId keeps it deterministic when the foreign load ties.
        //
        // GH-3959: advertised load leads the ordering — the least-pressured node with headroom fills
        // first, Orleans-style — but in 10-point bands, not raw readings. Raw readings almost never
        // tie exactly, so ordering on them would leave the foreign-count order below deciding nothing
        // and every family's pass chasing the same marginally-least-loaded node between two
        // heartbeats: precisely the cross-scheme stacking GH-3877 fixed. Within a band the readings
        // are treated as equal and the foreign count discriminates.
        //
        // A node advertising nothing sorts into the MIDDLE band, not the lowest. It is still eligible
        // (IsAcceptingAgents stays true for it, which is what keeps stores with no load persistence on
        // today's behavior), but "I have no reading" must not read as "I am the emptiest node in the
        // cluster" — that made a node mid-rolling-upgrade, or one whose sampler was throwing, the
        // preferred target for every placement precisely when it was least understood. When NO node
        // advertises — the feature off, or a store that cannot persist the reading — every node lands
        // in the same band and this is the original foreign-count/AssignedId ordering unchanged.
        var ordered = receiving
            .OrderBy(x => Math.Floor((x.LoadFactor ?? UnadvertisedLoadBand) / 10))
            .ThenBy(x => x.Agents.Count(a => !agentSet.Contains(a)))
            .ThenBy(x => x.AssignedId)
            .ToList();

        // First, pair down number of running agents if necessary. Might have to steal some later.
        // Overloaded nodes are exempt: their reduction is the rate-limited shed pass above, not a
        // ceiling computed over the nodes still accepting work. Pinned agents are never detached —
        // they count toward the ceiling, so a node carrying pins gives up more of its unpinned
        // agents instead.
        foreach (var node in receiving)
        {
            foreach (var agent in node.ExtrasAboveCeiling(agentSet.Contains, maximum))
            {
                agent.Detach();
            }
        }

        var missing = new Queue<Agent>(agents.Where(x => x.AssignedNode == null));

        // GH-4886 follow-up: this pass's per-node counts, taken once after the ceiling pass and kept current
        // as agents are placed, instead of recounting a node's agents through the set on every placement --
        // quadratic in the agent count at fleet scale.
        var counts = ordered.ToDictionary(x => x, countOn);

        // 2nd pass
        foreach (var node in ordered)
        {
            if (missing.Count == 0)
            {
                break;
            }

            var count = counts[node];

            for (var i = 0; i < minimum - count; i++)
            {
                if (missing.Count == 0)
                {
                    break;
                }

                var agent = missing.Dequeue();
                node.Assign(agent);
                counts[node]++;
            }
        }

        // Last pass for remainders
        while (missing.Count != 0)
        {
            var agent = missing.Dequeue();

            var node = ordered.FirstOrDefault(x => !x.IsLeader && counts[x] < maximum) ?? ordered.FirstOrDefault(x => !x.IsLeader) ?? ordered.First();
            node.Assign(agent);
            counts[node]++;
        }
    }

    /// <summary>
    /// Distribute agents of a scheme across nodes with <b>group affinity</b>: all agents that share a
    /// <paramref name="groupKey"/> (e.g. a shard database) are assigned to the same node. Intended for
    /// sharded event stores whose per-(shard, tenant) agents each connect to their shard database: an even
    /// per-agent spread makes every node open pools to (nearly) every database (pools grow as
    /// nodes×databases and exhaust a shared server's max_connections), while grouping keeps each node
    /// connected only to the databases it owns, so pools scale with the number of databases
    /// (JasperFx/marten#4806).
    ///
    /// <para>Groups are placed largest-first onto the least-loaded node (deterministic tie-breaks), so total
    /// agent count stays balanced and a steady grid does not churn.</para>
    /// </summary>
    public void DistributeByGroupAffinity(string scheme, Func<Uri, string> groupKey)
    {
        DistributeByGroupAffinity(scheme, groupKey, _ => true);
    }

    /// <summary>
    ///     Same as <see cref="DistributeByGroupAffinity(string, Func{Uri, string})" />, restricted to the
    ///     agents of the scheme matching <paramref name="filter" />. Agents outside the filter are left
    ///     completely untouched so one scheme can be distributed in several independent passes.
    ///
    ///     <para>Blue/green capability matching mirrors <see cref="DistributeEvenlyWithBlueGreenSemantics(string)" />:
    ///     with homogeneous node capabilities placement is capability-blind; otherwise a group's candidate
    ///     nodes are those capable of running every agent in the group, the least-loaded candidate hosts the
    ///     group, and when no node can host the whole group each agent falls back individually to its
    ///     least-loaded capable node — an agent no node declares a capability for is left exactly as the even
    ///     path leaves it (running where it is, or unassigned).</para>
    /// </summary>
    public void DistributeByGroupAffinity(string scheme, Func<Uri, string> groupKey, Func<Uri, bool> filter)
    {
        if (_nodes.Count == 0)
        {
            throw new InvalidOperationException("There are no active nodes");
        }

        // GH-5601: only the nodes running this scheme's workload take part, in both pools
        withinWorkload(scheme, filter, () => distributeByGroupAffinity(scheme, groupKey, filter));
    }

    private void distributeByGroupAffinity(string scheme, Func<Uri, string> groupKey, Func<Uri, bool> filter)
    {
        // Mirror DistributeEvenlyWithBlueGreenSemantics: identical capabilities everywhere means placement
        // is capability-blind; otherwise match each agent to the nodes that declare it as a capability.
        var sameCapabilities = AllNodesHaveSameCapabilities(scheme, filter);

        var agents = sameCapabilities
            ? AvailableAgentsForScheme(scheme, filter)
            : MatchAgentsToCapableNodesFor(scheme, filter);

        if (agents.Count == 0)
        {
            return;
        }

        markBuilds(agents);

        foreach (var agent in agents)
        {
            agent.Group = groupKey(agent.Uri);
        }

        if (!HasWarmupNodes)
        {
            groupAffinityPass(agents, pool, sameCapabilities, groupKey);
            return;
        }

        // GH-4569: with warm-up nodes present the serving nodes and the warm-up nodes are distributed as two
        // independent pools. Every agent's candidates are now either all serving or all warm-up nodes (see
        // MatchAgentsToCapableNodesFor), so the pools never compete for an agent, and each pool's ceiling is
        // computed over its own nodes -- one ceiling over both would sit below what the serving nodes carry
        // and push their shared agents around on every evaluation. An agent no node declares belongs to the
        // serving pool, where the GH-3341 rescue gives it a home; it never goes to a warm-up node.
        var warmupAgents = agents
            .Where(a => a.CandidateNodes.Count > 0 && a.CandidateNodes.All(n => n.IsWarmup))
            .ToList();
        var servingAgents = agents.Except(warmupAgents).ToList();

        groupAffinityPass(servingAgents, pool.Where(x => !x.IsWarmup), sameCapabilities, groupKey);
        groupAffinityPass(warmupAgents, pool.Where(x => x.IsWarmup), sameCapabilities, groupKey);
    }

    private void groupAffinityPass(IReadOnlyList<Agent> agents, IEnumerable<Node> pool, bool sameCapabilities,
        Func<Uri, string> groupKey)
    {
        var nodes = pool.OrderBy(x => x.IsLeader).ThenBy(x => x.AssignedId).ToList();

        // GH-4569: a pool can be empty -- every serving node gone with only warm-up nodes left. Its agents stay
        // unassigned rather than spill into the other pool.
        if (agents.Count == 0 || nodes.Count == 0)
        {
            noNodeInThePool(agents);
            return;
        }

        if (nodes.Count == 1)
        {
            // Same single-node behavior as both even paths: the only node takes everything.
            var only = nodes[0];
            foreach (var agent in agents)
            {
                only.Assign(agent);
            }

            return;
        }

        // marten#6420: a version that is being rolled out is placed after, and apart from, everything that is served
        var rollout = sameCapabilities ? null : findRollout(agents, nodes);
        var buildingOn = Enumerable.Empty<Agent>().ToLookup(_ => "", x => x.AssignedNode!);
        if (rollout != null)
        {
            agents = agents.Except(rollout.Builds).ToList();
            buildingOn = nodesByGroup(rollout.Builds, groupKey);
        }

        var load = nodes.ToDictionary(n => n, _ => 0);

        // Mirror the even paths' per-node ceiling so groups spread instead of piling up on the node that
        // happens to be running them today. A single group larger than the ceiling still occupies one
        // node whole — groups are indivisible by design.
        var maximum = (int)Math.Ceiling((double)agents.Count / nodes.Count);

        var groups = agents
            .GroupBy(a => groupKey(a.Uri))
            .OrderByDescending(g => g.Count())
            .ThenBy(g => g.Key, StringComparer.Ordinal)
            .ToList();

        // GH-4592: how many partitions may move off an overloaded node in this pass. The unit is a
        // partition rather than an agent because a partition is what this method refuses to split.
        var shedsRemaining = Math.Max(1, OverloadShedBatchSize);

        foreach (var group in groups)
        {
            // A group is one placement unit — except under mixed capabilities, where members declared by
            // different sets of nodes cannot share a host at all. That is what a blue/green rollout of a
            // multi-database store looks like: one shard database's group spans the previous version's
            // agents (only the blue nodes can build them) and the new version's (only the green nodes can),
            // so no node is capable of the whole group and the group has to split. Partitioning by
            // capability set keeps affinity inside a version — a database still has one owner per version,
            // not one per agent. With homogeneous capabilities there is exactly one partition, so the
            // common path is unchanged.
            var partitions = sameCapabilities
                ? [group.ToList()]
                : group
                    .GroupBy(capabilityKey)
                    .OrderByDescending(partition => partition.Count())
                    .ThenBy(partition => partition.Key, StringComparer.Ordinal)
                    .Select(partition => partition.ToList())
                    .ToList();

            // Partitions of one group prefer to land on the same node as their siblings: what a database
            // costs in connection pools is the number of DISTINCT nodes hosting any of its agents, so a
            // split group should still occupy as few nodes as its capability split forces — two during a
            // version bump (one per version), not one per partition.
            var siblingHosts = new List<Node>();

            foreach (var members in partitions)
            {
                // Set when this partition is being taken off an overloaded incumbent, so the placement
                // below does not hand it straight back.
                Node? shedFrom = null;

                // Candidate nodes for the whole partition: nodes that can run every member (all nodes when
                // capabilities are homogeneous), where a member the node is already running counts as one it
                // can run. That grandfathering mirrors the even paths, which leave running agents in place
                // regardless of declared capabilities: a node's capability snapshot is persisted once at node
                // startup, so a node that started before (say) a tenant database was provisioned never
                // declares that database's agents even though it is happily running them. It is per member,
                // not per partition: running one member must not make a node a home for members it neither
                // declares nor runs — during blue/green, that sends the new version's agents to a blue node
                // that cannot build them.
                var candidates = sameCapabilities
                    ? nodes
                    : nodes.Where(n => members.All(m => m.CandidateNodes.Contains(n) || m.OriginalNode == n))
                        .ToList();

                if (candidates.Count == 0)
                {
                    // GH-3341: a whole partition declared by no node at all is a stale-snapshot artifact,
                    // not a genuine blue/green gap. A node captures its event-subscription capabilities once
                    // at startup (StartLocalAgentProcessingAsync), so a shard database provisioned after
                    // every surviving node started is absent from all their snapshots even though every node
                    // can run it — the agents are still enumerated as supported by AllKnownAgentsAsync. When
                    // such a group's incumbent was a departed node, the OriginalNode grandfathering above
                    // cannot rescue it, and the per-member fallback below would park every member: the shard
                    // silently stops projecting with no running agent, no log, and no self-heal until a
                    // restart refreshes the snapshots. Treat the whole partition as assignable to any node so
                    // it always has a home, kept together to preserve the connection-pool affinity this
                    // method exists to provide.
                    //
                    // GH-4562: this tests the partition's capabilities ONLY, never whether its members are
                    // running. Every member of a partition shares one capabilityKey — the sorted ids of its
                    // candidate nodes — so either all of them are declared by no node or none of them are,
                    // and "undeclared" is the whole of the condition. It used to also require every member to
                    // be unassigned, which was redundant while a single running member grandfathered its node
                    // into the candidates and covered the rest. Now that grandfathering is per member, a node
                    // running PART of an undeclared partition no longer carries the rest, so this is the only
                    // thing standing between such a partition and the per-member fallback, which would
                    // scatter it one agent per node and open a connection pool per node to that database.
                    if (members.All(m => m.CandidateNodes.Count == 0))
                    {
                        candidates = nodes;
                    }
                    else
                    {
                        // An already-running member stays where it is (minimal disruption), an unassigned
                        // member with a capable node goes to its least-loaded one, and an unassigned member
                        // no node declares falls back to the least-loaded node overall rather than being
                        // silently stranded (GH-3341).
                        foreach (var member in members)
                        {
                            if (member.AssignedNode != null)
                            {
                                load[member.AssignedNode] = load.GetValueOrDefault(member.AssignedNode) + 1;
                                remember(siblingHosts, member.AssignedNode);
                                continue;
                            }

                            var candidate = InCapacityOrder(member.CandidateNodes, n => load.GetValueOrDefault(n))
                                .FirstOrDefault()
                                ?? InCapacityOrder(nodes, n => load.GetValueOrDefault(n)).First();

                            candidate.Assign(member);
                            load[candidate] += 1;
                            remember(siblingHosts, candidate);
                        }

                        continue;
                    }
                }

                // Minimal disruption, mirroring DistributeEvenly: the node already running the WHOLE
                // partition keeps it as long as that doesn't push the node past the ceiling. Without this,
                // every evaluation reshuffles groups from scratch and a node whose stale capability snapshot
                // keeps it out of the capability candidates can be starved permanently across evaluations.
                // GH-3987: the incumbent used to be recognised only when EVERY member sat on one node. A
                // partition split across two nodes -- one member released under a GH-3888 embargo and placed
                // on a peer, one member an operator pinned elsewhere, a start that landed on a fallback node
                // during a warm-up -- had no incumbent at all and was placed from scratch, which could put the
                // WHOLE shard database on a third node. One moved agent became a database's worth of moves,
                // and with the embargo lifting every AgentReleaseCooldown that repeated as a ten-minute
                // oscillation on a cluster whose node set never changed. The host is now the node already
                // running the most members (an operator's pin outranks that), and only the stragglers move.
                var incumbent = hostFor(members, candidates);

                // marten#6420: during a rollout everything that is served stays until its node goes, whatever the
                // ceiling. Every node of the old release is about to go, so evening out would only move it twice.
                if (incumbent != null && (rollout != null || load[incumbent] + members.Count <= maximum))
                {
                    // GH-4592: an OVERLOADED incumbent gives its partition up instead of keeping it --
                    // but only when somewhere else can actually take the whole thing, and only for a
                    // bounded number of partitions per evaluation.
                    //
                    // Both conditions matter. A partition is indivisible, so "shed" here means moving a
                    // whole shard database's agents; detaching with nowhere to put them would stop that
                    // database projecting entirely (GH-4590, the same mistake the even path made). And a
                    // node hosting twenty databases that shed all twenty at once would hand the cluster a
                    // connection-pool stampede and twenty rounds of projection catch-up, so pressure is
                    // relieved a partition at a time and re-sampled on the next heartbeat.
                    // A pinned member keeps its partition on the pinned node whatever the load reading says:
                    // shedding it would move everything but the pin, and split the database for good.
                    var shedding = incumbent.IsOverloaded
                                   && shedsRemaining > 0
                                   && !members.Any(m => m.IsPinned)
                                   && rollout?.CanMoveABuildFrom(incumbent) != true
                                   && candidates.Any(n => !ReferenceEquals(n, incumbent)
                                                          && n.IsAcceptingAgents
                                                          && load[n] + members.Count <= maximum);

                    if (!shedding)
                    {
                        place(incumbent, members, siblingHosts);
                        continue;
                    }

                    shedsRemaining--;
                    shedFrom = incumbent;
                }

                // Otherwise the least-loaded candidate hosts the whole partition — preferring a node that
                // already hosts a sibling partition of this same group, so a split group still costs as few
                // connection pools per database as its capability split allows (tie-breaks: non-leader
                // first, then node id).
                // GH-4592: a node being shed FROM must not win its own partition straight back. Every
                // other candidate stays eligible, including non-accepting ones -- see InCapacityOrder on
                // why capacity is a preference and never a filter here.
                // Not defensive: the shed above only fires once it has found another candidate that is
                // accepting AND has room for the whole partition, so excluding the source cannot empty
                // this. Said out loud because the two halves are thirty lines apart, and a future change
                // that breaks the invariant would otherwise hand the partition straight back to the node
                // it was just taken off -- a move command per evaluation, forever, achieving nothing.
                var placeable = shedFrom == null
                    ? candidates
                    : candidates.Where(n => !ReferenceEquals(n, shedFrom)).ToList();

                // GH-4901: the ceiling applies to the fallback too, not only to a sibling host. Without it the
                // load band outranks this pass's count, so every partition with no sibling to follow -- each
                // version-bumped partition during a blue/green warm-up -- went to whichever capable node sat in
                // the lowest band, however many it had already taken in this pass.
                var node = rollout?.HostFor(placeable, buildingOn[group.Key].ToList(), n => load[n], maximum)
                    ?? InCapacityOrder(
                        placeable.Where(n => siblingHosts.Contains(n) && load[n] + members.Count <= maximum),
                        n => load[n])
                    .FirstOrDefault()
                    ?? InCapacityOrder(placeable.Where(n => load[n] + members.Count <= maximum), n => load[n])
                        .FirstOrDefault()
                    ?? overflowHost(incumbent, placeable)
                    ?? InCapacityOrder(placeable, n => load[n]).First();

                place(node, members, siblingHosts);
            }
        }

        if (rollout != null)
        {
            placeBuilds(rollout, nodes, groupKey, nodesByGroup(agents, groupKey));
        }

        // Put a partition on its host: every member that is not already there is moved, except a pinned
        // member sitting elsewhere, which stays put and counts toward its own node's load instead. This
        // path never consulted IsPinned before (GH-4591 covered the even paths only), so a pin on one agent
        // of a multi-database store was quietly overridden on every evaluation.
        void place(Node host, List<Agent> members, List<Node> siblingHosts)
        {
            var placed = 0;
            foreach (var member in members)
            {
                if (member.IsPinned && member.AssignedNode != null && !ReferenceEquals(member.AssignedNode, host))
                {
                    load[member.AssignedNode] = load.GetValueOrDefault(member.AssignedNode) + 1;
                    continue;
                }

                if (!ReferenceEquals(member.AssignedNode, host))
                {
                    host.Assign(member);
                }

                placed++;
            }

            load[host] += placed;
            remember(siblingHosts, host);
        }

        // GH-4999: when no candidate has room under the ceiling, the incumbent keeps its partition unless an
        // accepting node carries strictly less. Picking afresh followed the load bands, which shift between
        // heartbeats, so a partition that fits nowhere -- the previous version on the blue nodes once the shared
        // agents push them past a ceiling computed over the whole fleet -- moved on every evaluation without
        // ever fitting. A move now always lands somewhere lighter than it left, so this settles.
        // The lighter nodes are ranked by count FIRST, not by load band as InCapacityOrder would: band order
        // could pick a lighter node that still carries more than another accepting one, and the next
        // evaluation would then move the partition again. Going straight to the lightest settles in one move.
        Node? overflowHost(Node? incumbent, List<Node> placeable)
        {
            if (incumbent == null || !placeable.Contains(incumbent))
            {
                return null;
            }

            return placeable
                .Where(n => n.IsAcceptingAgents && load[n] < load[incumbent])
                .OrderBy(n => load[n])
                .ThenBy(LoadBandOf)
                .ThenBy(n => n.IsLeader)
                .ThenBy(n => n.AssignedId)
                .FirstOrDefault() ?? incumbent;
        }

        static void remember(List<Node> hosts, Node node)
        {
            if (!hosts.Contains(node))
            {
                hosts.Add(node);
            }
        }
    }

    // The node a partition should stay on, if any: the node an operator pinned one of its members to,
    // else the node already running the most of them. Only a candidate counts -- a node running part of
    // a partition it cannot run the rest of is not a home for it (GH-4562). Deterministic tie-breaks so
    // two evaluations of the same split agree.
    private static Node? hostFor(List<Agent> members, List<Node> candidates)
    {
        var pinnedTo = members
            .Where(m => m.IsPinned && m.AssignedNode != null && candidates.Contains(m.AssignedNode))
            .Select(m => m.AssignedNode!)
            .OrderBy(n => n.IsLeader)
            .ThenBy(n => n.AssignedId)
            .FirstOrDefault();

        if (pinnedTo != null)
        {
            return pinnedTo;
        }

        return members
            .Where(m => m.AssignedNode != null && candidates.Contains(m.AssignedNode))
            .GroupBy(m => m.AssignedNode!)
            // marten#6420: a build joins the version that is served, not the other way around
            .OrderByDescending(g => g.Count(m => !m.IsBuilding))
            .ThenByDescending(g => g.Count())
            .ThenBy(g => g.Key.IsLeader)
            .ThenBy(g => g.Key.AssignedId)
            .Select(g => g.Key)
            .FirstOrDefault();
    }

    // marten#6420: the nodes running any agent of a group (a database)
    private static ILookup<string, Node> nodesByGroup(IEnumerable<Agent> agents, Func<Uri, string> groupKey) => agents
        .Where(x => x.AssignedNode != null)
        .Select(x => (Group: groupKey(x.Uri), Node: x.AssignedNode!))
        .Distinct()
        .ToLookup(x => x.Group, x => x.Node);

    /// <summary>
    ///     GH-5163 follow-up. A pool with no nodes leaves its agents unassigned with no node of the pool to run
    ///     them, which is <see cref="UnplacedReason.NoCapableNode" />. Today an empty pool only happens with
    ///     warm-up nodes present, which forces the capability-matching path (see
    ///     <see cref="AllNodesHaveSameCapabilities(string, Func{Uri, bool})" />), and that path has already
    ///     stamped every agent with no candidate. This keeps the early returns from ever being the place a
    ///     reason goes missing if that coupling changes. A reason an earlier pass recorded is kept.
    /// </summary>
    private static void noNodeInThePool(IEnumerable<Agent> agents)
    {
        foreach (var agent in agents)
        {
            if (agent.AssignedNode == null && agent.UnplacedReason == null)
            {
                agent.UnplacedReason = UnplacedReason.NoCapableNode;
            }
        }
    }

    /// <summary>
    /// Stable identity of the set of nodes that declare an agent as a capability, used to sub-partition a
    /// group in <see cref="DistributeByGroupAffinity(string, Func{Uri, string}, Func{Uri, bool})" />. Agents
    /// with the same key can share a host; agents with different keys generally cannot, which is exactly the
    /// blue/green split. An agent no node declares gets the empty key, so those stay together and keep the
    /// GH-3341 whole-group rescue.
    /// </summary>
    private static string capabilityKey(Agent agent) =>
        string.Join(",", agent.CandidateNodes.Select(n => n.AssignedId).OrderBy(id => id));

    /// <summary>
    ///     Distribute agents of a scheme evenly across the nodes — except that any agent for which
    ///     <paramref name="preferredNodeFor" /> names a node is placed on that node regardless of the even
    ///     spread. Built for cross-family database affinity (GH-3785): a shard database's durability agent
    ///     should live on whichever node already owns that database's event-subscription agents, so the
    ///     database attracts ONE node's connection pool instead of two. Preferred placements are deliberately
    ///     not ceiling-bounded — they piggyback on the other family's own balanced distribution, and the whole
    ///     point is to co-locate with it even when that costs strict evenness here. The remaining agents (no
    ///     preference) are spread evenly over the nodes counting only themselves toward the fill, with the
    ///     same minimal-disruption behavior as <see cref="DistributeEvenly(string)" />.
    /// </summary>
    public void DistributeEvenlyWithAffinity(string scheme, Func<Uri, Node?> preferredNodeFor)
    {
        DistributeEvenlyWithAffinity(scheme, preferredNodeFor, _ => true);
    }

    /// <summary>
    ///     Same as <see cref="DistributeEvenlyWithAffinity(string, Func{Uri, Node})" />, restricted to the nodes
    ///     for which <paramref name="nodeIsCapable" /> is true. Agents are never placed on an incapable node,
    ///     and any agent currently sitting on one is detached so it can move.
    /// </summary>
    /// <remarks>
    ///     GH-3954. Note the capability question here is per-NODE, not per-agent as in
    ///     <see cref="DistributeEvenlyWithBlueGreenSemantics(string)" /> — and deliberately NOT gated on
    ///     <see cref="AllNodesHaveSameCapabilities(string)" />, which returns true trivially both when there is
    ///     a single node (<c>_nodes.Skip(1)</c> is empty) and when every node is equally incapable. Those are
    ///     exactly the two configurations that were reported, so a fix modelled on the blue/green path would
    ///     not have changed either of them.
    ///
    ///     <para>When NO node is capable this assigns nothing and leaves the agents unassigned, rather than
    ///     handing them to a node that will throw "Unrecognized agent scheme" and be re-assigned the same work
    ///     five minutes later, forever. Callers should say so out loud — see
    ///     <c>MessageStoreCollection.EvaluateAssignmentsAsync</c>.</para>
    /// </remarks>
    public void DistributeEvenlyWithAffinity(string scheme, Func<Uri, Node?> preferredNodeFor,
        Func<Node, bool> nodeIsCapable)
    {
        if (_nodes.Count == 0)
        {
            throw new InvalidOperationException("There are no active nodes");
        }

        // GH-5601: only the nodes running this scheme's workload take part. A preferred node outside it is then
        // incapable, and dropped below like any other.
        withinWorkload(scheme, _ => true, () => distributeEvenlyWithAffinity(scheme, preferredNodeFor, nodeIsCapable));
    }

    private void distributeEvenlyWithAffinity(string scheme, Func<Uri, Node?> preferredNodeFor,
        Func<Node, bool> nodeIsCapable)
    {
        var agents = AvailableAgentsForScheme(scheme);
        if (agents.Count == 0)
        {
            return;
        }

        // GH-4569: a warm-up node is never capable, whatever the predicate says -- it does not publish the
        // durability marker, so the predicates in use already agree, but a custom one might not.
        var capableNodes = pool.Where(x => !x.IsWarmup && nodeIsCapable(x)).ToList();

        // Detach anything parked on a node that cannot run it, so the passes below can move it. This also
        // covers the "nobody is capable" case: everything ends up detached rather than latched onto a node
        // that will only throw.
        //
        // GH-4591: a PIN is not spared here, unlike the ceiling passes. Capability is a hard requirement
        // and a pin to a node that cannot run the agent is an instruction that cannot be carried out --
        // leaving it would park the agent on a node that only throws "Unrecognized agent scheme". The
        // ceiling below is a different matter: that is a preference about balance, which a pin outranks.
        foreach (var agent in agents.Where(x => x.AssignedNode != null && !capableNodes.Contains(x.AssignedNode!)))
        {
            agent.Detach();
        }

        if (capableNodes.Count == 0)
        {
            foreach (var agent in agents) agent.UnplacedReason = UnplacedReason.NoCapableNode;
            return;
        }

        if (capableNodes.Count == 1)
        {
            var only = capableNodes[0];
            foreach (var agent in agents)
            {
                only.Assign(agent);
            }

            return;
        }

        var remainder = new List<Agent>();
        foreach (var agent in agents)
        {
            var preferred = preferredNodeFor(agent.Uri);

            // GH-3954: the affinity preference follows another family's placements, and that family may
            // well be running on a node that cannot host durability agents. An incapable preference is
            // discarded rather than honoured -- co-location is an optimisation, capability is a hard
            // requirement -- and the agent falls through to the even spread over the capable nodes.
            if (preferred != null && !capableNodes.Contains(preferred))
            {
                preferred = null;
            }

            if (preferred == null)
            {
                remainder.Add(agent);
                continue;
            }

            // Node.Assign detaches from any current node first, so an agent running away from its
            // preferred node is MOVED (surfacing as a ReassignAgent command) — that one-time migration
            // is what converges an existing cluster onto the per-database co-location. An agent already
            // in place is left untouched, so the settled state is a fixed point.
            if (!ReferenceEquals(agent.AssignedNode, preferred))
            {
                preferred.Assign(agent);
            }
        }

        // The remainder — agents of databases with no other family's agents to follow — spreads evenly,
        // counting only the remainder itself toward each node's fill. Counting the preferred placements
        // too would push every no-affinity agent onto whichever nodes hold no projections, which is
        // exactly backwards: those nodes have no pool open to ANY shard database yet.
        var spread = (double)remainder.Count / capableNodes.Count;
        var minimum = (int)Math.Floor(spread);
        var maximum = (int)Math.Ceiling(spread);

        var remainderSet = remainder.ToHashSet();
        foreach (var node in capableNodes)
        {
            foreach (var agent in node.ExtrasAboveCeiling(remainderSet.Contains, maximum))
            {
                agent.Detach();
            }
        }

        var missing = new Queue<Agent>(remainder.Where(x => x.AssignedNode == null));

        // GH-4592: fill the capable nodes with headroom first. Preference, not a filter -- capability is
        // already a hard constraint here (an incapable node throws "Unrecognized agent scheme"), and
        // refusing the overloaded ones on top of that can leave a durability agent with nowhere legal to
        // go. The PREFERRED placements above are untouched on purpose: they exist to follow another
        // family's per-database co-location, and second-guessing that on load would reopen the
        // connection-pool problem GH-3785 closed.
        var byCapacity = InCapacityOrder(capableNodes, n => n.ForCurrentlyAssigned(remainder).Count()).ToList();

        foreach (var node in byCapacity)
        {
            if (missing.Count == 0)
            {
                break;
            }

            var count = node.ForCurrentlyAssigned(remainder).Count();

            for (var i = 0; i < minimum - count; i++)
            {
                if (missing.Count == 0)
                {
                    break;
                }

                node.Assign(missing.Dequeue());
            }
        }

        while (missing.Count != 0)
        {
            var agent = missing.Dequeue();

            var node = byCapacity.FirstOrDefault(x => !x.IsLeader && x.ForCurrentlyAssigned(remainder).Count() < maximum)
                       ?? byCapacity.FirstOrDefault(x => !x.IsLeader) ?? byCapacity.First();
            node.Assign(agent);
        }
    }

    public bool AllNodesHaveSameCapabilities(string scheme)
    {
        return AllNodesHaveSameCapabilities(scheme, _ => true);
    }

    /// <summary>
    ///     Same as <see cref="AllNodesHaveSameCapabilities(string)" />, only comparing the capabilities of the
    ///     scheme matching <paramref name="filter" /> — so one store's homogeneous capabilities aren't judged
    ///     "different" because another store of the same scheme is mid blue/green rollout.
    /// </summary>
    public bool AllNodesHaveSameCapabilities(string scheme, Func<Uri, bool> filter)
    {
        // GH-4569: a warm-up node must never be handed agents by a capability-blind placement, so a grid with
        // one always takes the capability-matching path, where MatchAgentsToCapableNodesFor keeps warm-up
        // nodes to the agents only they declare.
        if (HasWarmupNodes)
        {
            return false;
        }

        // GH-5098: event subscription capabilities compare tenant-neutrally. A node that started before a
        // tenant was added advertises the store-global agent (or the old tenants) and a node that started
        // after advertises the per-tenant agents; that is the same release, and judging it different put
        // every new tenant's agents on the newer nodes only.
        if (scheme.EqualsIgnoreCase(EventSubscriptionAgentFamily.SchemeName))
        {
            var goldKeys = capabilityKeysFor(pool[0], scheme, filter);
            return pool.Skip(1).All(node => goldKeys.SequenceEqual(capabilityKeysFor(node, scheme, filter)));
        }

        var gold = pool[0].OrderedCapabilitiesForScheme(scheme).Where(filter);

        foreach (var node in pool.Skip(1))
        {
            var matching = node.OrderedCapabilitiesForScheme(scheme).Where(filter);

            if (!gold.SequenceEqual(matching))
            {
                return false;
            }
        }

        return true;
    }

    private static List<string> capabilityKeysFor(Node node, string scheme, Func<Uri, bool> filter)
    {
        return node.OrderedCapabilitiesForScheme(scheme)
            .Where(filter)
            .Select(x => EventSubscriptionAgentFamily.CapabilityKeyOf(x) ?? x.ToString())
            .Distinct(StringComparer.Ordinal)
            .OrderBy(x => x, StringComparer.Ordinal)
            .ToList();
    }

    /// <summary>
    /// Attempts to redistribute agents for a given agent type evenly
    /// across the known, executing nodes with minimal disruption. This version assumes
    /// that there is some blue/green deployment capability matching
    /// </summary>
    /// <param name="scheme"></param>
    /// <exception cref="InvalidOperationException"></exception>
    public void DistributeEvenlyWithBlueGreenSemantics(string scheme)
    {
        DistributeEvenlyWithBlueGreenSemantics(scheme, _ => true);
    }

    /// <summary>
    ///     Same as <see cref="DistributeEvenlyWithBlueGreenSemantics(string)" />, restricted to the agents of
    ///     the scheme matching <paramref name="filter" />. Agents outside the filter are left completely
    ///     untouched so one scheme can be distributed in several independent passes.
    /// </summary>
    /// <exception cref="InvalidOperationException"></exception>
    public void DistributeEvenlyWithBlueGreenSemantics(string scheme, Func<Uri, bool> filter)
    {
        if (_nodes.Count == 0)
        {
            throw new InvalidOperationException("There are no active nodes");
        }

        // GH-5601: only the nodes running this scheme's workload take part, which also makes a node outside it
        // invisible to the "same capabilities everywhere" question
        withinWorkload(scheme, filter, () => distributeEvenlyWithBlueGreenSemantics(scheme, filter));
    }

    private void distributeEvenlyWithBlueGreenSemantics(string scheme, Func<Uri, bool> filter)
    {
        var nodes = pool;

        markBuilds(AvailableAgentsForScheme(scheme, filter));

        if (AllNodesHaveSameCapabilities(scheme, filter))
        {
            // marten#6420: what builds is spread on its own, or one node could end up with most of it
            DistributeEvenly(scheme, uri => filter(uri) && !_agents[uri].IsBuilding);
            DistributeEvenly(scheme, uri => filter(uri) && _agents[uri].IsBuilding);
            return;
        }

        var agents = MatchAgentsToCapableNodesFor(scheme, filter);

        if (agents.Count == 0)
        {
            return;
        }

        if (!HasWarmupNodes)
        {
            blueGreenPass(agents, nodes);
            return;
        }

        // GH-4569: serving and warm-up nodes as two independent pools, for the same reason as in
        // DistributeByGroupAffinity: each pool's ceiling over its own nodes and its own agents. An agent no node
        // declares has no candidate in either pool and stays unassigned, exactly as without warm-up nodes.
        var warmupAgents = agents
            .Where(a => a.CandidateNodes.Count > 0 && a.CandidateNodes.All(n => n.IsWarmup))
            .ToList();

        blueGreenPass(agents.Except(warmupAgents).ToList(), nodes.Where(x => !x.IsWarmup).ToList());
        blueGreenPass(warmupAgents, nodes.Where(x => x.IsWarmup).ToList());
    }

    private void blueGreenPass(IReadOnlyList<Agent> agents, IReadOnlyList<Node> nodes)
    {
        if (agents.Count == 0 || nodes.Count == 0)
        {
            noNodeInThePool(agents);
            return;
        }

        if (nodes.Count == 1)
        {
            // Only the agents this node can run: with a single node of a pool, every candidate of the pool's
            // agents is that node, except an agent nobody declares, which blue/green leaves unassigned.
            var node = nodes.Single();
            foreach (var agent in agents.Where(x => x.CandidateNodes.Contains(node))) node.Assign(agent);

            return;
        }

        // marten#6420: a version that is being rolled out is placed after, and apart from, everything that is served
        var rollout = findRollout(agents, nodes);
        if (rollout != null) agents = agents.Except(rollout.Builds).ToList();

        // Per-node counts must only consider the agents in this pass; see DistributeEvenly above.
        var agentSet = agents.ToHashSet();
        int countOn(Node node) => node.Agents.Count(agentSet.Contains);

        var spread = (double)agents.Count / nodes.Count;
        var minimum = (int)Math.Floor(spread);
        var maximum = (int)Math.Ceiling(spread); // this is helpful to reduce the number of assignments

        // First, pair down number of running agents if necessary. Might have to steal some later.
        // GH-4591: pinned agents are never detached here; see Node.ExtrasAboveCeiling.
        // marten#6420: nor is anything during a rollout, when it stays until its node goes.
        foreach (var node in rollout == null ? nodes : [])
        {
            foreach (var agent in node.ExtrasAboveCeiling(agentSet.Contains, maximum))
            {
                agent.Detach();
            }
        }

        // GH-4886 follow-up: this pass's per-node counts, taken once after the ceiling pass and kept current
        // as agents are placed, instead of recounting a node's agents through the set on every placement --
        // quadratic in the agent count at fleet scale.
        var counts = nodes.ToDictionary(x => x, countOn);
        int placed(Node node) => counts[node];

        // In the missing, we're going to put the agents up top that can be supported in fewer places
        var missing = agents.Where(x => x.AssignedNode == null).OrderBy(x => x.CandidateNodes.Count).ToList();
        foreach (var agent in missing)
        {
            // GH-4592: among the nodes CAPABLE of this agent, prefer the ones with headroom and the
            // lighter advertised load — a preference, never a filter, because the candidate set here is
            // already narrowed by declared capability and a second hard constraint can empty it. An
            // agent with one capable node still goes to that node even when it is over the line, which
            // is the right answer: a version's agent not running at all during a blue/green rollout is
            // worse than it running on a busy node.
            //
            // With capacity-aware assignment off, every node is accepting and none advertises a load, so
            // this is the original "first under the minimum, else least loaded" behavior unchanged.
            var candidate = rollout?.HostFor(agent.CandidateNodes, [], placed, maximum)
                ?? InCapacityOrder(agent.CandidateNodes.Where(x => placed(x) < minimum), placed)
                    .FirstOrDefault()
                ?? InCapacityOrder(agent.CandidateNodes, placed).FirstOrDefault();

            if (candidate != null)
            {
                candidate.Assign(agent);
                counts[candidate]++;
            }
        }

        if (rollout != null)
        {
            // A single database, so there is nothing to keep together: every agent is placed on its own
            placeBuilds(rollout, nodes, uri => uri.AbsoluteUri, nodesByGroup([], uri => uri.AbsoluteUri));
        }
    }

}
