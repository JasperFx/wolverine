namespace ActorTransportTests;

// GH-7095. Every backend-neutral actor test of ActorTests, with the actor topology's slots on Redis streams.
// CIActorsRedis runs these classes

[Trait(ActorBackends.Trait, ActorBackends.Redis)]
public class a_stale_copy_of_a_lightweight_actor_on_redis : a_stale_copy_of_a_lightweight_actor<RedisActors>;

[Trait(ActorBackends.Trait, ActorBackends.Redis)]
public class acknowledged_purge_and_cancel_6412_on_redis : acknowledged_purge_and_cancel_6412<RedisActors>;

[Trait(ActorBackends.Trait, ActorBackends.Redis)]
public class actor_fault_replies_6345_on_redis : actor_fault_replies_6345<RedisActors>;

[Trait(ActorBackends.Trait, ActorBackends.Redis)]
public class actor_housekeeping_follows_the_application_clock_6821_on_redis
    : actor_housekeeping_follows_the_application_clock_6821<RedisActors>;

[Trait(ActorBackends.Trait, ActorBackends.Redis)]
public class actor_lifecycle_methods_6957_on_redis : actor_lifecycle_methods_6957<RedisActors>;

[Trait(ActorBackends.Trait, ActorBackends.Redis)]
public class actor_owning_node_and_progress_6337_on_redis : actor_owning_node_and_progress_6337<RedisActors>;

[Trait(ActorBackends.Trait, ActorBackends.Redis)]
public class actor_registry_and_lifecycle_6256_on_redis : actor_registry_and_lifecycle_6256<RedisActors>;

[Trait(ActorBackends.Trait, ActorBackends.Redis)]
public class actor_registry_page_6427_on_redis : actor_registry_page_6427<RedisActors>;

[Trait(ActorBackends.Trait, ActorBackends.Redis)]
public class actor_reminder_controls_6348_on_redis : actor_reminder_controls_6348<RedisActors>;

[Trait(ActorBackends.Trait, ActorBackends.Redis)]
public class actor_reminders_6257_on_redis : actor_reminders_6257<RedisActors>;

[Trait(ActorBackends.Trait, ActorBackends.Redis)]
public class actor_reminders_follow_the_application_clock_6410_on_redis
    : actor_reminders_follow_the_application_clock_6410<RedisActors>;

[Trait(ActorBackends.Trait, ActorBackends.Redis)]
public class actor_slot_failover_balanced_6260_on_redis : actor_slot_failover_balanced_6260<RedisActors>;

[Trait(ActorBackends.Trait, ActorBackends.Redis)]
public class actor_slot_handover_chaos_6260_on_redis : actor_slot_handover_chaos_6260<RedisActors>;

[Trait(ActorBackends.Trait, ActorBackends.Redis)]
public class actor_slots_and_mailboxes_6255_on_redis : actor_slots_and_mailboxes_6255<RedisActors>;

[Trait(ActorBackends.Trait, ActorBackends.Redis)]
public class completed_actor_retention_5632_on_redis : completed_actor_retention_5632<RedisActors>;

[Trait(ActorBackends.Trait, ActorBackends.Redis)]
public class first_actor_pause_takes_effect_6405_on_redis : first_actor_pause_takes_effect_6405<RedisActors>;

[Trait(ActorBackends.Trait, ActorBackends.Redis)]
public class interrupted_steps_resume_on_the_next_owner_6454_on_redis
    : interrupted_steps_resume_on_the_next_owner_6454<RedisActors>;

[Trait(ActorBackends.Trait, ActorBackends.Redis)]
public class long_running_actors_6259_on_redis : long_running_actors_6259<RedisActors>;

[Trait(ActorBackends.Trait, ActorBackends.Redis)]
public class long_running_steps_and_the_execution_timeout_6452_on_redis
    : long_running_steps_and_the_execution_timeout_6452<RedisActors>;

[Trait(ActorBackends.Trait, ActorBackends.Redis)]
public class pause_and_resume_actors_6339_on_redis : pause_and_resume_actors_6339<RedisActors>;

[Trait(ActorBackends.Trait, ActorBackends.Redis)]
public class purging_a_tenant_6333_on_redis : purging_a_tenant_6333<RedisActors>;

[Trait(ActorBackends.Trait, ActorBackends.Redis)]
public class re_routed_messages_keep_their_saga_id_7005_on_redis
    : re_routed_messages_keep_their_saga_id_7005<RedisActors>;

[Trait(ActorBackends.Trait, ActorBackends.Redis)]
public class re_routed_messages_keep_their_tenant_6997_on_redis
    : re_routed_messages_keep_their_tenant_6997<RedisActors>;

[Trait(ActorBackends.Trait, ActorBackends.Redis)]
public class re_routed_messages_take_their_listeners_tenant_7006_on_redis
    : re_routed_messages_take_their_listeners_tenant_7006<RedisActors>;

[Trait(ActorBackends.Trait, ActorBackends.Redis)]
public class reply_tokens_7088_on_redis : reply_tokens_7088<RedisActors>;

[Trait(ActorBackends.Trait, ActorBackends.Redis)]
public class start_or_handle_actors_6344_on_redis : start_or_handle_actors_6344<RedisActors>;

[Trait(ActorBackends.Trait, ActorBackends.Redis)]
public class unknown_stored_message_types_in_actor_reminders_5671_on_redis
    : unknown_stored_message_types_in_actor_reminders_5671<RedisActors>;
