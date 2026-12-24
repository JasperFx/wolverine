using Bobcat;
using Bobcat.Xunit;

namespace ActorTests.Specs.Planned;

// GH-6952. Planned, not built. Actors whose state is kept in RavenDB, with the registry and reminders in a RavenDB
// message store. The behaviour is the same actor guarantees on this storage: the shipped specifications in
// src/Testing/ActorTests/Specs are expected to pass on RavenDB too. These are the guarantees the issue calls out
// for RavenDB itself. Event-sourced actors are not included. To be done after GH-6909 and PR 6908.
//
// Open question (Jeremy's): how a slot finds its own actors (a computed index per slot count, or stored buckets of
// the placement hash). The specs below only say what the slot reads. The issue says the slot count is deliberately not stored;
// what a changed slot count does is GH-6946's subject, so it has no example here.
// Open question (Jeremy's): cluster-wide transactions for the first registration of a declared actor, where two
// nodes race at startup. The spec below states the guarantee, not the mechanism.
// Open question (Jeremy's), from a comment on GH-6953: until a message store can hold the registry, should turning
// actors on fail at startup? Specified once, in registry_and_reminders_on_mysql_6953.cs.
[BobcatFeature("Planned: actors stored in RavenDB (GH-6952)")]
public class actors_in_ravendb_6952
{
    [BobcatSpec(Pending = true, Rule = "An actor type stored in RavenDB is accepted when the application starts")]
    public void an_application_with_a_ravendb_actor_starts()
    {
        // Given an application that turns actors on, with a RavenDB message store
        // And its device actor type is stored in RavenDB

        // When the application starts

        // Then it starts without an error
        // And device A, sent a reading of 20.5, saves it in RavenDB and is held in memory
    }

    [BobcatSpec(Pending = true, Rule = "An actor served from memory saves against the document version it was last saved at, not one its session loaded")]
    public void the_copy_in_memory_saves_without_being_loaded_again()
    {
        // Given device A, stored in RavenDB, has handled a reading of 20.5 and is held in memory

        // When device A receives a reading of 21.0

        // Then the reading runs against the copy in memory, without a load from RavenDB
        // And the save is accepted, because it is checked against the document version kept with the copy in memory
        // And device A's saved readings are 20.5 and 21.0
    }

    [BobcatSpec(Pending = true, Rule = "A save from a stale copy of an actor is refused as a concurrency failure")]
    public void two_copies_of_one_actor_never_both_save()
    {
        // Given two copies of device A, both taken from RavenDB with readings of 20.5 and each held in memory

        // When the first copy saves a reading of 21.0, and then the second copy saves a reading of 21.5

        // Then the first save is accepted
        // And the second save is refused as a concurrency failure
        // And device A's saved readings are 20.5 and 21.0
    }

    [BobcatSpec(Pending = true, Rule = "A save from a stale copy of an actor is refused as a concurrency failure")]
    public void a_stale_copy_in_memory_is_thrown_away_and_its_message_retried()
    {
        // Given device A, stored in RavenDB, has handled a reading of 20.5 and is held in memory
        // And something outside device A's mailbox has saved a reading of 21.0 to device A

        // When device A receives a reading of 21.5

        // Then its first save is refused as a concurrency failure, and the copy in memory is thrown away
        // And the reading is retried once against a fresh load, and succeeds
        // And device A's saved readings are 20.5, 21.0 and 21.5
    }

    [BobcatSpec(Pending = true, Rule = "The registry in a RavenDB message store does everything the registry does elsewhere")]
    public void an_actor_is_registered_after_its_first_message_and_can_be_found()
    {
        // Given an application with a RavenDB message store

        // When device A handles its first message

        // Then device A is in the registry as Active
        // And it can be found by its identity, and by a query for Active devices
        // And the counts of actors by slot and by node include it
    }

    [BobcatSpec(Pending = true, Rule = "The registry in a RavenDB message store does everything the registry does elsewhere")]
    public void a_pause_is_kept_in_the_registry_and_survives_a_handover()
    {
        // Given an application with a RavenDB message store
        // And device A is paused with the reason "INC-4211"

        // When device A's slot moves to another node

        // Then the registry still shows device A as Paused, with the reason "INC-4211"
        // And the new owner holds device A's messages
    }

    [BobcatSpec(Pending = true, Rule = "The registry in a RavenDB message store does everything the registry does elsewhere")]
    public void purging_a_tenant_removes_its_actors_and_their_reminders()
    {
        // Given an application with a RavenDB message store
        // And device A of tenant 7 and device A of tenant 8 are registered, each with a reminder

        // When tenant 7 is purged

        // Then tenant 7's device A and its reminder are gone from the registry
        // And tenant 8's device A and its reminder are untouched
    }

    [BobcatSpec(Pending = true, Rule = "A starting slot loads only its own actors from the registry, a page at a time")]
    public void a_slot_reads_its_own_actors_in_pages()
    {
        // Given an application with a RavenDB message store and 4 slots
        // And 250 devices are registered in slot 1, and 300 in the other slots
        // And a slot loads 100 actors at a time

        // When a node starts slot 1

        // Then it reads the 250 devices of slot 1 in 3 pages
        // And it loads none of the 300 devices of the other slots
    }

    [BobcatSpec(Pending = true, Rule = "A declared actor is started once, however many nodes start at the same time")]
    public void two_nodes_racing_to_register_a_declared_actor_start_it_once()
    {
        // Given an application with a RavenDB message store that declares a backfill of orders
        // And the backfill has never run

        // When two nodes start at the same moment

        // Then the backfill of orders is registered once
        // And it is started once
    }

    [BobcatSpec(Pending = true, Rule = "A reminder change commits with the actor's state when both are kept in the same RavenDB database")]
    public void a_reminder_change_and_the_state_commit_together_in_one_database()
    {
        // Given the message store and the device actors are kept in the same RavenDB database
        // And device A's reading handler schedules a "went quiet" check 15 minutes later

        // When device A handles a reading of 20.5, and the save fails

        // Then neither the reading nor the "went quiet" reminder is stored
    }

    [BobcatSpec(Pending = true, Rule = "A reminder change is written right after the commit when the message store and the actor's state are in different databases")]
    public void a_reminder_change_is_written_after_the_commit_across_two_databases()
    {
        // Given the message store is kept in one RavenDB database and the device actors in another
        // And device A's reading handler schedules a "went quiet" check 15 minutes later

        // When device A handles a reading of 20.5

        // Then the reading is saved first
        // And the "went quiet" reminder is stored right after, due 15 minutes later
    }
}
