using ActorTests.Backends;
using Bobcat;
using Bobcat.Engine;
using Bobcat.Xunit;
using IntegrationTests;
using JasperFx.Core;
using JasperFx.Resources;
using Microsoft.Extensions.DependencyInjection;
using Microsoft.Extensions.Hosting;
using Microsoft.Extensions.Logging;
using Npgsql;
using Wolverine;
using Wolverine.Actors;
using Wolverine.Persistence.Sagas;
using Wolverine.Postgresql;
using Wolverine.RDBMS;

namespace ActorTests.Specs;

// GH-7061 (7.5). Each slot of an actor topology runs up to MaxConcurrentActorsPerSlot actor messages at once, and each
// holds a database connection for its transaction. A node that may own every slot can therefore ask for slots x
// MaxConcurrentActorsPerSlot connections at once: past the message store's connection pool, handlers wait for a
// connection, and those that wait past the pool's timeout fail and, after their retries, are dead-lettered (the perf rig
// lost 1,431 of 10,000 new actors that way with 4 slots x 50 against Npgsql's default pool of 100). Until a per-node
// activation budget exists (GH-6942), the node warns at startup, naming the numbers and the two ways out
[BobcatFeature("A connection pool smaller than the actors' concurrency")]
public class a_connection_pool_smaller_than_the_actors_concurrency : IAsyncDisposable
{
    private const string Schema = "actor_specs_pool_budget";
    private readonly CapturedLog _log = new();
    private IHost? _host;

    public async ValueTask DisposeAsync()
    {
        if (_host == null) return;
        await _host.StopAsync();
        _host.Dispose();
    }

    [BobcatSpec(Rule = "A node warns at startup when its actor slots can run more actor messages at once than its message store's connection pool holds")]
    public async Task more_concurrent_actors_than_pooled_connections_is_warned_about()
    {
        await WhenANodeStarts(2, 50, 10);

        ThenAWarningNaming("'pool-budget'", "2 slots x MaxConcurrentActorsPerSlot 50 = 100", "pool of 10");
        ThenAWarningNaming("Max Pool Size", "MaxConcurrentActorsPerSlot", "dead-lettered");
    }

    [BobcatSpec(Rule = "A node warns at startup when its actor slots can run more actor messages at once than its message store's connection pool holds")]
    public async Task concurrency_within_the_pool_is_not_warned_about()
    {
        await WhenANodeStarts(2, 4, 10);

        ThenNoWarningNaming("MaxConcurrentActorsPerSlot");
    }

    [BobcatSpec(Rule = "A connection string without Max Pool Size has the driver's default pool of 100")]
    public async Task the_default_pool_of_100_is_assumed_when_none_is_set()
    {
        await WhenANodeStartsWithTheDefaultPool(4, 50);

        ThenAWarningNaming("'pool-budget'", "4 slots x MaxConcurrentActorsPerSlot 50 = 200", "pool of 100");
    }

    [When("a node starts with {slots} actor slots on PostgreSQL queues, MaxConcurrentActorsPerSlot {limit}, and a connection pool of {pool}")]
    public Task WhenANodeStarts(int slots, int limit, int pool) => startAsync(slots, limit, pool);

    [When("a node starts with {slots} actor slots on PostgreSQL queues, MaxConcurrentActorsPerSlot {limit}, and no Max Pool Size in its connection string")]
    public Task WhenANodeStartsWithTheDefaultPool(int slots, int limit) => startAsync(slots, limit, null);

    private async Task startAsync(int slots, int limit, int? pool)
    {
        // A node an earlier run left in the node table would hold up the leader
        await new PostgresqlActors().DropSchemasAsync(Schema);

        var builder = new NpgsqlConnectionStringBuilder(Servers.PostgresConnectionString);
        builder.Remove("Maximum Pool Size");
        if (pool.HasValue) builder.MaxPoolSize = pool.Value;

        _host = await Microsoft.Extensions.Hosting.Host.CreateDefaultBuilder()
            .ConfigureLogging(x => x.AddProvider(_log))
            .UseWolverine(opts =>
            {
                opts.ServiceName = "ActorSpecsPoolBudget";
                opts.Durability.Mode = DurabilityMode.Solo;

                opts.Discovery.DisableConventionalDiscovery().IncludeType(typeof(Gauge));
                opts.PersistMessagesWithPostgresql(builder.ConnectionString, Schema);
                opts.AddSagaType(typeof(Gauge));
                opts.UseActors(actors =>
                {
                    actors.MaxConcurrentActorsPerSlot = limit;
                    actors.GlobalPartitioned(t => t.UseShardedPostgresqlQueues("pool-budget", slots));
                    actors.ReminderPollingTime = 1.Hours();
                });
                opts.Services.AddResourceSetupOnStartup();
            }).StartAsync();
    }

    [Then("a warning naming {first}, {second} and {third} is logged")]
    public void ThenAWarningNaming(string first, string second, string third) =>
        SpecAssert.Fact(_log.Has(LogLevel.Warning, first, second, third), $"a warning names {first}, {second} and {third}");

    [Then("no warning naming {name} is logged")]
    public void ThenNoWarningNaming(string name) =>
        SpecAssert.Fact(!_log.Has(LogLevel.Warning, name), $"no warning names {name}");
}
