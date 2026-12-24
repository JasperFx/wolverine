using Bobcat;
using Bobcat.Xunit;

namespace ActorTests.Specs.Planned;

// GH-6939. Planned, not built. A new, explicit way to ask an actor a question through its mailbox and wait for the
// answer, with a timeout and a breaker for cycles. Decided 12/24: this is a new call, and invoking an actor's message
// inline keeps the behaviour it has today.
//
// Open question (Jeremy's): does a caller learn of a failed, refused or timed out ask through typed exceptions,
// through a result it inspects, or both? The specifications below only say what the caller is told.
// Open question (Jeremy's): where does the ask live: on the registry, on the message bus, or on an actor-typed entry point?
// Open question (Jeremy's): is an ask to a paused actor refused at once (proposed), or held until its timeout?
// Open question (Jeremy's): may an actor ask from inside one of its own handlers at all, or only callers outside,
// with request-then-continue (GH-6940) as the way for actors to talk to each other? The cycle breaker, the depth
// limit and the slot's permits only matter if it may, so those specifications are marked IF DECIDED.
// Open question (Jeremy's): is a generated gRPC service or HTTP endpoint that asks part of this work, or later?
// Not settled in the issue: the longest chain of waiting actors is given as "a small maximum (8?)"; 8 is used below.
// Not settled in the issue: how the answer finds its way back from another node on each slot transport.
[BobcatFeature("Planned: asking an actor through its mailbox (GH-6939)")]
public class ask_through_the_mailbox_6939
{
    [BobcatSpec(Pending = true, Rule = "An ask waits its turn in the actor's mailbox and is answered from the copy in memory")]
    public void an_ask_is_answered_after_the_messages_ahead_of_it()
    {
        // Given a device held in memory with the reading 20.5
        // And the readings 21.0 and 21.5 are waiting in its mailbox

        // When a caller outside the actor asks the device for its readings through its mailbox

        // Then the caller is told the ask completed, with the readings 20.5, 21.0 and 21.5
        // And the device was not loaded from storage to answer
    }

    [BobcatSpec(Pending = true, Rule = "An ask waits its turn in the actor's mailbox and is answered from the copy in memory")]
    public void an_ask_that_changes_the_actor_is_saved_and_kept_in_memory()
    {
        // Given a device held in memory with the reading 20.5

        // When a caller asks the device to take the reading 21.0 and answer with its readings

        // Then the caller is told the ask completed, with the readings 20.5 and 21.0
        // And the device's saved state has the readings 20.5 and 21.0
        // And the device's next message runs against the copy in memory, without a failed version check
    }

    [BobcatSpec(Pending = true, Rule = "An ask reaches the actor on whichever node owns its slot, and the answer comes back to the caller")]
    public void an_ask_from_the_node_that_owns_the_slot_stays_on_that_node()
    {
        // Given a device with the reading 20.5 whose slot this node owns

        // When a caller on this node asks the device for its readings

        // Then the caller is told the ask completed, with the reading 20.5
        // And the ask never left this node
    }

    [BobcatSpec(Pending = true, Rule = "An ask reaches the actor on whichever node owns its slot, and the answer comes back to the caller")]
    public void an_ask_from_another_node_is_answered_by_the_owner()
    {
        // Given two nodes that share the slots between them, on PostgreSQL slots and again on RabbitMQ slots
        // And a device with the reading 20.5 whose slot the second node owns

        // When a caller on the first node asks the device for its readings

        // Then the device answers from its mailbox on the second node
        // And the caller on the first node is told the ask completed, with the reading 20.5
    }

    [BobcatSpec(Pending = true, Rule = "The caller never gets an answer from state that was not saved")]
    public void no_answer_is_sent_when_the_actors_state_could_not_be_saved()
    {
        // Given a device held in memory
        // And saving the device's state will fail

        // When a caller asks the device to take the reading 21.0 and answer with its readings

        // Then the caller is told the ask failed
        // And the caller never receives the readings
    }

    [BobcatSpec(Pending = true, Rule = "A handler's failure comes back to the caller as a failure, not as a timeout")]
    public void a_handler_that_throws_is_reported_to_the_caller()
    {
        // Given a device whose handler throws for a reading below zero
        // And the caller will wait up to 5 seconds

        // When the caller asks the device to take the reading -1.0

        // Then the caller is told the ask failed, with the handler's failure
        // And the caller is told well before the 5 seconds are up
    }

    [BobcatSpec(Pending = true, Rule = "A failed ask is the caller's to handle")]
    public void a_failed_ask_is_not_retried_and_never_dead_lettered()
    {
        // Given a device whose handler throws for a reading below zero
        // And messages to the device are otherwise retried 3 times and then dead-lettered

        // When a caller asks the device to take the reading -1.0

        // Then the device's handler ran once
        // And nothing is in the dead letter queue for the ask
        // And the caller is told the ask failed
    }

    [BobcatSpec(Pending = true, Rule = "A failed ask is the caller's to handle")]
    public void an_ask_against_a_stale_copy_is_run_once_more_against_a_fresh_load()
    {
        // Given a device held in memory with the reading 20.5
        // And something outside the device's mailbox has since saved the reading 21.0 to it

        // When a caller asks the device for its readings

        // Then the stale copy in memory is thrown away
        // And the ask is run once more, against the device loaded from storage
        // And the caller is told the ask completed, with the readings 20.5 and 21.0
    }

    [BobcatSpec(Pending = true, Rule = "There is no ask without a timeout")]
    public void an_ask_with_no_timeout_of_its_own_gives_up_after_5_seconds()
    {
        // Given a device in the middle of a message that takes 10 seconds
        // And a caller that names no timeout

        // When the caller asks the device for its readings

        // Then the caller is told the ask timed out, 5 seconds after it asked
    }

