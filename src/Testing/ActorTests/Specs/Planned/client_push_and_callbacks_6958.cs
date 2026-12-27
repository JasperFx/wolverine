using Bobcat;
using Bobcat.Xunit;

namespace ActorTests.Specs.Planned;

// GH-6958. GATED, not built: design only until Jeremy has signed it off. This one does not wait on rig numbers; it
// waits on use cases and on a decision about how much of it belongs in Wolverine. Two ideas that let the outside
// world hear from an actor, or answer one, without polling: pushing messages to the clients that follow an actor,
// and a one-time token that something outside uses to answer an actor later. These specs state the intended
// behaviour and its safety properties only.
//
// Open question (Jeremy's): is client push a feature, or a documented recipe with a sample? The pieces exist; what
// is missing is the convention and the authorization hook.
// Open question (Jeremy's): should the progress of a long-running step be pushed to followers the same way? Not
// specified.
// Open question (Jeremy's): where pending callbacks are stored, in the actor's state or beside the registry like
// reminders. The specs below only say a callback is recorded with the actor in the same transaction.
// Open question (Jeremy's): should a token be signed, so an endpoint can reject garbage without a database read?
// Not specified.
// Open question (Jeremy's): is request-then-continue (GH-6940) plus a documented recipe enough, with no callback
// tokens at all?
[BobcatFeature("Gated: pushing to the clients that follow an actor, and callback tokens (GH-6958)")]
public class client_push_and_callbacks_6958
{
    [BobcatSpec(Pending = true, Rule = "A message an actor addresses to its followers reaches every connected client following that actor, after the actor's state is saved")]
    public void a_client_following_an_order_hears_that_it_shipped()
    {
        // Given a browser client is connected and following order 42
        // And order 42 tells its followers when it ships

        // When order 42 handles a command to ship

        // Then order 42's shipped state is saved
        // And the client receives the notice that order 42 shipped
    }

    [BobcatSpec(Pending = true, Rule = "A message an actor addresses to its followers reaches every connected client following that actor, after the actor's state is saved")]
    public void a_client_following_a_different_actor_hears_nothing()
    {
        // Given one client is following order 42, and another is following order 43

        // When order 42 handles a command to ship

        // Then the client following order 42 receives the notice
        // And the client following order 43 receives nothing
    }

    [BobcatSpec(Pending = true, Rule = "Followers hear nothing about a message whose state was not saved")]
    public void a_failed_message_pushes_nothing()
    {
        // Given a browser client is connected and following order 42
        // And order 42 tells its followers when it ships

        // When order 42 handles a command to ship, and the save of its state fails

        // Then the client receives no notice that order 42 shipped
    }

    [BobcatSpec(Pending = true, Rule = "A client may follow an actor only when the application's own authorization allows it")]
    public void a_client_the_application_refuses_does_not_get_to_follow()
    {
        // Given the application allows a customer to follow only that customer's own orders
        // And order 42 belongs to another customer

        // When a client asks to follow order 42 by its id

        // Then the request is refused
        // And the client receives nothing when order 42 ships
    }

    [BobcatSpec(Pending = true, Rule = "Delivery to followers is best effort, and the actor keeps no record of who is following")]
    public void a_disconnected_client_misses_the_message()
    {
        // Given a client was following order 42 and has lost its connection

        // When order 42 handles a command to ship

        // Then order 42's shipped state is saved all the same
        // And nothing is kept for the client to receive later
        // And order 42's saved state holds nothing about who was following it
    }

    [BobcatSpec(Pending = true, Rule = "A callback is recorded with the actor in the same transaction that creates it")]
    public void a_callback_created_by_a_failed_message_does_not_exist()
    {
        // Given approval 9 creates a callback for a decision, to be answered within 3 days, and hands its token out

        // When the message that created the callback fails, and nothing of it is saved

        // Then answering with that token is refused, as a token that is not known
    }

    [BobcatSpec(Pending = true, Rule = "Completing a callback with its token puts the answer in the actor's own mailbox, from any node")]
    public void an_answer_given_on_another_node_reaches_the_actor()
    {
        // Given two nodes, and approval 9's slot is owned by the first
        // And approval 9 has a pending callback for a decision, and its token has been sent to an approver

        // When the token is completed on the second node with the decision "approved"

        // Then the completion is accepted
        // And approval 9 handles the decision "approved" in its own mailbox, on the first node
    }

    [BobcatSpec(Pending = true, Rule = "Completing a callback with its token puts the answer in the actor's own mailbox, from any node")]
    public void a_pending_callback_survives_a_handover()
    {
        // Given approval 9 has a pending callback for a decision
        // And approval 9's slot has moved to another node since the callback was created

        // When the token is completed with the decision "approved"

        // Then approval 9 handles the decision "approved" on the node that now owns its slot
    }

    [BobcatSpec(Pending = true, Rule = "A token can be completed once. An unknown, used or expired token is refused")]
    public void a_second_completion_of_the_same_token_is_refused()
    {
        // Given approval 9 has a callback for a decision that was completed with "approved"

        // When the same token is completed again with "rejected"

        // Then the second completion is refused
        // And approval 9 handles one decision, "approved"
    }

    [BobcatSpec(Pending = true, Rule = "A token can be completed once. An unknown, used or expired token is refused")]
    public void a_token_that_was_never_issued_is_refused()
    {
        // Given approval 9 has a pending callback for a decision

        // When a token that no actor ever issued is completed with "approved"

        // Then the completion is refused
        // And approval 9 handles no decision
    }

    [BobcatSpec(Pending = true, Rule = "A token can be completed once. An unknown, used or expired token is refused")]
    public void a_token_completed_after_its_timeout_is_refused()
    {
        // Given approval 9 created a callback for a decision, to be answered within 3 days
        // And 4 days have passed

        // When the token is completed with "approved"

        // Then the completion is refused
        // And approval 9 handles no decision
    }

    [BobcatSpec(Pending = true, Rule = "A callback that is not completed in time tells the actor it timed out, once")]
    public void the_actor_is_told_when_nobody_answered_in_time()
    {
        // Given approval 9 created a callback for a decision, to be answered within 3 days
        // And nobody has completed it

        // When 3 days have passed

        // Then approval 9 is told, once, that its callback for a decision timed out
    }

    [BobcatSpec(Pending = true, Rule = "A callback that is not completed in time tells the actor it timed out, once")]
    public void completing_a_callback_cancels_its_timeout()
    {
        // Given approval 9 created a callback for a decision, to be answered within 3 days
        // And the token was completed with "approved" after 1 day

        // When 3 days have passed since the callback was created

        // Then approval 9 is not told that the callback timed out
        // And approval 9 has no reminder left for that callback
    }

    [BobcatSpec(Pending = true, Rule = "A token can be completed over HTTP, behind the application's own authorization")]
    public void a_webhook_completes_a_callback_over_http()
    {
        // Given the application has turned on the HTTP endpoint for completing callbacks
        // And approval 9 has a pending callback for a decision

        // When an authorized caller posts the decision "approved" to the endpoint with the token

        // Then the request succeeds
        // And approval 9 handles the decision "approved" in its own mailbox
    }

    [BobcatSpec(Pending = true, Rule = "A token can be completed over HTTP, behind the application's own authorization")]
    public void a_caller_the_application_does_not_authorize_is_refused()
    {
        // Given the application has turned on the HTTP endpoint for completing callbacks
        // And approval 9 has a pending callback for a decision

        // When a caller the application does not authorize posts the decision "approved" with the token

        // Then the request is refused
        // And approval 9 handles no decision, and its callback is still pending
    }
}
