using ActorTests.Backends;

namespace ActorTests;

// GH-7056. The specifications that run on every slot transport, with the slots on Oracle queues
// (UseShardedOracleQueues) and the message store in Oracle. CIActors leaves them out; CIActorsOracle runs them

[Trait(ActorBackends.Trait, ActorBackends.Oracle)]
public class actor_slots_and_mailboxes_6255_on_oracle_queues : actor_slots_and_mailboxes_6255<OracleQueueActors>;

[Trait(ActorBackends.Trait, ActorBackends.Oracle)]
public class actor_reminders_6257_on_oracle_queues : actor_reminders_6257<OracleQueueActors>;

[Trait(ActorBackends.Trait, ActorBackends.Oracle)]
public class actor_slot_failover_balanced_6260_on_oracle_queues : actor_slot_failover_balanced_6260<OracleQueueActors>;

[Trait(ActorBackends.Trait, ActorBackends.Oracle)]
public class reply_tokens_7088_on_oracle_queues : reply_tokens_7088<OracleQueueActors>;