    [BobcatSpec(Pending = true, Rule = "An ask that has expired before its turn comes is thrown away, not run")]
    public void an_expired_ask_is_not_run()
    {
        // Given a device with the reading 20.5, in the middle of a message that takes 10 seconds
        // And a caller that will wait up to 5 seconds

        // When the caller asks the device to take the reading 21.0

        // Then the caller is told the ask timed out
        // And when the ask reaches the front of the mailbox, it is discarded
        // And the device's readings are still only 20.5
    }

    [BobcatSpec(Pending = true, Rule = "An ask that is running is told to stop at the caller's deadline")]
    public void a_running_ask_is_cancelled_when_the_callers_time_is_up()
    {
        // Given a device whose handler for this ask takes 10 seconds
        // And a caller that will wait up to 5 seconds

        // When the caller asks the device

        // Then the handler is told to cancel 5 seconds after the caller asked
        // And the caller is told the ask timed out
    }

    [BobcatSpec(Pending = true, Rule = "The caller can tell a completed, a failed, a refused and a timed out ask apart")]
    public void a_timed_out_ask_says_the_message_may_still_be_applied()
    {
        // Given a device whose handler for this ask takes 10 seconds and ignores being told to cancel
        // And a caller that will wait up to 5 seconds

        // When the caller asks the device to take the reading 21.0

        // Then the caller is told the ask timed out, which is not the same answer as failed or refused
        // And the reading 21.0 may still be saved to the device after the caller was told
    }

    [BobcatSpec(Pending = true, Rule = "Invoking an actor's message inline behaves as it does today")]
    public void an_inline_invoke_still_runs_outside_the_mailbox()
    {
        // Given a device held in memory on the node that owns its slot, with the reading 20.5
        // And the reading 21.0 is waiting in its mailbox

        // When a reading of 22.0 for the device is invoked inline, not asked

        // Then the reading 22.0 is handled right there on the calling node, against a copy loaded from storage
        // And it did not wait behind the reading 21.0
    }

    [BobcatSpec(Pending = true, Rule = "IF DECIDED: an ask to a paused actor is refused at once")]
    public void an_ask_to_a_paused_actor_is_refused_without_waiting()
    {
        // Given a device that is paused
        // And a caller that will wait up to 5 seconds

        // When the caller asks the device for its readings

        // Then the caller is told the ask was refused because the device is paused
        // And the caller is told at once, not after 5 seconds
        // And the ask is not waiting in the device's mailbox
    }

    [BobcatSpec(Pending = true, Rule = "IF DECIDED: an ask to a paused actor is held until its timeout")]
    public void an_ask_to_a_paused_actor_waits_out_its_timeout()
    {
        // Given a device that is paused
        // And a caller that will wait up to 5 seconds

        // When the caller asks the device for its readings

        // Then the ask waits in the device's mailbox
        // And the caller is told the ask timed out after 5 seconds
        // And the ask is discarded, not run, when the device is resumed later
    }

    [BobcatSpec(Pending = true, Rule = "IF DECIDED: an actor may ask from inside a handler, and an ask that would close a circle of waiting actors is refused before it is sent")]
    public void an_ask_back_to_an_actor_that_is_already_waiting_is_refused()
    {
        // Given an order that, while handling a message, asks its customer a question
        // And the customer, to answer, asks the same order a question

        // When the order's message is handled

        // Then the customer's ask to the order is refused at once as a cycle, without being sent
        // And nobody waits for a timeout
    }

    [BobcatSpec(Pending = true, Rule = "IF DECIDED: an actor may ask from inside a handler, and an ask that would close a circle of waiting actors is refused before it is sent")]
    public void an_actor_asking_itself_is_refused()
    {
        // Given an order that, while handling a message, asks itself a question

        // When the order's message is handled

        // Then the ask is refused at once as a cycle, without being sent
    }

    [BobcatSpec(Pending = true, Rule = "IF DECIDED: an actor may ask from inside a handler, and an ask that would close a circle of waiting actors is refused before it is sent")]
    public void a_cycle_is_caught_when_the_actors_are_on_different_nodes()
    {
        // Given two nodes that share the slots between them
        // And an order on the first node that asks its customer on the second node
        // And the customer, to answer, asks the same order a question

        // When the order's message is handled

        // Then the customer's ask to the order is refused at once as a cycle, on the second node
    }

    [BobcatSpec(Pending = true, Rule = "IF DECIDED: an actor may ask from inside a handler, and a chain of waiting actors that grows too long is refused")]
    public void a_chain_of_waiting_actors_longer_than_the_maximum_is_refused()
    {
        // Given the longest chain of actors that may wait on one another is 8
        // And 8 different actors are each waiting on an ask to the next

        // When the eighth actor asks a ninth

        // Then that ask is refused at once because the chain is too long, without being sent
    }

    [BobcatSpec(Pending = true, Rule = "IF DECIDED: an actor may ask from inside a handler, and an actor waiting on an ask does not hold one of its slot's places")]
    public void actors_asking_their_neighbours_all_complete_in_a_slot_that_runs_two_at_a_time()
    {
        // Given a slot that runs at most 2 different actors at the same time
        // And four devices in that slot, each of which asks one of the other three a question while handling a message

        // When all four devices receive that message at once

        // Then all four devices complete their messages
        // And none of the asks timed out
    }

    [BobcatSpec(Pending = true, Rule = "IF DECIDED: an actor may ask from inside a handler, and its own mailbox stands still while it waits")]
    public void an_actor_waiting_on_an_ask_handles_nothing_else_meanwhile()
    {
        // Given an order that is waiting on an ask to its customer
        // And a second message for the order arrives while it waits

        // When the customer answers

        // Then the order finishes the message that asked
        // And only then handles the second message
    }
}
