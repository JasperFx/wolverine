using Bobcat;
using Bobcat.Xunit;

namespace ActorTests.Specs.Planned;

// GH-6946. Planned, not built. An actor's slot is worked out from its identity and the number of slots, so every node
// has to agree on a topology's layout: the slot count, the way identities are hashed, and how each actor type on it is
// placed. This work records the layout, checks a starting node against it, and gives a deliberate way to change it
// while the cluster is stopped.
//
// Open question (Jeremy's): does a node that disagrees with the recorded layout refuse to start its actor slots
// (proposed), or start and log an error?
// Open question (Jeremy's): is growing a topology without a full stop worth designing later? Not proposed now.
// Open question (Jeremy's): where does the record live for stores that are not relational (GH-6951, GH-6952)?
// Not settled in the issue: whether the step that changes the layout waits for the messages still in the old slots
// or moves them (the issue first has to find out what happens to them today). The specifications only say none is lost.
// Not settled in the issue: what a node whose layout disagrees does when no other node is alive and the deliberate
// step was not used.
[BobcatFeature("Planned: nodes must agree on an actor topology's layout (GH-6946)")]
public class topology_layout_guard_6946
{
    [BobcatSpec(Pending = true, Rule = "The first node to start with a layout records it")]
    public void the_first_node_records_the_topologys_layout()
    {
        // Given a new application whose actors live on a topology of 8 slots
        // And no layout has been recorded for that topology

        // When the first node starts

        // Then the topology's layout is recorded under the topology's name: 8 slots, the version of the hashing,
        // and a fingerprint of how each actor type on it is placed
        // And the node starts its actor slots
    }

    [BobcatSpec(Pending = true, Rule = "A node that agrees with the recorded layout starts as usual")]
    public void a_single_node_restarting_with_the_same_layout_is_unaffected()
    {
        // Given a single node whose actors live on a topology of 8 slots, recorded as 8 slots
        // And a registered device with the reading 20.5

        // When the node restarts with the same configuration, and the device receives the reading 21.0

        // Then the node starts its actor slots
        // And the device has the readings 20.5 and 21.0
    }

    [BobcatSpec(Pending = true, Rule = "A node that agrees with the recorded layout starts as usual")]
    public void a_second_node_with_the_same_layout_joins()
    {
        // Given a running node whose actors live on a topology of 8 slots, recorded as 8 slots

        // When a second node starts with the same configuration

        // Then the second node starts, and takes its share of the 8 slots
    }

    [BobcatSpec(Pending = true, Rule = "IF DECIDED: a node that disagrees with the recorded layout while other nodes are alive does not start its actor slots")]
    public void a_node_with_a_different_slot_count_refuses()
    {
        // Given a running node whose actors live on a topology of 8 slots, recorded as 8 slots

        // When a second node starts with that topology set to 12 slots

        // Then the second node does not start its actor slots
        // And its failure names the topology and both slot counts, 8 and 12
        // And the first node goes on owning all 8 slots
    }

    [BobcatSpec(Pending = true, Rule = "IF DECIDED: a node that disagrees with the recorded layout while other nodes are alive does not start its actor slots")]
    public void a_node_with_a_renamed_actor_type_refuses()
    {
        // Given a running node on which devices are known by the name "device"
        // And the layout was recorded with that name

        // When a second node starts on which the same actor type is known by the name "sensor"

        // Then the second node does not start its actor slots
        // And its failure says the placement of the topology's actor types differs from what is recorded
    }

    [BobcatSpec(Pending = true, Rule = "IF DECIDED: a node that disagrees with the recorded layout while other nodes are alive does not start its actor slots")]
    public void a_node_that_places_a_type_by_tenant_when_the_others_do_not_refuses()
    {
        // Given a running node on which devices are placed by their whole identity
        // And the layout was recorded that way

        // When a second node starts on which devices are placed by their tenant

        // Then the second node does not start its actor slots
        // And its failure says the placement of the topology's actor types differs from what is recorded
    }

    [BobcatSpec(Pending = true, Rule = "IF DECIDED: a node that disagrees with the recorded layout while other nodes are alive does not start its actor slots")]
    public void a_node_that_moves_a_type_onto_slots_of_its_own_refuses()
    {
        // Given a running node on which imports share the application's 8 slots
        // And the layout was recorded that way

        // When a second node starts on which imports have 4 slots of their own

        // Then the second node does not start its actor slots
        // And its failure says the placement of the topology's actor types differs from what is recorded
    }

    [BobcatSpec(Pending = true, Rule = "IF DECIDED: a node that disagrees with the recorded layout starts anyway and logs an error")]
    public void a_node_with_a_different_slot_count_starts_and_logs_an_error()
    {
        // Given a running node whose actors live on a topology of 8 slots, recorded as 8 slots

        // When a second node starts with that topology set to 12 slots

        // Then the second node starts its actor slots
        // And an error is logged that names the topology and both slot counts, 8 and 12
    }

    [BobcatSpec(Pending = true, Rule = "The layout is only changed deliberately, with every other node stopped")]
    public void the_change_of_layout_is_refused_while_another_node_is_alive()
    {
        // Given two running nodes whose actors live on a topology of 8 slots, recorded as 8 slots

        // When the deliberate change of that topology to 12 slots is asked for

        // Then the change is refused, because another node is alive
        // And the recorded layout is still 8 slots
    }

    [BobcatSpec(Pending = true, Rule = "The layout is only changed deliberately, with every other node stopped")]
    public void the_change_of_layout_writes_the_new_record()
    {
        // Given every node is stopped
        // And the actors live on a topology recorded as 8 slots

        // When the deliberate change of that topology to 12 slots is carried out

        // Then the recorded layout is 12 slots
        // And nodes that start with 12 slots start their actor slots as usual
    }

    [BobcatSpec(Pending = true, Rule = "A deliberate change of layout loses no actor, no message and no reminder")]
    public void every_actor_is_found_by_its_new_slot_after_the_change()
    {
        // Given every node is stopped
        // And 100 devices are registered on a topology recorded as 8 slots, each with the reading 20.5

        // When the topology is deliberately changed to 12 slots, a node starts, and each device receives the reading 21.0

        // Then each of the 100 devices has the readings 20.5 and 21.0
        // And each device is held in memory in the slot its identity gives among 12
        // And the registry lists all 100 devices by their new slots
    }

    [BobcatSpec(Pending = true, Rule = "A deliberate change of layout loses no actor, no message and no reminder")]
    public void messages_waiting_in_the_old_slots_are_not_lost()
    {
        // Given every node is stopped
        // And 50 numbered readings for devices are still waiting, unhandled, in the slots of a topology recorded as 8 slots

        // When the topology is deliberately changed to 12 slots, and a node starts

        // Then every one of the 50 readings is handled exactly once, by the device it was sent to
    }

    [BobcatSpec(Pending = true, Rule = "A deliberate change of layout loses no actor, no message and no reminder")]
    public void a_reminder_follows_its_actor_to_the_new_slot()
    {
        // Given every node is stopped
        // And a device on a topology recorded as 8 slots has a reminder that it went quiet, due in 15 minutes

        // When the topology is deliberately changed to 12 slots, a node starts, and 15 minutes pass

        // Then the device handles its reminder once, in the slot its identity gives among 12
    }
}
