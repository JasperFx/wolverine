using Bobcat;
using Bobcat.Xunit;

namespace ActorTests.Specs.Planned;

// GH-6942. Planned, not built. A limit on how many messages one actor's mailbox may hold, a policy for a message that
// arrives when it is full, a lane that lets Wolverine's own control messages pass the backlog, and a way to see which
// actor is deep. Ships together with the failure budget (GH-6943).
//
// Open question (Jeremy's): the order of an actor's messages under the "defer" policy. Either a deferred message may
// be handled after a later one, or everything for an overflowing actor is deferred until its mailbox drains and is
// then recovered in arrival order, or "defer" is left out of the first version (proposed). No order is specified below.
// Open question (Jeremy's): may applications mark their own messages for the control lane? Proposed: no, only
// Wolverine's own control messages and read-only handlers, until someone asks.
// Open question (Jeremy's): a default limit in 8.0, once the performance rig (GH-6936) says what a sensible number is?
// Not settled in the issue: the depth at which a deep mailbox is logged and flagged for a monitoring tool.
[BobcatFeature("Planned: a mailbox limit per actor, an overflow policy and a control lane (GH-6942)")]
public class mailbox_bound_and_control_lane_6942
{
    [BobcatSpec(Pending = true, Rule = "The depth of one actor's mailbox can be seen")]
    public void an_actors_snapshot_says_how_many_messages_wait_in_its_mailbox()
    {
        // Given a device held in memory on this node, in the middle of a slow message
        // And 7 more readings are waiting in its mailbox

        // When the device is looked up in the registry on this node

        // Then the answer says 7 messages are waiting in its mailbox
    }

    [BobcatSpec(Pending = true, Rule = "The depth of one actor's mailbox can be seen")]
    public void the_deepest_mailboxes_are_listed_across_nodes()
    {
        // Given two nodes that share the slots between them
        // And device A on the first node has 900 messages waiting, device B on the second node has 400,
        // and every other device has fewer than 10

        // When the 2 deepest mailboxes are asked for on the first node

        // Then the answer is device A with 900 and device B with 400, in that order
    }

    [BobcatSpec(Pending = true, Rule = "The depth of one actor's mailbox can be seen")]
    public void mailbox_depth_is_measured_by_actor_type_and_never_by_actor()
    {
        // Given devices and imports receiving messages

        // When the metrics are read

        // Then there is a distribution of the mailbox depth each message found when it arrived, for devices
        // and for imports
        // And no metric carries the id of an actor
    }

    [BobcatSpec(Pending = true, Rule = "The depth of one actor's mailbox can be seen")]
    public void a_mailbox_that_passes_the_threshold_is_logged()
    {
        // Given a device whose mailbox is one message short of the depth that counts as deep

        // When one more reading arrives for the device

        // Then a log entry names the device and the depth of its mailbox
        // And a monitoring tool can see that the device's mailbox is deep
    }

    [BobcatSpec(Pending = true, Rule = "A mailbox has no limit unless one is set")]
    public void without_a_limit_a_mailbox_holds_everything_it_is_sent()
    {
        // Given devices with no mailbox limit
        // And a device in the middle of a slow message

        // When 600 readings arrive for the device

        // Then all 600 readings wait in its mailbox
        // And none is dead-lettered, discarded or deferred
    }

    [BobcatSpec(Pending = true, Rule = "A message that arrives at a full mailbox is dead-lettered with the reason, when that is the policy")]
    public void a_message_over_the_limit_is_dead_lettered()
    {
        // Given devices whose mailboxes hold at most 3 messages, and dead-letter what arrives beyond that
        // And a device in the middle of a slow message, with the readings 20.5, 21.0 and 21.5 waiting

        // When the reading 22.0 arrives for the device

        // Then the reading 22.0 is in the dead letter queue, with the reason that the device's mailbox was full
        // And the device goes on to handle the readings 20.5, 21.0 and 21.5, in that order
        // And the dead-lettered message is counted in the metrics
    }

    [BobcatSpec(Pending = true, Rule = "A message that arrives at a full mailbox is dropped, logged and counted, when that is the policy")]
    public void a_message_over_the_limit_is_discarded()
    {
        // Given devices whose mailboxes hold at most 3 messages, and discard what arrives beyond that
        // And a device in the middle of a slow message, with the readings 20.5, 21.0 and 21.5 waiting

        // When the reading 22.0 arrives for the device

        // Then the reading 22.0 is never handled, and is not in the dead letter queue
        // And the drop is logged and counted in the metrics
        // And the device goes on to handle the readings 20.5, 21.0 and 21.5, in that order
    }

    [BobcatSpec(Pending = true, Rule = "A full mailbox parks its actor, when that is the policy")]
    public void a_message_over_the_limit_parks_the_actor()
    {
        // Given devices whose mailboxes hold at most 3 messages, and are parked when one more arrives
        // And a device in the middle of a slow message, with the readings 20.5, 21.0 and 21.5 waiting

        // When the reading 22.0 arrives for the device

        // Then the device is parked, and the registry says its mailbox was full
        // And the readings 20.5, 21.0, 21.5 and 22.0 are held in order until the device is resumed
    }

