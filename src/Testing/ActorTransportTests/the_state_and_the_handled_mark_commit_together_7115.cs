using ActorTests.LightweightStorage;
using ActorTransportTests.Backends;

namespace ActorTransportTests;

// GH-7115. The lightweight saga tables of the other three relational message stores. They save the state and the
// mark in the same transaction too, one statement at a time: Oracle and SQLite have no command batches, and MySqlConnector's
// batches did not report each command's row count

[Trait(ActorBackends.Trait, ActorBackends.MySql)]
public class the_state_and_the_handled_mark_commit_together_on_mysql
    : the_state_and_the_handled_mark_commit_together<MySqlActors>;

[Trait(ActorBackends.Trait, ActorBackends.Oracle)]
public class the_state_and_the_handled_mark_commit_together_on_oracle
    : the_state_and_the_handled_mark_commit_together<OracleActors>;

[Trait(ActorBackends.Trait, ActorBackends.Sqlite)]
public class the_state_and_the_handled_mark_commit_together_on_sqlite
    : the_state_and_the_handled_mark_commit_together<SqliteQueueActors>;
