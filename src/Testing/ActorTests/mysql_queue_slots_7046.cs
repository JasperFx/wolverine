using ActorTests.Backends;

namespace ActorTests;

// GH-7046. The specifications that run on every slot transport, with the slots on MySQL queues
// (UseShardedMySqlQueues) and the message store in MySQL. CIActors leaves them out; CIActorsMySql runs them

[Trait(ActorBackends.Trait, ActorBackends.MySql)]
public class actor_slots_and_mailboxes_6255_on_mysql_queues : actor_slots_and_mailboxes_6255<MySqlQueueActors>;

[Trait(ActorBackends.Trait, ActorBackends.MySql)]
public class actor_reminders_6257_on_mysql_queues : actor_reminders_6257<MySqlQueueActors>;

[Trait(ActorBackends.Trait, ActorBackends.MySql)]
public class actor_slot_failover_balanced_6260_on_mysql_queues : actor_slot_failover_balanced_6260<MySqlQueueActors>;