    [BobcatSpec(Pending = true, Rule = "IF DECIDED: defer is in the first version, and a deferred message leaves memory but stays in the durable inbox")]
    public void a_message_over_the_limit_is_deferred()
    {
        // Given devices whose mailboxes hold at most 3 messages, and defer what arrives beyond that
        // And a device in the middle of a slow message, with the readings 20.5, 21.0 and 21.5 waiting

        // When the reading 22.0 arrives for the device

        // Then the reading 22.0 is not held in memory, and is still in the durable inbox
        // And the device handles the reading 22.0 later, once
    }

    [BobcatSpec(Pending = true, Rule = "A flooded actor with a mailbox limit does not stop the other actors in its slot")]
    public void a_quiet_actor_keeps_going_beside_a_flooded_one()
    {
        // Given devices whose mailboxes hold at most 500 messages
        // And devices A and B in the same slot, and the slot's listener is paused when 1,000 messages are in flight
        // And device A is slow, and is sent 5,000 readings

        // When device B receives a reading while device A is flooded

        // Then device B handles its reading as promptly as it does when the slot is quiet
        // And the slot's listener was never paused by back pressure
        // And the readings beyond device A's limit did not count toward the slot's limit
    }

    [BobcatSpec(Pending = true, Rule = "A handover loses none of a limited actor's messages")]
    public void a_handover_with_messages_over_the_limit_loses_nothing()
    {
        // Given two nodes that share the slots between them
        // And devices whose mailboxes hold at most 3 messages, and are parked when one more arrives
        // And a device on the first node that was sent 10 numbered readings and is parked with all 10 unhandled

        // When the device's slot moves to the second node, and the device is resumed

        // Then the device has each of the 10 readings exactly once
    }

    [BobcatSpec(Pending = true, Rule = "A control message waits for the message that is running, not for the backlog")]
    public void a_stop_is_handled_ahead_of_1_000_queued_messages()
    {
        // Given a device in the middle of handling a reading
        // And 1,000 more readings are waiting in its mailbox

        // When the device is stopped through the registry

        // Then the device finishes the reading it was handling
        // And the stop is handled next, before any of the 1,000 readings
    }

    [BobcatSpec(Pending = true, Rule = "A control message waits for the message that is running, not for the backlog")]
    public void a_reminder_control_is_handled_ahead_of_1_000_queued_messages()
    {
        // Given a device with a nightly sync reminder, in the middle of handling a reading
        // And 1,000 more readings are waiting in its mailbox

        // When the device's nightly sync reminder is cancelled through the registry

        // Then the reminder is cancelled as soon as the running reading has finished, before any of the 1,000
    }

    [BobcatSpec(Pending = true, Rule = "A control message waits for the message that is running, not for the backlog")]
    public void an_ordinary_message_still_waits_its_turn()
    {
        // Given a device in the middle of handling a reading
        // And the readings 21.0 and 21.5 are waiting in its mailbox

        // When the reading 22.0 arrives for the device

        // Then the device handles 21.0, then 21.5, then 22.0
    }

    [BobcatSpec(Pending = true, Rule = "A paused actor can be stopped, and its reminders changed, without resuming it")]
    public void a_paused_actor_is_stopped()
    {
        // Given a device that is paused, with 5 readings held in its mailbox

        // When the device is stopped through the registry

        // Then the stop is handled while the device is still paused
        // And the device completes
    }

    [BobcatSpec(Pending = true, Rule = "A paused actor can be stopped, and its reminders changed, without resuming it")]
    public void a_paused_actors_reminder_is_cancelled()
    {
        // Given a device that is paused, with a nightly sync reminder

        // When the device's nightly sync reminder is cancelled through the registry

        // Then the reminder is cancelled while the device is still paused
        // And the device's held messages are still held
    }

    [BobcatSpec(Pending = true, Rule = "Passivating a paused actor still waits for it to be resumed")]
    public void a_paused_actor_is_not_passivated_until_it_is_resumed()
    {
        // Given a device that is paused and held in memory
        // And it was asked, through the registry, to be passivated

        // When the device is resumed

        // Then the device was held in memory for as long as it was paused
        // And it is passivated only after the resume
    }

    [BobcatSpec(Pending = true, Rule = "A long-running step still holds up control messages, and is cancelled out of band")]
    public void a_stop_waits_for_a_long_running_step()
    {
        // Given a backfill in the middle of a long-running step

        // When the backfill is stopped through the registry

        // Then the stop is not handled until the step is over
    }

    [BobcatSpec(Pending = true, Rule = "A long-running step still holds up control messages, and is cancelled out of band")]
    public void cancelling_a_step_does_not_wait_for_anything()
    {
        // Given a backfill in the middle of a long-running step
        // And a stop for the backfill is waiting for the step to end

        // When the step is cancelled through the registry

        // Then the step is cancelled right away
        // And the stop is handled next
    }

    [BobcatSpec(Pending = true, Rule = "When back pressure pauses a slot, the actors holding the most messages are named")]
    public void back_pressure_on_a_slot_says_which_actors_caused_it()
    {
        // Given devices with no mailbox limit, in a slot whose listener is paused when 1,000 messages are in flight
        // And device A is slow and has 990 readings waiting, and 9 other devices have 1 each

        // When one more reading arrives and back pressure pauses the slot's listener

        // Then a log entry says the slot was paused, and names device A as holding the most messages, with its count
        // And an operator can see the same through the registry
    }
}
