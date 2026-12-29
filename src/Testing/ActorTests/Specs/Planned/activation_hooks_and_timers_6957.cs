using Bobcat;
using Bobcat.Xunit;

namespace ActorTests.Specs.Planned;

// GH-6957. Four related ideas. Two are built (Jeremy, 12/29): the code an actor runs when it comes into memory and
// when it is passivated, and members an actor keeps in memory that are not part of its saved state. Their
// specifications are real now, in an_actors_on_activated_method.cs, an_actors_on_passivating_method.cs and
// lifecycle_methods_refused_at_startup.cs, and their Pending twins are gone from this file.
//
// What the code turned out to do differently from the Pending specifications:
//
// CHANGED: activation code does not run at the slot's background load. It runs before the next message the copy
//   handles, in that message's turn. So "a state change made on activation is not stored" could not be specified by
//   loading the actor in the background: it is specified as "the activation saves nothing", by a message that fails
//   after it, and beside it stands what does happen when the message succeeds (the change is saved with the actor).
// CHANGED: a new actor's Start runs without activation code, which runs before the actor's next message. The Pending
//   specifications did not say.
// DROPPED: "passivation code does not run when the node is killed". A killed process runs nothing, so a specification
//   of it would only test the test. The documentation says it. The slot losing its fence, which is what a hung owner
//   looks like from inside, is specified instead.
// ADDED: a failure in activation code (two specifications), the passivation taking the actor's turn, passivation
//   code that throws or does not finish in time, completion not being passivation, passivation code only for a copy
//   that was activated, and the lifecycle methods refused at startup.
//
// Still GATED, not built: timers that live only in memory, and a handler that declares it changed nothing so no save
// is made. Nothing starts on them until the perf rig (GH-6936) has numbers and Jeremy has signed off the design.
// These specs state the intended behaviour only.
//
// Decided (Jeremy, 12/29): an in-memory timer does not keep an idle actor from being passivated, as in Orleans, and
// activation code is where an actor starts its timer again. Activation code runs before a copy's next message today,
// so a timer started there starts with that message, not when the slot loads the actor: when timers are built, the
// slot's load has to give each actor it loads a turn that runs the activation code.
//
// Not specified: how fine an in-memory timer's resolution is (the issue says finer than a reminder's one second,
// with no figure).
[BobcatFeature("Gated: in-memory timers and a handler that saves nothing (GH-6957)")]
public class activation_hooks_and_timers_6957
{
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

    // Decided 12/29
    [BobcatSpec(Pending = true, Rule = "An in-memory timer does not keep an idle actor in memory")]
    public void a_running_timer_does_not_keep_an_idle_actor_from_being_passivated()
    {
        // Given device actors are passivated after 10 minutes idle
        // And device A has an in-memory timer that tells it to flush its buffer every 2 seconds

        // When device A has handled nothing but its timer's flushes for 10 minutes

        // Then device A is passivated, and its timer is gone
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
