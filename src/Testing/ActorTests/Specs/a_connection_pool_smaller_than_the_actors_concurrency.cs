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
using Wolverine.Tracking;

namespace ActorTests.Specs;

// GH-7061 (7.5). Each slot of an actor topology runs up to MaxConcurrentActorsPerSlot actor messages at once, and each
// holds a database connection for its transaction. A node that may own every slot can therefore ask for slots x
// MaxConcurrentActorsPerSlot connections at once: past the message store's connection pool, handlers wait for a
// connection, and those that wait past the pool's timeout fail and, after their retries, are dead-lettered (the perf rig
// lost 1,431 of 10,000 new actors that way with 4 slots x 50 against Npgsql's default pool of 100).
// GH-7061, the activation budget: a node runs no more actor messages at once than its pool can serve
// (ActorOptions.MaxConcurrentActorMessagesPerNode, sized from the pool unless set), and one whose budget is turned off or
// set past the pool is warned at startup, naming the numbers and the ways out
[BobcatFeature("A connection pool smaller than the actors' concurrency")]
public abstract class a_connection_pool_smaller_than_the_actors_concurrency : IAsyncDisposable
{
    private const string Schema = "actor_specs_pool_budget";
    private readonly CapturedLog _log = new();
    private IHost? _host;
    private ITrackedSession? _burst;

    public async ValueTask DisposeAsync()
    {
        if (_host == null) return;
        await _host.StopAsync();
        _host.Dispose();
    }

    [BobcatRule("A node runs no more actor messages at once than its connection pool can serve, so a burst of new actors waits for a place instead of failing")]
    public class the_budget_of_a_node : a_connection_pool_smaller_than_the_actors_concurrency
    {
        [BobcatSpec]
        public async Task a_burst_of_new_actors_larger_than_the_pool_is_started_in_full()
        {
            await WhenANodeStarts(2, 50, 10, "left unset");

            await WhenGaugesAreInstalledAtOnce(200);

            ThenEveryGaugeStartedAndNoneWasDeadLettered(200);
        }

        [BobcatSpec]
        public async Task the_budget_is_sized_from_the_pool_and_nothing_is_warned_about()
        {
            await WhenANodeStarts(2, 50, 10, "left unset");

            ThenTheNodesActorMessageBudgetIs("6");
            ThenNoWarningNaming("MaxConcurrentActorsPerSlot");
        }
    }

    [BobcatRule("A connection string without Max Pool Size has the driver's default pool of 100")]
    public class the_drivers_default_pool : a_connection_pool_smaller_than_the_actors_concurrency
    {
        [BobcatSpec]
        public async Task the_default_pool_of_100_gives_a_budget_of_80()
        {
            await WhenANodeStartsWithTheDefaultPool(4, 50);

            ThenTheNodesActorMessageBudgetIs("80");
            ThenNoWarningNaming("MaxConcurrentActorsPerSlot");
        }
    }

    [BobcatRule("MaxConcurrentActorMessagesPerNode sets the budget, and 0 turns it off")]
    public class a_budget_of_ones_own : a_connection_pool_smaller_than_the_actors_concurrency
    {
        [BobcatSpec]
        public async Task an_explicit_budget_is_used_as_it_is()
        {
            await WhenANodeStarts(2, 50, 10, "5");

            ThenTheNodesActorMessageBudgetIs("5");
            ThenNoWarningNaming("MaxConcurrentActorsPerSlot");
        }
    }

    [BobcatRule("A node warns at startup when its actors can run more messages at once than its connection pool holds")]
    public class the_warning_at_startup : a_connection_pool_smaller_than_the_actors_concurrency
    {
        [BobcatSpec]
        public async Task a_budget_turned_off_past_the_pool_is_warned_about()
        {
            await WhenANodeStarts(2, 50, 10, "0");

            ThenTheNodesActorMessageBudgetIs("none");
            ThenAWarningNaming("'pool-budget' with 2 slots x MaxConcurrentActorsPerSlot 50 = 100", "MaxConcurrentActorMessagesPerNode turned off", "pool of 10");
            ThenAWarningNaming("Max Pool Size", "MaxConcurrentActorMessagesPerNode", "dead-lettered");
        }

