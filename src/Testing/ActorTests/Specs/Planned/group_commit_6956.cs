using Bobcat;
using Bobcat.Xunit;

namespace ActorTests.Specs.Planned;

// GH-6956. GATED, not built: nothing starts until the perf rig (GH-6936) has numbers that say the commit is the
// cost worth attacking, and Jeremy has signed off the design. The idea: when an actor has several messages waiting,
// handle a batch of them against the copy in memory and commit once. "Saved on every message" becomes "saved before
// any message's effects are visible". These specs state the intended behaviour and its safety properties only.
//
// Open question (Jeremy's): is one hot actor a case we want to be good at, or one where the docs keep sending people
// to an actor framework? That decision comes before any number.
// Open question (Jeremy's): how many messages one commit may cover: the 16 an actor already handles in a row before
// it gives its turn back, or a setting of its own. The specs below use batches of 3 or fewer, inside either answer.
// Open question (Jeremy's): should a read of an actor wait for the batch to commit, or accept being a batch behind?
// Not specified.
[BobcatFeature("Gated: one commit for a batch of an actor's waiting messages (GH-6956)")]
public class group_commit_6956
{
    [BobcatSpec(Pending = true, Rule = "An actor type that has opted in handles the messages already waiting for one actor in order, and commits once for all of them")]
    public void three_waiting_readings_are_saved_by_one_commit()
    {
        // Given device actors have opted in to one commit for a batch
        // And readings of 20.5, 21.0 and 21.5 are waiting in device A's mailbox

        // When device A's turn comes

        // Then the three readings are handled one at a time, in the order they were sent
        // And device A's state is saved once, with readings 20.5, 21.0 and 21.5
        // And all three readings are marked as handled by that same commit
    }

    [BobcatSpec(Pending = true, Rule = "An actor type that has opted in handles the messages already waiting for one actor in order, and commits once for all of them")]
    public void the_reminder_changes_of_the_batch_commit_with_it()
    {
        // Given device actors have opted in to one commit for a batch
        // And each reading pushes device A's "went quiet" check back to 15 minutes after it
        // And readings of 20.5 and 21.0 are waiting in device A's mailbox

        // When device A's turn comes

        // Then the readings and the "went quiet" reminder are stored by one commit
        // And the reminder is due 15 minutes after the second reading
    }

    [BobcatSpec(Pending = true, Rule = "An actor type that has not opted in commits once for every message, as it always did")]
    public void without_the_opt_in_every_message_is_its_own_commit()
    {
        // Given device actors have not opted in to one commit for a batch
        // And readings of 20.5, 21.0 and 21.5 are waiting in device A's mailbox

        // When device A's turn comes

        // Then device A's state is saved three times, once after each reading
    }

    [BobcatSpec(Pending = true, Rule = "Only messages that are already waiting are batched. Nothing waits for a batch to fill")]
    public void a_single_waiting_message_is_handled_and_committed_at_once()
    {
        // Given device actors have opted in to one commit for a batch
        // And a single reading of 20.5 is waiting in device A's mailbox

        // When device A's turn comes

        // Then the reading is handled and committed straight away, without waiting for another message
        // And device A's saved readings are 20.5
    }

    [BobcatSpec(Pending = true, Rule = "Only messages that are already waiting are batched. Nothing waits for a batch to fill")]
    public void a_message_that_arrives_after_the_batch_began_is_not_waited_for()
    {
        // Given device actors have opted in to one commit for a batch
        // And readings of 20.5 and 21.0 are waiting in device A's mailbox

        // When device A's turn comes, and no other reading has arrived by the time those two are handled

        // Then the two readings are committed at once
        // And a reading of 21.5 that arrives afterwards is committed by a later commit
    }

    [BobcatSpec(Pending = true, Rule = "No message of a batch is acknowledged, no outgoing message leaves and no reply is sent before the batch has committed")]
    public void nothing_is_visible_while_the_batch_is_still_uncommitted()
    {
        // Given device actors have opted in to one commit for a batch
        // And each reading makes device A publish an alert
        // And readings of 20.5, 21.0 and 21.5 are waiting in device A's mailbox

        // When device A has handled all three readings, and the commit has not yet finished

        // Then none of the three readings is marked as handled
        // And none of the three alerts has been sent
    }

    [BobcatSpec(Pending = true, Rule = "No message of a batch is acknowledged, no outgoing message leaves and no reply is sent before the batch has committed")]
    public void outgoing_messages_leave_once_the_batch_has_committed()
    {
        // Given device actors have opted in to one commit for a batch
        // And each reading makes device A publish an alert
        // And readings of 20.5, 21.0 and 21.5 are waiting in device A's mailbox

        // When device A's turn comes, and the batch commits

        // Then the three alerts are sent, in the order of their readings
    }

