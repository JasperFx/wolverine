namespace ActorTransportTests;

// GH-7095. Every backend-neutral actor test of ActorTests, with the actor topology's slots on Oracle queues and
// the message store in Oracle. CIActorsOracle runs these classes

[Trait(ActorBackends.Trait, ActorBackends.Oracle)]
public class a_stale_copy_of_a_lightweight_actor_on_oracle_queues
    : a_stale_copy_of_a_lightweight_actor<OracleQueueActors>;

[Trait(ActorBackends.Trait, ActorBackends.Oracle)]
public class acknowledged_purge_and_cancel_6412_on_oracle_queues
    : acknowledged_purge_and_cancel_6412<OracleQueueActors>;

[Trait(ActorBackends.Trait, ActorBackends.Oracle)]
public class actor_fault_replies_6345_on_oracle_queues : actor_fault_replies_6345<OracleQueueActors>;

[Trait(ActorBackends.Trait, ActorBackends.Oracle)]
public class actor_housekeeping_follows_the_application_clock_6821_on_oracle_queues
    : actor_housekeeping_follows_the_application_clock_6821<OracleQueueActors>;

[Trait(ActorBackends.Trait, ActorBackends.Oracle)]
public class actor_lifecycle_methods_6957_on_oracle_queues : actor_lifecycle_methods_6957<OracleQueueActors>;

[Trait(ActorBackends.Trait, ActorBackends.Oracle)]
public class actor_owning_node_and_progress_6337_on_oracle_queues
    : actor_owning_node_and_progress_6337<OracleQueueActors>;

[Trait(ActorBackends.Trait, ActorBackends.Oracle)]
public class actor_registry_and_lifecycle_6256_on_oracle_queues : actor_registry_and_lifecycle_6256<OracleQueueActors>;

[Trait(ActorBackends.Trait, ActorBackends.Oracle)]
public class actor_registry_page_6427_on_oracle_queues : actor_registry_page_6427<OracleQueueActors>;

[Trait(ActorBackends.Trait, ActorBackends.Oracle)]
public class actor_reminder_controls_6348_on_oracle_queues : actor_reminder_controls_6348<OracleQueueActors>;

[Trait(ActorBackends.Trait, ActorBackends.Oracle)]
public class actor_reminders_6257_on_oracle_queues : actor_reminders_6257<OracleQueueActors>;

[Trait(ActorBackends.Trait, ActorBackends.Oracle)]
public class actor_reminders_follow_the_application_clock_6410_on_oracle_queues
    : actor_reminders_follow_the_application_clock_6410<OracleQueueActors>;

[Trait(ActorBackends.Trait, ActorBackends.Oracle)]
public class actor_slot_failover_balanced_6260_on_oracle_queues : actor_slot_failover_balanced_6260<OracleQueueActors>;

[Trait(ActorBackends.Trait, ActorBackends.Oracle)]
public class actor_slot_handover_chaos_6260_on_oracle_queues : actor_slot_handover_chaos_6260<OracleQueueActors>;

[Trait(ActorBackends.Trait, ActorBackends.Oracle)]
public class actor_slots_and_mailboxes_6255_on_oracle_queues : actor_slots_and_mailboxes_6255<OracleQueueActors>;

[Trait(ActorBackends.Trait, ActorBackends.Oracle)]
public class completed_actor_retention_5632_on_oracle_queues : completed_actor_retention_5632<OracleQueueActors>;

[Trait(ActorBackends.Trait, ActorBackends.Oracle)]
public class first_actor_pause_takes_effect_6405_on_oracle_queues
    : first_actor_pause_takes_effect_6405<OracleQueueActors>;

[Trait(ActorBackends.Trait, ActorBackends.Oracle)]
public class interrupted_steps_resume_on_the_next_owner_6454_on_oracle_queues
    : interrupted_steps_resume_on_the_next_owner_6454<OracleQueueActors>;

[Trait(ActorBackends.Trait, ActorBackends.Oracle)]
public class long_running_actors_6259_on_oracle_queues : long_running_actors_6259<OracleQueueActors>;

[Trait(ActorBackends.Trait, ActorBackends.Oracle)]
public class long_running_steps_and_the_execution_timeout_6452_on_oracle_queues
    : long_running_steps_and_the_execution_timeout_6452<OracleQueueActors>;

[Trait(ActorBackends.Trait, ActorBackends.Oracle)]
public class pause_and_resume_actors_6339_on_oracle_queues : pause_and_resume_actors_6339<OracleQueueActors>;

[Trait(ActorBackends.Trait, ActorBackends.Oracle)]
public class purging_a_tenant_6333_on_oracle_queues : purging_a_tenant_6333<OracleQueueActors>;

[Trait(ActorBackends.Trait, ActorBackends.Oracle)]
public class re_routed_messages_keep_their_saga_id_7005_on_oracle_queues
    : re_routed_messages_keep_their_saga_id_7005<OracleQueueActors>;

[Trait(ActorBackends.Trait, ActorBackends.Oracle)]
public class re_routed_messages_keep_their_tenant_6997_on_oracle_queues
    : re_routed_messages_keep_their_tenant_6997<OracleQueueActors>;

[Trait(ActorBackends.Trait, ActorBackends.Oracle)]
public class re_routed_messages_take_their_listeners_tenant_7006_on_oracle_queues
    : re_routed_messages_take_their_listeners_tenant_7006<OracleQueueActors>;

[Trait(ActorBackends.Trait, ActorBackends.Oracle)]
public class reply_tokens_7088_on_oracle_queues : reply_tokens_7088<OracleQueueActors>;

[Trait(ActorBackends.Trait, ActorBackends.Oracle)]
public class start_or_handle_actors_6344_on_oracle_queues : start_or_handle_actors_6344<OracleQueueActors>;

[Trait(ActorBackends.Trait, ActorBackends.Oracle)]
public class unknown_stored_message_types_in_actor_reminders_5671_on_oracle_queues
    : unknown_stored_message_types_in_actor_reminders_5671<OracleQueueActors>;
