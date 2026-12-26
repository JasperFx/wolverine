using ActorTests.Backends;

namespace ActorTests;

// GH-6938. The specifications that run on RabbitMQ slots, on the six other broker slot transports. Each class carries
// the trait of its transport (ActorBackends), so CIActors leaves them out and each CIActors<Transport> target runs
// only its own, with only its own broker and PostgreSQL. Azure Service Bus is in azure_service_bus_slots_6938.cs

// ---- Kafka ----
[Trait(ActorBackends.Trait, ActorBackends.Kafka)]
public class actor_slots_and_mailboxes_6255_on_kafka : actor_slots_and_mailboxes_6255<KafkaActors>;

[Trait(ActorBackends.Trait, ActorBackends.Kafka)]
public class actor_registry_and_lifecycle_6256_on_kafka : actor_registry_and_lifecycle_6256<KafkaActors>;

[Trait(ActorBackends.Trait, ActorBackends.Kafka)]
public class actor_reminders_6257_on_kafka : actor_reminders_6257<KafkaActors>;

[Trait(ActorBackends.Trait, ActorBackends.Kafka)]
public class actor_slot_failover_balanced_6260_on_kafka : actor_slot_failover_balanced_6260<KafkaActors>;

[Trait(ActorBackends.Trait, ActorBackends.Kafka)]
public class actor_slot_handover_chaos_6260_on_kafka : actor_slot_handover_chaos_6260<KafkaActors>;

[Trait(ActorBackends.Trait, ActorBackends.Kafka)]
public class completed_actor_retention_5632_on_kafka : completed_actor_retention_5632<KafkaActors>;

[Trait(ActorBackends.Trait, ActorBackends.Kafka)]
public class long_running_actors_6259_on_kafka : long_running_actors_6259<KafkaActors>;

[Trait(ActorBackends.Trait, ActorBackends.Kafka)]
public class pause_and_resume_actors_6339_on_kafka : pause_and_resume_actors_6339<KafkaActors>;


// ---- AmazonSqs ----
[Trait(ActorBackends.Trait, ActorBackends.AmazonSqs)]
public class actor_slots_and_mailboxes_6255_on_sqs : actor_slots_and_mailboxes_6255<AmazonSqsActors>;

[Trait(ActorBackends.Trait, ActorBackends.AmazonSqs)]
public class actor_registry_and_lifecycle_6256_on_sqs : actor_registry_and_lifecycle_6256<AmazonSqsActors>;

[Trait(ActorBackends.Trait, ActorBackends.AmazonSqs)]
public class actor_reminders_6257_on_sqs : actor_reminders_6257<AmazonSqsActors>;

[Trait(ActorBackends.Trait, ActorBackends.AmazonSqs)]
public class actor_slot_failover_balanced_6260_on_sqs : actor_slot_failover_balanced_6260<AmazonSqsActors>;

[Trait(ActorBackends.Trait, ActorBackends.AmazonSqs)]
public class actor_slot_handover_chaos_6260_on_sqs : actor_slot_handover_chaos_6260<AmazonSqsActors>;

[Trait(ActorBackends.Trait, ActorBackends.AmazonSqs)]
public class completed_actor_retention_5632_on_sqs : completed_actor_retention_5632<AmazonSqsActors>;

[Trait(ActorBackends.Trait, ActorBackends.AmazonSqs)]
public class long_running_actors_6259_on_sqs : long_running_actors_6259<AmazonSqsActors>;

[Trait(ActorBackends.Trait, ActorBackends.AmazonSqs)]
public class pause_and_resume_actors_6339_on_sqs : pause_and_resume_actors_6339<AmazonSqsActors>;


// ---- Nats ----
[Trait(ActorBackends.Trait, ActorBackends.Nats)]
public class actor_slots_and_mailboxes_6255_on_nats : actor_slots_and_mailboxes_6255<NatsActors>;

[Trait(ActorBackends.Trait, ActorBackends.Nats)]
public class actor_registry_and_lifecycle_6256_on_nats : actor_registry_and_lifecycle_6256<NatsActors>;

[Trait(ActorBackends.Trait, ActorBackends.Nats)]
public class actor_reminders_6257_on_nats : actor_reminders_6257<NatsActors>;

[Trait(ActorBackends.Trait, ActorBackends.Nats)]
public class actor_slot_failover_balanced_6260_on_nats : actor_slot_failover_balanced_6260<NatsActors>;

[Trait(ActorBackends.Trait, ActorBackends.Nats)]
public class actor_slot_handover_chaos_6260_on_nats : actor_slot_handover_chaos_6260<NatsActors>;

[Trait(ActorBackends.Trait, ActorBackends.Nats)]
public class completed_actor_retention_5632_on_nats : completed_actor_retention_5632<NatsActors>;

[Trait(ActorBackends.Trait, ActorBackends.Nats)]
public class long_running_actors_6259_on_nats : long_running_actors_6259<NatsActors>;

