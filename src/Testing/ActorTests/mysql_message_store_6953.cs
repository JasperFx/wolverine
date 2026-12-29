using ActorTests.Backends;

namespace ActorTests;

// GH-6953. The specifications that run on RabbitMQ slots, with a MySQL message store: the registry, the reminders and
// the lightweight saga tables in MySQL. CIActors leaves them out; CIActorsMySql runs them with MySQL and RabbitMQ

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
