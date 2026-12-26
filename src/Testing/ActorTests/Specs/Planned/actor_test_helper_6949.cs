using Bobcat;
using Bobcat.Xunit;

namespace ActorTests.Specs.Planned;

// GH-6949. Planned, not built. A testing tool for actors: a switch that reloads an actor for every message, a check
// that an actor's state survives a save and a load, a cluster of nodes inside one test, storage failures on demand,
// and a way for a unit test to read the reminders a handler asked for.
//
// Open question (Jeremy's): does this ship with the actors package or in a separate testing package?
// Open question (Jeremy's): is the cluster in a test something users get, or does it stay internal to these tests
// while only the reload switch, the round-trip check and the reminder reader ship? The cluster and storage fault
// specs below say what the tool does for whoever has it.
// Open question (Jeremy's): should the reload switch be refused outside a development environment? Not specified.
//
// Not specified: the Bobcat steps for actors (a later pull request); the issue names them without saying what each does.
[BobcatFeature("Planned: a test helper for actors (GH-6949)")]
public class actor_test_helper_6949
{
    [BobcatSpec(Pending = true, Rule = "With the reload switch on, every message runs against an actor freshly loaded from storage")]
    public void no_copy_is_kept_in_memory_between_messages()
    {
        // Given a test host with the reload switch on
        // And device A has handled a reading of 20.5

        // When device A receives a reading of 21.0

        // Then device A was loaded from storage for that reading
        // And device A's saved readings are 20.5 and 21.0
        // And device A is not held in memory afterwards
    }

    [BobcatSpec(Pending = true, Rule = "With the reload switch on, every message runs against an actor freshly loaded from storage")]
    public void a_member_that_is_not_saved_is_lost_by_the_very_next_message()
    {
        // Given a test host with the reload switch on
        // And the device actor keeps its last reading in a member that is not saved with its state
        // And device A has handled a reading of 20.5

        // When device A is asked for its last reading

        // Then device A answers that it has no last reading
    }

    [BobcatSpec(Pending = true, Rule = "With the reload switch on, every message runs against an actor freshly loaded from storage")]
    public void without_the_switch_the_same_mistake_goes_unnoticed()
    {
        // Given a test host with the reload switch off
        // And the device actor keeps its last reading in a member that is not saved with its state
        // And device A has handled a reading of 20.5

        // When device A is asked for its last reading

        // Then device A answers 20.5, from the copy still in memory
    }

    [BobcatSpec(Pending = true, Rule = "The round-trip check passes only when a saved and reloaded actor equals the one in memory")]
    public void an_actor_whose_whole_state_is_saved_passes_the_check()
    {
        // Given device A holds readings 20.5 and 21.0, and all of its state is saved

        // When the test checks that device A survives a reload

        // Then the check passes
    }

    [BobcatSpec(Pending = true, Rule = "The round-trip check passes only when a saved and reloaded actor equals the one in memory")]
    public void a_lost_member_fails_the_check_with_a_readable_difference()
    {
        // Given the device actor keeps its last reading in a member that is not saved with its state
        // And device A has handled a reading of 20.5

        // When the test checks that device A survives a reload

        // Then the check fails
        // And the failure names the last reading as the member that was lost, 20.5 in memory and nothing after the reload
    }

    [BobcatSpec(Pending = true, Rule = "The round-trip check passes only when a saved and reloaded actor equals the one in memory")]
    public void an_event_sourced_actor_is_rebuilt_from_its_stream_and_compared()
    {
        // Given an event-sourced device A whose stream holds readings 20.5 and 21.0
        // And device A's copy in memory holds a reading count that none of its events record

        // When the test checks that device A survives a reload

        // Then device A is rebuilt from its stream and compared with the copy in memory
        // And the check fails, naming the reading count as the difference
    }

    [BobcatSpec(Pending = true, Rule = "A test can start a cluster of nodes in one process and find the node that owns an actor")]
    public void a_started_cluster_has_an_owner_for_every_slot()
    {
        // Given a test that asks for a cluster of 3 nodes

        // When the cluster has started

        // Then every slot is owned by one of the 3 nodes
        // And the test can ask which node owns the slot of device A, and gets exactly one node
    }

