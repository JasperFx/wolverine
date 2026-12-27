using Bobcat;
using Bobcat.Xunit;

namespace ActorTests.Specs.Planned;

// GH-6943. Planned, not built. A failure budget per actor type: an actor that fails too often in too short a time is
// parked, which is a pause with a reason Wolverine gives, until someone resumes it. A circuit breaker for one actor,
// not a supervision tree. Ships together with the mailbox limit (GH-6942).
//
// Open question (Jeremy's): is "parked" a status of its own in the registry, or "paused" with a reason that marks it
// as parked? The specifications below only say the registry shows the actor as parked, and why.
// Open question (Jeremy's): does every failed attempt count against the budget, or only a message that ran out of
// retries (proposed)?
// Open question (Jeremy's): does a parked actor resume by itself after a delay that doubles, in the first version,
// or only when someone resumes it?
// Open question (Jeremy's): does a parked actor refuse asks (GH-6939) at once?
[BobcatFeature("Planned: a failure budget that parks a broken actor (GH-6943)")]
public class failure_budget_6943
{
    [BobcatSpec(Pending = true, Rule = "An actor that uses up its failure budget is parked")]
    public void five_dead_lettered_messages_inside_a_minute_park_the_actor()
    {
        // Given devices are parked after 5 failures within 1 minute
        // And 4 readings for one device were dead-lettered in the last 30 seconds

        // When a fifth reading for that device is dead-lettered

        // Then the device is parked
        // And the registry shows the device as parked, with the reason and the last failure
    }

    [BobcatSpec(Pending = true, Rule = "An actor that uses up its failure budget is parked")]
    public void four_dead_lettered_messages_do_not_park_the_actor()
    {
        // Given devices are parked after 5 failures within 1 minute
        // And 3 readings for one device were dead-lettered in the last 30 seconds

        // When a fourth reading for that device is dead-lettered

        // Then the device is not parked
        // And its next reading is handled as usual
    }

    [BobcatSpec(Pending = true, Rule = "An actor that uses up its failure budget is parked")]
    public void five_failures_spread_over_a_longer_time_do_not_park_the_actor()
    {
        // Given devices are parked after 5 failures within 1 minute
        // And 4 readings for one device were dead-lettered, 30 seconds apart

        // When a fifth reading for that device is dead-lettered, 30 seconds after the fourth

        // Then the device is not parked
    }

    [BobcatSpec(Pending = true, Rule = "An actor that uses up its failure budget is parked")]
    public void one_actors_failures_do_not_park_another()
    {
        // Given devices are parked after 5 failures within 1 minute
        // And device A has had 5 readings dead-lettered within a minute, and is parked

        // When device B, in the same slot, receives a reading

        // Then device B handles its reading as usual
    }

    [BobcatSpec(Pending = true, Rule = "No actor is parked unless its type has a failure budget")]
    public void without_a_budget_a_failing_actor_is_never_parked()
    {
        // Given devices have no failure budget

        // When 50 readings for one device are dead-lettered within a minute

        // Then the device is not parked
        // And each reading went where its error handling sent it
    }

    [BobcatSpec(Pending = true, Rule = "A message that is dead-lettered, a message an error policy discards, a failed load and a failed reminder each count as a failure")]
    public void a_message_discarded_by_its_error_handling_counts()
    {
        // Given devices are parked after 5 failures within 1 minute
        // And failed readings are discarded by their error handling, not dead-lettered
        // And 4 readings for one device were discarded in the last 30 seconds

        // When a fifth reading for that device is discarded

        // Then the device is parked
    }

    [BobcatSpec(Pending = true, Rule = "A message that is dead-lettered, a message an error policy discards, a failed load and a failed reminder each count as a failure")]
    public void an_actor_whose_saved_state_cannot_be_read_is_parked()
    {
        // Given devices are parked after 5 failures within 1 minute
        // And one device's saved state can no longer be read back

        // When 5 readings arrive for that device within a minute, and each fails to load it

        // Then the device is parked
        // And the registry shows the reason as its state failing to load
    }

    [BobcatSpec(Pending = true, Rule = "A message that is dead-lettered, a message an error policy discards, a failed load and a failed reminder each count as a failure")]
    public void a_failing_reminder_parks_the_actor_and_stops_being_delivered()
    {
        // Given devices are parked after 5 failures within 1 minute
        // And a device has a health check reminder whose message fails every time it is delivered

        // When the reminder's message has failed 5 times within a minute

        // Then the device is parked
        // And the reminder is not delivered again while the device is parked
    }

    [BobcatSpec(Pending = true, Rule = "The retry after a stale copy does not count as a failure")]
    public void a_stale_copy_does_not_use_up_the_budget()
    {
        // Given devices are parked after 5 failures within 1 minute
        // And 4 readings for one device were dead-lettered in the last 30 seconds
        // And something outside the device's mailbox has since changed the device

        // When a reading arrives, fails its version check, and succeeds on its one retry against a fresh load

        // Then the device is not parked
    }

    [BobcatSpec(Pending = true, Rule = "A failed ask does not count as a failure, because its caller hears about it")]
    public void a_failed_ask_does_not_use_up_the_budget()
    {
        // Given devices are parked after 5 failures within 1 minute
        // And 4 readings for one device were dead-lettered in the last 30 seconds

        // When a caller asks the device a question through its mailbox, and the handler throws

        // Then the caller is told the ask failed
        // And the device is not parked
    }

    [BobcatSpec(Pending = true, Rule = "IF DECIDED: only a message that ran out of retries counts as a failure")]
    public void an_attempt_that_will_be_retried_does_not_count()
    {
        // Given devices are parked after 5 failures within 1 minute
        // And a reading is retried up to 5 times before it is dead-lettered

        // When one reading for a device fails 5 attempts within a minute and succeeds on the sixth

        // Then the device is not parked
    }

