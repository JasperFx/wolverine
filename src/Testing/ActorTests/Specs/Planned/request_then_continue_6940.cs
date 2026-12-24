using Bobcat;
using Bobcat.Xunit;

namespace ActorTests.Specs.Planned;

// GH-6940. Planned, not built. Request-then-continue between actors: an actor sends a request, finishes its current
// message without waiting, and gets the reply, or word that no reply came in time, as a new message in its own mailbox.
//
// Open question (Jeremy's): the shape of the request: something the handler returns, something the actor queues the
// way it schedules a reminder, or an option on the sent message?
// Open question (Jeremy's): is the reply handler told which request it answers, or is telling requests apart the
// application's job? (The issue says several requests of one type in flight need a value the actor can see.)
// Open question (Jeremy's): is a reply that arrives after the timeout was handled delivered anyway (proposed), or dropped?
// Open question (Jeremy's): is fan-out (ask N actors, continue when all have answered) in or out of this issue?
[BobcatFeature("Planned: request-then-continue, with the reply in the asking actor's mailbox (GH-6940)")]
public class request_then_continue_6940
{
    [BobcatSpec(Pending = true, Rule = "The reply to an actor's request is delivered to that actor's own mailbox")]
    public void the_reply_finds_the_asking_actor_though_it_does_not_carry_its_id()
    {
        // Given an order that asks for a credit check on its customer, and will give up after 30 seconds
        // And the credit decision that comes back carries no id for the order

        // When the credit check answers with an approval

        // Then the approval is handled by that same order, in its own mailbox, after any messages ahead of it
        // And the order's saved state says its credit was approved
    }

    [BobcatSpec(Pending = true, Rule = "The reply to an actor's request is delivered to that actor's own mailbox")]
    public void the_one_who_answers_does_not_have_to_be_an_actor()
    {
        // Given an order that asks for a credit check on its customer
        // And credit checks are answered by a plain message handler, not by an actor

        // When the handler returns an approval

        // Then the approval is handled by the order, in its own mailbox
    }

    [BobcatSpec(Pending = true, Rule = "The reply to an actor's request is delivered to that actor's own mailbox")]
    public void asker_and_answerer_in_one_slot()
    {
        // Given an order and a credit account that are in the same slot
        // And the order asks the credit account for a credit check

        // When the credit account answers with an approval

        // Then the approval is handled by the order, in its own mailbox
    }

    [BobcatSpec(Pending = true, Rule = "The reply to an actor's request is delivered to that actor's own mailbox")]
    public void asker_and_answerer_in_different_slots()
    {
        // Given an order and a credit account that are in different slots of one node
        // And the order asks the credit account for a credit check

        // When the credit account answers with an approval

        // Then the approval is handled by the order, in its own mailbox
    }

    [BobcatSpec(Pending = true, Rule = "The reply to an actor's request is delivered to that actor's own mailbox")]
    public void asker_and_answerer_on_different_nodes()
    {
        // Given two nodes that share the slots between them
        // And an order on the first node asks a credit account on the second node for a credit check

        // When the credit account answers with an approval

        // Then the approval is handled by the order, in its own mailbox on the first node
    }

    [BobcatSpec(Pending = true, Rule = "The asking actor does not wait for the reply")]
    public void the_asker_handles_other_messages_between_the_request_and_the_reply()
    {
        // Given an order that has asked for a credit check and has no reply yet

        // When a change of delivery address arrives for the order

        // Then the order handles the change of address right away
        // And it is still expecting its credit decision
    }

    [BobcatSpec(Pending = true, Rule = "A request and its deadline are saved with the asking actor's state, or not at all")]
    public void a_failed_message_sends_no_request_and_sets_no_deadline()
    {
        // Given an order whose handler asks for a credit check and then fails

        // When the order's message is handled

        // Then no credit check was requested
        // And the order has no deadline waiting for a credit decision
    }

    [BobcatSpec(Pending = true, Rule = "Nothing about a request in flight is held in memory")]
    public void the_reply_follows_the_asker_when_its_slot_moves()
    {
        // Given two nodes that share the slots between them
        // And an order on the first node has asked for a credit check and has no reply yet

        // When the order's slot moves to the second node, and then the credit check answers with an approval

        // Then the approval is handled by the order, in its own mailbox on the second node
    }

    [BobcatSpec(Pending = true, Rule = "Nothing about a request in flight is held in memory")]
    public void the_deadline_follows_the_asker_when_its_slot_moves()
    {
        // Given two nodes that share the slots between them
        // And an order on the first node has asked for a credit check, and will give up after 30 seconds

        // When the order's slot moves to the second node, and 30 seconds pass with no reply

        // Then the order is told, once, in its own mailbox on the second node, that no credit decision came in time
    }

    [BobcatSpec(Pending = true, Rule = "The asking actor handles exactly one of the reply or the news that none came in time")]
    public void no_reply_in_time_is_told_to_the_asker_once()
    {
        // Given an order that asks for a credit check, and will give up after 30 seconds

        // When 30 seconds pass with no reply

        // Then the order is told, once, in its own mailbox, that no credit decision came in time
    }

    [BobcatSpec(Pending = true, Rule = "The asking actor handles exactly one of the reply or the news that none came in time")]
    public void a_reply_in_time_cancels_the_deadline()
    {
        // Given an order that asks for a credit check, and will give up after 30 seconds
        // And the credit check answers with an approval after 10 seconds

        // When 30 seconds have passed since the request

        // Then the order handled the approval
        // And the order was never told that no credit decision came in time
    }

    [BobcatSpec(Pending = true, Rule = "The asking actor handles exactly one of the reply or the news that none came in time")]
    public void the_deadline_is_cancelled_together_with_the_replys_change_to_the_state()
    {
        // Given an order that asks for a credit check, and will give up after 30 seconds
        // And the order's handling of the approval fails

        // When the credit check answers with an approval

        // Then the order's state does not say its credit was approved
        // And the order's deadline for the credit decision is still set
    }

    [BobcatSpec(Pending = true, Rule = "An actor is still told when the request it sent was dead-lettered")]
    public void the_asker_is_told_of_a_request_that_failed()
    {
        // Given an order that asks for a credit check
        // And the credit check fails every attempt and is dead-lettered

        // When the request has been dead-lettered

        // Then the order is told, in its own mailbox, that its credit check failed
    }

    [BobcatSpec(Pending = true, Rule = "IF DECIDED: the asking actor is told which request a reply or a missed deadline belongs to")]
    public void two_requests_of_one_kind_in_flight_are_told_apart()
    {
        // Given an order that has asked for a credit check on customer A and a credit check on customer B

        // When the credit check on customer B answers with a refusal

        // Then the order is told the refusal answers its request about customer B
        // And it is still expecting the decision on customer A
    }

    [BobcatSpec(Pending = true, Rule = "IF DECIDED: a reply that arrives after its deadline was handled is delivered anyway")]
    public void a_late_reply_is_still_handled_by_the_asker()
    {
        // Given an order that was told no credit decision came within 30 seconds

        // When the credit check answers with an approval after 45 seconds

        // Then the approval is handled by the order, in its own mailbox, and the order decides what to do with it
    }

    [BobcatSpec(Pending = true, Rule = "IF DECIDED: a reply that arrives after its deadline was handled is dropped")]
    public void a_late_reply_is_dropped()
    {
        // Given an order that was told no credit decision came within 30 seconds

        // When the credit check answers with an approval after 45 seconds

        // Then the order never handles the approval
    }
}
