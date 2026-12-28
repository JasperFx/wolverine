using Bobcat;
using Bobcat.Engine;
using Bobcat.Xunit;
using JasperFx.Core;
using JasperFx.Resources;
using Microsoft.Extensions.DependencyInjection;
using Microsoft.Extensions.Hosting;
using Microsoft.Extensions.Logging;
using Wolverine;
using Wolverine.Actors;
using Wolverine.Persistence.Sagas;
using Wolverine.RDBMS;
using Wolverine.Sqlite;
using Wolverine.Tracking;
using Wolverine.Transports;

namespace ActorTests.Specs;

// GH-6945 (item 6). A SQLite file is not shared between machines, so actors on SQLite slots run on one node, with no
// second node to keep off a slot. The database queue fence does not cover SQLite, and a node on SQLite slots is neither
// fenced nor warned about the fence
[BobcatFeature("Actors on SQLite slots need no fence")]
public class actors_on_sqlite_slots_need_no_fence : IAsyncDisposable
{
    private readonly CapturedLog _log = new();
    private readonly string _file = Path.Combine(Path.GetTempPath(), $"actor-specs-sqlite-{Guid.NewGuid():N}.db");
    private IHost? _host;

    public async ValueTask DisposeAsync()
    {
        if (_host != null)
        {
            await _host.StopAsync();
            _host.Dispose();
        }

        foreach (var file in new[] { _file, _file + "-wal", _file + "-shm" })
        {
            try
            {
                File.Delete(file);
            }
            catch (IOException)
            {
                // A file still open is the temp directory's to clean up
            }
        }
    }

    [BobcatSpec(Rule = "A single node on SQLite slots needs no fence")]
    public async Task actors_on_sqlite_slots_run_without_a_fence()
    {
        await WhenASingleNodeStartsWithActorSlotsOnSqliteQueues();

        await ThenEverySlotIsOwnedWithItsFence(ListenerFenceStatus.NotFenced);
        ThenNoWarningNaming("FenceExclusiveDatabaseQueueListeners");
    }

    [When("a single node starts with actor slots on SQLite queues")]
    public async Task WhenASingleNodeStartsWithActorSlotsOnSqliteQueues()
    {
        _host = await Microsoft.Extensions.Hosting.Host.CreateDefaultBuilder()
            .ConfigureLogging(x => x.AddProvider(_log))
            .UseWolverine(opts =>
            {
                opts.ServiceName = "ActorSpecsSqliteSlots";

                // A SQLite file has one writer
                opts.Durability.Mode = DurabilityMode.Solo;

                opts.Discovery.DisableConventionalDiscovery().IncludeType(typeof(Gauge));
                opts.UseSqlitePersistenceAndTransport($"Data Source={_file}");
                opts.AddSagaType(typeof(Gauge));
                opts.UseActors(actors =>
                {
                    actors.GlobalPartitioned(t => t.UseShardedSqliteQueues("sqlite_slots", 2));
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

        await SpecAssert.EventuallyAsync("slots owned", () => slots.Count(x => x.IsOwned), 2, timeout: 60.Seconds());

        foreach (var slot in slots)
        {
            await SpecAssert.EventuallyAsync($"fence of {slot.External.Uri}",
                () => runtime.Endpoints.FindListeningAgent(slot.External.Uri)?.FenceStatus.ToString() ?? "(no listener)",
                status.ToString(), timeout: 30.Seconds());
        }
    }

    [Then("no warning naming {name} is logged")]
    public void ThenNoWarningNaming(string name) =>
        SpecAssert.Fact(!_log.Has(LogLevel.Warning, name), $"no warning names {name}");
}
