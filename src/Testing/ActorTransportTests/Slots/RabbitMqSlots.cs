namespace ActorTransportTests;

// GH-7095. Every backend-neutral actor test of ActorTests, with the actor topology's slots on Rabbit MQ queues.
// CIActorsRabbitMQ runs these classes

[Trait(ActorBackends.Trait, ActorBackends.RabbitMq)]
public class a_stale_copy_of_a_lightweight_actor_on_rabbitmq : a_stale_copy_of_a_lightweight_actor<RabbitMqActors>;

[Trait(ActorBackends.Trait, ActorBackends.RabbitMq)]
public class acknowledged_purge_and_cancel_6412_on_rabbitmq : acknowledged_purge_and_cancel_6412<RabbitMqActors>;

[Trait(ActorBackends.Trait, ActorBackends.RabbitMq)]
public class actor_fault_replies_6345_on_rabbitmq : actor_fault_replies_6345<RabbitMqActors>;

[Trait(ActorBackends.Trait, ActorBackends.RabbitMq)]
public class actor_housekeeping_follows_the_application_clock_6821_on_rabbitmq
    : actor_housekeeping_follows_the_application_clock_6821<RabbitMqActors>;

[Trait(ActorBackends.Trait, ActorBackends.RabbitMq)]
public class actor_lifecycle_methods_6957_on_rabbitmq : actor_lifecycle_methods_6957<RabbitMqActors>;

[Trait(ActorBackends.Trait, ActorBackends.RabbitMq)]
public class actor_owning_node_and_progress_6337_on_rabbitmq : actor_owning_node_and_progress_6337<RabbitMqActors>;

[Trait(ActorBackends.Trait, ActorBackends.RabbitMq)]
public class actor_registry_and_lifecycle_6256_on_rabbitmq : actor_registry_and_lifecycle_6256<RabbitMqActors>;

[Trait(ActorBackends.Trait, ActorBackends.RabbitMq)]
public class actor_registry_page_6427_on_rabbitmq : actor_registry_page_6427<RabbitMqActors>;

[Trait(ActorBackends.Trait, ActorBackends.RabbitMq)]
public class actor_reminder_controls_6348_on_rabbitmq : actor_reminder_controls_6348<RabbitMqActors>;

[Trait(ActorBackends.Trait, ActorBackends.RabbitMq)]
public class actor_reminders_6257_on_rabbitmq : actor_reminders_6257<RabbitMqActors>;

[Trait(ActorBackends.Trait, ActorBackends.RabbitMq)]
public class actor_reminders_follow_the_application_clock_6410_on_rabbitmq
    : actor_reminders_follow_the_application_clock_6410<RabbitMqActors>;

[Trait(ActorBackends.Trait, ActorBackends.RabbitMq)]
public class actor_slot_failover_balanced_6260_on_rabbitmq : actor_slot_failover_balanced_6260<RabbitMqActors>;

[Trait(ActorBackends.Trait, ActorBackends.RabbitMq)]
public class actor_slot_handover_chaos_6260_on_rabbitmq : actor_slot_handover_chaos_6260<RabbitMqActors>;

[Trait(ActorBackends.Trait, ActorBackends.RabbitMq)]
public class actor_slots_and_mailboxes_6255_on_rabbitmq : actor_slots_and_mailboxes_6255<RabbitMqActors>;

[Trait(ActorBackends.Trait, ActorBackends.RabbitMq)]
public class completed_actor_retention_5632_on_rabbitmq : completed_actor_retention_5632<RabbitMqActors>;

[Trait(ActorBackends.Trait, ActorBackends.RabbitMq)]
public class first_actor_pause_takes_effect_6405_on_rabbitmq : first_actor_pause_takes_effect_6405<RabbitMqActors>;

[Trait(ActorBackends.Trait, ActorBackends.RabbitMq)]
public class interrupted_steps_resume_on_the_next_owner_6454_on_rabbitmq
    : interrupted_steps_resume_on_the_next_owner_6454<RabbitMqActors>;

[Trait(ActorBackends.Trait, ActorBackends.RabbitMq)]
public class long_running_actors_6259_on_rabbitmq : long_running_actors_6259<RabbitMqActors>;

[Trait(ActorBackends.Trait, ActorBackends.RabbitMq)]
public class long_running_steps_and_the_execution_timeout_6452_on_rabbitmq
    : long_running_steps_and_the_execution_timeout_6452<RabbitMqActors>;

[Trait(ActorBackends.Trait, ActorBackends.RabbitMq)]
public class pause_and_resume_actors_6339_on_rabbitmq : pause_and_resume_actors_6339<RabbitMqActors>;

[Trait(ActorBackends.Trait, ActorBackends.RabbitMq)]
public class purging_a_tenant_6333_on_rabbitmq : purging_a_tenant_6333<RabbitMqActors>;

[Trait(ActorBackends.Trait, ActorBackends.RabbitMq)]
public class re_routed_messages_keep_their_saga_id_7005_on_rabbitmq
    : re_routed_messages_keep_their_saga_id_7005<RabbitMqActors>;

[Trait(ActorBackends.Trait, ActorBackends.RabbitMq)]
public class re_routed_messages_keep_their_tenant_6997_on_rabbitmq
    : re_routed_messages_keep_their_tenant_6997<RabbitMqActors>;

[Trait(ActorBackends.Trait, ActorBackends.RabbitMq)]
public class re_routed_messages_take_their_listeners_tenant_7006_on_rabbitmq
    : re_routed_messages_take_their_listeners_tenant_7006<RabbitMqActors>;

[Trait(ActorBackends.Trait, ActorBackends.RabbitMq)]
public class reply_tokens_7088_on_rabbitmq : reply_tokens_7088<RabbitMqActors>;

[Trait(ActorBackends.Trait, ActorBackends.RabbitMq)]
public class start_or_handle_actors_6344_on_rabbitmq : start_or_handle_actors_6344<RabbitMqActors>;

[Trait(ActorBackends.Trait, ActorBackends.RabbitMq)]
public class unknown_stored_message_types_in_actor_reminders_5671_on_rabbitmq
    : unknown_stored_message_types_in_actor_reminders_5671<RabbitMqActors>;
