using Bobcat;
using Bobcat.Xunit;

namespace ActorTests.Specs.Planned;

// GH-6950. Documentation corrections and additions: no product change. The issue's statements describe SHIPPED
// behaviour, so each corrected sentence in the docs can be reviewed against a specification.
//
// Made real, in the folder above. Where running one showed the issue's statement to be wrong, the real specification
// says what the code does:
//   - Idle passivation and the completed purge on the application's clock: already "Idle passivation" and "Keeping
//     completed actors", whose time is the application's clock.
//   - Last activity: "The actor registry". It is stamped from the application's clock when the actor is recorded,
//     and CHANGED: a message an Active actor handles afterwards does not move it.
//   - An invoke leaves the owner's copy a version behind: already "Actor mailboxes" (a change from outside the
//     mailbox is caught by the version check).
//   - Invokes: "Invoking a message for an actor" and "An invoked message for an actor, and timeouts". CHANGED: two
//     overlapping invokes do not end with one failing. Both succeed; the loser runs again against a fresh load.
//     Two actors that invoke each other: the first actor's message is tried twice and dead-lettered, and each
//     attempt's pong and echo are saved.
//   - Members that are not saved: "Members that are not saved with an actor's state".
//   - What a slot loads when it starts: "A slot changes owner" and "Idle passivation". CHANGED: a type's idle timeout
//     does not decide it. A starting slot loads every Active actor, and leaves a Passivated one for its next message.
//
// Still Pending below, and why:
//   - Anything that needs two real nodes: an invoke from a node that does not own the slot, and how long a killed
//     or a stopped node's slots have no owner.
//   - The hung-owner fence, back pressure from one hot actor, and the storage refusals (RavenDB, CosmosDB, event
//     sourcing through EF Core): not attempted yet.
//   - The last spec (a message store with no actor tables) is from a comment on GH-6953 that says it was read from
//     the code and not verified by running it. Confirm it before making it real.
//
// "Invoked" below means a message for an actor that the caller runs and waits on (InvokeAsync), as opposed to one
// that is sent to the actor.
//
// Not specified, and why:
//   - "Anything that works on a global partitioned topology works for actors" is a statement about which slot
//     transports have actor tests, not a behaviour. It follows slot transport coverage GH-6938.
//   - What goes wrong when the slot count, an actor type's alias, tenant placement or a type's own topology is
//     changed node by node: the issue asks for it to be written down without saying what it is (GH-6946 adds the guard).
//   - "A handler in a mailbox is not cancelled when its slot is released": the issue says this is from reading the
//     code and must be confirmed first.
[BobcatFeature("Planned: the actor documentation matches what actors already do (GH-6950)")]
public class actor_docs_corrections_6950
{
    [BobcatSpec(Pending = true, Rule = "An invoked message for an actor runs on the calling node, against its own copy from storage")]
    public void an_invoked_message_runs_on_the_node_that_invoked_it()
    {
        // Given two nodes, and device A's slot is owned by the first
        // And device A has handled a reading of 20.5 and is held in memory on the first node

        // When the second node invokes a reading of 21.0 for device A

        // Then the reading is handled on the second node, against a copy of device A it loaded from storage
        // And nothing was put in device A's mailbox
        // And device A's saved readings are 20.5 and 21.0
    }

    [BobcatSpec(Pending = true, Rule = "A killed node's slots start elsewhere once the node is noticed missing, about a minute later with the default settings")]
    public void a_killed_nodes_slots_wait_for_the_stale_node_timeout()
    {
        // Given two nodes with the default settings: a node is stale after 1 minute, and health is checked every 10 seconds
        // And device A's slot is owned by the first node

        // When the first node is killed

        // Then device A's slot has no owner for at least 1 minute
        // And the second node starts device A's slot no later than about 1 minute and 10 seconds after the kill
        // And a reading sent to device A in between is handled once the slot has started, and is not lost
    }

    [BobcatSpec(Pending = true, Rule = "A cleanly stopped node's slots start elsewhere at the leader's next health check, about 10 seconds with the default settings")]
    public void a_stopped_nodes_slots_start_at_the_leaders_next_check()
    {
        // Given two nodes with the default settings, where health is checked every 10 seconds
        // And device A's slot is owned by the node that is not the leader

        // When that node is stopped cleanly

        // Then it stops all of its slots before it is gone
        // And the leader starts device A's slot at its next health check, within about 10 seconds
    }

    [BobcatSpec(Pending = true, Rule = "The lock that fences a hung owner of a database queue slot is off unless the application turns it on")]
    public void by_default_an_owner_holds_no_database_lock_for_its_slots()
    {
        // Given an application with its actor slots on database queues and the default settings

        // When a node owns 4 slots

        // Then the node holds no database lock for any of those slots
        // And it keeps no extra database connection open for them
    }

    [BobcatSpec(Pending = true, Rule = "The lock that fences a hung owner of a database queue slot is off unless the application turns it on")]
    public void with_the_fence_on_an_owner_holds_one_lock_and_one_connection_per_slot()
    {
        // Given an application with its actor slots on database queues, and the fence turned on

        // When a node owns 4 slots

        // Then the node holds 4 database locks, one for each slot it owns
        // And it keeps 4 database connections open to hold them
    }

    [BobcatSpec(Pending = true, Rule = "An actor that receives faster than it handles fills its slot's buffers, and back pressure then holds up the whole slot")]
    public void one_hot_actor_applies_back_pressure_to_its_slot()
    {
        // Given devices A and B are in the same slot
        // And device A takes 1 second to handle each reading

        // When readings arrive for device A faster than one a second, until the slot's buffering limit is reached

        // Then the slot stops taking in new messages until device A has worked some off
        // And a reading for device B waits with them, though device B itself is idle
    }

    [BobcatSpec(Pending = true, Rule = "An actor type kept in storage that cannot hold actors is refused when the application starts")]
    public void an_actor_type_stored_in_ravendb_or_cosmosdb_is_refused_at_startup()
    {
        // Given an application that turns actors on
        // And its device actor type is stored in RavenDB, or in CosmosDB

        // When the application starts

        // Then it fails to start, with an error that names the device actor type and says its storage cannot hold an actor
    }

    [BobcatSpec(Pending = true, Rule = "An actor type kept in storage that cannot hold actors is refused when the application starts")]
    public void an_event_sourced_actor_through_ef_core_is_refused_at_startup()
    {
        // Given an application that turns actors on
        // And its device actor type is event-sourced and stored through EF Core

        // When the application starts

        // Then it fails to start, with an error that names the device actor type
    }

    // Unverified: read from the code in a comment on GH-6953, not run. Confirm before making this real
    [BobcatSpec(Pending = true, Rule = "On a message store with no actor tables, actors run today with no registry and no durable reminders, and nothing says so")]
    public void actors_on_a_mysql_or_oracle_message_store_run_without_a_registry()
    {
        // Given an application whose message store is MySQL, or Oracle, and whose device actors are kept in lightweight saga tables
        // And the application turns actors on

        // When the application starts, and device A handles a reading of 20.5

        // Then the application starts without an error
        // And device A's reading is saved
        // And device A is not in the registry
        // And a reminder device A scheduled is not stored, and is gone when its slot next starts
    }
}
