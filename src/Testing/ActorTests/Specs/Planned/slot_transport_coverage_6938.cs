using Bobcat;
using Bobcat.Xunit;

namespace ActorTests.Specs.Planned;

// GH-6938. Planned, not built. The actor specifications that already run on PostgreSQL, SQL Server and RabbitMQ slots
// are to run on the seven slot transports that have none today. This work adds coverage, not behaviour: each
// specification below is a behaviour every one of those transports must show, and whatever a transport fails is
// fixed or filed with that transport's work.
//
// Done for Kafka, Amazon SQS, NATS, Redis, Pulsar and GCP Pub/Sub (not Azure Service Bus):
//   - In order, and a reminder: "Actors on Kafka topics" and its five twins (actors_on_every_slot_transport.cs).
//   - A slow actor and its neighbour, the registry, failover, handover under load, completed rows, a long step, and
//     pausing: the backend tests that run on RabbitMQ slots now run on each of the six (slot_transports_6938.cs),
//     which the issue names as the proof on every backend. CHANGED on Redis: a node that stops in the middle of a
//     stepped run finishes the whole run before its slot moves, so the failover test is skipped there (GH-6986).
//   - Each transport's gate: CIActorsKafka, CIActorsAmazonSqs, CIActorsNats, CIActorsRedis, CIActorsPulsar and
//     CIActorsPubsub, each starting only its broker, PostgreSQL and SQL Server (ActorTests' one-run guard), and run
//     together as the CIActorSlotTransports job. CIActors leaves them out. Locally they run in ActorTests' unit.
//
// Still Pending below: Azure Service Bus, what keeps a second reader off a slot per transport (not verified for the
// six), the refusal of a non-durable topology per transport, and one Kafka topic per slot (not asserted yet).
[BobcatFeature("Planned: the actor specifications on the seven untested slot transports (GH-6938)")]
public class slot_transport_coverage_6938
{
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