    [BobcatSpec(Pending = true, Rule = "A node stopped through the cluster drains its slots and hands them over")]
    public void a_stopped_nodes_actors_are_served_by_another_node()
    {
        // Given a cluster of 3 nodes
        // And device A has handled a reading of 20.5 on the node that owns its slot

        // When the test stops that node and waits until every slot has an owner again

        // Then the stopped node finished its running messages and forgot its actors before it let its slots go
        // And another node owns the slot of device A
        // And a reading of 21.0 sent to device A is handled there, and its saved readings are 20.5 and 21.0
    }

    [BobcatSpec(Pending = true, Rule = "A node killed through the cluster gets no drain, as a crash would not")]
    public void a_killed_nodes_actors_are_served_by_another_node()
    {
        // Given a cluster of 3 nodes
        // And device A has handled a reading of 20.5 on the node that owns its slot

        // When the test kills that node and waits until every slot has an owner again

        // Then the killed node did not drain its slots or hand anything over
        // And another node owns the slot of device A
        // And a reading of 21.0 sent to device A is handled there, and its saved readings are 20.5 and 21.0
    }

    [BobcatSpec(Pending = true, Rule = "A tracked session through the cluster follows a message across every node")]
    public void a_tracked_session_waits_for_work_done_on_another_node()
    {
        // Given a cluster of 3 nodes
        // And device A's slot is owned by a different node than the one the test sends from

        // When the test sends a reading of 20.5 to device A in a session tracked across the cluster

        // Then the session does not finish until the owning node has handled the reading
        // And the session's record shows the reading handled on the owning node
    }

    [BobcatSpec(Pending = true, Rule = "A test can make the next saves of one actor fail a set number of times")]
    public void a_failed_save_is_retried_and_the_actor_is_reloaded()
    {
        // Given a cluster of 3 nodes
        // And device A has handled a reading of 20.5
        // And the test makes the next 2 saves of device A fail

        // When device A receives a reading of 21.0

        // Then the save of device A fails twice
        // And device A's copy in memory is thrown away after each failure, and it is loaded from storage again
        // And the reading is handled on the third attempt, and device A's saved readings are 20.5 and 21.0
    }

    [BobcatSpec(Pending = true, Rule = "A test can make the next saves of one actor fail a set number of times")]
    public void the_fault_touches_only_the_actor_it_was_set_for()
    {
        // Given a cluster of 3 nodes
        // And the test makes the next 2 saves of device A fail

        // When device B receives a reading of 30.0

        // Then device B's reading is saved at the first attempt
    }

    [BobcatSpec(Pending = true, Rule = "A test can make the next loads of one actor fail a set number of times")]
    public void a_failed_load_is_retried()
    {
        // Given a cluster of 3 nodes
        // And device A has handled a reading of 20.5 and is not held in memory
        // And the test makes the next load of device A fail once

        // When device A receives a reading of 21.0

        // Then the first attempt fails at the load
        // And the reading is handled on the next attempt, and device A's saved readings are 20.5 and 21.0
    }

    [BobcatSpec(Pending = true, Rule = "A unit test of a handler can read the reminders the handler scheduled and cancelled")]
    public void a_unit_test_reads_the_reminder_a_handler_scheduled()
    {
        // Given a unit test that holds a device actor, with no host running
        // And the device's reading handler schedules a "went quiet" check 15 minutes later

        // When the test calls the reading handler with a reading of 20.5

        // Then the test can read that a "went quiet" reminder was scheduled, due 15 minutes later
    }

    [BobcatSpec(Pending = true, Rule = "A unit test of a handler can read the reminders the handler scheduled and cancelled")]
    public void a_unit_test_reads_the_reminder_a_handler_cancelled()
    {
        // Given a unit test that holds a device actor, with no host running
        // And the device's retire handler cancels its "went quiet" check

        // When the test calls the retire handler

        // Then the test can read that the "went quiet" reminder was cancelled
        // And no reminder was scheduled
    }
}
