using ActorTests.Backends;
using ActorTests.Specs;
using IntegrationTests;
using JasperFx.Core;
using JasperFx.Resources;
using Microsoft.Extensions.DependencyInjection;
using Microsoft.Extensions.Hosting;
using Npgsql;
using Shouldly;
using Wolverine;
using Wolverine.Actors;
using Wolverine.RDBMS;
using Wolverine.Runtime;
using Wolverine.Tracking;

namespace ActorTests;

// GH-7125. An actor that parks itself is held in memory at once, and its registry row says so a moment later. Only the node
// that owns its slot knows about it in that moment. ResumeAsync() on another node read the row, found the actor active and
// answered that it is not paused. The moment is held open here with a lock on the row
public class resuming_an_actor_that_just_parked_on_another_node_7125 : IAsyncLifetime
{
    private const string Schema = "actors_7125";
    private static readonly PostgresqlActors Backend = new();

    private readonly List<IHost> _hosts = [];

    public async ValueTask InitializeAsync() => await Backend.DropSchemasAsync(Schema, $"{Schema}_queues");

    public async ValueTask DisposeAsync()
    {
        _hosts.Reverse();
        foreach (var host in _hosts.ToArray())
        {
            host.GetRuntime().Agents.DisableHealthChecks();
            await host.StopAsync();
            host.Dispose();
        }
    }

    private async Task<IHost> startHostAsync()
    {
        var host = await Host.CreateDefaultBuilder()
            .UseWolverine(opts =>
            {
                opts.ServiceName = "ResumeAfterParking";
                opts.Durability.Mode = DurabilityMode.Balanced;
                opts.Durability.HealthCheckPollingTime = 1.Seconds();
                opts.Durability.NodeReassignmentPollingTime = 1.Seconds();
                opts.Durability.CheckAssignmentPeriod = 1.Seconds();
                opts.Durability.StaleNodeTimeout = 3.Seconds();

                opts.Discovery.DisableConventionalDiscovery().IncludeType<Pump>();
                Backend.PersistMessages(opts, Schema, autoPurgeQueues: false);
                opts.AddSagaType<Pump>();

                opts.UseActors(actors =>
                {
                    actors.GlobalPartitioned(t => Backend.UseSlots(opts, t, Schema, "pumps", 2));
                    actors.ReminderRetryDelay = 10.Seconds();

                    // Five failures park a pump
                    actors.ForActor<Pump>(x => x.ParkAfter(5, 1.Minutes()));
                });

                opts.Services.AddResourceSetupOnStartup();
            }).StartAsync(TestContext.Current.CancellationToken);

        _hosts.Add(host);
        return host;
    }

    private static ActorSlot[] slotsOn(IHost host) =>
        host.GetRuntime().ActorRuntime()!.AllSlots().Where(x => x.IsOwned).ToArray();

    [Fact]
    public async Task a_resume_on_another_node_waits_until_the_parking_is_on_the_registry_row()
    {
        var token = TestContext.Current.CancellationToken;
        var one = await startHostAsync();
        var two = await startHostAsync();
        await Poll.UntilAsync(() => slotsOn(one).Length == 1 && slotsOn(two).Length == 1, 60.Seconds());

        // A pump whose slot is on node two, resumed from node one
        var actors = two.GetRuntime().ActorRuntime()!;
        var type = actors.TypeForAlias("pump")!;
        var slotOnTwo = slotsOn(two).Single();
        Guid thePump;
        do
        {
            thePump = Guid.NewGuid();
        } while (actors.SlotFor(type, $"actor://pump/{thePump}", null).Index != slotOnTwo.Index);

        var actor = new Uri($"actor://pump/{thePump}");
        var identity = actor.ToString();
        var registry = one.Services.GetRequiredService<IActorRegistry>();

        await one.MessageBus().SendAsync(new InstallPump(thePump));
        await Poll.UntilAsync(() => slotOnTwo.TryFind(identity, out var installed) && installed.IsRegistered, 60.Seconds());
        slotOnTwo.TryFind(identity, out var activation).ShouldBeTrue();

        await using var conn = new NpgsqlConnection(Servers.PostgresConnectionString);
        await conn.OpenAsync(token);
        await using var held = await conn.BeginTransactionAsync(token);
        await using (var hold = conn.CreateCommand())
        {
            hold.CommandText = $"select status from {Schema}.wolverine_actors where uri = @uri for update";
            hold.Parameters.AddWithValue("uri", identity);
            (await hold.ExecuteScalarAsync(token)).ShouldBe(nameof(ActorStatus.Active));
        }

        for (var i = 0; i < 5; i++) await one.MessageBus().SendAsync(new PumpReading(thePump, -1));
        await Poll.UntilAsync(() => activation.IsParked, 60.Seconds());

        var resume = registry.ResumeAsync(actor, token);

        // Not answered yet: node two is still writing the parking
        await Task.WhenAny(resume, Task.Delay(1.Seconds(), token));
        resume.IsCompleted.ShouldBeFalse(resume.IsCompleted ? (await resume).Message : null);

        await held.RollbackAsync(token);

        var answer = await resume.WaitAsync(30.Seconds(), token);
        answer.Outcome.ShouldBe(ActorControlOutcome.Accepted, answer.Message);
        activation.IsPaused.ShouldBeFalse();
        (await registry.FindAsync(actor, token))!.Record.Status.ShouldBe(ActorStatus.Active);
    }

    [Fact]
    public async Task a_resume_on_another_node_still_refuses_an_actor_that_is_not_paused()
    {
        var token = TestContext.Current.CancellationToken;
        var one = await startHostAsync();
        var two = await startHostAsync();
        await Poll.UntilAsync(() => slotsOn(one).Length == 1 && slotsOn(two).Length == 1, 60.Seconds());

        var actors = two.GetRuntime().ActorRuntime()!;
        var type = actors.TypeForAlias("pump")!;
        var slotOnTwo = slotsOn(two).Single();
        Guid thePump;
        do
        {
            thePump = Guid.NewGuid();
        } while (actors.SlotFor(type, $"actor://pump/{thePump}", null).Index != slotOnTwo.Index);

        var actor = new Uri($"actor://pump/{thePump}");
        var registry = one.Services.GetRequiredService<IActorRegistry>();
        await one.MessageBus().SendAsync(new InstallPump(thePump));
        await Poll.UntilAsync(async () => await registry.FindAsync(actor, token) != null, 60.Seconds());

        var answer = await registry.ResumeAsync(actor, token).WaitAsync(15.Seconds(), token);
        answer.Outcome.ShouldBe(ActorControlOutcome.Refused);
        answer.Message.ShouldBe($"Actor {actor} is not paused");
    }
}
