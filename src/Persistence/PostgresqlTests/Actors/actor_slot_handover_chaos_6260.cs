using IntegrationTests;
using JasperFx.Core;
using JasperFx.Resources;
using Microsoft.Extensions.Hosting;
using Npgsql;
using Shouldly;
using Wolverine;
using Wolverine.Postgresql;
using Wolverine.RDBMS;
using Wolverine.Runtime;
using Wolverine.Tracking;
using Xunit;

namespace PostgresqlTests.Actors;

// GH-6260. A deterministic version of the chaos rig's "drain timeout expires with a handler still running" scenario:
// the slot moves while an actor's handler is stuck, the next owner runs the actor's next message, and the late writer's
// save from its stale copy must fail the version check rather than overwrite the newer state. Nothing is lost and
// nothing is applied twice
[Collection("actors")]
public class actor_slot_handover_chaos_6260 : IAsyncLifetime
{
    private const string Schema = "actors_6260";

    private IHost _host = null!;

    public async ValueTask InitializeAsync()
    {
        CounterActor.Reset();

        _host = await Host.CreateDefaultBuilder()
            .UseWolverine(opts =>
            {
                opts.Durability.Mode = DurabilityMode.Solo;

                // The old owner gives up waiting for the stuck handler quickly
                opts.Durability.DrainTimeout = 1.Seconds();

                opts.Discovery.DisableConventionalDiscovery().IncludeType<CounterActor>();

                opts.PersistMessagesWithPostgresql(Servers.PostgresConnectionString, Schema)
                    .EnableMessageTransport(x => x.TransportSchemaName($"{Schema}_queues").AutoProvision().AutoPurgeOnStartup());
                opts.AddSagaType<CounterActor>();

                opts.UseActors(actors => actors.GlobalPartitioned(t => ActorSlots.Use(opts, t, Schema, "handover", 1)));
            }).StartAsync();

        await _host.ResetResourceState();
    }

    public async ValueTask DisposeAsync()
    {
        CounterActor.Release();
        await _host.StopAsync();
        _host.Dispose();
    }

    [Fact]
    public async Task a_late_writer_from_the_old_owner_fails_the_version_check_and_nothing_is_lost()
    {
        var runtime = _host.GetRuntime();
        var id = Guid.NewGuid();
        await _host.TrackActivity().IncludeExternalTransports().Timeout(30.Seconds())
            .SendMessageAndWaitAsync(new StartCounter(id));

        // The old owner's handler is stuck holding the copy it took from memory
        CounterActor.Hold();
        await _host.MessageBus().SendAsync(new SlowIncrement(id));
        await CounterActor.Holding.Task.WaitAsync(30.Seconds(), TestContext.Current.CancellationToken);

        // The slot moves: the drain times out with the handler still running, the actors are forgotten, and the slot
        // starts again with nothing in memory
        var slot = runtime.Actors!.AllSlots().Single();
        await runtime.Endpoints.StopListenerAsync(slot.External, CancellationToken.None);
        await runtime.Endpoints.StartListenerAsync(slot.External, CancellationToken.None);

        // The new owner runs the actor's next message against a fresh load
        await _host.TrackActivity().IncludeExternalTransports().Timeout(30.Seconds())
            .SendMessageAndWaitAsync(new Increment(id, 1));
        (await readCountAsync(id)).ShouldBe(1);

        // The late writer wakes up: its save from the stale copy fails the version check, and its retry loads the
        // newer state, so both increments are applied exactly once
        CounterActor.Release();
        await Poll.UntilAsync(async () => await readCountAsync(id) == 2, 30.Seconds());

        CounterActor.SlowRuns[id].ShouldBe(2);
        await Task.Delay(500, TestContext.Current.CancellationToken);
        (await readCountAsync(id)).ShouldBe(2);
    }

    private static async Task<int> readCountAsync(Guid id)
    {
        await using var conn = new NpgsqlConnection(Servers.PostgresConnectionString);
        await conn.OpenAsync();
        await using var cmd = conn.CreateCommand();
        cmd.CommandText = $"select body ->> 'Count' from {Schema}.counteractor_saga where id = @id";
        cmd.Parameters.AddWithValue("id", id);
        return int.Parse((string)(await cmd.ExecuteScalarAsync())!);
    }
}
