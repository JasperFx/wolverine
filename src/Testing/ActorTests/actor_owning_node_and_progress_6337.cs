using IntegrationTests;
using JasperFx.Core;
using JasperFx.Resources;
using Microsoft.Extensions.DependencyInjection;
using Microsoft.Extensions.Hosting;
using Shouldly;
using Wolverine;
using Wolverine.Actors;
using Wolverine.RDBMS;
using Wolverine.Runtime;
using Wolverine.Tracking;

using ActorTests.Backends;

namespace ActorTests;

// GH-6337. Where an actor is, and how far its step is, read from a node that does not own the actor's slot
public abstract class actor_owning_node_and_progress_6337<TBackend> : IAsyncLifetime where TBackend : IActorBackend, new()
{
    protected static readonly TBackend Backend = new();

    private static readonly string Schema = Backend.SchemaFor("actors_6337");

    private readonly List<IHost> _hosts = [];

    public async ValueTask InitializeAsync()
    {
        BackfillActor.Reset();
        await Backend.DropSchemasAsync(Schema, $"{Schema}_queues");
    }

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
                opts.ServiceName = "ActorOwningNode";
                opts.Durability.Mode = DurabilityMode.Balanced;
                opts.Durability.HealthCheckPollingTime = 1.Seconds();
                opts.Durability.NodeReassignmentPollingTime = 1.Seconds();
                opts.Durability.CheckAssignmentPeriod = 1.Seconds();
                opts.Durability.StaleNodeTimeout = 3.Seconds();

                opts.Discovery.DisableConventionalDiscovery().IncludeType<BackfillActor>();

                Backend.PersistMessages(opts, Schema, autoPurgeQueues: false);
                opts.AddSagaType<BackfillActor>();

                opts.UseActors(actors => actors.GlobalPartitioned(t => Backend.UseSlots(opts, t, Schema, "owned", 2)));

                opts.Services.AddResourceSetupOnStartup();
            }).StartAsync(TestContext.Current.CancellationToken);

        _hosts.Add(host);
        return host;
    }

    private static ActorSlot[] slotsOn(IHost host) =>
        host.GetRuntime().ActorRuntime()!.AllSlots().Where(x => x.IsOwned).ToArray();

    [Fact]
    public async Task the_snapshot_names_the_owning_node_and_progress_is_read_from_it()
    {
        var one = await startHostAsync();
        var two = await startHostAsync();

        await Poll.UntilAsync(() => slotsOn(one).Length == 1 && slotsOn(two).Length == 1, 60.Seconds());

        // An actor whose slot is on node two
        var actors = one.GetRuntime().ActorRuntime()!;
        var type = actors.TypeForAlias("backfill")!;
        var slotOnTwo = slotsOn(two).Single().Index;
        Guid id;
        do
        {
            id = Guid.NewGuid();
        } while (actors.SlotFor(type, $"actor://backfill/{id}", null).Index != slotOnTwo);

        var actor = new Uri($"actor://backfill/{id}");
        await one.MessageBus().SendAsync(new StartBackfill(id));
        await one.MessageBus().SendAsync(new RunBackfill(id, 2000));

        var onTwo = two.Services.GetRequiredService<IActorRegistry>();
        await Poll.UntilAsync(() => onTwo.ProgressOf(actor)?.Processed >= 3, 60.Seconds());

        var registry = one.Services.GetRequiredService<IActorRegistry>();

        // Node one does not have it, and knows which node does
        var snapshot = await registry.FindAsync(actor, TestContext.Current.CancellationToken);
        snapshot.ShouldNotBeNull();
        snapshot.LoadedOnThisNode.ShouldBeFalse();
        snapshot.OwningNodeNumber.ShouldBe(two.GetRuntime().Options.Durability.AssignedNodeNumber);

        // The local read knows nothing here; the async read asks the owner
        registry.ProgressOf(actor).ShouldBeNull();
        var progress = await registry.ProgressAsync(actor, TestContext.Current.CancellationToken);
        progress.ShouldNotBeNull();
        progress.Processed.ShouldBeGreaterThanOrEqualTo(3);
        progress.Total.ShouldBe(2000);
        progress.NodeNumber.ShouldBe(two.GetRuntime().Options.Durability.AssignedNodeNumber);

        (await registry.CancelStepAsync(actor, TestContext.Current.CancellationToken)).Outcome
            .ShouldBe(ActorControlOutcome.Accepted);
        await Poll.UntilAsync(() => BackfillActor.CancelledAt.ContainsKey(id), 30.Seconds());
    }
}

// The backends this specification runs on
public class actor_owning_node_and_progress_6337_on_postgresql : actor_owning_node_and_progress_6337<PostgresqlActors>;

public class actor_owning_node_and_progress_6337_on_sqlserver : actor_owning_node_and_progress_6337<SqlServerActors>;
