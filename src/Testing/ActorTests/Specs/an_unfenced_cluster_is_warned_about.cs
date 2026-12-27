using Bobcat;
using Bobcat.Engine;
using Bobcat.Xunit;
using IntegrationTests;
using JasperFx.Core;
using JasperFx.Resources;
using Microsoft.Extensions.DependencyInjection;
using Microsoft.Extensions.Hosting;
using Microsoft.Extensions.Logging;
using Wolverine;
using Wolverine.Actors;
using Wolverine.Persistence.Sagas;
using Wolverine.Postgresql;
using Wolverine.RDBMS;

namespace ActorTests.Specs;

// GH-6945 (8.1). The database queue fence stays opt-in. A Balanced cluster that shares actor slots on database queues
// without it is warned about at startup, since a hung owner can then read a slot next to its new owner
[BobcatFeature("An unfenced actor cluster is warned about")]
public class an_unfenced_cluster_is_warned_about : IAsyncDisposable
{
    private const string Schema = "actor_specs_fence_warning";
    private readonly CapturedLog _log = new();
    private IHost? _host;

    public async ValueTask DisposeAsync()
    {
        if (_host == null) return;
        await _host.StopAsync();
        _host.Dispose();
    }

    [BobcatSpec(Rule = "A Balanced cluster with actor slots on database queues and the fence off logs a warning at startup")]
    public async Task an_unfenced_balanced_cluster_logs_a_warning()
    {
        await WhenANodeStarts("Balanced", "off");

        ThenAWarningNaming("'fence-warning'", "FenceExclusiveDatabaseQueueListeners");
    }

    [BobcatSpec(Rule = "A Balanced cluster with actor slots on database queues and the fence off logs a warning at startup")]
    public async Task a_fenced_balanced_cluster_logs_nothing()
    {
        await WhenANodeStarts("Balanced", "on");

        ThenNoWarningNaming("FenceExclusiveDatabaseQueueListeners");
    }

    [BobcatSpec(Rule = "A single node shares its slots with no one, so it needs no fence")]
    public async Task a_solo_node_logs_nothing()
    {
        await WhenANodeStarts("Solo", "off");

        ThenNoWarningNaming("FenceExclusiveDatabaseQueueListeners");
    }

    [When("a {mode} node starts with actor slots on PostgreSQL queues and the fence {fence}")]
    public async Task WhenANodeStarts(string mode, string fence)
    {
        _host = await Microsoft.Extensions.Hosting.Host.CreateDefaultBuilder()
            .ConfigureLogging(x => x.AddProvider(_log))
            .UseWolverine(opts =>
            {
                opts.Durability.Mode = Enum.Parse<DurabilityMode>(mode);
                opts.Durability.FenceExclusiveDatabaseQueueListeners = fence == "on";
                opts.Discovery.DisableConventionalDiscovery().IncludeType(typeof(Gauge));
                opts.PersistMessagesWithPostgresql(Servers.PostgresConnectionString, Schema);
                opts.AddSagaType(typeof(Gauge));
                opts.UseActors(actors =>
                {
                    actors.GlobalPartitioned(t => t.UseShardedPostgresqlQueues("fence-warning", 2));
                    actors.ReminderPollingTime = 1.Hours();
                });
                opts.Services.AddResourceSetupOnStartup();
            }).StartAsync();
    }

    [Then("a warning naming {first} and {second} is logged")]
    public void ThenAWarningNaming(string first, string second) =>
        SpecAssert.Fact(_log.Has(LogLevel.Warning, first, second), $"a warning names {first} and {second}");

    [Then("no warning naming {name} is logged")]
    public void ThenNoWarningNaming(string name) =>
        SpecAssert.Fact(!_log.Has(LogLevel.Warning, name), $"no warning names {name}");
}
