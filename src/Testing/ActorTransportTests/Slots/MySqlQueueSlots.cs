namespace ActorTransportTests;

// GH-7095. Every backend-neutral actor test of ActorTests, with the actor topology's slots on MySQL queues and
// the message store in MySQL. CIActorsMySql runs these classes

[Trait(ActorBackends.Trait, ActorBackends.MySql)]
public class a_stale_copy_of_a_lightweight_actor_on_mysql_queues
    : a_stale_copy_of_a_lightweight_actor<MySqlQueueActors>;

[Trait(ActorBackends.Trait, ActorBackends.MySql)]
public class acknowledged_purge_and_cancel_6412_on_mysql_queues : acknowledged_purge_and_cancel_6412<MySqlQueueActors>;

[Trait(ActorBackends.Trait, ActorBackends.MySql)]
public class actor_fault_replies_6345_on_mysql_queues : actor_fault_replies_6345<MySqlQueueActors>;

[Trait(ActorBackends.Trait, ActorBackends.MySql)]
public class actor_housekeeping_follows_the_application_clock_6821_on_mysql_queues
    : actor_housekeeping_follows_the_application_clock_6821<MySqlQueueActors>;

[Trait(ActorBackends.Trait, ActorBackends.MySql)]
public class actor_lifecycle_methods_6957_on_mysql_queues : actor_lifecycle_methods_6957<MySqlQueueActors>;

[Trait(ActorBackends.Trait, ActorBackends.MySql)]
public class actor_owning_node_and_progress_6337_on_mysql_queues
    : actor_owning_node_and_progress_6337<MySqlQueueActors>;

[Trait(ActorBackends.Trait, ActorBackends.MySql)]
public class actor_registry_and_lifecycle_6256_on_mysql_queues : actor_registry_and_lifecycle_6256<MySqlQueueActors>;

[Trait(ActorBackends.Trait, ActorBackends.MySql)]
public class actor_registry_page_6427_on_mysql_queues : actor_registry_page_6427<MySqlQueueActors>;

[Trait(ActorBackends.Trait, ActorBackends.MySql)]
public class actor_reminder_controls_6348_on_mysql_queues : actor_reminder_controls_6348<MySqlQueueActors>;

[Trait(ActorBackends.Trait, ActorBackends.MySql)]
public class actor_reminders_6257_on_mysql_queues : actor_reminders_6257<MySqlQueueActors>;

[Trait(ActorBackends.Trait, ActorBackends.MySql)]
public class actor_reminders_follow_the_application_clock_6410_on_mysql_queues
    : actor_reminders_follow_the_application_clock_6410<MySqlQueueActors>;

[Trait(ActorBackends.Trait, ActorBackends.MySql)]
public class actor_slot_failover_balanced_6260_on_mysql_queues : actor_slot_failover_balanced_6260<MySqlQueueActors>;

[Trait(ActorBackends.Trait, ActorBackends.MySql)]
public class actor_slot_handover_chaos_6260_on_mysql_queues : actor_slot_handover_chaos_6260<MySqlQueueActors>;

[Trait(ActorBackends.Trait, ActorBackends.MySql)]
public class actor_slots_and_mailboxes_6255_on_mysql_queues : actor_slots_and_mailboxes_6255<MySqlQueueActors>;

[Trait(ActorBackends.Trait, ActorBackends.MySql)]
public class completed_actor_retention_5632_on_mysql_queues : completed_actor_retention_5632<MySqlQueueActors>;

[Trait(ActorBackends.Trait, ActorBackends.MySql)]
public class first_actor_pause_takes_effect_6405_on_mysql_queues
    : first_actor_pause_takes_effect_6405<MySqlQueueActors>;

[Trait(ActorBackends.Trait, ActorBackends.MySql)]
public class interrupted_steps_resume_on_the_next_owner_6454_on_mysql_queues
    : interrupted_steps_resume_on_the_next_owner_6454<MySqlQueueActors>;

[Trait(ActorBackends.Trait, ActorBackends.MySql)]
public class long_running_actors_6259_on_mysql_queues : long_running_actors_6259<MySqlQueueActors>;

[Trait(ActorBackends.Trait, ActorBackends.MySql)]
public class long_running_steps_and_the_execution_timeout_6452_on_mysql_queues
    : long_running_steps_and_the_execution_timeout_6452<MySqlQueueActors>;

[Trait(ActorBackends.Trait, ActorBackends.MySql)]
public class pause_and_resume_actors_6339_on_mysql_queues : pause_and_resume_actors_6339<MySqlQueueActors>;

[Trait(ActorBackends.Trait, ActorBackends.MySql)]
public class purging_a_tenant_6333_on_mysql_queues : purging_a_tenant_6333<MySqlQueueActors>;

[Trait(ActorBackends.Trait, ActorBackends.MySql)]
public class re_routed_messages_keep_their_saga_id_7005_on_mysql_queues
    : re_routed_messages_keep_their_saga_id_7005<MySqlQueueActors>;

[Trait(ActorBackends.Trait, ActorBackends.MySql)]
public class re_routed_messages_keep_their_tenant_6997_on_mysql_queues
    : re_routed_messages_keep_their_tenant_6997<MySqlQueueActors>;

[Trait(ActorBackends.Trait, ActorBackends.MySql)]
public class re_routed_messages_take_their_listeners_tenant_7006_on_mysql_queues
    : re_routed_messages_take_their_listeners_tenant_7006<MySqlQueueActors>;

[Trait(ActorBackends.Trait, ActorBackends.MySql)]
public class reply_tokens_7088_on_mysql_queues : reply_tokens_7088<MySqlQueueActors>;

[Trait(ActorBackends.Trait, ActorBackends.MySql)]
public class start_or_handle_actors_6344_on_mysql_queues : start_or_handle_actors_6344<MySqlQueueActors>;

[Trait(ActorBackends.Trait, ActorBackends.MySql)]
public class unknown_stored_message_types_in_actor_reminders_5671_on_mysql_queues
    : unknown_stored_message_types_in_actor_reminders_5671<MySqlQueueActors>;
