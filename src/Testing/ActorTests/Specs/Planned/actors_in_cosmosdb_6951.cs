using Bobcat;
using Bobcat.Xunit;

namespace ActorTests.Specs.Planned;

// GH-6951. Planned, not built. Actors whose state is kept in CosmosDB, with the registry and reminders in a CosmosDB
// message store. The behaviour is the same actor guarantees on this storage: the shipped specifications in
// src/Testing/ActorTests/Specs are expected to pass on CosmosDB too. These are the guarantees the issue calls out
// for CosmosDB itself. Event-sourced actors are not included (there is no event store here).
//
// Open question (Jeremy's): reminders in the same partition as the actor's state, so both commit together, or
// written right after the commit? One "IF DECIDED" spec for each. What a crash between the two writes leaves behind
// in the second case is asked by the issue and not answered, so it is not specified.
// Open question (Jeremy's): how the registry is partitioned (by actor type, or by a bucket of the placement hash).
// The spec below only says a slot's load reads that slot's actors.
// Open question (Jeremy's): test slots on Azure Service Bus or on RabbitMQ. Not a behaviour; not specified.
// Open question (Jeremy's), from a comment on GH-6953: until a message store can hold the registry, should turning
// actors on fail at startup? Specified once, in registry_and_reminders_on_mysql_6953.cs.
[BobcatFeature("Planned: actors stored in CosmosDB (GH-6951)")]
public class actors_in_cosmosdb_6951
{
    [BobcatSpec(Pending = true, Rule = "An actor type stored in CosmosDB is accepted when the application starts")]
    public void an_application_with_a_cosmosdb_actor_starts()
    {
        // Given an application that turns actors on, with a CosmosDB message store
        // And its device actor type is stored in CosmosDB

        // When the application starts

        // Then it starts without an error
        // And device A, sent a reading of 20.5, saves it in CosmosDB and is held in memory
    }

    [BobcatSpec(Pending = true, Rule = "The document's version tag is the fence: a save from a stale copy of an actor is refused")]
    public void the_copy_in_memory_saves_with_the_version_tag_of_its_last_save()
    {
        // Given device A, stored in CosmosDB, has handled a reading of 20.5 and is held in memory

        // When device A receives a reading of 21.0

        // Then the reading runs against the copy in memory, without a load from CosmosDB
        // And the save is accepted, because the copy in memory carries the version tag of its last save
        // And device A's saved readings are 20.5 and 21.0
    }

    [BobcatSpec(Pending = true, Rule = "The document's version tag is the fence: a save from a stale copy of an actor is refused")]
    public void a_stale_copy_cannot_overwrite_a_newer_save()
    {
        // Given device A, stored in CosmosDB, has handled a reading of 20.5 and is held in memory
        // And something outside device A's mailbox has saved a reading of 21.0 to device A

        // When device A receives a reading of 21.5

        // Then its first save is refused as a concurrency failure, and the copy in memory is thrown away
        // And the reading is retried once against a fresh load, and succeeds
        // And device A's saved readings are 20.5, 21.0 and 21.5
    }

    [BobcatSpec(Pending = true, Rule = "The document's version tag is the fence: a save from a stale copy of an actor is refused")]
    public void two_copies_of_one_actor_never_both_save()
    {
        // Given two copies of device A, both loaded from CosmosDB with readings of 20.5

        // When the first copy saves a reading of 21.0, and then the second copy saves a reading of 21.5

        // Then the first save is accepted
        // And the second save is refused as a concurrency failure
        // And device A's saved readings are 20.5 and 21.0
    }

    [BobcatSpec(Pending = true, Rule = "An actor is created only if it does not exist yet")]
    public void a_second_create_of_the_same_actor_is_refused()
    {
        // Given device A, stored in CosmosDB, has been registered and has readings of 20.5

        // When a second copy of device A is created and saved as new

        // Then the save is refused as a concurrency failure
        // And device A's saved readings are still 20.5
    }

