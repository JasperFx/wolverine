using Bobcat;
using Bobcat.Xunit;

namespace ActorTests.Specs.Planned;

// GH-6950. Planned, not built. Documentation corrections and additions: no product change. These specifications
// describe SHIPPED behaviour, as the issue states it, so each corrected sentence in the docs can be reviewed against
// one. They can be made real without product changes.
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
//   - The last spec in this file (a message store with no actor tables) is from a comment on GH-6953 that says it
//     was read from the code and not verified by running it. Confirm it before making it real.
[BobcatFeature("Planned: the actor documentation matches what actors already do (GH-6950)")]
public class actor_docs_corrections_6950
{
    [BobcatSpec(Pending = true, Rule = "Idle passivation and the purge of completed actors judge time on the application's clock")]
    public void an_actor_idle_by_the_applications_clock_is_passivated()
    {
        // Given device actors are passivated after 10 minutes idle
        // And device A handled its last reading at 12:00 by the application's clock

        // When the application's clock is moved forward to 12:11, and the slot next looks for idle actors

        // Then device A is not held in memory, and is registered as Passivated
    }

    [BobcatSpec(Pending = true, Rule = "Idle passivation and the purge of completed actors judge time on the application's clock")]
    public void a_completed_actors_registry_row_is_purged_by_the_applications_clock()
    {
        // Given completed file imports are kept in the registry for 1 hour
        // And import 7 completed at 12:00 by the application's clock

        // When the application's clock is moved forward to 13:01, and the slot next purges completed actors

        // Then import 7 is no longer in the registry
    }

    [BobcatSpec(Pending = true, Rule = "An actor's last activity is stamped from the application's clock")]
    public void last_activity_is_the_applications_time()
    {
        // Given the application's clock reads 12:00 on 1 January 2030

        // When device A handles a reading of 20.5

        // Then the registry shows device A's last activity as 12:00 on 1 January 2030
    }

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

    [BobcatSpec(Pending = true, Rule = "An invoke leaves the owner's copy one version behind, so the actor's next mailbox message fails the version check once and is retried")]
    public void the_next_sent_message_is_retried_once_after_an_invoke()
    {
        // Given device A has handled a reading of 20.5 and is held in memory on the node that owns its slot
        // And a reading of 21.0 has been invoked for device A

        // When a reading of 21.5 is sent to device A

        // Then its first attempt fails the version check, and the stale copy in memory is thrown away
        // And it is retried once against a fresh load, and succeeds
        // And device A's saved readings are 20.5, 21.0 and 21.5
    }

    [BobcatSpec(Pending = true, Rule = "Two overlapping invokes for one actor run side by side, and one of them fails with a concurrency error")]
    public void one_of_two_overlapping_invokes_fails()
    {
        // Given device A has handled a reading of 20.5

        // When readings of 21.0 and 21.5 are invoked for device A at the same time, and both load it before either saves

        // Then one invoke succeeds
        // And the other fails with a concurrency error, back to its caller
        // And device A's saved readings are 20.5 and whichever reading succeeded
    }

    [BobcatSpec(Pending = true, Rule = "An invoke never waits on a mailbox, so invokes between actors cannot deadlock")]
    public void an_actor_invoking_another_actor_in_its_own_slot_does_not_wait()
    {
        // Given devices A and B are in the same slot
        // And device A's handler for a relay command invokes a reading of 21.0 for device B

        // When a relay command is sent to device A

        // Then device B's reading is handled inside device A's handler, without waiting behind any mailbox
        // And device A's relay command completes
    }

    [BobcatSpec(Pending = true, Rule = "An invoke never waits on a mailbox, so invokes between actors cannot deadlock")]
    public void two_actors_that_invoke_each_other_do_not_deadlock()
    {
        // Given device A's handler for a ping invokes a pong for device B
        // And device B's handler for a pong invokes an echo for device A

        // When a ping is sent to device A

        // Then the pong and the echo both run inside device A's ping, the echo against its own copy of device A from storage
        // And device A's ping ends in a failed version check, because the echo saved device A underneath it
        // And nothing waits forever
    }

    [BobcatSpec(Pending = true, Rule = "No execution timeout applies to an invoked message for an actor, and the timeout the caller gives is ignored")]
    public void an_invoke_that_outlasts_its_timeout_still_finishes()
    {
        // Given device A's handler for a slow reading takes 3 seconds

        // When a slow reading is invoked for device A with a timeout of 1 second

        // Then the invoke returns after about 3 seconds, without a timeout error
        // And device A's state from the slow reading is saved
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

    [BobcatSpec(Pending = true, Rule = "A slot loads every registered actor into memory when it starts, unless the actor's type has an idle timeout")]
    public void registered_actors_of_a_type_with_no_idle_timeout_are_loaded_at_slot_start()
    {
        // Given device actors have no idle timeout
        // And devices A, B and C are registered in one slot

        // When a node starts that slot and its background load has finished

        // Then devices A, B and C are all held in memory, though none has received a message
    }

    [BobcatSpec(Pending = true, Rule = "A slot loads every registered actor into memory when it starts, unless the actor's type has an idle timeout")]
    public void registered_actors_of_a_type_with_an_idle_timeout_wait_for_their_next_message()
    {
        // Given device actors are passivated after 10 minutes idle
        // And devices A, B and C are registered in one slot

        // When a node starts that slot and its background load has finished

        // Then none of devices A, B and C is held in memory
        // And device A is loaded by the next reading it receives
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

    [BobcatSpec(Pending = true, Rule = "A member that is not saved with an actor's state is lost whenever the actor leaves memory")]
    public void an_unsaved_member_is_lost_after_a_failed_message()
    {
        // Given the device actor keeps its last reading in a member that is not saved with its state
        // And device A has handled a reading of 20.5

        // When a message for device A fails, and device A's copy in memory is thrown away

        // Then device A is loaded from storage by its next message
        // And device A has no last reading
    }

    [BobcatSpec(Pending = true, Rule = "A member that is not saved with an actor's state is lost whenever the actor leaves memory")]
    public void an_unsaved_member_is_lost_on_passivation()
    {
        // Given the device actor keeps its last reading in a member that is not saved with its state
        // And device A has handled a reading of 20.5

        // When device A is passivated, and then receives its next message

        // Then device A has no last reading
    }

    [BobcatSpec(Pending = true, Rule = "A member that is not saved with an actor's state is lost whenever the actor leaves memory")]
    public void an_unsaved_member_is_lost_on_handover()
    {
        // Given the device actor keeps its last reading in a member that is not saved with its state
        // And device A has handled a reading of 20.5 on the node that owns its slot

        // When device A's slot moves to another node, and device A receives its next message there

        // Then device A has no last reading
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
