namespace ActorTransportTests;

// GH-6953. The actor tests that look at the message store or move a slot, with a MySQL message store and RabbitMQ slots:
// the registry, the reminders and the lightweight saga tables in MySQL, with the slots in no database at all. Every actor
// test runs on a MySQL store with MySQL queues (Slots/MySqlQueueSlots.cs). CIActorsMySql runs both

[Trait(ActorBackends.Trait, ActorBackends.MySql)]
public class actor_slots_and_mailboxes_6255_on_mysql : actor_slots_and_mailboxes_6255<MySqlActors>;

[Trait(ActorBackends.Trait, ActorBackends.MySql)]
public class actor_registry_and_lifecycle_6256_on_mysql : actor_registry_and_lifecycle_6256<MySqlActors>;

[Trait(ActorBackends.Trait, ActorBackends.MySql)]
public class actor_reminders_6257_on_mysql : actor_reminders_6257<MySqlActors>;

[Trait(ActorBackends.Trait, ActorBackends.MySql)]
public class actor_slot_failover_balanced_6260_on_mysql : actor_slot_failover_balanced_6260<MySqlActors>;

[Trait(ActorBackends.Trait, ActorBackends.MySql)]
public class actor_slot_handover_chaos_6260_on_mysql : actor_slot_handover_chaos_6260<MySqlActors>;

[Trait(ActorBackends.Trait, ActorBackends.MySql)]
public class completed_actor_retention_5632_on_mysql : completed_actor_retention_5632<MySqlActors>;

[Trait(ActorBackends.Trait, ActorBackends.MySql)]
public class long_running_actors_6259_on_mysql : long_running_actors_6259<MySqlActors>;

[Trait(ActorBackends.Trait, ActorBackends.MySql)]
public class pause_and_resume_actors_6339_on_mysql : pause_and_resume_actors_6339<MySqlActors>;

[Trait(ActorBackends.Trait, ActorBackends.MySql)]
public class reply_tokens_7088_on_mysql : reply_tokens_7088<MySqlActors>;
