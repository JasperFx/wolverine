using Bobcat;
using Bobcat.Xunit;

namespace ActorTests.Specs.Planned;

// GH-6957. GATED, not built: nothing starts until the perf rig (GH-6936) has numbers and Jeremy has signed off the
// design. Four related ideas: code an actor runs when it comes into memory and when it is passivated, members an
// actor keeps in memory that are not part of its saved state, timers that live only in memory, and a handler that
// declares it changed nothing so no save is made. These specs state the intended behaviour only.
//
// Open question (Jeremy's): the activation and passivation code and the unsaved members without the timers and the
// no-save handler? They reopen nothing by themselves and could leave the gate.
// Open question (Jeremy's): may the code an actor runs on activation send messages? Not specified.
// Open question (Jeremy's): does an in-memory timer keep an idle actor from being passivated? Not specified.
//
// Not specified: how fine an in-memory timer's resolution is (the issue says finer than a reminder's one second,
// with no figure), and whether activation code runs right at the slot's background load or lazily before the first
// message (the issue leaves both open; the specs only say it has run before the next message is handled).
[BobcatFeature("Gated: activation and passivation code, unsaved members and in-memory timers (GH-6957)")]
public class activation_hooks_and_timers_6957
{
    [BobcatSpec(Pending = true, Rule = "An actor's activation code runs each time the actor comes into memory, before the next message it handles")]
    public void activation_code_runs_before_the_message_that_loaded_the_actor()
    {
        // Given the device actor's activation code loads its price list into a member that is not saved
        // And device A is registered and is not held in memory

        // When device A receives a reading of 20.5

        // Then device A's activation code ran after device A was loaded and before the reading was handled
        // And the reading's handler saw the price list
    }

    [BobcatSpec(Pending = true, Rule = "An actor's activation code runs each time the actor comes into memory, before the next message it handles")]
    public void activation_code_runs_for_an_actor_loaded_when_its_slot_started()
    {
        // Given the device actor's activation code loads its price list into a member that is not saved
        // And device A was loaded into memory by its slot's background load, and has received no message since

        // When device A receives a reading of 20.5

        // Then device A's activation code has run once before the reading was handled
        // And the reading's handler saw the price list
    }

    [BobcatSpec(Pending = true, Rule = "An actor's activation code runs each time the actor comes into memory, before the next message it handles")]
    public void activation_code_runs_again_after_every_reload_not_only_when_the_actor_is_created()
    {
        // Given the device actor's activation code loads its price list into a member that is not saved
        // And device A was created yesterday, and has since been passivated

        // When device A receives a reading of 20.5

        // Then device A's activation code runs again, though device A is not new
    }

    [BobcatSpec(Pending = true, Rule = "An actor's activation code runs each time the actor comes into memory, before the next message it handles")]
    public void unsaved_members_are_rebuilt_after_a_failed_message()
    {
        // Given the device actor's activation code loads its price list into a member that is not saved
        // And a message for device A failed, so device A's copy in memory was thrown away

        // When device A receives a reading of 20.5

        // Then device A is loaded from storage, and its activation code runs before the reading is handled
        // And the reading's handler saw the price list
    }

    [BobcatSpec(Pending = true, Rule = "Activation code runs in the actor's own turn, so it never runs beside one of the actor's messages")]
    public void no_message_is_handled_while_activation_code_is_running()
    {
        // Given the device actor's activation code takes 2 seconds
        // And device A is not held in memory, and readings of 20.5 and 21.0 are waiting in its mailbox

        // When device A's turn comes

        // Then the activation code finishes before the reading of 20.5 starts
        // And the readings are handled one at a time, in order
    }

    [BobcatSpec(Pending = true, Rule = "A change activation code makes to the actor's saved state is not saved by the activation")]
    public void a_state_change_made_on_activation_is_not_stored()
    {
        // Given the device actor's activation code adds a reading of 99.0 to its saved readings
        // And device A has saved readings of 20.5 and is not held in memory

        // When device A is loaded into memory by its slot's background load

        // Then device A's saved readings in storage are still only 20.5
    }

