using Bobcat;
using Bobcat.Xunit;

namespace ActorTests.Specs.Planned;

// GH-6936. Planned, not built. Actor lanes in the performance rig, so that every claim about actor performance has
// rig numbers behind it. This work only measures: it changes nothing about how actors behave, and no specification
// here states a number, only what is measured, what it is compared with and what is recorded.
[BobcatFeature("Planned: actors measured in the performance rig (GH-6936)")]
public class actor_perf_rig_lanes_6936
{
    [BobcatSpec(Pending = true, Rule = "The rig measures what keeping an actor in memory saves on each message")]
    public void the_same_work_is_measured_as_a_saga_and_as_an_actor()
    {
        // Given one class of work that the rig can run as a saga reloaded from storage on every message,
        // or as an actor kept in memory
        // And both run on a global partitioned topology with the same number of slots, from the same build
        // And the two are run in turns, one after the other, more than once

        // When the same load of messages is sent to each

        // Then the throughput of each is recorded
        // And the median, 95th percentile, 99th percentile and maximum of the transit, dwell, handler and total
        // times of each are recorded
        // And the difference per message between the saga and the actor is recorded, whichever of the two it favours
    }

    [BobcatSpec(Pending = true, Rule = "The rig measures how fast one actor can go, and where its time goes")]
    public void one_hot_actor_is_measured_at_the_publishers_full_rate()
    {
        // Given one actor
        // And a publisher that sends it messages as fast as it can

        // When the load runs

        // Then the messages per second that one actor handles are recorded
        // And the time of a message is recorded in three parts: in the handler, in the commit, and waiting in the mailbox
    }

    [BobcatSpec(Pending = true, Rule = "The rig measures how fast one actor can go, and where its time goes")]
    public void the_share_of_a_messages_time_spent_in_the_commit_is_stated()
    {
        // Given the measurements of one actor at the publisher's full rate

        // When the results are posted

        // Then the share of the time per message that is spent in the commit is stated
        // And that share is named as the figure the decision on committing several messages together waits for
    }

    [BobcatSpec(Pending = true, Rule = "The rig measures what the limit on actors running at the same time does to a slot's throughput")]
    public void many_actors_with_even_traffic_are_measured_at_each_limit()
    {
        // Given a population of 1,000 actors, and then of 10,000 actors, with traffic spread evenly over them
        // And a slot that may run 1, 10, 50 or 200 different actors at the same time

        // When the load runs for each population at each limit

        // Then the throughput per slot is recorded for each combination
        // And the results show what raising or lowering the limit does, whichever way it falls
    }

    [BobcatSpec(Pending = true, Rule = "The rig measures what a slow actor and a flooded actor cost the quiet actors in their slot")]
    public void quiet_actors_are_measured_beside_a_slow_actor_and_a_flooded_actor()
    {
        // Given a slot of quiet actors
        // And one actor in that slot whose every message is slow
        // And one actor in that slot that is sent far more messages than it can handle

        // When the load runs

        // Then the latency of the quiet actors is recorded
        // And the point at which back pressure pauses the slot's listener is recorded
    }

    [BobcatSpec(Pending = true, Rule = "The rig measures what it costs a node to take on a large population of registered actors")]
    public void a_node_starting_with_a_large_population_is_measured()
    {
        // Given 10,000, then 100,000, then 1,000,000 actors registered in one topology

        // When a node starts and takes the topology's slots

        // Then the time until each slot has loaded its actors is recorded
        // And the memory used per loaded actor is recorded
        // And the time until the first message is served is recorded
        // And the size of what a slot reads from the registry when it starts is recorded
    }

    [BobcatSpec(Pending = true, Rule = "The rig measures what a large number of reminders costs a slot")]
    public void a_slot_with_100_000_recurring_reminders_is_measured()
    {
        // Given 100,000 reminders in one slot, each repeating at an interval

        // When the slot runs under that load

        // Then the cost of looking for due reminders every second is recorded
        // And how late the reminders fire is recorded
    }

    [BobcatSpec(Pending = true, Rule = "The rig measures what a large number of reminders costs a slot")]
    public void a_slot_starting_with_every_reminder_overdue_is_measured()
    {
        // Given 100,000 reminders in one slot, every one of them already overdue

        // When the slot starts on a node

        // Then the burst of reminders that fire at the start is recorded
        // And how late they fire is recorded
    }

    [BobcatSpec(Pending = true, Rule = "The rig measures the gap in service when a slot is handed over gracefully under load")]
    public void a_graceful_handover_under_load_is_measured()
    {
        // Given two nodes, and a slot whose actors are receiving messages
        // And the first node owns the slot

        // When the first node is stopped gracefully

        // Then the time from the last message handled on the first node to the first message handled on the next
        // owner is recorded
    }

    [BobcatSpec(Pending = true, Rule = "Each measurement is repeated for every kind of actor storage and slot transport in the plan")]
    public void the_measurements_are_repeated_across_storage_and_slot_transports()
    {
        // Given actors stored in the lightweight saga table on PostgreSQL, as Marten documents, as Marten event
        // streams, and through EF Core on PostgreSQL
        // And actors stored on SQL Server, for the saga-against-actor and the one-hot-actor measurements only
        // And slots on PostgreSQL queues that are polled, on PostgreSQL queues that are notified, and on RabbitMQ queues

        // When the measurements run

        // Then each result is recorded with the storage and the slot transport it was measured on
    }

    [BobcatSpec(Pending = true, Rule = "Each measurement is repeated for a message from outside and for a message an actor sends itself")]
    public void the_measurements_are_repeated_for_both_kinds_of_sender()
    {
        // Given messages sent to an actor by a publisher outside the node
        // And messages an actor sends itself, which never leave the node that owns its slot

        // When the measurements run

        // Then each result is recorded with the kind of sender it was measured with
    }

    [BobcatSpec(Pending = true, Rule = "A comparison is only recorded when its before and after came from runs that can be compared")]
    public void a_comparison_has_its_before_case_pinned()
    {
        // Given a measurement that compares a before case with an after case

        // When the comparison is run

        // Then the before case comes from the same build, switched by a setting of the rig, or from a second
        // worktree that was built by itself
        // And the before and after runs are taken in turns
        // And every run starts from a clean database schema and clean broker queues
    }

    [BobcatSpec(Pending = true, Rule = "A result that goes against the claim is recorded like any other")]
    public void a_negative_result_is_recorded()
    {
        // Given a measurement in which the actor is no faster than the saga, or is slower

        // When the results are posted

        // Then that result is in the results table with the rest
    }

    [BobcatSpec(Pending = true, Rule = "The results are published with what they were measured on")]
    public void the_results_are_posted_with_the_machine_and_the_commit()
    {
        // Given every measurement in the plan has been run by one script

        // When the results are posted on the issue

        // Then the results table names the machine and the commit they were measured on
        // And the rig's own documentation describes each measurement and each setting
        // And the actor documentation gets sizing guidance from the measurements of many actors and of large populations
    }
}
