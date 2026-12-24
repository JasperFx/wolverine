using Bobcat;
using Bobcat.Xunit;

namespace ActorTests.Specs.Planned;

// GH-6945. Planned, not built. The fence that keeps a hung owner off a database-queue slot already exists (a lock the
// database enforces, held by the slot's listener), but it is off by default, no actor specification uses it, and the
// actor documentation does not mention it. This work is the default, the specifications and the edges: a lost lock,
// a frozen process, and broker slots.
//
// Open question (Jeremy's): for actor slots on database queues, is the fence on by default (proposed), opt-in with a
// warning at startup when the nodes share the slots, or a matter of documentation only?
// Open question (Jeremy's): RabbitMQ slot queues do not declare a single active consumer today. Is that a bug to fix
// now, for every global partitioned topology on RabbitMQ, or part of this plan?
// Open question (Jeremy's): is a lease with an expiry worth having for a frozen process, or is "safe but stalled,
// and visible" enough? Proposed: do not build the lease.
// Not settled in the issue: how a RabbitMQ slot queue that already exists would gain a single active consumer
// (a migration or an opt-in), since a queue cannot be declared again with a new argument.
[BobcatFeature("Planned: the hung-owner story for actor slots (GH-6945)")]
public class hung_owner_fence_6945
{
    [BobcatSpec(Pending = true, Rule = "With the fence on, an actor is never in memory on two nodes, even when the old owner never hears its slot moved")]
    public void the_new_owner_waits_while_the_old_owner_still_holds_the_slot()
    {
        // Given two nodes, with slots on database queues and the fence on
        // And a device with the reading 20.5 is held in memory on the first node, which owns its slot
        // And the slot is given to the second node, and the first node never hears of it

        // When the reading 21.0 is sent to the device

        // Then the second node is waiting for the slot, and reads nothing from it
        // And the device is not held in memory on the second node
        // And the reading 21.0 is handled once, on the first node
    }

    [BobcatSpec(Pending = true, Rule = "With the fence on, an actor is never in memory on two nodes, even when the old owner never hears its slot moved")]
    public void the_new_owner_takes_over_when_the_old_owners_session_ends()
    {
        // Given two nodes, with slots on database queues and the fence on
        // And the slot of a device with the reading 20.5 was given to the second node, which is waiting for it
        // And the first node, which still holds the slot, never heard that it moved

        // When the first node's session with the database ends, and the reading 21.0 is sent to the device

        // Then the second node starts reading the slot
        // And the device has the readings 20.5 and 21.0, in that order
        // And at no time was the device held in memory on both nodes
    }

    [BobcatSpec(Pending = true, Rule = "With the fence off, the version check still keeps an actor's state right, but both nodes' handlers run")]
    public void two_owners_without_the_fence_keep_the_state_right_at_the_cost_of_running_twice()
    {
        // Given two nodes, with slots on database queues and the fence off
        // And a device with the reading 20.5 is held in memory on the first node, which owns its slot
        // And the slot is given to the second node, and the first node never hears of it

        // When one reading is sent to the device through each node at the same moment

        // Then the handlers on both nodes ran for the device
        // And one of the two readings failed its version check and was retried against the state the other saved
        // And the device has the reading 20.5 and each of the two new readings exactly once
    }

    [BobcatSpec(Pending = true, Rule = "A slot that loses its fence stops at once, without waiting to be told")]
    public void a_slot_whose_lock_is_lost_stops_its_mailboxes_and_forgets_its_actors()
    {
        // Given a node that owns a slot on database queues, with the fence on
        // And devices A and B of that slot are held in memory, with readings waiting in their mailboxes

        // When the connection that holds the slot's lock fails

        // Then the slot stops handling the readings waiting in its mailboxes, at once
        // And devices A and B are no longer held in memory on that node
        // And the slot's health is reported as unhealthy, with the lock lost
    }

