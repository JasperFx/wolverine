using Bobcat;
using Bobcat.Xunit;

namespace ActorTests.Specs.Planned;

// GH-6938. Planned, not built. The actor specifications that already run on PostgreSQL, SQL Server and RabbitMQ slots
// are to run on the seven slot transports that have none today. This work adds coverage, not behaviour: each
// specification below is a behaviour every one of those transports must show, and whatever a transport fails is
// fixed or filed with that transport's work.
[BobcatFeature("Planned: the actor specifications on the seven untested slot transports (GH-6938)")]
public class slot_transport_coverage_6938
{
    [BobcatSpec(Pending = true, Rule = "On every slot transport, an actor handles its own messages one at a time, in order, on the node that owns its slot")]
    public void readings_are_handled_in_order_on_every_slot_transport()
    {
        // Given actors whose slots are on Kafka topics, Amazon SQS queues, Azure Service Bus queues, NATS subjects,
        // Pulsar topics, Redis streams or GCP Pub/Sub topics
        // And a registered device

        // When the readings 20.5, 21.0 and 21.5 are sent to the device, one after another

        // Then the device has the readings 20.5, 21.0 and 21.5, in that order
        // And the device is held in memory on the node that owns its slot
    }

    [BobcatSpec(Pending = true, Rule = "On every slot transport, a slow actor never holds up another actor in its slot")]
    public void a_slow_device_does_not_hold_up_its_neighbour_on_every_slot_transport()
    {
        // Given actors whose slots are on Kafka topics, Amazon SQS queues, Azure Service Bus queues, NATS subjects,
        // Pulsar topics, Redis streams or GCP Pub/Sub topics
        // And devices A and B in the same slot
        // And device A is in the middle of a slow message

        // When device B receives a reading

        // Then device B has handled its reading before device A finishes
    }

    [BobcatSpec(Pending = true, Rule = "On every slot transport, the registry starts, finds, stops and passivates actors")]
    public void the_registry_controls_an_actor_on_every_slot_transport()
    {
        // Given actors whose slots are on Kafka topics, Amazon SQS queues, Azure Service Bus queues, NATS subjects,
        // Pulsar topics, Redis streams or GCP Pub/Sub topics
        // And a device that was started through the registry and is registered as active

        // When the device is stopped through the registry

        // Then the stop is accepted
        // And the device handles the messages already in its mailbox, and then completes
        // And the device is no longer held in memory
    }

    [BobcatSpec(Pending = true, Rule = "On every slot transport, a reminder fires on the node that owns the actor")]
    public void a_reminder_fires_on_every_slot_transport()
    {
        // Given actors whose slots are on Kafka topics, Amazon SQS queues, Azure Service Bus queues, NATS subjects,
        // Pulsar topics, Redis streams or GCP Pub/Sub topics
        // And a device with a reminder that it went quiet, due in 15 minutes

        // When 15 minutes pass with no reading

        // Then the device handles its reminder once, in its own mailbox
        // And the device is marked offline
    }

    [BobcatSpec(Pending = true, Rule = "On every slot transport, a slot whose owner goes away is taken over by another node")]
    public void a_slot_fails_over_on_every_slot_transport()
    {
        // Given actors whose slots are on Kafka topics, Amazon SQS queues, Azure Service Bus queues, NATS subjects,
        // Pulsar topics, Redis streams or GCP Pub/Sub topics
        // And two nodes that share the slots between them
        // And a device with the reading 20.5 whose slot the first node owns

        // When the first node stops, and the reading 21.0 is sent to the device

        // Then the second node owns the device's slot
        // And the device has the readings 20.5 and 21.0, in that order
    }

    [BobcatSpec(Pending = true, Rule = "On every slot transport, a handover under load applies every message exactly once to the actor's state")]
    public void a_handover_under_load_loses_and_repeats_nothing_on_every_slot_transport()
    {
        // Given actors whose slots are on Kafka topics, Amazon SQS queues, Azure Service Bus queues, NATS subjects,
        // Pulsar topics, Redis streams or GCP Pub/Sub topics
        // And two nodes that share the slots between them
        // And devices that are each being sent 100 numbered readings

        // When the slots are handed from one node to the other while the readings are arriving

        // Then every device has each of its 100 readings exactly once
    }

