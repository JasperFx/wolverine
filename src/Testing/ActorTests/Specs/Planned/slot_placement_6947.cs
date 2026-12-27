using Bobcat;
using Bobcat.Xunit;

namespace ActorTests.Specs.Planned;

// GH-6947. Parts 2 to 4, planned, not built: a topology's slots kept to the nodes that are marked for them, pins that
// outlast their node, and version-aware assignment. Part 1, placing an actor type by a key, is built: see
// placing_actors_by_a_key.cs. Not reopened: no pinning of one actor to one node, no placement directory, no live
// migration. A slot stays a pure function of the actor's identity.
//
// Deferred (10.2): whether the marks a node carries are a new concept or a reuse of NodeWorkloads.
// Deferred (10.3): preferring the newest nodes during a rolling deploy goes with the agent handover work (GH-6925).
// Not settled in the issue: how a pin outlasts its node, by naming something stable in place of a node number or by
// lying dormant while the node is away. To be decided with GH-6925. Only the outcome is specified below.
[BobcatFeature("Planned: node constraints for slots (GH-6947, parts 2 to 4)")]
public class slot_placement_6947
{
    [BobcatSpec(Pending = true, Rule = "A topology's slots run only on the nodes that are marked for it")]
    public void the_import_slots_all_run_on_the_one_node_marked_for_imports()
    {
        // Given three nodes that share the slots between them, and only the first is marked for imports
        // And imports have 4 slots of their own, which may run only on nodes marked for imports

        // When the cluster has settled

        // Then all 4 import slots are owned by the first node
        // And none is owned by the second or the third node
    }

    [BobcatSpec(Pending = true, Rule = "A topology's slots run only on the nodes that are marked for it")]
    public void with_no_marked_node_alive_the_slots_stay_unassigned_and_that_is_reported()
    {
        // Given three nodes that share the slots between them, and only the first is marked for imports
        // And imports have 4 slots of their own, all owned by the first node

        // When the first node stops

        // Then the 4 import slots are owned by no node
        // And it is reported that no live node qualifies to run them
        // And neither the second nor the third node takes an import slot
    }

    [BobcatSpec(Pending = true, Rule = "A topology's slots run only on the nodes that are marked for it")]
    public void the_slots_move_to_a_second_marked_node_when_one_starts()
    {
        // Given two running nodes that are not marked for imports
        // And the 4 import slots are owned by no node, because the one node marked for imports has stopped

        // When another node marked for imports starts

        // Then all 4 import slots are owned by that node
        // And an import that was waiting handles its next message there
    }

    [BobcatSpec(Pending = true, Rule = "A slot pinned to a node is still pinned after that node restarts")]
    public void a_pin_survives_its_node_restarting()
    {
        // Given three nodes that share the slots between them
        // And the first import slot is pinned to the node with the big disk

        // When that node restarts and rejoins the cluster

        // Then the first import slot is owned by that node again
        // And the pin is still in place
    }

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