    [BobcatSpec(Pending = true, Rule = "An actor's passivation code runs when the actor leaves memory in an orderly way: idle passivation, the in-memory limit, and a graceful handover")]
    public void passivation_code_runs_on_idle_passivation()
    {
        // Given device actors are passivated after 10 minutes idle
        // And the device actor's passivation code closes its connection to the device

        // When device A has sat idle for 10 minutes and is passivated

        // Then device A's passivation code ran, and the connection is closed
    }

    [BobcatSpec(Pending = true, Rule = "An actor's passivation code runs when the actor leaves memory in an orderly way: idle passivation, the in-memory limit, and a graceful handover")]
    public void passivation_code_runs_on_a_graceful_handover()
    {
        // Given the device actor's passivation code closes its connection to the device
        // And device A is held in memory on the node that owns its slot

        // When that node is stopped cleanly, and hands device A's slot over

        // Then device A's passivation code ran on the old owner before the slot was let go
    }

    [BobcatSpec(Pending = true, Rule = "Passivation code is best effort: it does not run after a crash, nor when a failure throws the actor's copy away")]
    public void passivation_code_does_not_run_when_the_node_is_killed()
    {
        // Given the device actor's passivation code closes its connection to the device
        // And device A is held in memory on the node that owns its slot

        // When that node is killed

        // Then device A's passivation code never ran
    }

    [BobcatSpec(Pending = true, Rule = "Passivation code is best effort: it does not run after a crash, nor when a failure throws the actor's copy away")]
    public void passivation_code_does_not_run_when_a_failed_message_evicts_the_actor()
    {
        // Given the device actor's passivation code closes its connection to the device
        // And device A is held in memory

        // When a message for device A fails, and device A's copy in memory is thrown away

        // Then device A's passivation code did not run
    }

    [BobcatSpec(Pending = true, Rule = "An in-memory timer fires into the actor's mailbox as a message, so the actor still handles one thing at a time")]
    public void a_timer_tick_waits_its_turn_in_the_mailbox()
    {
        // Given device A has an in-memory timer that tells it to flush its buffer every 2 seconds
        // And device A is in the middle of a reading that takes 3 seconds

        // When the timer comes due during that reading

        // Then the flush is put in device A's mailbox
        // And it is handled after the reading has finished, not beside it
    }

    [BobcatSpec(Pending = true, Rule = "An in-memory timer is not durable: it is gone when the actor leaves memory, and it is not restored")]
    public void a_timer_is_gone_after_passivation()
    {
        // Given device A has an in-memory timer that tells it to flush its buffer every 2 seconds
        // And device A's activation code does not start any timer

        // When device A is passivated, and later loaded again by a reading

        // Then nothing is stored for the timer
        // And device A is not told to flush again
    }

    [BobcatSpec(Pending = true, Rule = "An in-memory timer is not durable: it is gone when the actor leaves memory, and it is not restored")]
    public void a_timer_is_gone_after_a_handover()
    {
        // Given device A has an in-memory timer that tells it to flush its buffer every 2 seconds
        // And device A's activation code does not start any timer

        // When device A's slot moves to another node

        // Then device A is not told to flush on the new owner
    }

    [BobcatSpec(Pending = true, Rule = "An in-memory timer is not durable: it is gone when the actor leaves memory, and it is not restored")]
    public void activation_code_is_where_an_actor_starts_its_timer_again()
    {
        // Given device A's activation code starts an in-memory timer that tells it to flush its buffer every 2 seconds
        // And device A has been passivated

        // When device A is loaded again by a reading

        // Then device A is told to flush its buffer every 2 seconds again
    }

    [BobcatSpec(Pending = true, Rule = "A handler that declares it changes no state makes no save, no new version and no registry update")]
    public void a_handler_that_changes_nothing_writes_nothing()
    {
        // Given the device actor's flush handler declares that it changes no state
        // And device A is held in memory at version 4, with its last activity at 12:00

        // When device A handles a flush at 12:05

        // Then device A's state is not saved, and its version is still 4
        // And the registry still shows device A's last activity as 12:00
    }

    [BobcatSpec(Pending = true, Rule = "A handler that declares it changes no state makes no save, no new version and no registry update")]
    public void a_test_mode_catches_a_handler_that_changed_state_after_all()
    {
        // Given the device actor's flush handler declares that it changes no state, and adds a reading anyway
        // And the application runs in the test mode that compares an actor's state before and after such a handler

        // When device A handles a flush

        // Then the comparison reports that the flush handler changed device A's readings
    }
}
