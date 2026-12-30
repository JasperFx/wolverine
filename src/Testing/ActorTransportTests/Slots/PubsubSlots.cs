namespace ActorTransportTests;

// GH-7095. Every backend-neutral actor test of ActorTests, with the actor topology's slots on GCP Pub/Sub topics
// (the emulator). CIActorsPubsub runs these classes

[Trait(ActorBackends.Trait, ActorBackends.Pubsub)]
public class a_stale_copy_of_a_lightweight_actor_on_pubsub : a_stale_copy_of_a_lightweight_actor<PubsubActors>;

[Trait(ActorBackends.Trait, ActorBackends.Pubsub)]
public class acknowledged_purge_and_cancel_6412_on_pubsub : acknowledged_purge_and_cancel_6412<PubsubActors>;

[Trait(ActorBackends.Trait, ActorBackends.Pubsub)]
public class actor_fault_replies_6345_on_pubsub : actor_fault_replies_6345<PubsubActors>;

[Trait(ActorBackends.Trait, ActorBackends.Pubsub)]
public class actor_housekeeping_follows_the_application_clock_6821_on_pubsub
    : actor_housekeeping_follows_the_application_clock_6821<PubsubActors>;

[Trait(ActorBackends.Trait, ActorBackends.Pubsub)]
public class actor_lifecycle_methods_6957_on_pubsub : actor_lifecycle_methods_6957<PubsubActors>;

[Trait(ActorBackends.Trait, ActorBackends.Pubsub)]
public class actor_owning_node_and_progress_6337_on_pubsub : actor_owning_node_and_progress_6337<PubsubActors>;

[Trait(ActorBackends.Trait, ActorBackends.Pubsub)]
public class actor_registry_and_lifecycle_6256_on_pubsub : actor_registry_and_lifecycle_6256<PubsubActors>;

[Trait(ActorBackends.Trait, ActorBackends.Pubsub)]
public class actor_registry_page_6427_on_pubsub : actor_registry_page_6427<PubsubActors>;

[Trait(ActorBackends.Trait, ActorBackends.Pubsub)]
public class actor_reminder_controls_6348_on_pubsub : actor_reminder_controls_6348<PubsubActors>;

[Trait(ActorBackends.Trait, ActorBackends.Pubsub)]
public class actor_reminders_6257_on_pubsub : actor_reminders_6257<PubsubActors>;

[Trait(ActorBackends.Trait, ActorBackends.Pubsub)]
public class actor_reminders_follow_the_application_clock_6410_on_pubsub
    : actor_reminders_follow_the_application_clock_6410<PubsubActors>;

[Trait(ActorBackends.Trait, ActorBackends.Pubsub)]
public class actor_slot_failover_balanced_6260_on_pubsub : actor_slot_failover_balanced_6260<PubsubActors>;

[Trait(ActorBackends.Trait, ActorBackends.Pubsub)]
public class actor_slot_handover_chaos_6260_on_pubsub : actor_slot_handover_chaos_6260<PubsubActors>;

[Trait(ActorBackends.Trait, ActorBackends.Pubsub)]
public class actor_slots_and_mailboxes_6255_on_pubsub : actor_slots_and_mailboxes_6255<PubsubActors>;

[Trait(ActorBackends.Trait, ActorBackends.Pubsub)]
public class completed_actor_retention_5632_on_pubsub : completed_actor_retention_5632<PubsubActors>;

[Trait(ActorBackends.Trait, ActorBackends.Pubsub)]
public class first_actor_pause_takes_effect_6405_on_pubsub : first_actor_pause_takes_effect_6405<PubsubActors>;

[Trait(ActorBackends.Trait, ActorBackends.Pubsub)]
public class interrupted_steps_resume_on_the_next_owner_6454_on_pubsub
    : interrupted_steps_resume_on_the_next_owner_6454<PubsubActors>;

[Trait(ActorBackends.Trait, ActorBackends.Pubsub)]
public class long_running_actors_6259_on_pubsub : long_running_actors_6259<PubsubActors>;

[Trait(ActorBackends.Trait, ActorBackends.Pubsub)]
public class long_running_steps_and_the_execution_timeout_6452_on_pubsub
    : long_running_steps_and_the_execution_timeout_6452<PubsubActors>;

[Trait(ActorBackends.Trait, ActorBackends.Pubsub)]
public class pause_and_resume_actors_6339_on_pubsub : pause_and_resume_actors_6339<PubsubActors>;

[Trait(ActorBackends.Trait, ActorBackends.Pubsub)]
public class purging_a_tenant_6333_on_pubsub : purging_a_tenant_6333<PubsubActors>;

[Trait(ActorBackends.Trait, ActorBackends.Pubsub)]
public class re_routed_messages_keep_their_saga_id_7005_on_pubsub
    : re_routed_messages_keep_their_saga_id_7005<PubsubActors>;

[Trait(ActorBackends.Trait, ActorBackends.Pubsub)]
public class re_routed_messages_keep_their_tenant_6997_on_pubsub
    : re_routed_messages_keep_their_tenant_6997<PubsubActors>;

[Trait(ActorBackends.Trait, ActorBackends.Pubsub)]
public class re_routed_messages_take_their_listeners_tenant_7006_on_pubsub
    : re_routed_messages_take_their_listeners_tenant_7006<PubsubActors>;

[Trait(ActorBackends.Trait, ActorBackends.Pubsub)]
public class reply_tokens_7088_on_pubsub : reply_tokens_7088<PubsubActors>;

[Trait(ActorBackends.Trait, ActorBackends.Pubsub)]
public class start_or_handle_actors_6344_on_pubsub : start_or_handle_actors_6344<PubsubActors>;

[Trait(ActorBackends.Trait, ActorBackends.Pubsub)]
public class unknown_stored_message_types_in_actor_reminders_5671_on_pubsub
    : unknown_stored_message_types_in_actor_reminders_5671<PubsubActors>;