    [BobcatSpec(Pending = true, Rule = "On every slot transport, a completed actor's registry row is kept for as long as its type says")]
    public void a_completed_actors_row_is_kept_on_every_slot_transport()
    {
        // Given actors whose slots are on Kafka topics, Amazon SQS queues, Azure Service Bus queues, NATS subjects,
        // Pulsar topics, Redis streams or GCP Pub/Sub topics
        // And imports keep their completed runs for 30 days

        // When an import completes

        // Then the import is still in the registry, as completed
        // And its slot removes the row once the 30 days have passed
    }

    [BobcatSpec(Pending = true, Rule = "On every slot transport, a long-running step reports progress and can be cancelled from outside the mailbox")]
    public void a_long_step_reports_and_is_cancelled_on_every_slot_transport()
    {
        // Given actors whose slots are on Kafka topics, Amazon SQS queues, Azure Service Bus queues, NATS subjects,
        // Pulsar topics, Redis streams or GCP Pub/Sub topics
        // And a backfill running a step of 10 pages that has reported page 3

        // When the step is cancelled through the registry

        // Then the step stops and is reported as cancelled
        // And the last progress reported for it is page 3 of 10
    }

    [BobcatSpec(Pending = true, Rule = "On every slot transport, a paused actor holds its messages in order until it is resumed")]
    public void a_paused_actor_holds_its_messages_on_every_slot_transport()
    {
        // Given actors whose slots are on Kafka topics, Amazon SQS queues, Azure Service Bus queues, NATS subjects,
        // Pulsar topics, Redis streams or GCP Pub/Sub topics
        // And a device that is paused
        // And the readings 20.5 and 21.0 were sent to it while it was paused

        // When the device is resumed

        // Then the device has the readings 20.5 and 21.0, in that order
    }

    [BobcatSpec(Pending = true, Rule = "For each slot transport, it is written down what keeps a second reader off a slot")]
    public void what_keeps_a_second_reader_off_a_slot_is_recorded_per_transport()
    {
        // Given a slot on Kafka topics, Amazon SQS queues, Azure Service Bus queues, NATS subjects, Pulsar topics,
        // Redis streams or GCP Pub/Sub topics
        // And two nodes that both believe they own that slot

        // When the transport's coverage is finished

        // Then it is recorded how that transport keeps the second node from reading the slot, and whether
        // Wolverine uses it
        // And the actor documentation has a table of the tested slot transports with that answer for each
    }

    [BobcatSpec(Pending = true, Rule = "Each slot transport's actor specifications run as a gate of their own")]
    public void each_transport_runs_with_only_its_own_services()
    {
        // Given the actor specifications for slots on Kafka topics, Amazon SQS queues, Azure Service Bus queues,
        // NATS subjects, Pulsar topics, Redis streams and GCP Pub/Sub topics

        // When the gate for one of those transports runs

        // Then only that transport's actor specifications run
        // And the gate needs only that transport's own service and PostgreSQL
        // And those specifications are not added to the gate that runs the actor specifications today
    }

    [BobcatSpec(Pending = true, Rule = "Each slot transport's actor specifications run as a gate of their own")]
    public void azure_service_bus_stays_opt_in_on_a_developers_machine()
    {
        // Given the actor specifications for slots on Azure Service Bus queues

        // When every gate is run on a developer's machine without asking for Azure Service Bus

        // Then the Azure Service Bus actor specifications are skipped
    }

    [BobcatSpec(Pending = true, Rule = "An actor topology has to be durable on every slot transport")]
    public void a_topology_that_is_not_durable_is_refused_on_every_slot_transport()
    {
        // Given actors whose slots are on Kafka topics, Amazon SQS queues, Azure Service Bus queues, NATS subjects,
        // Pulsar topics, Redis streams or GCP Pub/Sub topics
        // And the slots are set up to process in parallel and acknowledge to the broker directly

        // When the application starts

        // Then the application refuses to start, and says the actor topology must be durable
    }

    [BobcatSpec(Pending = true, Rule = "On Kafka, every slot is a topic of its own")]
    public void each_kafka_slot_is_its_own_topic()
    {
        // Given actors on 4 slots on Kafka

        // When the application starts

        // Then there are 4 topics, one for each slot
        // And each topic is read by the one node that owns its slot
    }
}
