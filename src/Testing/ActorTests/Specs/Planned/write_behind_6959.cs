using Bobcat;
using Bobcat.Xunit;

namespace ActorTests.Specs.Planned;

// GH-6959. GATED, not built, and the riskiest item in the plan: nothing starts until group commit (GH-6956) has
// been measured, a user has a workload group commit does not satisfy, and Jeremy has signed off a design with a
// written failure model. It may well end as "decided against". The issue does not propose one behaviour; it lays
// out three options. So nothing here is decided, and every spec but the first is marked "IF DECIDED" for the option
// it belongs to, stating only what the issue says that option would do and what it would give up.
//
// Open question (Jeremy's): do we want to compete on in-memory throughput at all? The gap analysis recommended
// staying out.
// Open question (Jeremy's): which option, if any. A: a group commit that lingers a few milliseconds for more
// messages (every guarantee kept; it would be a setting of GH-6956, not a feature of its own). B: acknowledge first
// and save later (gives up "every message's effect is durable with its state"). C: actors that are not persisted, or
// only on passivation (a different product).
// Open question (Jeremy's): if C, is such a thing an actor at all, or a separate kind so nobody mistakes one for the
// other? Not specified.
//
// Not specified: the interval or the count at which option B saves, what option B's reads and reminders see between
// saves beyond "stale", and whether option C's messages are durable ("need not be", says the issue).
[BobcatFeature("Gated: opt-in write-behind for actors (GH-6959)")]
public class write_behind_6959
{
    [BobcatSpec(Pending = true, Rule = "An actor type that has not opted in keeps today's guarantee: its state is saved before any effect of a message is visible")]
    public void an_actor_type_that_did_not_opt_in_is_unchanged()
    {
        // Given device actors have not opted in to anything in this issue
        // And each reading makes device A publish an alert

        // When device A handles a reading of 20.5

        // Then device A's state with the reading is saved
        // And only then is the reading marked as handled and the alert sent
    }

    [BobcatSpec(Pending = true, Rule = "IF DECIDED: option A, a lingering group commit. A batch is held open a few milliseconds for more messages, and every guarantee is kept")]
    public void a_lingering_batch_takes_in_a_message_that_arrives_during_the_wait()
    {
        // Given device actors commit once for a batch, and hold a batch open for 5 milliseconds
        // And a reading of 20.5 is waiting in device A's mailbox

        // When device A's turn comes, and a reading of 21.0 arrives 2 milliseconds later

        // Then both readings are saved by one commit
        // And neither reading is marked as handled, and no outgoing message of either leaves, before that commit
    }

    [BobcatSpec(Pending = true, Rule = "IF DECIDED: option A, a lingering group commit. A batch is held open a few milliseconds for more messages, and every guarantee is kept")]
    public void a_lone_message_pays_the_wait_and_nothing_else()
    {
        // Given device actors commit once for a batch, and hold a batch open for 5 milliseconds
        // And a single reading of 20.5 is waiting in device A's mailbox

        // When device A's turn comes, and no other reading arrives

        // Then the reading is committed after the 5 millisecond wait
        // And it is marked as handled only after that commit
    }

    [BobcatSpec(Pending = true, Rule = "IF DECIDED: option B, acknowledge first and save later. Messages are acknowledged and their outgoing messages sent as each is handled, and the state is saved later")]
    public void the_state_is_saved_when_the_actor_is_passivated()
    {
        // Given device actors acknowledge first and save later
        // And device A has handled readings of 20.5 and 21.0, both acknowledged, and neither saved yet

        // When device A is passivated

        // Then device A's state is saved with readings 20.5 and 21.0 before it leaves memory
    }

    [BobcatSpec(Pending = true, Rule = "IF DECIDED: option B, acknowledge first and save later. Messages are acknowledged and their outgoing messages sent as each is handled, and the state is saved later")]
    public void a_graceful_handover_saves_before_the_slot_is_let_go()
    {
        // Given device actors acknowledge first and save later
        // And device A has handled readings of 20.5 and 21.0 on the node that owns its slot, and neither is saved yet

        // When that node is stopped cleanly, and hands device A's slot over

        // Then device A's state is saved with readings 20.5 and 21.0 before the slot is let go
        // And the slot's next owner loads device A with both readings
    }

    [BobcatSpec(Pending = true, Rule = "IF DECIDED: option B, acknowledge first and save later. A crash loses the state changes since the last save, though their messages are gone and their effects are out")]
    public void a_crash_loses_what_was_not_yet_saved()
    {
        // Given device actors acknowledge first and save later
        // And each reading makes device A publish an alert
        // And device A's reading of 20.5 is saved
        // And device A has handled a reading of 21.0: it is acknowledged, its alert is sent, and it is not saved yet

        // When the node that owns device A's slot is killed

        // Then the slot's next owner loads device A with readings of 20.5 only
        // And the reading of 21.0 is not delivered again
        // And the alert for 21.0 has already gone out, and stays out
    }

    [BobcatSpec(Pending = true, Rule = "IF DECIDED: option C, volatile actors. An actor type declared as not persisted keeps its state in memory only")]
    public void a_volatile_actors_state_is_not_saved_on_a_message()
    {
        // Given presence actors are declared as not persisted
        // And presence of user 5 is held in memory

        // When presence of user 5 handles a heartbeat

        // Then nothing is saved for presence of user 5
        // And its next heartbeat runs against the copy in memory
    }

    [BobcatSpec(Pending = true, Rule = "IF DECIDED: option C, volatile actors. An actor type declared as persisted only on passivation saves its state when it leaves memory in an orderly way")]
    public void a_volatile_actor_saved_on_passivation_only()
    {
        // Given session actors are declared as persisted only on passivation
        // And session 12 has handled 3 messages, and nothing has been saved for it

        // When session 12 is passivated

        // Then session 12's state after those 3 messages is saved
    }
}
