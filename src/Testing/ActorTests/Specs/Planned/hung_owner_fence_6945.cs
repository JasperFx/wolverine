using Bobcat;
using Bobcat.Xunit;

namespace ActorTests.Specs.Planned;

// GH-6945. Planned, not built. The fence that keeps a hung owner off a database-queue slot already exists (a lock the
// database enforces, held by the slot's listener), but it is off by default, no actor specification uses it, and the
// actor documentation does not mention it. This work is the default, the specifications and the edges: a lost lock,
// a frozen process, and broker slots.
//
// Decided (8.1, revisited 12/28 for GH-7056): the fence is on by default for actor slots on PostgreSQL, SQL Server,
// MySQL and Oracle queues in Balanced mode, with an explicit opt-out that logs a warning at startup; a node whose Oracle
// user lacks EXECUTE on SYS.DBMS_LOCK fails at startup: built, "The database queue fence of a Balanced actor cluster". What an application that
// turns it off risks is "An actor's version conflicts": without a rule of its own, a second conflict is dead-lettered.
// Decided (8.2, revisited 12/28 for GH-7057): RabbitMQ actor slot queues get a single active consumer by default since
// 7.5, WithoutSingleActiveConsumer() opts out, and a slot queue that already exists without the argument is used as it
// is, with a warning: built, "A RabbitMQ slot with a single active consumer". To migrate an existing queue, it is
// deleted and declared again while the cluster is stopped.
// Decided (8.3): no lease with an expiry for a frozen owner: "safe but stalled", documented.
// Decided (8.4): the per-transport fencing table is in the docs, with a two-reader specification for Kafka, "A Kafka
// slot read by two nodes".
//
// Made real, in the folder above:
//   - A slot whose lock is lost: "The hung-owner fence of a database queue slot". CHANGED: the slot does not forget
//     its mailboxes. It holds them where they are, keeps no actor in memory, and goes on with them, in order, when it
//     has the lock back; if the slot moves instead, the held messages go back to the inbox for the next owner, as a
//     paused actor's do. A message already running finishes, and its copy of the actor is not kept. The health part
//     was already true (a lost lock is unhealthy) and the specification reads the fence status.
//   - Two nodes listening to one RabbitMQ slot: "A RabbitMQ slot read by two nodes". Both nodes handle some of the
//     slot's messages: the broker does nothing to keep a second reader off a slot.
//   - A single node on SQLite slots: "Actors on SQLite slots need no fence" (12/28).
//
// Still planned below: the two-node hung-owner specifications (the new owner waits, takes over when the old owner's
// session ends; without the fence both handlers run) and the frozen owner (the waiting node's degraded health names
// the node holding the lock; the new owner takes over when the frozen one dies).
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
}
