using Bobcat;
using Bobcat.Xunit;

namespace ActorTests.Specs.Planned;

// GH-6947. Part 4, planned, not built: version-aware assignment, which goes with the agent handover work (GH-6925).
// Part 1, placing an actor type by a key, is built: see placing_actors_by_a_key.cs. Parts 2 and 3 are built for GH-7059.
// Not reopened: no pinning of one actor to one node, no placement directory, no live migration. A slot stays a pure
// function of the actor's identity.
//
// Decided (10.2, GH-7059): the marks a node carries are a new concept, node labels (opts.Durability.NodeLabels), not a
// reuse of NodeWorkloads, which is a fixed set of Wolverine's own tiers. They travel as capability markers, so no node
// table changes. Decided (GH-7059): a pin outlasts its node by naming a label (AgentRestrictions.PinAgentToNodeLabel), and
// waits while no live node carries it.
// Deferred (10.3): preferring the newest nodes during a rolling deploy goes with the agent handover work (GH-6925).
//
// Made real, in TwoNodes/slots_kept_to_labelled_nodes.cs:
//   - "Slots kept to the nodes with a label": the import slots all run on the one node labelled for imports.
//   - "... when no such node is alive": the slots stay unassigned and the leader reports NoNodeWithLabels. CHANGED: the
//     report is the slot agents' UnplacedReason in the leader's assignment grid (what CritterWatch reads) and a warning.
//   - "... when a labelled node joins": the waiting slots start on it.
//   - "A slot pinned to a node label": the pin survives the node restarting under a new number. CHANGED: the pin names a
//     node label ("big-disk"), not the node, and the specification uses a slot of the default topology.
[BobcatFeature("Planned: version-aware slot assignment (GH-6947, part 4)")]
public class slot_placement_6947
{
    [BobcatSpec(Pending = true, Rule = "IF DECIDED: preferring the newest nodes stays in this issue, and a slot that has to move during a rolling deploy moves once")]
    public void a_slot_that_has_to_move_goes_to_a_node_on_the_newest_version()
    {
        // Given three nodes on the old version, one of which owns a device's slot
        // And a rolling deploy has already replaced one of the other two with a node on the new version

        // When the node that owns the device's slot is stopped for its turn in the deploy

        // Then the slot moves to the node on the new version, not to the remaining node on the old version
        // And the slot does not move again during the rest of the deploy
    }
}
