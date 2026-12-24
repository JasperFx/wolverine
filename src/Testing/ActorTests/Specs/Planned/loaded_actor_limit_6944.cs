using Bobcat;
using Bobcat.Xunit;

namespace ActorTests.Specs.Planned;

// GH-6944. Planned, not built. A limit on how many actors one slot keeps in memory: over the limit, the slot drops the
// idle actors that have gone longest without a message, and a starting slot loads no more than the limit.
//
// Open question (Jeremy's): is a count the right unit, or should the limit also be a share of memory from the start?
// Open question (Jeremy's): is an actor dropped by the limit registered as passivated (proposed), or does it stay
// registered as active so that the next slot start considers it again?
// Open question (Jeremy's): a default limit in 8.0, once the performance rig (GH-6936) gives a number per actor?
// Open question (Jeremy's): should loading a slot's actors when it starts be optional altogether, so that every
// actor is loaded by its first message?
// Not settled in the issue: the issue allows the choice of which actors to drop to be approximate (by sampling),
// while its tests say the actors kept are exactly the most recently active. The specifications below say the latter.
// Not settled in the issue: dropping actors when the process is short of memory is a second step, and the issue
// does not say how far below the limit it goes, so it has no specification here.
[BobcatFeature("Planned: a limit on the actors a slot keeps in memory (GH-6944)")]
public class loaded_actor_limit_6944
{
    [BobcatSpec(Pending = true, Rule = "A slot at its limit drops the actor that has been idle the longest")]
    public void the_least_recently_active_actor_is_dropped_at_the_limit()
    {
        // Given a slot that may keep at most 2 actors in memory
        // And devices A and B are in memory, A handled its last message before B did

        // When device C, in the same slot, receives a reading

        // Then device C is held in memory
        // And device A is not held in memory
        // And device B is still held in memory
    }

    [BobcatSpec(Pending = true, Rule = "A slot at its limit drops the actor that has been idle the longest")]
    public void a_slot_of_50_actors_with_a_limit_of_10_keeps_the_10_most_recently_active()
    {
        // Given a slot that may keep at most 10 actors in memory
        // And 50 devices in that slot, each of which handled one reading, one device after another

        // When the slot next looks for actors to drop

        // Then 10 devices are held in memory
        // And they are the 10 that handled their reading last
    }

    [BobcatSpec(Pending = true, Rule = "A slot at its limit drops the actor that has been idle the longest")]
    public void an_actor_dropped_by_the_limit_is_loaded_again_by_its_next_message()
    {
        // Given a slot that may keep at most 2 actors in memory
        // And device A, with the reading 20.5, was dropped from memory by the limit

        // When device A receives the reading 21.0

        // Then device A has the readings 20.5 and 21.0
        // And device A is held in memory
    }

    [BobcatSpec(Pending = true, Rule = "A slot at its limit drops the actor that has been idle the longest")]
    public void event_sourced_actors_count_toward_the_limit()
    {
        // Given a slot that may keep at most 2 actors in memory
        // And event-sourced devices A and B are in memory, A handled its last message before B did

        // When event-sourced device C, in the same slot, receives a reading

        // Then device C is held in memory
        // And device A is not held in memory
    }

    [BobcatSpec(Pending = true, Rule = "An actor that is running, has messages waiting or is paused is never dropped by the limit")]
    public void an_actor_with_a_message_running_is_not_dropped()
    {
        // Given a slot that may keep at most 2 actors in memory
        // And devices A and B are in memory, A started its last message before B did
        // And device A is still in the middle of that message

        // When device C, in the same slot, receives a reading

        // Then device A is still held in memory
        // And device B is not held in memory
    }

    [BobcatSpec(Pending = true, Rule = "An actor that is running, has messages waiting or is paused is never dropped by the limit")]
    public void an_actor_with_messages_waiting_is_not_dropped()
    {
        // Given a slot that may keep at most 2 actors in memory, and runs one actor at a time
        // And devices A and B are in memory, A handled its last message before B did
        // And a reading for device A is waiting in its mailbox

        // When device C, in the same slot, receives a reading

        // Then device A is still held in memory
        // And device B is not held in memory
    }

