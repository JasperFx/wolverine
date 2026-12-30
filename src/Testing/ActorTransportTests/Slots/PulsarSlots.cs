namespace ActorTransportTests;

// GH-7095. Every backend-neutral actor test of ActorTests, with the actor topology's slots on Pulsar topics.
// CIActorsPulsar runs these classes

[Trait(ActorBackends.Trait, ActorBackends.Pulsar)]
public class a_stale_copy_of_a_lightweight_actor_on_pulsar : a_stale_copy_of_a_lightweight_actor<PulsarActors>;

[Trait(ActorBackends.Trait, ActorBackends.Pulsar)]
public class acknowledged_purge_and_cancel_6412_on_pulsar : acknowledged_purge_and_cancel_6412<PulsarActors>;

[Trait(ActorBackends.Trait, ActorBackends.Pulsar)]
public class actor_fault_replies_6345_on_pulsar : actor_fault_replies_6345<PulsarActors>;

[Trait(ActorBackends.Trait, ActorBackends.Pulsar)]
public class actor_housekeeping_follows_the_application_clock_6821_on_pulsar
    : actor_housekeeping_follows_the_application_clock_6821<PulsarActors>;

[Trait(ActorBackends.Trait, ActorBackends.Pulsar)]
public class actor_lifecycle_methods_6957_on_pulsar : actor_lifecycle_methods_6957<PulsarActors>;

[Trait(ActorBackends.Trait, ActorBackends.Pulsar)]
public class actor_owning_node_and_progress_6337_on_pulsar : actor_owning_node_and_progress_6337<PulsarActors>;

[Trait(ActorBackends.Trait, ActorBackends.Pulsar)]
public class actor_registry_and_lifecycle_6256_on_pulsar : actor_registry_and_lifecycle_6256<PulsarActors>;

[Trait(ActorBackends.Trait, ActorBackends.Pulsar)]
public class actor_registry_page_6427_on_pulsar : actor_registry_page_6427<PulsarActors>;

[Trait(ActorBackends.Trait, ActorBackends.Pulsar)]
public class actor_reminder_controls_6348_on_pulsar : actor_reminder_controls_6348<PulsarActors>;

[Trait(ActorBackends.Trait, ActorBackends.Pulsar)]
public class actor_reminders_6257_on_pulsar : actor_reminders_6257<PulsarActors>;

[Trait(ActorBackends.Trait, ActorBackends.Pulsar)]
public class actor_reminders_follow_the_application_clock_6410_on_pulsar
    : actor_reminders_follow_the_application_clock_6410<PulsarActors>;

[Trait(ActorBackends.Trait, ActorBackends.Pulsar)]
public class actor_slot_failover_balanced_6260_on_pulsar : actor_slot_failover_balanced_6260<PulsarActors>;

[Trait(ActorBackends.Trait, ActorBackends.Pulsar)]
public class actor_slot_handover_chaos_6260_on_pulsar : actor_slot_handover_chaos_6260<PulsarActors>;

[Trait(ActorBackends.Trait, ActorBackends.Pulsar)]
public class actor_slots_and_mailboxes_6255_on_pulsar : actor_slots_and_mailboxes_6255<PulsarActors>;

[Trait(ActorBackends.Trait, ActorBackends.Pulsar)]
public class completed_actor_retention_5632_on_pulsar : completed_actor_retention_5632<PulsarActors>;

[Trait(ActorBackends.Trait, ActorBackends.Pulsar)]
public class first_actor_pause_takes_effect_6405_on_pulsar : first_actor_pause_takes_effect_6405<PulsarActors>;

[Trait(ActorBackends.Trait, ActorBackends.Pulsar)]
public class interrupted_steps_resume_on_the_next_owner_6454_on_pulsar
    : interrupted_steps_resume_on_the_next_owner_6454<PulsarActors>;

[Trait(ActorBackends.Trait, ActorBackends.Pulsar)]
public class long_running_actors_6259_on_pulsar : long_running_actors_6259<PulsarActors>;

[Trait(ActorBackends.Trait, ActorBackends.Pulsar)]
public class long_running_steps_and_the_execution_timeout_6452_on_pulsar
    : long_running_steps_and_the_execution_timeout_6452<PulsarActors>;

[Trait(ActorBackends.Trait, ActorBackends.Pulsar)]
public class pause_and_resume_actors_6339_on_pulsar : pause_and_resume_actors_6339<PulsarActors>;

[Trait(ActorBackends.Trait, ActorBackends.Pulsar)]
public class purging_a_tenant_6333_on_pulsar : purging_a_tenant_6333<PulsarActors>;

[Trait(ActorBackends.Trait, ActorBackends.Pulsar)]
public class re_routed_messages_keep_their_saga_id_7005_on_pulsar
    : re_routed_messages_keep_their_saga_id_7005<PulsarActors>;

[Trait(ActorBackends.Trait, ActorBackends.Pulsar)]
public class re_routed_messages_keep_their_tenant_6997_on_pulsar
    : re_routed_messages_keep_their_tenant_6997<PulsarActors>;

[Trait(ActorBackends.Trait, ActorBackends.Pulsar)]
public class re_routed_messages_take_their_listeners_tenant_7006_on_pulsar
    : re_routed_messages_take_their_listeners_tenant_7006<PulsarActors>;

[Trait(ActorBackends.Trait, ActorBackends.Pulsar)]
public class reply_tokens_7088_on_pulsar : reply_tokens_7088<PulsarActors>;

[Trait(ActorBackends.Trait, ActorBackends.Pulsar)]
public class start_or_handle_actors_6344_on_pulsar : start_or_handle_actors_6344<PulsarActors>;

[Trait(ActorBackends.Trait, ActorBackends.Pulsar)]
public class unknown_stored_message_types_in_actor_reminders_5671_on_pulsar
    : unknown_stored_message_types_in_actor_reminders_5671<PulsarActors>;
