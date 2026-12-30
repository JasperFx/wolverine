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
using Wolverine;
using Wolverine.Actors;
using Wolverine.Persistence.Sagas;
using Wolverine.Postgresql;
using Wolverine.RDBMS;
using Wolverine.Runtime;
using Wolverine.Tracking;
using Wolverine.Transports;

namespace ActorTests.Specs;

// GH-6945, GH-7056 (7.5). In Balanced mode the slots of an actor topology on PostgreSQL, SQL Server, MySQL or Oracle queues are
// fenced by default: each slot's listener only reads its queue while it holds a lock the database enforces, so a hung
// owner that wakes up after its slots moved cannot read them next to the new owner. An application can turn the fence
// off, and is warned at startup when it does. Before 7.5 the fence was opt-in, with that warning for every Balanced
// cluster on database queue slots
[BobcatFeature("The database queue fence of a Balanced actor cluster")]
public abstract class the_fence_of_a_balanced_cluster : IAsyncDisposable
{
    private const string Schema = "actor_specs_fence_default";
    private readonly CapturedLog _log = new();
    private IHost? _host;

    public async ValueTask DisposeAsync()
    {
        if (_host == null) return;
        await _host.StopAsync();
        _host.Dispose();
    }

    [BobcatRule("In Balanced mode the owner of an actor slot on a database queue holds the slot's database lock, unless the application turns the fence off")]
    public class fenced_by_default : the_fence_of_a_balanced_cluster
    {
        [BobcatSpec]
        public async Task a_balanced_node_fences_its_slots_by_default()
        {
            await WhenANodeStarts("Balanced", "left unset");

            await ThenEverySlotIsOwnedWithItsFence(ListenerFenceStatus.Held);
            ThenNoWarningNaming("FenceExclusiveDatabaseQueueListeners");
        }

        [BobcatSpec]
        public async Task a_balanced_node_fences_its_slots_when_the_fence_is_turned_on()
        {
            await WhenANodeStarts("Balanced", "turned on");

            await ThenEverySlotIsOwnedWithItsFence(ListenerFenceStatus.Held);
            ThenNoWarningNaming("FenceExclusiveDatabaseQueueListeners");
        }
    }

    [BobcatRule("A Balanced cluster whose fence is turned off holds no database lock for its slots, and logs a warning at startup")]
    public class the_fence_turned_off : the_fence_of_a_balanced_cluster
    {
        [BobcatSpec]
        public async Task a_balanced_node_with_the_fence_turned_off_is_warned_about()
        {
            await WhenANodeStarts("Balanced", "turned off");

            await ThenEverySlotIsOwnedWithItsFence(ListenerFenceStatus.NotFenced);
            ThenAWarningNaming("'fence-default'", "FenceExclusiveDatabaseQueueListeners", "ConcurrencyException");
        }
    }

    [BobcatRule("A single node shares its slots with no one, so by default it holds no lock and is not warned")]
    public class a_single_node : the_fence_of_a_balanced_cluster
    {
        [BobcatSpec]
        public async Task a_solo_node_holds_no_lock_and_logs_nothing()
        {
            await WhenANodeStarts("Solo", "left unset");

            await ThenEverySlotIsOwnedWithItsFence(ListenerFenceStatus.NotFenced);
            ThenNoWarningNaming("FenceExclusiveDatabaseQueueListeners");
        }
    }

    [When("a {mode} node starts with actor slots on PostgreSQL queues, and the fence {fence}")]
    public async Task WhenANodeStarts(string mode, string fence)
    {
        // A node an earlier run left in the node table would hold up the leader
        await new PostgresqlActors().DropSchemasAsync(Schema);

        _host = await Microsoft.Extensions.Hosting.Host.CreateDefaultBuilder()
            .ConfigureLogging(x => x.AddProvider(_log))
            .UseWolverine(opts =>
            {
                opts.ServiceName = "ActorSpecsFenceDefault";
                opts.Durability.Mode = Enum.Parse<DurabilityMode>(mode);

                // A one-node cluster settles in seconds
                opts.Durability.HealthCheckPollingTime = 1.Seconds();
                opts.Durability.NodeReassignmentPollingTime = 1.Seconds();
                opts.Durability.CheckAssignmentPeriod = 1.Seconds();

                if (fence == "turned on") opts.Durability.FenceExclusiveDatabaseQueueListeners = true;
                if (fence == "turned off") opts.Durability.FenceExclusiveDatabaseQueueListeners = false;

                opts.Discovery.DisableConventionalDiscovery().IncludeType(typeof(Gauge));
                opts.PersistMessagesWithPostgresql(Servers.PostgresConnectionString, Schema);
                opts.AddSagaType(typeof(Gauge));
                opts.UseActors(actors =>
                {
                    actors.GlobalPartitioned(t => t.UseShardedPostgresqlQueues("fence-default", 2));
                    actors.ReminderPollingTime = 1.Hours();
                });
                opts.Services.AddResourceSetupOnStartup();
            }).StartAsync();
    }

    [Then("this node owns both slots, and the database fence of each slot's listener is {status}")]
    public async Task ThenEverySlotIsOwnedWithItsFence(ListenerFenceStatus status)
    {
        var runtime = _host!.GetRuntime();
        var slots = runtime.ActorRuntime()!.AllSlots().ToArray();

        // In Balanced mode the leader gives the node its slots a few seconds after it starts
        await SpecAssert.EventuallyAsync("slots owned", () => slots.Count(x => x.IsOwned), 2, timeout: 60.Seconds());

        foreach (var slot in slots)
        {
            await SpecAssert.EventuallyAsync($"fence of {slot.External.Uri}",
                () => runtime.Endpoints.FindListeningAgent(slot.External.Uri)?.FenceStatus.ToString() ?? "(no listener)",
                status.ToString(), timeout: 30.Seconds());
        }
    }

    [Then("a warning naming {first}, {second} and {third} is logged")]
    public void ThenAWarningNaming(string first, string second, string third) =>
        SpecAssert.Fact(_log.Has(LogLevel.Warning, first, second, third), $"a warning names {first}, {second} and {third}");

    [Then("no warning naming {name} is logged")]
    public void ThenNoWarningNaming(string name) =>
        SpecAssert.Fact(!_log.Has(LogLevel.Warning, name), $"no warning names {name}");
}