    [BobcatSpec(Pending = true, Rule = "No message of a batch is acknowledged, no outgoing message leaves and no reply is sent before the batch has committed")]
    public void a_crash_before_the_commit_loses_nothing_and_sends_nothing()
    {
        // Given device actors have opted in to one commit for a batch
        // And each reading makes device A publish an alert
        // And readings of 20.5, 21.0 and 21.5 are waiting in device A's mailbox

        // When the node is killed after device A handled all three readings and before the commit

        // Then no alert was sent
        // And the slot's next owner handles the three readings again, in order
        // And device A's saved readings are 20.5, 21.0 and 21.5, each once
    }

    [BobcatSpec(Pending = true, Rule = "When anything in a batch fails, nothing of the batch is saved, and its messages are handled again one at a time")]
    public void a_bad_message_is_found_by_replaying_the_batch_one_at_a_time()
    {
        // Given device actors have opted in to one commit for a batch
        // And readings of 20.5, a reading that always fails, and 21.5 are waiting in device A's mailbox, in that order

        // When device A's turn comes

        // Then the batch is rolled back, and device A's copy in memory is thrown away
        // And the three messages are handled again one at a time, each with its own commit
        // And device A's saved readings are 20.5 and 21.5
        // And the failing reading alone goes through the application's error handling
    }

    [BobcatSpec(Pending = true, Rule = "When anything in a batch fails, nothing of the batch is saved, and its messages are handled again one at a time")]
    public void a_batch_is_never_dead_lettered_as_a_batch()
    {
        // Given device actors have opted in to one commit for a batch
        // And a failing message is moved to the dead letter queue
        // And readings of 20.5, a reading that always fails, and 21.5 are waiting in device A's mailbox

        // When device A's turn comes

        // Then the dead letter queue holds the failing reading and nothing else
    }

    [BobcatSpec(Pending = true, Rule = "The version check is still the fence for a batch")]
    public void a_batch_from_a_stale_copy_is_refused_and_replayed()
    {
        // Given device actors have opted in to one commit for a batch
        // And device A is held in memory with readings of 20.5
        // And something outside device A's mailbox has saved a reading of 21.0 to device A
        // And readings of 21.5 and 22.0 are waiting in device A's mailbox

        // When device A's turn comes

        // Then the batch's commit fails the version check, and nothing of it is saved
        // And the stale copy is thrown away, and the two readings are handled again against a fresh load
        // And device A's saved readings are 20.5, 21.0, 21.5 and 22.0
    }

    [BobcatSpec(Pending = true, Rule = "A long-running step, an ask and a control message are never batched with other messages")]
    public void a_step_of_long_running_work_commits_alone()
    {
        // Given file import actors have opted in to one commit for a batch
        // And a progress note, the next step of the import, and another progress note are waiting in import 7's mailbox

        // When import 7's turn comes

        // Then the step is committed alone, in a commit that holds no other message
    }

    [BobcatSpec(Pending = true, Rule = "A long-running step, an ask and a control message are never batched with other messages")]
    public void a_stop_from_the_registry_commits_alone()
    {
        // Given device actors have opted in to one commit for a batch
        // And a reading of 20.5, a stop from the registry, and a reading of 21.0 are waiting in device A's mailbox

        // When device A's turn comes

        // Then the stop is committed alone, in a commit that holds no other message
        // And the reading of 20.5 is handled before the stop
    }

    [BobcatSpec(Pending = true, Rule = "A long-running step, an ask and a control message are never batched with other messages")]
    public void a_request_that_waits_for_the_actors_answer_commits_alone()
    {
        // Given device actors have opted in to one commit for a batch
        // And a reading of 20.5, a request for device A's average that a caller is waiting on, and a reading of 21.0 are waiting

        // When device A's turn comes

        // Then the request is committed alone, in a commit that holds no other message
        // And the caller gets its answer only after that commit
    }

    [BobcatSpec(Pending = true, Rule = "An event-sourced actor appends all the events of a batch in one commit, against the version it holds in memory")]
    public void the_events_of_a_batch_are_appended_together()
    {
        // Given event-sourced device actors have opted in to one commit for a batch
        // And device A's stream is at version 4, and device A is held in memory at version 4
        // And readings of 20.5, 21.0 and 21.5 are waiting in device A's mailbox, each recorded as one event

        // When device A's turn comes

        // Then three events are appended to device A's stream by one commit, expecting version 4
        // And device A's stream is at version 7
    }
}
