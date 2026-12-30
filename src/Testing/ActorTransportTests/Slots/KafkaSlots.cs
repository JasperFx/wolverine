namespace ActorTransportTests;

// GH-7095. Every backend-neutral actor test of ActorTests, with the actor topology's slots on Kafka topics.
// CIActorsKafka runs these classes

[Trait(ActorBackends.Trait, ActorBackends.Kafka)]
public class a_stale_copy_of_a_lightweight_actor_on_kafka : a_stale_copy_of_a_lightweight_actor<KafkaActors>;

[Trait(ActorBackends.Trait, ActorBackends.Kafka)]
public class acknowledged_purge_and_cancel_6412_on_kafka : acknowledged_purge_and_cancel_6412<KafkaActors>;

[Trait(ActorBackends.Trait, ActorBackends.Kafka)]
public class actor_fault_replies_6345_on_kafka : actor_fault_replies_6345<KafkaActors>;

[Trait(ActorBackends.Trait, ActorBackends.Kafka)]
public class actor_housekeeping_follows_the_application_clock_6821_on_kafka
    : actor_housekeeping_follows_the_application_clock_6821<KafkaActors>;

[Trait(ActorBackends.Trait, ActorBackends.Kafka)]
public class actor_lifecycle_methods_6957_on_kafka : actor_lifecycle_methods_6957<KafkaActors>;

[Trait(ActorBackends.Trait, ActorBackends.Kafka)]
public class actor_owning_node_and_progress_6337_on_kafka : actor_owning_node_and_progress_6337<KafkaActors>;

[Trait(ActorBackends.Trait, ActorBackends.Kafka)]
public class actor_registry_and_lifecycle_6256_on_kafka : actor_registry_and_lifecycle_6256<KafkaActors>;

[Trait(ActorBackends.Trait, ActorBackends.Kafka)]
public class actor_registry_page_6427_on_kafka : actor_registry_page_6427<KafkaActors>;

[Trait(ActorBackends.Trait, ActorBackends.Kafka)]
public class actor_reminder_controls_6348_on_kafka : actor_reminder_controls_6348<KafkaActors>;

[Trait(ActorBackends.Trait, ActorBackends.Kafka)]
public class actor_reminders_6257_on_kafka : actor_reminders_6257<KafkaActors>;

[Trait(ActorBackends.Trait, ActorBackends.Kafka)]
public class actor_reminders_follow_the_application_clock_6410_on_kafka
    : actor_reminders_follow_the_application_clock_6410<KafkaActors>;

[Trait(ActorBackends.Trait, ActorBackends.Kafka)]
public class actor_slot_failover_balanced_6260_on_kafka : actor_slot_failover_balanced_6260<KafkaActors>;

[Trait(ActorBackends.Trait, ActorBackends.Kafka)]
public class actor_slot_handover_chaos_6260_on_kafka : actor_slot_handover_chaos_6260<KafkaActors>;

[Trait(ActorBackends.Trait, ActorBackends.Kafka)]
public class actor_slots_and_mailboxes_6255_on_kafka : actor_slots_and_mailboxes_6255<KafkaActors>;

[Trait(ActorBackends.Trait, ActorBackends.Kafka)]
public class completed_actor_retention_5632_on_kafka : completed_actor_retention_5632<KafkaActors>;

[Trait(ActorBackends.Trait, ActorBackends.Kafka)]
public class first_actor_pause_takes_effect_6405_on_kafka : first_actor_pause_takes_effect_6405<KafkaActors>;

[Trait(ActorBackends.Trait, ActorBackends.Kafka)]
public class interrupted_steps_resume_on_the_next_owner_6454_on_kafka
    : interrupted_steps_resume_on_the_next_owner_6454<KafkaActors>;

[Trait(ActorBackends.Trait, ActorBackends.Kafka)]
public class long_running_actors_6259_on_kafka : long_running_actors_6259<KafkaActors>;

[Trait(ActorBackends.Trait, ActorBackends.Kafka)]
public class long_running_steps_and_the_execution_timeout_6452_on_kafka
    : long_running_steps_and_the_execution_timeout_6452<KafkaActors>;

[Trait(ActorBackends.Trait, ActorBackends.Kafka)]
public class pause_and_resume_actors_6339_on_kafka : pause_and_resume_actors_6339<KafkaActors>;

[Trait(ActorBackends.Trait, ActorBackends.Kafka)]
public class purging_a_tenant_6333_on_kafka : purging_a_tenant_6333<KafkaActors>;

[Trait(ActorBackends.Trait, ActorBackends.Kafka)]
public class re_routed_messages_keep_their_saga_id_7005_on_kafka
    : re_routed_messages_keep_their_saga_id_7005<KafkaActors>;

[Trait(ActorBackends.Trait, ActorBackends.Kafka)]
public class re_routed_messages_keep_their_tenant_6997_on_kafka
    : re_routed_messages_keep_their_tenant_6997<KafkaActors>;

[Trait(ActorBackends.Trait, ActorBackends.Kafka)]
public class re_routed_messages_take_their_listeners_tenant_7006_on_kafka
    : re_routed_messages_take_their_listeners_tenant_7006<KafkaActors>;

[Trait(ActorBackends.Trait, ActorBackends.Kafka)]
public class reply_tokens_7088_on_kafka : reply_tokens_7088<KafkaActors>;

[Trait(ActorBackends.Trait, ActorBackends.Kafka)]
public class start_or_handle_actors_6344_on_kafka : start_or_handle_actors_6344<KafkaActors>;

[Trait(ActorBackends.Trait, ActorBackends.Kafka)]
public class unknown_stored_message_types_in_actor_reminders_5671_on_kafka
    : unknown_stored_message_types_in_actor_reminders_5671<KafkaActors>;
