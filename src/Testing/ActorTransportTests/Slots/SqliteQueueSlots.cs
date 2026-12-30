namespace ActorTransportTests;

// GH-7095. Every backend-neutral actor test of ActorTests, with the actor topology's slots on SQLite queues and
// the message store in the same file. CIActorsSqlite runs these classes
// A SQLite file has one writer and is not shared between machines, so actors on SQLite run on one node, in Solo mode. The
// classes that start a cluster are left out, each with its reason in every_slot_transport_runs_every_actor_test_7095

[Trait(ActorBackends.Trait, ActorBackends.Sqlite)]
public class a_stale_copy_of_a_lightweight_actor_on_sqlite_queues
    : a_stale_copy_of_a_lightweight_actor<SqliteQueueActors>;

[Trait(ActorBackends.Trait, ActorBackends.Sqlite)]
public class actor_fault_replies_6345_on_sqlite_queues : actor_fault_replies_6345<SqliteQueueActors>;

[Trait(ActorBackends.Trait, ActorBackends.Sqlite)]
public class actor_housekeeping_follows_the_application_clock_6821_on_sqlite_queues
    : actor_housekeeping_follows_the_application_clock_6821<SqliteQueueActors>;

[Trait(ActorBackends.Trait, ActorBackends.Sqlite)]
public class actor_lifecycle_methods_6957_on_sqlite_queues : actor_lifecycle_methods_6957<SqliteQueueActors>;

[Trait(ActorBackends.Trait, ActorBackends.Sqlite)]
public class actor_registry_and_lifecycle_6256_on_sqlite_queues : actor_registry_and_lifecycle_6256<SqliteQueueActors>;

[Trait(ActorBackends.Trait, ActorBackends.Sqlite)]
public class actor_reminder_controls_6348_on_sqlite_queues : actor_reminder_controls_6348<SqliteQueueActors>;

[Trait(ActorBackends.Trait, ActorBackends.Sqlite)]
public class actor_reminders_6257_on_sqlite_queues : actor_reminders_6257<SqliteQueueActors>;

[Trait(ActorBackends.Trait, ActorBackends.Sqlite)]
public class actor_reminders_follow_the_application_clock_6410_on_sqlite_queues
    : actor_reminders_follow_the_application_clock_6410<SqliteQueueActors>;

[Trait(ActorBackends.Trait, ActorBackends.Sqlite)]
public class actor_slot_handover_chaos_6260_on_sqlite_queues : actor_slot_handover_chaos_6260<SqliteQueueActors>;

[Trait(ActorBackends.Trait, ActorBackends.Sqlite)]
public class actor_slots_and_mailboxes_6255_on_sqlite_queues : actor_slots_and_mailboxes_6255<SqliteQueueActors>;

[Trait(ActorBackends.Trait, ActorBackends.Sqlite)]
public class completed_actor_retention_5632_on_sqlite_queues : completed_actor_retention_5632<SqliteQueueActors>;

[Trait(ActorBackends.Trait, ActorBackends.Sqlite)]
public class interrupted_steps_resume_on_the_next_owner_6454_on_sqlite_queues
    : interrupted_steps_resume_on_the_next_owner_6454<SqliteQueueActors>;

[Trait(ActorBackends.Trait, ActorBackends.Sqlite)]
public class long_running_actors_6259_on_sqlite_queues : long_running_actors_6259<SqliteQueueActors>;

[Trait(ActorBackends.Trait, ActorBackends.Sqlite)]
public class long_running_steps_and_the_execution_timeout_6452_on_sqlite_queues
    : long_running_steps_and_the_execution_timeout_6452<SqliteQueueActors>;

[Trait(ActorBackends.Trait, ActorBackends.Sqlite)]
public class pause_and_resume_actors_6339_on_sqlite_queues : pause_and_resume_actors_6339<SqliteQueueActors>;

[Trait(ActorBackends.Trait, ActorBackends.Sqlite)]
public class re_routed_messages_keep_their_saga_id_7005_on_sqlite_queues
    : re_routed_messages_keep_their_saga_id_7005<SqliteQueueActors>;

[Trait(ActorBackends.Trait, ActorBackends.Sqlite)]
public class re_routed_messages_keep_their_tenant_6997_on_sqlite_queues
    : re_routed_messages_keep_their_tenant_6997<SqliteQueueActors>;

[Trait(ActorBackends.Trait, ActorBackends.Sqlite)]
public class re_routed_messages_take_their_listeners_tenant_7006_on_sqlite_queues
    : re_routed_messages_take_their_listeners_tenant_7006<SqliteQueueActors>;

[Trait(ActorBackends.Trait, ActorBackends.Sqlite)]
public class reply_tokens_7088_on_sqlite_queues : reply_tokens_7088<SqliteQueueActors>;

[Trait(ActorBackends.Trait, ActorBackends.Sqlite)]
public class start_or_handle_actors_6344_on_sqlite_queues : start_or_handle_actors_6344<SqliteQueueActors>;

[Trait(ActorBackends.Trait, ActorBackends.Sqlite)]
public class unknown_stored_message_types_in_actor_reminders_5671_on_sqlite_queues
    : unknown_stored_message_types_in_actor_reminders_5671<SqliteQueueActors>;
