using Bobcat;
using Bobcat.Xunit;

namespace ActorTests.Specs.Planned;

// GH-6949, parts 3 and 4. Planned, internal to these tests for now (12.2): a cluster of nodes inside one test and
// storage failures on demand. Parts 1, 2 and 5 (the reload switch, the round-trip check and the reminder reader) ship in
// WolverineFx.Actors: see testing_actors.cs.
//
// Made real (GH-7060, the LATER part of the round-trip check): "Checking that an event-sourced actor survives a rebuild
// from its stream", in testing_actors.cs. It replaces the Pending specification that sat in the round-trip feature.
// CHANGED: the flights stand in for the event-sourced device the Pending specification named, and the lost member is a
// gate the handler set without an event rather than a reading count. The copy in memory is compared with the stream
// rebuilt up to the version that copy reflects, not to the stream's latest: Polecat and Fisher keep a copy one message
// behind and catch it up at the next message's fetch.
//
// Not specified: the Bobcat steps for actors (a later pull request); the issue names them without saying what each does.
[BobcatFeature("Planned: a cluster and storage faults for actor tests (GH-6949, parts 3 and 4)")]
public class actor_test_helper_6949
{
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
}