    [BobcatSpec(Pending = true, Rule = "An actor that is running, has messages waiting or is paused is never dropped by the limit")]
    public void a_paused_actor_is_not_dropped()
    {
        // Given a slot that may keep at most 2 actors in memory
        // And devices A and B are in memory, A handled its last message before B did
        // And device A is paused

        // When device C, in the same slot, receives a reading

        // Then device A is still held in memory, and still paused
        // And device B is not held in memory
    }

    [BobcatSpec(Pending = true, Rule = "A starting slot loads no more actors than its limit, the most recently active first")]
    public void a_slot_with_1_000_registered_actors_and_a_limit_of_100_loads_100()
    {
        // Given a slot that may keep at most 100 actors in memory
        // And 1,000 devices are registered as active in that slot, each last active at a different time

        // When the slot starts on a node

        // Then 100 devices are held in memory
        // And they are the 100 that were active most recently
        // And the registry was read a page at a time, not all 1,000 rows at once
    }

    [BobcatSpec(Pending = true, Rule = "A starting slot loads no more actors than its limit, the most recently active first")]
    public void an_actor_the_slot_did_not_load_is_loaded_by_its_next_message()
    {
        // Given a slot that may keep at most 100 actors in memory
        // And the slot started with 1,000 registered devices, and device A was not among the 100 it loaded

        // When device A receives a reading

        // Then device A handles the reading against its saved state
        // And device A is held in memory
    }

    [BobcatSpec(Pending = true, Rule = "An actor dropped by the limit keeps its reminders")]
    public void a_dropped_actors_reminder_still_fires_and_loads_it_again()
    {
        // Given a slot that may keep at most 2 actors in memory
        // And device A has a reminder that it went quiet, due in 15 minutes
        // And device A was dropped from memory by the limit

        // When 15 minutes pass

        // Then device A handles its reminder
        // And device A is held in memory again
    }

    [BobcatSpec(Pending = true, Rule = "A passivation caused by the limit is counted apart from an idle one and a requested one")]
    public void the_limit_shows_as_its_own_reason_on_the_passivation_count()
    {
        // Given a slot that may keep at most 2 actors in memory
        // And devices A and B are in memory

        // When device C, in the same slot, receives a reading and device A is dropped

        // Then the count of device passivations goes up by one, with the limit as the reason
        // And the counts for idle and for requested passivations do not change
    }

    [BobcatSpec(Pending = true, Rule = "An actor type with slots of its own can have a limit of its own")]
    public void imports_on_their_own_slots_have_their_own_limit()
    {
        // Given the application's slots may keep at most 100 actors in memory each
        // And imports have slots of their own, which may keep at most 2 imports in memory each
        // And imports A and B are in memory in one of those slots, A handled its last message before B did

        // When import C, in the same slot, receives a message

        // Then import A is not held in memory
        // And imports B and C are held in memory
    }

    [BobcatSpec(Pending = true, Rule = "There is no limit unless one is set")]
    public void without_a_limit_every_registered_actor_stays_in_memory()
    {
        // Given no limit is set, and devices have no idle timeout
        // And 500 devices in one slot have each handled a reading

        // When one more device in that slot receives a reading

        // Then all 501 devices are held in memory
    }

    [BobcatSpec(Pending = true, Rule = "IF DECIDED: an actor dropped by the limit is registered as passivated")]
    public void a_dropped_actor_is_registered_as_passivated()
    {
        // Given a slot that may keep at most 2 actors in memory
        // And devices A and B are in memory, A handled its last message before B did

        // When device C, in the same slot, receives a reading

        // Then device A is registered as passivated
        // And the slot's next start does not load device A
    }

    [BobcatSpec(Pending = true, Rule = "IF DECIDED: an actor dropped by the limit stays registered as active")]
    public void a_dropped_actor_stays_registered_as_active()
    {
        // Given a slot that may keep at most 2 actors in memory
        // And devices A and B are in memory, A handled its last message before B did

        // When device C, in the same slot, receives a reading

        // Then device A is still registered as active
        // And the slot's next start considers device A for loading again
    }

    [BobcatSpec(Pending = true, Rule = "IF DECIDED: loading a slot's actors when it starts can be turned off")]
    public void a_slot_that_does_not_load_at_start_loads_each_actor_by_its_first_message()
    {
        // Given loading a slot's actors when it starts is turned off
        // And 1,000 devices are registered as active in one slot

        // When the slot starts on a node

        // Then no device is held in memory
        // And a device that then receives a reading is loaded and handles it
    }
}
