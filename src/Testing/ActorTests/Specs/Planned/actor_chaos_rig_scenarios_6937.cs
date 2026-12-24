using Bobcat;
using Bobcat.Xunit;

namespace ActorTests.Specs.Planned;

// GH-6937. Planned, not built. An actor workload in the durability chaos rig: nodes that own actor slots are killed,
// stopped, paused and starved, and a ledger is checked for lost, duplicated and stuck work. This work changes no
// behaviour. Each scenario runs for slots on PostgreSQL queues and for slots on RabbitMQ queues. The time a slot is
// without an owner is measured and recorded, never asserted.
[BobcatFeature("Planned: actor scenarios in the durability chaos rig (GH-6937)")]
public class actor_chaos_rig_scenarios_6937
{
    [BobcatSpec(Pending = true, Rule = "An actor's messages are applied exactly once to its state when its owner is killed")]
    public void the_owner_is_killed_under_load()
    {
        // Given a cluster of workers that share the actor slots between them, on PostgreSQL slot queues and
        // again on RabbitMQ slot queues
        // And a population of document actors and event-sourced actors, each receiving numbered messages from a producer
        // And every handler writes a ledger row in the actor's own transaction

        // When the worker that owns a slot is killed outright while its actors are handling messages

        // Then no numbered message is missing from the ledger
        // And no numbered message is in the ledger twice
        // And each actor's own count and hash of what it applied agree with the ledger
        // And no actor is left with unhandled messages once the cluster has settled
        // And the time the slot was without an owner is recorded
    }

    [BobcatSpec(Pending = true, Rule = "An actor's messages are applied exactly once to its state when its owner is stopped with a handler still running")]
    public void the_owner_is_stopped_with_a_handler_running_past_the_drain()
    {
        // Given a cluster of workers that share the actor slots between them, on PostgreSQL slot queues and
        // again on RabbitMQ slot queues
        // And an actor whose handler is still running when the drain gives up waiting for it

        // When the worker that owns the actor's slot is asked to stop

        // Then no numbered message is missing from the ledger, and none is there twice
        // And each actor's own count and hash of what it applied agree with the ledger
        // And no actor is left with unhandled messages once the cluster has settled
        // And the time the slot was without an owner is recorded
    }

    [BobcatSpec(Pending = true, Rule = "With the fence off, a paused owner that wakes up cannot corrupt an actor's state, and the overlap is reported")]
    public void the_owner_is_paused_past_the_stale_node_timeout_with_the_fence_off()
    {
        // Given a cluster of workers that share the actor slots between them, on PostgreSQL slot queues
        // And the fence on the slot queues is off
        // And every handler records its actor, its node, and when it started and ended

        // When the worker that owns a slot is frozen for longer than the stale node timeout, and then woken up

        // Then each actor's own count and hash of what it applied agree with the ledger
        // And the handler runs of one actor that overlapped on two nodes are counted and reported
        // And the time the slot was without an owner is recorded
    }

    [BobcatSpec(Pending = true, Rule = "With the fence on, an actor never runs on two nodes at once, even when its owner is paused and wakes up")]
    public void the_owner_is_paused_past_the_stale_node_timeout_with_the_fence_on()
    {
        // Given a cluster of workers that share the actor slots between them, on PostgreSQL slot queues
        // And the fence on the slot queues is on
        // And every handler records its actor, its node, and when it started and ended

        // When the worker that owns a slot is frozen for longer than the stale node timeout, and then woken up

        // Then no two handler runs of one actor overlap on two nodes
        // And no numbered message is missing from the ledger, and none is there twice
        // And each actor's own count and hash of what it applied agree with the ledger
        // And the time the slot was without an owner is recorded
    }

    [BobcatSpec(Pending = true, Rule = "Nothing is lost, duplicated or stuck when the database goes away and comes back")]
    public void the_database_goes_down_under_load()
    {
        // Given a cluster of workers that share the actor slots between them, on PostgreSQL slot queues and
        // again on RabbitMQ slot queues
        // And a population of actors receiving numbered messages

        // When the database is taken down and brought back

        // Then no numbered message is missing from the ledger, and none is there twice
        // And each actor's own count and hash of what it applied agree with the ledger
        // And no actor is left with unhandled messages once the cluster has settled
    }

    [BobcatSpec(Pending = true, Rule = "Nothing is lost, duplicated or stuck when the broker goes away and comes back")]
    public void the_broker_goes_down_under_load()
    {
        // Given a cluster of workers that share the actor slots between them, on RabbitMQ slot queues
        // And a population of actors receiving numbered messages

        // When the broker is taken down and brought back

        // Then no numbered message is missing from the ledger, and none is there twice
        // And each actor's own count and hash of what it applied agree with the ledger
        // And no actor is left with unhandled messages once the cluster has settled
    }

