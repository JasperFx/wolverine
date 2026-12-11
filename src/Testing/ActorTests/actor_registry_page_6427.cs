using IntegrationTests;
using JasperFx.Core;
using JasperFx.Resources;
using Microsoft.Extensions.DependencyInjection;
using Microsoft.Extensions.Hosting;
using Shouldly;
using Wolverine;
using Wolverine.Actors;
using Wolverine.Attributes;
using Wolverine.RDBMS;
using Wolverine.Runtime;
using Wolverine.Tracking;

using ActorTests.Backends;

namespace ActorTests;

// GH-6427. The registry as a list: a page of snapshots with each actor's slot and owning node, counts by type, status,
// slot and node, ordering by last activity and a filter on the id's prefix. Two Balanced nodes and two slots, so the
// placement is real
public abstract class actor_registry_page_6427<TBackend> : IAsyncLifetime where TBackend : IActorBackend, new()
{
    protected static readonly TBackend Backend = new();

    private static readonly string Schema = Backend.SchemaFor("actors_6427");

    private readonly List<IHost> _hosts = [];
    private IHost _one = null!;
    private IHost _two = null!;

    public async ValueTask InitializeAsync()
    {
        await Backend.DropSchemasAsync(Schema, $"{Schema}_queues");

        _one = await startHostAsync();
        _two = await startHostAsync();

        await Poll.UntilAsync(() => slotsOn(_one).Length == 1 && slotsOn(_two).Length == 1, 60.Seconds());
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
                opts.ServiceName = "ActorRegistryPage";
                opts.Durability.Mode = DurabilityMode.Balanced;
                opts.Durability.HealthCheckPollingTime = 1.Seconds();
                opts.Durability.NodeReassignmentPollingTime = 1.Seconds();
                opts.Durability.CheckAssignmentPeriod = 1.Seconds();
                opts.Durability.StaleNodeTimeout = 3.Seconds();

                opts.Discovery.DisableConventionalDiscovery().IncludeType<RosterActor>();

                Backend.PersistMessages(opts, Schema, autoPurgeQueues: false);
                opts.AddSagaType<RosterActor>();

                opts.UseActors(actors =>
                {
                    actors.GlobalPartitioned(t => Backend.UseSlots(opts, t, Schema, "roster", 2));

                    // A stopped actor keeps a Completed row, so the counts show one
                    actors.ForActor<RosterActor>(x => x.KeepCompletedFor = 1.Hours());
                });

                opts.Services.AddResourceSetupOnStartup();
            }).StartAsync(TestContext.Current.CancellationToken);

        _hosts.Add(host);
        return host;
    }

    private static ActorSlot[] slotsOn(IHost host) =>
        host.GetRuntime().ActorRuntime()!.AllSlots().Where(x => x.IsOwned).ToArray();

    private IActorRegistry theRegistry => _one.Services.GetRequiredService<IActorRegistry>();

    private int nodeNumberOf(IHost host) => host.GetRuntime().Options.Durability.AssignedNodeNumber;

    // The node that owns a slot right now, by the slot listeners actually running
    private int nodeOwning(int slot) => slotsOn(_one).Single().Index == slot ? nodeNumberOf(_one) : nodeNumberOf(_two);

    private static int slotOf(string id) =>
        ActorIdentity.SlotFor(ActorIdentity.PlacementHash($"actor://roster/{Uri.EscapeDataString(id)}"), 2);

    private async Task startAsync(params string[] ids)
    {
        foreach (var id in ids)
        {
            await _one.MessageBus().SendAsync(new StartRoster(id));
        }

        await waitForRegisteredAsync(ids.Length);
    }

    private Task waitForRegisteredAsync(int count) =>
        Poll.UntilAsync(async () => (await theRegistry.QueryAsync(new ActorQuery { Alias = "roster" })).TotalCount == count,
            60.Seconds());

    [Fact]
    public async Task a_snapshot_page_names_each_actors_slot_and_owning_node()
    {
        // Three actors in each slot
        var ids = new List<string>();
        for (var i = 0; ids.Count(x => slotOf(x) == 0) < 3 || ids.Count(x => slotOf(x) == 1) < 3; i++)
        {
            var id = $"placed-{i:D3}";
            if (ids.Count(x => slotOf(x) == slotOf(id)) < 3) ids.Add(id);
        }

        await startAsync(ids.ToArray());

        var query = new ActorQuery { Alias = "roster", PageSize = 4 };

        // The persisted node assignments catch up with the slot listeners
        await Poll.UntilAsync(async () =>
        {
            var page = await theRegistry.QuerySnapshotsAsync(query);
            return page.Actors.All(x => x.OwningNodeNumber == nodeOwning(x.Slot));
        }, 60.Seconds());

        var first = await theRegistry.QuerySnapshotsAsync(query, TestContext.Current.CancellationToken);
        var second = await theRegistry.QuerySnapshotsAsync(query with { PageNumber = 2 },
            TestContext.Current.CancellationToken);

        first.TotalCount.ShouldBe(6);
        first.PageNumber.ShouldBe(1);
        first.PageSize.ShouldBe(4);
        first.Actors.Count.ShouldBe(4);
        second.TotalCount.ShouldBe(6);
        second.Actors.Count.ShouldBe(2);

        // The same rows, in the same order, as the plain page
        var all = first.Actors.Concat(second.Actors).ToArray();
        all.Select(x => x.Record.Id).ShouldBe(ids.Order(StringComparer.Ordinal).ToArray());

        var oneOwns = slotsOn(_one).Single().Index;
        foreach (var snapshot in all)
        {
            snapshot.Slot.ShouldBe(slotOf(snapshot.Record.Id));
            snapshot.Slot.ShouldBe(ActorIdentity.SlotFor(snapshot.Record.PlacementHash, 2));
            snapshot.OwningNodeNumber.ShouldBe(nodeOwning(snapshot.Slot));

            // Only what node one has in memory
            snapshot.LoadedOnThisNode.ShouldBe(snapshot.Slot == oneOwns);
        }

        // Both nodes carry actors
        all.Select(x => x.OwningNodeNumber).Distinct().Count().ShouldBe(2);

        // And the counts by slot and by node say the same
        var topology = _one.GetRuntime().ActorRuntime()!.TypeForAlias("roster")!.Topology.Name;
        var bySlot = await theRegistry.CountBySlotAsync(token: TestContext.Current.CancellationToken);
        bySlot.OrderBy(x => x.Slot).ShouldBe([
            new ActorSlotCount("roster", 0, ActorStatus.Active, 3) { Topology = topology, OwningNodeNumber = nodeOwning(0) },
            new ActorSlotCount("roster", 1, ActorStatus.Active, 3) { Topology = topology, OwningNodeNumber = nodeOwning(1) }
        ]);

        var byNode = await theRegistry.CountByNodeAsync(token: TestContext.Current.CancellationToken);
        byNode.OrderBy(x => x.OwningNodeNumber).ShouldBe(new[]
        {
            new ActorNodeCount(nodeNumberOf(_one), ActorStatus.Active, 3),
            new ActorNodeCount(nodeNumberOf(_two), ActorStatus.Active, 3)
        }.OrderBy(x => x.OwningNodeNumber));
    }

    [Fact]
    public async Task pages_are_ordered_by_last_activity_and_filtered_by_id_prefix()
    {
        string[] ids = ["alpha-1", "alpha-2", "alp_x", "alphabet", "beta-1", "50%-off"];
        await startAsync(ids);

        // Last activity, oldest first: beta-1, alpha-2, 50%-off, alphabet, alp_x, alpha-1
        string[] byActivity = ["beta-1", "alpha-2", "50%-off", "alphabet", "alp_x", "alpha-1"];
        var start = new DateTimeOffset(2026, 1, 1, 0, 0, 0, TimeSpan.Zero);
        for (var i = 0; i < byActivity.Length; i++)
        {
            await Backend.ExecuteAsync($"update {Schema}.wolverine_actors set last_activity = @at where actor_id = @id",
                ("at", start.AddMinutes(i)), ("id", byActivity[i]));
        }

        async Task<string[]> idsOf(ActorQuery query) =>
            (await theRegistry.QueryAsync(query with { Alias = "roster" }, TestContext.Current.CancellationToken))
            .Actors.Select(x => x.Id).ToArray();

        // The default is still the identity, in the database's collation, so only what every collation agrees on is
        // checked here
        var byDefault = await idsOf(new ActorQuery());
        byDefault.ShouldBe(await idsOf(new ActorQuery { OrderBy = ActorQueryOrder.Uri }));
        byDefault.Last().ShouldBe("beta-1");
        byDefault.ShouldNotBe(byActivity);

        (await idsOf(new ActorQuery { OrderBy = ActorQueryOrder.LastActivityAscending })).ShouldBe(byActivity);
        (await idsOf(new ActorQuery { OrderBy = ActorQueryOrder.LastActivityDescending }))
            .ShouldBe(Enumerable.Reverse(byActivity).ToArray());

        // Paging follows the order
        (await idsOf(new ActorQuery { OrderBy = ActorQueryOrder.LastActivityDescending, PageSize = 4, PageNumber = 2 }))
            .ShouldBe(["alpha-2", "beta-1"]);

        // The prefix is literal: '_' and '%' are not wildcards
        (await idsOf(new ActorQuery { IdPrefix = "alpha-" })).ShouldBe(["alpha-1", "alpha-2"]);
        (await idsOf(new ActorQuery { IdPrefix = "alp_" })).ShouldBe(["alp_x"]);
        (await idsOf(new ActorQuery { IdPrefix = "50%" })).ShouldBe(["50%-off"]);
        (await idsOf(new ActorQuery { IdPrefix = "alph", OrderBy = ActorQueryOrder.LastActivityAscending }))
            .ShouldBe(["alpha-2", "alphabet", "alpha-1"]);
        (await idsOf(new ActorQuery { IdPrefix = "gamma" })).ShouldBeEmpty();

        var page = await theRegistry.QueryAsync(new ActorQuery { Alias = "roster", IdPrefix = "alph", PageSize = 2 },
            TestContext.Current.CancellationToken);
        page.TotalCount.ShouldBe(3);
        page.Actors.Count.ShouldBe(2);

        // And the snapshot page reads the same rows in the same order
        var snapshots = await theRegistry.QuerySnapshotsAsync(
            new ActorQuery { Alias = "roster", IdPrefix = "alph", OrderBy = ActorQueryOrder.LastActivityDescending },
            TestContext.Current.CancellationToken);
        snapshots.TotalCount.ShouldBe(3);
        snapshots.Actors.Select(x => x.Record.Id).ShouldBe(["alpha-1", "alphabet", "alpha-2"]);
    }

    [Fact]
    public async Task counts_by_type_status_slot_and_node_after_pause_passivate_and_stop()
    {
        await startAsync("count-active", "count-paused", "count-passivated", "count-stopped");
        await _one.MessageBus().SendAsync(new StartRoster("count-tenant"), new DeliveryOptions { TenantId = "t6427" });
        await waitForRegisteredAsync(5);

        (await theRegistry.PauseAsync(new Uri("actor://roster/count-paused"), "counting",
            TestContext.Current.CancellationToken)).Outcome.ShouldBe(ActorControlOutcome.Accepted);

        (await theRegistry.PassivateAsync(new Uri("actor://roster/count-passivated"),
            TestContext.Current.CancellationToken)).Outcome.ShouldBe(ActorControlOutcome.Accepted);

        (await theRegistry.StopAsync(new Uri("actor://roster/count-stopped"),
            TestContext.Current.CancellationToken)).Outcome.ShouldBe(ActorControlOutcome.Accepted);

        await Poll.UntilAsync(async () =>
            (await theRegistry.FindAsync(new Uri("actor://roster/count-passivated")))?.Record.Status ==
            ActorStatus.Passivated &&
            (await theRegistry.FindAsync(new Uri("actor://roster/count-stopped")))?.Record.Status ==
            ActorStatus.Completed, 60.Seconds());

        var counts = await theRegistry.CountAsync(token: TestContext.Current.CancellationToken);
        counts.OrderBy(x => x.Status).ShouldBe([
            new ActorCount("roster", ActorStatus.Active, 2),
            new ActorCount("roster", ActorStatus.Passivated, 1),
            new ActorCount("roster", ActorStatus.Completed, 1),
            new ActorCount("roster", ActorStatus.Paused, 1)
        ]);

        // One tenant only
        (await theRegistry.CountAsync("t6427", TestContext.Current.CancellationToken))
            .ShouldBe([new ActorCount("roster", ActorStatus.Active, 1)]);

        // The slots and the nodes add up to the same totals
        await Poll.UntilAsync(async () =>
            (await theRegistry.CountBySlotAsync()).All(x => x.OwningNodeNumber == nodeOwning(x.Slot)), 60.Seconds());

        var bySlot = await theRegistry.CountBySlotAsync(token: TestContext.Current.CancellationToken);
        foreach (var count in counts)
        {
            bySlot.Where(x => x.Status == count.Status).Sum(x => x.Count).ShouldBe(count.Count);
        }

        bySlot.ShouldAllBe(x => x.Slot == 0 || x.Slot == 1);

        var byNode = await theRegistry.CountByNodeAsync(token: TestContext.Current.CancellationToken);
        byNode.Sum(x => x.Count).ShouldBe(5);
        byNode.Single(x => x.Status == ActorStatus.Paused).OwningNodeNumber.ShouldBe(nodeOwning(slotOf("count-paused")));
        byNode.ShouldAllBe(x => x.OwningNodeNumber == nodeNumberOf(_one) || x.OwningNodeNumber == nodeNumberOf(_two));

        var tenantSlots = await theRegistry.CountBySlotAsync("t6427", TestContext.Current.CancellationToken);
        tenantSlots.Sum(x => x.Count).ShouldBe(1);
    }
}

// Ignored by conventional discovery so the other hosts in this assembly, which do not use actors, start
[WolverineIgnore]
[Actor("roster")]
public class RosterActor : Actor
{
    public string Id { get; set; } = null!;

    public static RosterActor Start(StartRoster command) => new() { Id = command.Id };

    public void Handle(PingRoster command)
    {
    }
}

public record StartRoster(string Id);

public record PingRoster(string Id);

// The backends this specification runs on
public class actor_registry_page_6427_on_postgresql : actor_registry_page_6427<PostgresqlActors>;

public class actor_registry_page_6427_on_sqlserver : actor_registry_page_6427<SqlServerActors>;