        [BobcatSpec]
        public async Task a_budget_set_past_the_pool_is_warned_about()
        {
            await WhenANodeStarts(2, 50, 10, "40");

            ThenAWarningNaming("can run 40 actor messages at once", "MaxConcurrentActorMessagesPerNode 40", "pool of 10");
        }

        [BobcatSpec]
        public async Task concurrency_within_the_pool_is_not_warned_about()
        {
            await WhenANodeStarts(2, 4, 10, "0");

            ThenNoWarningNaming("MaxConcurrentActorsPerSlot");
        }
    }

    [When("a node starts with {slots} actor slots on PostgreSQL queues, MaxConcurrentActorsPerSlot {limit}, a connection pool of {pool}, and MaxConcurrentActorMessagesPerNode {budget}")]
    public Task WhenANodeStarts(int slots, int limit, int pool, string budget) => startAsync(slots, limit, pool, budget);

    [When("a node starts with {slots} actor slots on PostgreSQL queues, MaxConcurrentActorsPerSlot {limit}, and no Max Pool Size in its connection string")]
    public Task WhenANodeStartsWithTheDefaultPool(int slots, int limit) => startAsync(slots, limit, null, "left unset");

    private async Task startAsync(int slots, int limit, int? pool, string budget)
    {
        // A node an earlier run left in the node table would hold up the leader
        await new PostgresqlActors().DropSchemasAsync(Schema);

        var builder = new NpgsqlConnectionStringBuilder(Servers.PostgresConnectionString);
        builder.Remove("Maximum Pool Size");
        if (pool.HasValue)
        {
            builder.MaxPoolSize = pool.Value;

            // A handler that waits for a connection past this fails, so the burst is quick to go wrong
            builder.Timeout = 2;
        }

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
                    if (budget != "left unset") actors.MaxConcurrentActorMessagesPerNode = int.Parse(budget);
                    actors.GlobalPartitioned(t => t.UseShardedPostgresqlQueues("pool-budget", slots));
                    actors.ReminderPollingTime = 1.Hours();
                });
                opts.Services.AddResourceSetupOnStartup();
            }).StartAsync();
    }

    [When("{count} gauges are installed at the same moment")]
    public async Task WhenGaugesAreInstalledAtOnce(int count)
    {
        var ids = Enumerable.Range(0, count).Select(_ => Guid.NewGuid()).ToArray();
        _burst = await _host!.TrackActivity().Timeout(120.Seconds()).DoNotAssertOnExceptionsDetected()
            .IncludeExternalTransports()
            .ExecuteAndWaitAsync(c => Task.WhenAll(ids.Select(id => c.SendAsync(new InstallGauge(id)).AsTask())));
    }

    [Then("all {count} gauges started, and none of their starts was dead-lettered")]
    public void ThenEveryGaugeStartedAndNoneWasDeadLettered(int count)
    {
        SpecAssert.Check("dead-lettered", _burst!.MovedToErrorQueue.MessagesOf<InstallGauge>().Count(), 0);
        SpecAssert.Check("started", _burst.MessageSucceeded.MessagesOf<InstallGauge>().Select(x => x.GaugeId).Distinct().Count(),
            count);
    }

    [Then("the node's budget of actor messages at once is {budget}")]
    public void ThenTheNodesActorMessageBudgetIs(string budget) =>
        SpecAssert.Check("budget", _host!.GetRuntime().ActorRuntime()!.MessageBudget.Limit?.ToString() ?? "none", budget);

    [Then("a warning naming {first}, {second} and {third} is logged")]
    public void ThenAWarningNaming(string first, string second, string third) =>
        SpecAssert.Fact(_log.Has(LogLevel.Warning, first, second, third), $"a warning names {first}, {second} and {third}");

    [Then("no warning naming {name} is logged")]
    public void ThenNoWarningNaming(string name) =>
        SpecAssert.Fact(!_log.Has(LogLevel.Warning, name), $"no warning names {name}");
}
