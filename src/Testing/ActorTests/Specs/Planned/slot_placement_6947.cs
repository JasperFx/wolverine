using Bobcat;
using Bobcat.Xunit;

namespace ActorTests.Specs.Planned;

// GH-6947. Planned, not built. Two ways to say where actors live without pinning one actor: an actor type may be
// placed by a key worked out from its identity, so related actors share a slot, and a topology's slots may be kept to
// the nodes that are marked for them. Not reopened: no pinning of one actor to one node, no placement directory, no
// live migration. A slot stays a pure function of the actor's identity.
//
// Open question (Jeremy's): is placement by a key enough by itself for a first version? The node constraints, the
// lasting pins and the version-aware assignment are agent assignment features that actors would benefit from.
// Open question (Jeremy's): are the marks a node carries a new concept, or a reuse of what nodes already declare?
// Open question (Jeremy's): does preferring the newest nodes during a rolling deploy belong here, or with the agent
// handover work (GH-6925)?
// Not settled in the issue: how a pin outlasts its node, by naming something stable in place of a node number or by
// lying dormant while the node is away. To be decided with GH-6925. Only the outcome is specified below.
// Not settled in the issue: the helper that places one actor type by another type's key is named as a need, with no
// behaviour of its own beyond the two types sharing a slot.
[BobcatFeature("Planned: placement keys and node constraints for slots (GH-6947)")]
public class slot_placement_6947
{
    [BobcatSpec(Pending = true, Rule = "Actors placed by the same key always share a slot")]
    public void an_orders_lines_live_in_the_orders_slot()
    {
        // Given orders and order lines on one topology of 8 slots
        // And an order line is placed by the part of its id before the slash, which is its order's id

        // When order "order-123" and its lines "order-123/line-4" and "order-123/line-7" each receive a message

        // Then all three are held in memory in the same slot, on the same node
    }

    [BobcatSpec(Pending = true, Rule = "A message between actors that share a slot never leaves the node")]
    public void an_order_line_reaches_its_order_without_leaving_the_node()
    {
        // Given two nodes that share the slots between them
        // And order "order-123" and its line "order-123/line-4" are placed by the same key

        // When the line, while handling a message, sends a message to its order

        // Then the order handles the message on the same node as the line
        // And the message was never sent through the slot's queue on the transport
    }

    [BobcatSpec(Pending = true, Rule = "The slot of an actor is still worked out from its identity alone, on every node")]
    public void every_sender_works_out_the_same_slot_without_a_lookup()
    {
        // Given two nodes that share the slots between them
        // And an order line is placed by the part of its id before the slash

        // When a message for line "order-123/line-4" is sent from each of the two nodes

        // Then both messages arrive in the same slot, in the line's one mailbox
        // And neither sender looked up where the line lives
    }

    [BobcatSpec(Pending = true, Rule = "The registry still finds actors that are placed by a key")]
    public void the_registry_lists_keyed_actors_by_their_slot()
    {
        // Given order "order-123" and its lines "order-123/line-4" and "order-123/line-7" are registered,
        // placed by the same key

        // When the registry is asked how many actors are in each slot

        // Then the order and both lines are counted in the one slot they share
        // And looking up line "order-123/line-4" names that slot and the node that owns it
    }

    [BobcatSpec(Pending = true, Rule = "Placing a tenant's actors together keeps working as it does today")]
    public void a_tenants_actors_still_share_a_slot()
    {
        // Given devices are placed by their tenant
        // And tenant "red" has devices A, B and C

        // When each of the three devices receives a reading

        // Then all three are held in memory in the same slot
        // And each one still handles its messages in a mailbox of its own
    }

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
