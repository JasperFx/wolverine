namespace ActorTransportTests;

// GH-7095. Every backend-neutral actor test of ActorTests, with the actor topology's slots on NATS subjects.
// CIActorsNats runs these classes

[Trait(ActorBackends.Trait, ActorBackends.Nats)]
public class a_stale_copy_of_a_lightweight_actor_on_nats : a_stale_copy_of_a_lightweight_actor<NatsActors>;

[Trait(ActorBackends.Trait, ActorBackends.Nats)]
public class acknowledged_purge_and_cancel_6412_on_nats : acknowledged_purge_and_cancel_6412<NatsActors>;

[Trait(ActorBackends.Trait, ActorBackends.Nats)]
public class actor_fault_replies_6345_on_nats : actor_fault_replies_6345<NatsActors>;

[Trait(ActorBackends.Trait, ActorBackends.Nats)]
public class actor_housekeeping_follows_the_application_clock_6821_on_nats
    : actor_housekeeping_follows_the_application_clock_6821<NatsActors>;

[Trait(ActorBackends.Trait, ActorBackends.Nats)]
public class actor_lifecycle_methods_6957_on_nats : actor_lifecycle_methods_6957<NatsActors>;

[Trait(ActorBackends.Trait, ActorBackends.Nats)]
public class actor_owning_node_and_progress_6337_on_nats : actor_owning_node_and_progress_6337<NatsActors>;

[Trait(ActorBackends.Trait, ActorBackends.Nats)]
public class actor_registry_and_lifecycle_6256_on_nats : actor_registry_and_lifecycle_6256<NatsActors>;

[Trait(ActorBackends.Trait, ActorBackends.Nats)]
public class actor_registry_page_6427_on_nats : actor_registry_page_6427<NatsActors>;

[Trait(ActorBackends.Trait, ActorBackends.Nats)]
public class actor_reminder_controls_6348_on_nats : actor_reminder_controls_6348<NatsActors>;

[Trait(ActorBackends.Trait, ActorBackends.Nats)]
public class actor_reminders_6257_on_nats : actor_reminders_6257<NatsActors>;

[Trait(ActorBackends.Trait, ActorBackends.Nats)]
public class actor_reminders_follow_the_application_clock_6410_on_nats
    : actor_reminders_follow_the_application_clock_6410<NatsActors>;

[Trait(ActorBackends.Trait, ActorBackends.Nats)]
public class actor_slot_failover_balanced_6260_on_nats : actor_slot_failover_balanced_6260<NatsActors>;

[Trait(ActorBackends.Trait, ActorBackends.Nats)]
public class actor_slot_handover_chaos_6260_on_nats : actor_slot_handover_chaos_6260<NatsActors>;

[Trait(ActorBackends.Trait, ActorBackends.Nats)]
public class actor_slots_and_mailboxes_6255_on_nats : actor_slots_and_mailboxes_6255<NatsActors>;

[Trait(ActorBackends.Trait, ActorBackends.Nats)]
public class completed_actor_retention_5632_on_nats : completed_actor_retention_5632<NatsActors>;

[Trait(ActorBackends.Trait, ActorBackends.Nats)]
public class first_actor_pause_takes_effect_6405_on_nats : first_actor_pause_takes_effect_6405<NatsActors>;

[Trait(ActorBackends.Trait, ActorBackends.Nats)]
public class interrupted_steps_resume_on_the_next_owner_6454_on_nats
    : interrupted_steps_resume_on_the_next_owner_6454<NatsActors>;

[Trait(ActorBackends.Trait, ActorBackends.Nats)]
public class long_running_actors_6259_on_nats : long_running_actors_6259<NatsActors>;

[Trait(ActorBackends.Trait, ActorBackends.Nats)]
public class long_running_steps_and_the_execution_timeout_6452_on_nats
    : long_running_steps_and_the_execution_timeout_6452<NatsActors>;

[Trait(ActorBackends.Trait, ActorBackends.Nats)]
public class pause_and_resume_actors_6339_on_nats : pause_and_resume_actors_6339<NatsActors>;

[Trait(ActorBackends.Trait, ActorBackends.Nats)]
public class purging_a_tenant_6333_on_nats : purging_a_tenant_6333<NatsActors>;

[Trait(ActorBackends.Trait, ActorBackends.Nats)]
public class re_routed_messages_keep_their_saga_id_7005_on_nats
    : re_routed_messages_keep_their_saga_id_7005<NatsActors>;

[Trait(ActorBackends.Trait, ActorBackends.Nats)]
public class re_routed_messages_keep_their_tenant_6997_on_nats : re_routed_messages_keep_their_tenant_6997<NatsActors>;

[Trait(ActorBackends.Trait, ActorBackends.Nats)]
public class re_routed_messages_take_their_listeners_tenant_7006_on_nats
    : re_routed_messages_take_their_listeners_tenant_7006<NatsActors>;

[Trait(ActorBackends.Trait, ActorBackends.Nats)]
public class reply_tokens_7088_on_nats : reply_tokens_7088<NatsActors>;

[Trait(ActorBackends.Trait, ActorBackends.Nats)]
public class start_or_handle_actors_6344_on_nats : start_or_handle_actors_6344<NatsActors>;

[Trait(ActorBackends.Trait, ActorBackends.Nats)]
public class unknown_stored_message_types_in_actor_reminders_5671_on_nats
    : unknown_stored_message_types_in_actor_reminders_5671<NatsActors>;
