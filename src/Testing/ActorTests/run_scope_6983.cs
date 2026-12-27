using IntegrationTests;
using Microsoft.Data.SqlClient;
using Npgsql;
using Shouldly;

namespace ActorTests;

// GH-6983. Every name ActorTests uses outside its own database is derived from that database, so the run guard can be
// per database: two runs on two databases share no name on any server
public class run_scope_6983
{
    [Fact]
    public void the_default_database_keeps_every_name_as_it_was()
    {
        RunScope.TagFor("postgres").ShouldBe("");
        RunScope.TagFor("Postgres").ShouldBe("");
    }

    [Fact]
    public void any_other_database_gets_a_short_tag_of_its_own()
    {
        var lane0 = RunScope.TagFor("wolverine_gate_actortests_w0");
        var lane1 = RunScope.TagFor("wolverine_gate_actortests_w1");

        lane0.Length.ShouldBe(7);
        lane0.ShouldStartWith("r");
        lane0.ShouldNotBe(lane1);

        // The same database always gets the same tag, so a run finds what the last run on it left behind
        RunScope.TagFor("wolverine_gate_actortests_w0").ShouldBe(lane0);
    }

    [Fact]
    public void names_outside_the_database_follow_this_runs_database()
    {
        if (RunScope.IsDefault)
        {
            RunScope.BrokerName("actors-specs").ShouldBe("actors-specs");
            RunScope.MySqlDatabase("actor_specs_mysql").ShouldBe("actor_specs_mysql");
            RunScope.SiblingDatabase("efcore_actors_red").ShouldBe("efcore_actors_red");
            RunScope.KafkaConsumerGroup.ShouldBeNull();
        }
        else
        {
            RunScope.BrokerName("actors-specs").ShouldBe($"{RunScope.Tag}-actors-specs");
            RunScope.MySqlDatabase("actor_specs_mysql").ShouldBe($"{RunScope.Tag}_actor_specs_mysql");
            RunScope.SiblingDatabase("efcore_actors_red").ShouldBe($"{Servers.PostgresDatabaseName}_efcore_actors_red");
            RunScope.KafkaConsumerGroup.ShouldBe($"actortests-{RunScope.Tag}");
        }
    }
}

// GH-6983. The guard still keeps a second run off this run's databases, and no longer keeps a run on other databases waiting
public class one_run_at_a_time_6983(OneRunAtATime guard) : TestRunGuardCompliance(guard)
{
    protected override TestRunGuard AnotherRunOfThisSuite() =>
        new OneRunAtATime { MaximumWait = TimeSpan.Zero, Log = TextWriter.Null };

    protected override RunLock NewLock() => new PostgresRunLock(Servers.PostgresConnectionString, RunLockScope.Database);

    [Fact]
    public async Task a_run_on_other_databases_of_the_same_servers_starts_at_once()
    {
        var otherPostgres = new NpgsqlConnectionStringBuilder(Servers.PostgresConnectionString)
        {
            Database = Servers.PostgresDatabaseName + "_other_run"
        }.ConnectionString;
        var otherSqlServer = new SqlConnectionStringBuilder(Servers.SqlServerConnectionString)
        {
            InitialCatalog = Servers.SqlServerDatabaseName + "_other_run"
        }.ConnectionString;

        // This run holds its own databases' locks the whole time (the assembly fixture), and the other run does not wait
        var other = new AnotherRun(OneRunAtATime.LocksFor(otherPostgres, otherSqlServer))
        {
            MaximumWait = TimeSpan.Zero, Log = TextWriter.Null
        };
        await other.InitializeAsync();
        await other.DisposeAsync();
    }

    private sealed class AnotherRun(RunLock[] locks) : TestRunGuard(OneRunAtATime.SuiteName, locks);
}