[Trait(ActorBackends.Trait, ActorBackends.Nats)]
public class pause_and_resume_actors_6339_on_nats : pause_and_resume_actors_6339<NatsActors>;


// ---- Redis ----
[Trait(ActorBackends.Trait, ActorBackends.Redis)]
public class actor_slots_and_mailboxes_6255_on_redis : actor_slots_and_mailboxes_6255<RedisActors>;

[Trait(ActorBackends.Trait, ActorBackends.Redis)]
public class actor_registry_and_lifecycle_6256_on_redis : actor_registry_and_lifecycle_6256<RedisActors>;

[Trait(ActorBackends.Trait, ActorBackends.Redis)]
public class actor_reminders_6257_on_redis : actor_reminders_6257<RedisActors>;

[Trait(ActorBackends.Trait, ActorBackends.Redis)]
public class actor_slot_failover_balanced_6260_on_redis : actor_slot_failover_balanced_6260<RedisActors>;

[Trait(ActorBackends.Trait, ActorBackends.Redis)]
public class actor_slot_handover_chaos_6260_on_redis : actor_slot_handover_chaos_6260<RedisActors>;

[Trait(ActorBackends.Trait, ActorBackends.Redis)]
public class completed_actor_retention_5632_on_redis : completed_actor_retention_5632<RedisActors>;

[Trait(ActorBackends.Trait, ActorBackends.Redis)]
public class long_running_actors_6259_on_redis : long_running_actors_6259<RedisActors>;

[Trait(ActorBackends.Trait, ActorBackends.Redis)]
public class pause_and_resume_actors_6339_on_redis : pause_and_resume_actors_6339<RedisActors>;


// ---- Pulsar ----
[Trait(ActorBackends.Trait, ActorBackends.Pulsar)]
public class actor_slots_and_mailboxes_6255_on_pulsar : actor_slots_and_mailboxes_6255<PulsarActors>;

[Trait(ActorBackends.Trait, ActorBackends.Pulsar)]
public class actor_registry_and_lifecycle_6256_on_pulsar : actor_registry_and_lifecycle_6256<PulsarActors>;

[Trait(ActorBackends.Trait, ActorBackends.Pulsar)]
public class actor_reminders_6257_on_pulsar : actor_reminders_6257<PulsarActors>;

[Trait(ActorBackends.Trait, ActorBackends.Pulsar)]
public class actor_slot_failover_balanced_6260_on_pulsar : actor_slot_failover_balanced_6260<PulsarActors>;

[Trait(ActorBackends.Trait, ActorBackends.Pulsar)]
public class actor_slot_handover_chaos_6260_on_pulsar : actor_slot_handover_chaos_6260<PulsarActors>;

[Trait(ActorBackends.Trait, ActorBackends.Pulsar)]
public class completed_actor_retention_5632_on_pulsar : completed_actor_retention_5632<PulsarActors>;

[Trait(ActorBackends.Trait, ActorBackends.Pulsar)]
public class long_running_actors_6259_on_pulsar : long_running_actors_6259<PulsarActors>;

[Trait(ActorBackends.Trait, ActorBackends.Pulsar)]
public class pause_and_resume_actors_6339_on_pulsar : pause_and_resume_actors_6339<PulsarActors>;


// ---- Pubsub ----
[Trait(ActorBackends.Trait, ActorBackends.Pubsub)]
public class actor_slots_and_mailboxes_6255_on_pubsub : actor_slots_and_mailboxes_6255<PubsubActors>;

[Trait(ActorBackends.Trait, ActorBackends.Pubsub)]
public class actor_registry_and_lifecycle_6256_on_pubsub : actor_registry_and_lifecycle_6256<PubsubActors>;

[Trait(ActorBackends.Trait, ActorBackends.Pubsub)]
public class actor_reminders_6257_on_pubsub : actor_reminders_6257<PubsubActors>;

[Trait(ActorBackends.Trait, ActorBackends.Pubsub)]
public class actor_slot_failover_balanced_6260_on_pubsub : actor_slot_failover_balanced_6260<PubsubActors>;

[Trait(ActorBackends.Trait, ActorBackends.Pubsub)]
public class actor_slot_handover_chaos_6260_on_pubsub : actor_slot_handover_chaos_6260<PubsubActors>;

[Trait(ActorBackends.Trait, ActorBackends.Pubsub)]
public class completed_actor_retention_5632_on_pubsub : completed_actor_retention_5632<PubsubActors>;

[Trait(ActorBackends.Trait, ActorBackends.Pubsub)]
public class long_running_actors_6259_on_pubsub : long_running_actors_6259<PubsubActors>;

[Trait(ActorBackends.Trait, ActorBackends.Pubsub)]
public class pause_and_resume_actors_6339_on_pubsub : pause_and_resume_actors_6339<PubsubActors>;