    [BobcatSpec(Pending = true, Rule = "The registry in a CosmosDB message store does everything the registry does elsewhere")]
    public void an_actor_is_registered_after_its_first_message_and_can_be_found()
    {
        // Given an application with a CosmosDB message store

        // When device A handles its first message

        // Then device A is in the registry as Active
        // And it can be found by its identity, and by a query for Active devices
        // And the counts of actors by slot and by node include it
    }

    [BobcatSpec(Pending = true, Rule = "The registry in a CosmosDB message store does everything the registry does elsewhere")]
    public void a_pause_is_kept_in_the_registry_and_survives_a_handover()
    {
        // Given an application with a CosmosDB message store
        // And device A is paused with the reason "INC-4211"

        // When device A's slot moves to another node

        // Then the registry still shows device A as Paused, with the reason "INC-4211"
        // And the new owner holds device A's messages
    }

    [BobcatSpec(Pending = true, Rule = "The registry in a CosmosDB message store does everything the registry does elsewhere")]
    public void completed_actors_are_purged_when_their_retention_ends()
    {
        // Given an application with a CosmosDB message store
        // And completed file imports are kept in the registry for 1 hour
        // And import 7 completed 61 minutes ago

        // When import 7's slot next purges completed actors

        // Then import 7 is no longer in the registry
    }

    [BobcatSpec(Pending = true, Rule = "The registry in a CosmosDB message store does everything the registry does elsewhere")]
    public void purging_a_tenant_removes_its_actors_and_their_reminders()
    {
        // Given an application with a CosmosDB message store
        // And device A of tenant 7 and device A of tenant 8 are registered, each with a reminder

        // When tenant 7 is purged

        // Then tenant 7's device A and its reminder are gone from the registry
        // And tenant 8's device A and its reminder are untouched
    }

    [BobcatSpec(Pending = true, Rule = "A starting slot loads only its own actors from the registry, a page at a time")]
    public void a_slot_reads_its_own_actors_in_pages()
    {
        // Given an application with a CosmosDB message store and 4 slots
        // And 250 devices are registered in slot 1, and 300 in the other slots
        // And a slot loads 100 actors at a time

        // When a node starts slot 1

        // Then it reads the 250 devices of slot 1 in 3 pages
        // And it loads none of the 300 devices of the other slots
    }

    [BobcatSpec(Pending = true, Rule = "Reminders in a CosmosDB message store are durable and fire on the node that owns the actor")]
    public void a_reminder_survives_a_restart_and_fires_once()
    {
        // Given an application with a CosmosDB message store
        // And device A has a reminder to poll it every 5 minutes
        // And every node is stopped for 22 minutes

        // When a node starts device A's slot

        // Then device A is polled once, on that node
        // And the reminder is listed with its next poll 5 minutes later
    }

    [BobcatSpec(Pending = true, Rule = "IF DECIDED: reminders share the partition of the actor's state. A reminder change commits with the actor's state, or not at all")]
    public void a_reminder_change_and_the_state_commit_together()
    {
        // Given device A, stored in CosmosDB, with no reminders
        // And device A's reading handler schedules a "went quiet" check 15 minutes later

        // When device A handles a reading of 20.5, and the save of its state fails

        // Then neither the reading nor the "went quiet" reminder is stored
    }

    [BobcatSpec(Pending = true, Rule = "IF DECIDED: reminders are written after the commit. A reminder change is written right after the actor's state is saved")]
    public void a_reminder_change_is_written_right_after_the_state_is_saved()
    {
        // Given device A, stored in CosmosDB, with no reminders
        // And device A's reading handler schedules a "went quiet" check 15 minutes later

        // When device A handles a reading of 20.5

        // Then the reading is saved first
        // And the "went quiet" reminder is stored right after, due 15 minutes later
        // And a reading whose save fails stores no reminder
    }
}