    [BobcatSpec(Pending = true, Rule = "A frozen owner keeps its lock, so its slot stands still but is never read twice")]
    public void the_new_owner_waits_for_a_frozen_owner_and_says_who_holds_the_lock()
    {
        // Given two nodes, with slots on database queues and the fence on
        // And the first node owns a device's slot, and its process is frozen without losing its database session
        // And the slot is given to the second node

        // When the reading 21.0 is sent to the device

        // Then the reading 21.0 waits, and is handled by neither node
        // And the second node's health for that slot is degraded, and names the first node as holding the lock
    }

    [BobcatSpec(Pending = true, Rule = "A frozen owner keeps its lock, so its slot stands still but is never read twice")]
    public void the_new_owner_takes_the_slot_when_the_frozen_owner_dies()
    {
        // Given two nodes, with slots on database queues and the fence on
        // And the first node is frozen while holding a slot's lock, and the second node is waiting for that slot
        // And the reading 21.0 for a device in the slot is waiting

        // When the first node's process is killed

        // Then the second node starts reading the slot
        // And the device handles the reading 21.0 once
    }

    [BobcatSpec(Pending = true, Rule = "A single node on SQLite slots needs no fence")]
    public void actors_on_sqlite_slots_run_without_a_fence()
    {
        // Given actors on SQLite slots, in an application that runs as a single node

        // When the application starts

        // Then its slots hold no lock on the database
        // And the application starts without a warning about the fence
    }

    [BobcatSpec(Pending = true, Rule = "It is established by a specification whether two nodes can both read one RabbitMQ slot")]
    public void two_nodes_listening_to_one_rabbitmq_slot_are_observed()
    {
        // Given two nodes, with slots on RabbitMQ queues
        // And both nodes are listening to the same slot's queue

        // When 100 numbered readings are sent to devices in that slot

        // Then it is recorded how many of the readings each node received
        // And that finding goes into the per-transport table of what keeps a second reader off a slot
    }

    [BobcatSpec(Pending = true, Rule = "IF DECIDED: the fence is on by default for actor slots on database queues")]
    public void actor_slots_on_database_queues_are_fenced_without_being_asked()
    {
        // Given actors with slots on database queues, and nothing said about the fence

        // When the application starts and a node takes a slot

        // Then that slot's listener holds the database's lock for the slot, on a connection of its own
        // And listeners that are not actor slots are fenced only if the application asked for it
    }

    [BobcatSpec(Pending = true, Rule = "IF DECIDED: the fence is on by default for actor slots on database queues")]
    public void an_application_can_turn_the_default_fence_off()
    {
        // Given actors with slots on database queues
        // And the application says its actor slots are not to be fenced

        // When the application starts and a node takes a slot

        // Then that slot's listener holds no lock, and opens no extra connection
    }

    [BobcatSpec(Pending = true, Rule = "IF DECIDED: the fence stays opt-in, and an unfenced actor topology is warned about at startup")]
    public void an_unfenced_actor_topology_in_a_cluster_logs_a_warning()
    {
        // Given actors with slots on database queues, and the fence off
        // And the application's nodes share the slots between them

        // When the application starts

        // Then a warning says the actor slots are not fenced, and what a hung owner can then do
        // And the application starts
    }

    [BobcatSpec(Pending = true, Rule = "IF DECIDED: RabbitMQ slot queues are declared so that the broker lets only one node read a slot")]
    public void only_one_node_reads_a_rabbitmq_slot()
    {
        // Given two nodes, with slots on RabbitMQ queues
        // And both nodes are listening to the same slot's queue

        // When 100 numbered readings are sent to devices in that slot

        // Then all 100 readings are received by one node, and none by the other
        // And when that node goes away, the other starts receiving the slot's messages
    }

    [BobcatSpec(Pending = true, Rule = "IF DECIDED: a lease with an expiry is built for a frozen owner")]
    public void a_frozen_owners_hold_on_its_slot_expires()
    {
        // Given two nodes, with slots on database queues and the fence on
        // And the first node is frozen while holding a slot, and its hold expires after 30 seconds
        // And the second node is waiting for that slot

        // When 30 seconds pass

        // Then the second node starts reading the slot, though the first node's process is still frozen
    }
}
