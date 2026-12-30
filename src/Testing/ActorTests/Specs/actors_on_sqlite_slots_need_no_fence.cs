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
public abstract class actors_on_sqlite_slots_need_no_fence : IAsyncDisposable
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

    [BobcatRule("A single node on SQLite slots needs no fence")]
    public class no_fence_is_needed : actors_on_sqlite_slots_need_no_fence
    {
        [BobcatSpec]
        public async Task actors_on_sqlite_slots_run_without_a_fence()
        {
            await WhenASingleNodeStartsWithActorSlotsOnSqliteQueues();

            await ThenEverySlotIsOwnedWithItsFence(ListenerFenceStatus.NotFenced);
            ThenNoWarningNaming("FenceExclusiveDatabaseQueueListeners");
        }
    }

    [BobcatRule("On SQLite slots, the first message to a new actor is handled at once")]
    public class the_first_message : actors_on_sqlite_slots_need_no_fence
    {
        // GH-7071. The first message to a new actor used to wait about 30 seconds on "database is locked" while the actor
        // registry wrote the actor's row
        [BobcatSpec]
        public async Task the_first_message_to_a_new_actor_on_sqlite_slots_is_handled_at_once()
        {
            await WhenASingleNodeStartsWithActorSlotsOnSqliteQueues();
            await ThenEverySlotIsOwnedWithItsFence(ListenerFenceStatus.NotFenced);

            await WhenANewDeviceIsRegistered();

            ThenTheMessageWasHandledWithinSeconds(5);
            await ThenTheActorRegistryHasTheDevice();
            ThenNoWarningNaming("database is locked");
        }
    }

    private readonly Guid _device = Guid.NewGuid();
    private TimeSpan _handledIn;

    // A device declares a reminder, which the message that starts it writes in the actor's own transaction
    [When("a message registers a new device")]
    public async Task WhenANewDeviceIsRegistered()
    {
        var stopwatch = System.Diagnostics.Stopwatch.StartNew();
        await _host!.TrackActivity().Timeout(90.Seconds()).IncludeExternalTransports()
            .ExecuteAndWaitAsync(c => c.SendAsync(new RegisterDevice(_device)));
        _handledIn = stopwatch.Elapsed;
    }

    [Then("the message was handled within {seconds} seconds")]
    public void ThenTheMessageWasHandledWithinSeconds(int seconds) =>
        SpecAssert.Fact(_handledIn < seconds.Seconds(),
            $"handled within {seconds} seconds (took {_handledIn.TotalSeconds:F1} seconds)");

    [Then("the actor registry has the device")]
    public async Task ThenTheActorRegistryHasTheDevice()
    {
        var runtime = _host!.GetRuntime();
        var identity = runtime.ActorRuntime()!.TypeFor(typeof(Device))!.IdentityFor(ActorIdentity.IdToString(_device), null);

        await SpecAssert.EventuallyAsync("the device's registry row",
            async () => await runtime.Storage.Actors.FindAsync(identity, CancellationToken.None) != null, true,
            timeout: 5.Seconds());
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

                opts.Discovery.DisableConventionalDiscovery().IncludeType(typeof(Gauge)).IncludeType(typeof(Device));
                opts.UseSqlitePersistenceAndTransport($"Data Source={_file}");
                opts.AddSagaType(typeof(Gauge));
                opts.AddSagaType(typeof(Device));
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