    [BobcatSpec(Pending = true, Rule = "Nothing is lost, duplicated or stuck when one worker is cut off from the database")]
    public void the_network_between_one_worker_and_the_database_is_cut()
    {
        // Given a cluster of workers that share the actor slots between them, on PostgreSQL slot queues and
        // again on RabbitMQ slot queues
        // And a population of actors receiving numbered messages

        // When the network between one worker and the database is cut, and later restored

        // Then no numbered message is missing from the ledger, and none is there twice
        // And each actor's own count and hash of what it applied agree with the ledger
        // And the handler runs of one actor that overlapped on two nodes are counted and reported
        // And no actor is left with unhandled messages once the cluster has settled
        // And the time each slot was without an owner is recorded
    }

    [BobcatSpec(Pending = true, Rule = "Nothing is lost, duplicated or stuck when a larger cluster is restarted one worker at a time")]
    public void three_and_five_workers_are_restarted_in_turn()
    {
        // Given a cluster of 3 workers, and then of 5 workers, that share the actor slots between them, on
        // PostgreSQL slot queues and again on RabbitMQ slot queues
        // And a population of actors receiving numbered messages

        // When every worker is restarted, one after another, while the load runs

        // Then no numbered message is missing from the ledger, and none is there twice
        // And each actor's own count and hash of what it applied agree with the ledger
        // And no actor is left with unhandled messages once the cluster has settled
        // And the time each slot was without an owner is recorded
    }

    [BobcatSpec(Pending = true, Rule = "Stepped work stays in order across a fault")]
    public void a_stepped_actor_never_records_a_step_before_the_one_ahead_of_it()
    {
        // Given a stepped actor that sends itself its next step and keeps its cursor in its state
        // And it is part of the way through its steps

        // When the worker that owns its slot is killed

        // Then the ledger never has step 5 recorded before step 4, or any step before the one ahead of it
        // And every step is in the ledger exactly once
    }

    [BobcatSpec(Pending = true, Rule = "A one-time reminder fires exactly once across a fault")]
    public void a_one_time_reminder_is_not_lost_and_does_not_fire_twice()
    {
        // Given an actor with a one-time reminder that is about to come due

        // When the worker that owns its slot is killed

        // Then the ledger has exactly one row for that reminder
    }

    [BobcatSpec(Pending = true, Rule = "A recurring reminder keeps firing while a node is up, and stops when its actor completes")]
    public void an_interval_reminder_fires_in_every_window_a_node_was_up()
    {
        // Given an actor with a reminder that repeats at an interval
        // And the actor completes part of the way through the run

        // When workers are killed and restarted while the reminder repeats

        // Then the ledger has at least one row for the reminder in every interval during which a node was up
        // And the ledger has no row for the reminder from after the actor completed
    }

    [BobcatSpec(Pending = true, Rule = "A long-running step killed in the middle resumes on the next owner from its own checkpoints")]
    public void a_long_step_resumes_from_its_last_checkpoint()
    {
        // Given an actor running a long step that keeps its checkpoints outside the actor's state
        // And the step has passed checkpoint 3 of 10

        // When the worker running the step is killed

        // Then the step's checkpoints show that it resumed on the next owner
        // And none of the work before checkpoint 3 is done a second time
        // And the step runs to checkpoint 10
    }

    [BobcatSpec(Pending = true, Rule = "A message one actor sends another is applied exactly once across a fault")]
    public void messages_between_actors_survive_a_fault()
    {
        // Given actors that send numbered messages to other actors as part of handling their own

        // When the worker that owns the sending actor's slot is killed

        // Then every message sent between actors is in the ledger exactly once
    }

    [BobcatSpec(Pending = true, Rule = "The time a slot is without an owner is measured for each kind of fault")]
    public void the_time_without_an_owner_is_recorded_per_fault()
    {
        // Given every scenario has run

        // When the results are reported

        // Then for each kind of fault, the time from the last message handled on the old owner to the first on
        // the new owner is reported as a distribution
        // And those measured times are posted on the issue and go into the actor documentation
    }

    [BobcatSpec(Pending = true, Rule = "A run is clean only when messages were sent and every check is at zero")]
    public void a_run_that_sent_nothing_is_not_clean()
    {
        // Given a run in which the producer sent no messages

        // When the run is judged

        // Then the run is not clean, even though every check is at zero
    }

    [BobcatSpec(Pending = true, Rule = "Every run that is not clean gets an issue of its own with a deterministic test")]
    public void a_run_that_is_not_clean_is_filed()
    {
        // Given a run in which 1 numbered message is in the ledger twice

        // When the run is judged

        // Then the run is not clean
        // And an issue is filed for it, with a deterministic test that shows the same fault
    }
}
