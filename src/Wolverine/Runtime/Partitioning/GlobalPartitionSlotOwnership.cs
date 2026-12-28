using Wolverine.Configuration;
using Wolverine.Runtime.Agents;
using Wolverine.Transports;

namespace Wolverine.Runtime.Partitioning;

/// <summary>
///     GH-7027. One slot of a global partitioned topology (actors' sharded slots included), and the node that owns it, if
///     any node does yet
/// </summary>
/// <param name="Slot">The slot endpoint</param>
/// <param name="Agent">The exclusive listener agent that owns the slot</param>
/// <param name="OwnerNodeNumber">The assigned number of the node that owns the slot, or null while no node does</param>
internal record GlobalPartitionSlotOwner(Uri Slot, Uri Agent, int? OwnerNodeNumber);

/// <summary>
///     GH-7027. Which node owns each slot of the application's global partitioned topologies. A slot nobody owns has no
///     listener anywhere in the cluster, so a message for one of its groups waits until the leader assigns it
/// </summary>
internal static class GlobalPartitionSlotOwnership
{
    /// <summary>
    ///     The slots of every global partitioned topology: the exclusive listeners of a sharded topology. Listen-only slots
    ///     follow the publish target's slot with the same index and have no agent of their own, so they are left out
    /// </summary>
    public static IReadOnlyList<Endpoint> Slots(IWolverineRuntime runtime)
        => runtime.Endpoints.ExclusiveListeners().Where(x => x.UsedInShardedTopology).ToList();

    /// <summary>
    ///     The owner of each of <paramref name="slots" />. Under <see cref="DurabilityMode.Balanced" />, a slot is owned when
    ///     this node runs its agent, or when a live node's persisted agent assignments include it. In any other mode only
    ///     this node can own a slot, and owns it while it listens to it: under <see cref="DurabilityMode.Solo" /> it starts
    ///     every slot listener as it starts
    /// </summary>
    public static async Task<IReadOnlyList<GlobalPartitionSlotOwner>> FindAsync(IWolverineRuntime runtime,
        IReadOnlyList<Endpoint> slots, CancellationToken token)
    {
        if (slots.Count == 0) return [];

        var self = runtime.DurabilitySettings.AssignedNodeNumber;
        var running = runtime is WolverineRuntime wolverine ? wolverine.AllRunningAgentUris().ToHashSet() : [];

        IReadOnlyList<WolverineNode> live = [];
        if (runtime.Options.Durability.Mode == DurabilityMode.Balanced)
        {
            var staleTime = runtime.DurabilitySettings.Clock.GetUtcNow()
                .Subtract(runtime.Options.Durability.StaleNodeTimeout);
            var nodes = await runtime.Storage.Nodes.LoadAllNodesAsync(token);
            live = nodes.Where(x => x.LastHealthCheck >= staleTime).ToList();
        }

        var owners = new List<GlobalPartitionSlotOwner>(slots.Count);
        foreach (var slot in slots)
        {
            var agent = ExclusiveListenerAgent.AgentUriFor(slot);
            int? owner = null;

            if (running.Contains(agent) || isListeningHereWithoutAgents(runtime, running, slot))
            {
                owner = self;
            }
            else if (live.FirstOrDefault(x => x.ActiveAgents.Contains(agent)) is { } node)
            {
                owner = node.AssignedNodeNumber;
            }

            owners.Add(new GlobalPartitionSlotOwner(slot.Uri, agent, owner));
        }

        return owners;
    }

    // Outside Balanced there is no assignment grid: a Solo node starts its slot listeners directly as it starts (not as
    // exclusive listener agents), and a mode without node agents starts no agent at all. The slot's listener is the fact
    private static bool isListeningHereWithoutAgents(IWolverineRuntime runtime, HashSet<Uri> running, Endpoint slot)
    {
        if (runtime.Options.Durability.Mode == DurabilityMode.Balanced)
        {
            return false;
        }

        return runtime.Endpoints.FindListeningAgent(slot.Uri) is { Status: not ListeningStatus.Stopped };
    }
}