    [BobcatSpec(Pending = true, Rule = "IF DECIDED: every failed attempt counts as a failure")]
    public void every_failed_attempt_counts()
    {
        // Given devices are parked after 5 failures within 1 minute
        // And a reading is retried up to 5 times before it is dead-lettered

        // When one reading for a device fails its fifth attempt within a minute

        // Then the device is parked
    }

    [BobcatSpec(Pending = true, Rule = "The message that used up the budget goes where its error handling sent it, and parking holds what comes after")]
    public void the_message_that_tripped_the_budget_is_dead_lettered_as_usual()
    {
        // Given devices are parked after 5 failures within 1 minute
        // And 4 readings for one device were dead-lettered in the last 30 seconds

        // When a fifth reading for that device fails every attempt

        // Then the fifth reading is in the dead letter queue, like the four before it
        // And the device is parked
    }

    [BobcatSpec(Pending = true, Rule = "The message that used up the budget goes where its error handling sent it, and parking holds what comes after")]
    public void a_parked_actor_holds_later_messages_in_order_until_it_is_resumed()
    {
        // Given a device that is parked
        // And the readings 20.5, 21.0 and 21.5 were sent to it after it was parked

        // When the device is resumed through the registry

        // Then the device handles the readings 20.5, 21.0 and 21.5, in that order
        // And the registry no longer shows the device as parked
    }

    [BobcatSpec(Pending = true, Rule = "The message that used up the budget goes where its error handling sent it, and parking holds what comes after")]
    public void a_parked_actors_reminders_wait_and_fire_once_on_resume()
    {
        // Given a device that is parked, with a health check reminder that repeats every minute
        // And 10 minutes pass while it is parked

        // When the device is resumed through the registry

        // Then the health check reminder fires once, not 10 times
    }

    [BobcatSpec(Pending = true, Rule = "A park is recorded in the registry, so it survives a handover or a restart")]
    public void the_park_survives_a_handover_to_another_node()
    {
        // Given two nodes that share the slots between them
        // And a device on the first node that is parked, with the readings 20.5 and 21.0 held

        // When the device's slot moves to the second node

        // Then the second node holds the device as parked, and handles none of its messages
        // And once the device is resumed it handles the readings 20.5 and 21.0, in that order
    }

    [BobcatSpec(Pending = true, Rule = "An operator can see which actors are parked, and why")]
    public void parked_actors_can_be_listed_with_their_reason()
    {
        // Given devices A and B are parked, and device C is not

        // When the registry is asked for the parked devices

        // Then the answer is devices A and B, each with its reason and its last failure
    }

    [BobcatSpec(Pending = true, Rule = "An operator can see which actors are parked, and why")]
    public void a_park_is_logged_and_counted()
    {
        // Given devices are parked after 5 failures within 1 minute

        // When a device is parked

        // Then a log entry names the device and carries the last failure
        // And the count of parked actors goes up by one for devices and for that reason
        // And no metric carries the id of the device
    }

    [BobcatSpec(Pending = true, Rule = "An actor type that cannot be paused cannot have a failure budget")]
    public void a_budget_on_a_type_that_cannot_be_paused_fails_at_startup()
    {
        // Given payments are a kind of actor that may not be paused
        // And payments are given a failure budget of 5 failures within 1 minute

        // When the application starts

        // Then the application refuses to start
        // And the failure names payments and says a type that cannot be paused cannot be parked
    }

    [BobcatSpec(Pending = true, Rule = "A parked actor's held messages are subject to its mailbox limit")]
    public void the_mailbox_limit_applies_to_a_parked_actor()
    {
        // Given devices whose mailboxes hold at most 3 messages, and dead-letter what arrives beyond that
        // And a device that is parked, with 3 readings held

        // When a fourth reading arrives for the parked device

        // Then the fourth reading is in the dead letter queue, with the reason that the device's mailbox was full
        // And the other devices in the slot keep handling their messages
    }

    [BobcatSpec(Pending = true, Rule = "IF DECIDED: a parked actor resumes by itself after a delay, and the delay doubles each time it is parked again")]
    public void a_parked_actor_tries_again_after_its_delay()
    {
        // Given devices are parked after 5 failures within 1 minute, and try again by themselves after 30 seconds
        // And a device that has just been parked for the first time

        // When 30 seconds pass

        // Then the device is resumed, and handles the messages it was holding
    }

    [BobcatSpec(Pending = true, Rule = "IF DECIDED: a parked actor resumes by itself after a delay, and the delay doubles each time it is parked again")]
    public void the_delay_doubles_when_the_actor_is_parked_again()
    {
        // Given devices are parked after 5 failures within 1 minute, and try again by themselves after 30 seconds
        // And a device that resumed by itself after 30 seconds, and has used up its budget again

        // When the device is parked the second time

        // Then it stays parked for 60 seconds before it tries again
    }

    [BobcatSpec(Pending = true, Rule = "IF DECIDED: a parked actor is only resumed by someone")]
    public void a_parked_actor_stays_parked_until_someone_resumes_it()
    {
        // Given a device that is parked

        // When an hour passes and nobody resumes it

        // Then the device is still parked, and still holding its messages
    }

    [BobcatSpec(Pending = true, Rule = "IF DECIDED: a parked actor refuses an ask at once")]
    public void an_ask_to_a_parked_actor_is_refused()
    {
        // Given a device that is parked
        // And a caller that will wait up to 5 seconds

        // When the caller asks the device a question through its mailbox

        // Then the caller is told at once that the ask was refused because the device is parked
    }
}
