using Bobcat;
using Bobcat.Xunit;

namespace ActorTests.Specs.Planned;

// GH-6953. Planned, not built. The actor registry and reminders in a MySQL message store, so an application on
// MySQL can turn actors on. The behaviour is the same actor guarantees on this storage: the shipped specifications
// in src/Testing/ActorTests/Specs are expected to pass on MySQL too (on RabbitMQ slots). These are the guarantees
// the issue calls out for MySQL itself.
//
// Open question (Jeremy's): actor slots on MySQL database queues, in this issue, a separate one, or not wanted?
// Not specified; these specs assume the slots are on a broker.
// Open question (Jeremy's): is a user asking for this, or is it for completeness? It decides the order against
// CosmosDB GH-6951 and RavenDB GH-6952. Not a behaviour.
// Open question (Jeremy's), from the comment on this issue: until a message store can hold the registry, should
// turning actors on fail at startup? It turns a silent gap into a startup failure for anyone already running that
// way. One "IF DECIDED" spec below; it applies to GH-6951, GH-6952 and GH-6954 as well.
[BobcatFeature("Planned: the actor registry and reminders in a MySQL message store (GH-6953)")]
public class registry_and_reminders_on_mysql_6953
{
    [BobcatSpec(Pending = true, Rule = "An application whose message store is MySQL can turn actors on")]
    public void turning_actors_on_adds_the_registry_and_reminder_tables()
    {
        // Given an application whose message store is MySQL, and whose device actors are kept in lightweight saga tables
        // And the application turns actors on

        // When the application starts

        // Then it starts without an error
        // And the MySQL message store has a table for the actor registry and a table for reminders
    }

    [BobcatSpec(Pending = true, Rule = "The registry in a MySQL message store does everything the registry does elsewhere")]
    public void an_actor_is_registered_after_its_first_message_and_can_be_found()
    {
        // Given an application with a MySQL message store

        // When device A handles its first message

        // Then device A is in the registry as Active
        // And it can be found by its identity, and by a query for Active devices
    }

    [BobcatSpec(Pending = true, Rule = "The registry in a MySQL message store does everything the registry does elsewhere")]
    public void registering_an_actor_again_updates_its_row()
    {
        // Given an application with a MySQL message store
        // And device A is in the registry as Passivated

        // When device A handles its next message

        // Then the registry has one row for device A, and it is Active
    }

    [BobcatSpec(Pending = true, Rule = "The registry in a MySQL message store does everything the registry does elsewhere")]
    public void a_query_pages_through_the_actors()
    {
        // Given an application with a MySQL message store
        // And 25 devices are registered

        // When the Active devices are queried 10 at a time

        // Then the pages hold 10, 10 and 5 devices
        // And every one of the 25 devices is in exactly one page
    }

    [BobcatSpec(Pending = true, Rule = "The registry in a MySQL message store does everything the registry does elsewhere")]
    public void times_are_stored_and_read_back_as_the_same_moment()
    {
        // Given an application with a MySQL message store
        // And the application's clock reads 12:00 UTC on 1 January 2030

        // When device A handles a reading of 20.5

        // Then the registry shows device A's last activity as 12:00 UTC on 1 January 2030
    }

    [BobcatSpec(Pending = true, Rule = "A starting slot loads only its own actors from the registry")]
    public void a_slot_reads_only_its_own_actors()
    {
        // Given an application with a MySQL message store and 4 slots
        // And 250 devices are registered in slot 1, and 300 in the other slots

        // When a node starts slot 1

        // Then it loads the 250 devices of slot 1
        // And it loads none of the 300 devices of the other slots
        // And the counts of actors by slot show 250 for slot 1
    }

    [BobcatSpec(Pending = true, Rule = "Reminders in a MySQL message store are durable and fire on the node that owns the actor")]
    public void a_reminder_survives_a_restart_and_fires_once()
    {
        // Given an application with a MySQL message store
        // And device A has a reminder to poll it every 5 minutes
        // And every node is stopped for 22 minutes

        // When a node starts device A's slot

        // Then device A is polled once, on that node
        // And the reminder is listed with its next poll 5 minutes later
    }

    [BobcatSpec(Pending = true, Rule = "On MySQL a reminder change commits in the same transaction as the actor's state")]
    public void a_reminder_change_commits_with_state_in_lightweight_saga_tables()
    {
        // Given device actors kept in lightweight saga tables in the MySQL message store's database
        // And device A's reading handler schedules a "went quiet" check 15 minutes later

        // When device A handles a reading of 20.5, and the transaction fails to commit

        // Then neither the reading nor the "went quiet" reminder is stored
    }

    [BobcatSpec(Pending = true, Rule = "On MySQL a reminder change commits in the same transaction as the actor's state")]
    public void a_reminder_change_commits_with_state_saved_through_ef_core()
    {
        // Given device actors stored through EF Core in the MySQL message store's database
        // And device A's reading handler schedules a "went quiet" check 15 minutes later

        // When device A handles a reading of 20.5

        // Then the reading and the "went quiet" reminder are stored by one commit
        // And when that commit fails instead, neither is stored
    }

    [BobcatSpec(Pending = true, Rule = "IF DECIDED: a message store that cannot hold the actor registry refuses to start with actors turned on")]
    public void turning_actors_on_over_a_message_store_with_no_actor_tables_fails_at_startup()
    {
        // Given an application whose message store has no tables for the actor registry and reminders
        // And its device actors are kept in storage that can hold actors
        // And the application turns actors on

        // When the application starts

        // Then it fails to start
        // And the error says the message store cannot hold the actor registry
    }
}
