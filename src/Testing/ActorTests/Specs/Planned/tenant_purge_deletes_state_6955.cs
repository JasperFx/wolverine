using Bobcat;
using Bobcat.Xunit;

namespace ActorTests.Specs.Planned;

// GH-6955. Planned, not built. An option on a tenant purge, off by default, that also deletes the state of the
// tenant's actors, for tenants that share a database and for data deletion requests.
//
// Open question (Jeremy's): is this wanted at all? It was NOT among the 12/24 picks, and the plan (GH-6960) lists it
// as a decision that blocks a start. Close the issue, and delete this file, if it is not wanted.
// Open question (Jeremy's): tombstones. Keep a registry row for a purged actor for a while, so a late message is
// answered as "not found" and does not create the actor again? That reverses today's "purging isn't a tombstone".
// One "IF DECIDED" spec below.
// Open question (Jeremy's): event-sourced actors. Archive the streams, or use the store's tenant delete? Not
// specified.
//
// Not specified: what a later message for a purged actor finds when its state was deleted and there is no
// tombstone. The issue does not say.
[BobcatFeature("Planned: a tenant purge that can also delete the actors' state (GH-6955)")]
public class tenant_purge_deletes_state_6955
{
    [BobcatSpec(Pending = true, Rule = "A tenant purge leaves the actors' state alone unless it is asked to delete it")]
    public void a_plain_purge_keeps_the_state_and_a_later_message_carries_on()
    {
        // Given device A of tenant 7 has saved readings of 20.5

        // When tenant 7 is purged without asking for the state to be deleted, and device A then receives a reading of 21.0

        // Then device A is loaded from its saved state and registered again
        // And device A's saved readings are 20.5 and 21.0
    }

    [BobcatSpec(Pending = true, Rule = "A tenant purge asked to delete state removes the saved state of every actor of that tenant")]
    public void the_state_of_the_tenants_actors_is_deleted()
    {
        // Given tenants 7 and 8 share one database
        // And devices A and B of tenant 7 each have saved readings

        // When tenant 7 is purged, and the purge is asked to delete state

        // Then no saved state is left for device A or device B of tenant 7
        // And their registry rows and reminders are gone, and no node holds them in memory
    }

    [BobcatSpec(Pending = true, Rule = "A tenant purge asked to delete state removes the saved state of every actor of that tenant")]
    public void every_actor_type_of_the_tenant_is_covered()
    {
        // Given tenant 7 has device A with saved readings and file import 7 with saved progress

        // When tenant 7 is purged, and the purge is asked to delete state

        // Then no saved state is left for tenant 7's device A
        // And no saved state is left for tenant 7's file import 7
    }

    [BobcatSpec(Pending = true, Rule = "A tenant purge asked to delete state removes the saved state of every actor of that tenant")]
    public void the_state_is_deleted_on_each_kind_of_storage()
    {
        // Given tenant 7 has a device kept in a lightweight saga table, a device kept as a document, and a device stored through EF Core
        // And each of them has saved readings

        // When tenant 7 is purged, and the purge is asked to delete state

        // Then no saved state is left for any of the three devices
    }

    [BobcatSpec(Pending = true, Rule = "Deleting one tenant's actor state never touches another tenant's actors")]
    public void another_tenants_actor_with_the_same_id_is_untouched()
    {
        // Given tenants 7 and 8 share one database
        // And device A of tenant 7 has saved readings of 20.5, and device A of tenant 8 has saved readings of 30.0

        // When tenant 7 is purged, and the purge is asked to delete state

        // Then tenant 8's device A still has its saved readings of 30.0
        // And tenant 8's device A is still in the registry, with its reminders
    }

    [BobcatSpec(Pending = true, Rule = "A message that was running during the purge cannot write the deleted state back")]
    public void a_message_that_commits_after_the_delete_does_not_bring_the_state_back()
    {
        // Given device A of tenant 7 has saved readings of 20.5
        // And device A is in the middle of handling a reading of 21.0

        // When tenant 7 is purged, and the purge is asked to delete state, before that reading has been saved

        // Then the reading still finishes
        // And no saved state is left for tenant 7's device A afterwards
        // And device A is not registered again, and is not held in memory
    }

    [BobcatSpec(Pending = true, Rule = "IF DECIDED: tombstones are wanted. A purged actor is remembered as purged for a retention period, and a late message does not create it again")]
    public void a_late_message_for_a_purged_actor_is_answered_as_not_found()
    {
        // Given purged actors are remembered for 30 days
        // And tenant 7 was purged yesterday, with its actors' state deleted

        // When a reading of 21.0 arrives for tenant 7's device A

        // Then the registry shows device A as purged
        // And the reading is handled as a message for an actor that was not found
        // And device A is not created again, and has no saved state
    }
}
