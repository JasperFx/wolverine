using System.Diagnostics;
using Bobcat;
using Bobcat.CritterStack;
using Microsoft.Extensions.DependencyInjection;
using Microsoft.Extensions.Hosting;
using Wolverine.Bobcat.Tests.TenantDatabases;
using Wolverine.Bobcat.Tests.TenantedActs;
using Wolverine.Runtime;

namespace Wolverine.Bobcat.Tests.SoakCaptureSpecs;

// GH-7084: the agents a cluster has assigned, the database of the tenant an attempt ran for, and a saga

[Collection(nameof(SoakCaptureCollection))]
public class a_soak_capture_of_a_clustered_node(ClusteredParcels app, SoakDirectory soak) : IClassFixture<ClusteredParcels>
{
    [Fact]
    public async Task writes_the_agents_each_node_is_assigned()
    {
        var runtime = app.Host.Services.GetRequiredService<IWolverineRuntime>();

        // The node has to become the leader and assign the agents first, which is Wolverine's own time to take
        var watch = Stopwatch.StartNew();
        while (!(await runtime.Storage.Nodes.LoadNodeAgentStateAsync(TestContext.Current.CancellationToken)).Nodes
               .Any(x => x.IsLeader() && x.ActiveAgents.Count > 1))
        {
            watch.Elapsed.ShouldBeLessThan(TimeSpan.FromSeconds(60), "no node was assigned an agent");
            await Task.Delay(250, TestContext.Current.CancellationToken);
        }

        var capture = await soak.FailAsync(() =>
        {
            ScenarioRecorder.Current!.FailureDescription = "failed";
            return Task.CompletedTask;
        });

        var file = capture.Read("nodes.json");
        file["thisNode"].Text("mode").ShouldBe("Balanced");
        var leader = file.Rows("nodes").Single(x => x.Text("leader") == "true");
        leader.Text("id").ShouldBe(runtime.Options.UniqueNodeId.ToString());
        leader.Lines("agents").ShouldContain(x => x.StartsWith("wolverinedb://"));
        leader.Lines("agents").ShouldContain(x => x.StartsWith("wolverine://leader"));
    }
}

[Collection(nameof(SoakCaptureCollection))]
public abstract class a_soak_capture_of_a_tenant<THost>(THost app, SoakDirectory soak) where THost : DatabasePerTenantHost
{
    [Fact]
    public async Task reads_the_tenants_own_database()
    {
        app.Host.CaptureSoakFailures();
        var theCrate = Guid.CreateVersion7();

        var capture = await soak.FailAsync(async () =>
        {
            var scenario = new WolverineScenario(app.Host);
            await scenario.WhenReceived(new ShipCrate(theCrate), options: new DeliveryOptions { TenantId = DatabasePerTenantHost.Red });
            ScenarioRecorder.Current!.FailureDescription = "failed";
        });

        capture.Record.Error.ShouldBeNull();

        var store = capture.Read("event-stores.json").Rows("stores")[0];
        store.Text("problems").ShouldBeNull();
        store.Rows("databases").Count.ShouldBeGreaterThanOrEqualTo(2);

        var stream = store.Rows("streams").ShouldHaveSingleItem();
        (stream.Text("id"), stream.Text("tenant"), stream.Text("found")).ShouldBe((theCrate.ToString(), DatabasePerTenantHost.Red, "true"));
        store.Rows("newestEvents")[0].Text("stream").ShouldBe(theCrate.ToString());

        // The main store, and one in each tenant's database
        capture.Read("messages.json").Rows("stores").Count.ShouldBeGreaterThanOrEqualTo(2);
    }
}

public sealed class a_soak_capture_of_a_tenant_on_marten(MartenDatabasePerTenantActsHost app, SoakDirectory soak)
    : a_soak_capture_of_a_tenant<MartenDatabasePerTenantActsHost>(app, soak), IClassFixture<MartenDatabasePerTenantActsHost>;

public sealed class a_soak_capture_of_a_tenant_on_polecat(PolecatDatabasePerTenantActsHost app, SoakDirectory soak)
    : a_soak_capture_of_a_tenant<PolecatDatabasePerTenantActsHost>(app, soak), IClassFixture<PolecatDatabasePerTenantActsHost>;

public record OpenLocker(Guid LockerId);

public class Locker : Saga
{
    public Guid Id { get; set; }

    public static Locker Start(OpenLocker command) => new() { Id = command.LockerId };
}

[Collection(nameof(SoakCaptureCollection))]
public class a_soak_capture_of_a_saga(SoakDirectory soak)
{
    [Fact]
    public async Task says_whether_it_exists_with_no_event_store_at_all()
    {
        using var host = await Microsoft.Extensions.Hosting.Host.CreateDefaultBuilder()
            .UseWolverine(opts =>
            {
                opts.ServiceName = "lockers";
                opts.Discovery.DisableConventionalDiscovery().IncludeType(typeof(Locker));
            })
            .StartAsync(TestContext.Current.CancellationToken);
        host.CaptureSoakFailures();

        var (opened, neverOpened) = (Guid.NewGuid(), Guid.NewGuid());
        var capture = await soak.FailAsync(async () =>
        {
            var scenario = new WolverineScenario(host);
            await scenario.WhenReceived(new OpenLocker(opened));
            await scenario.ThenSaga<Locker>(opened);
            await scenario.ThenNoSaga<Locker>(neverOpened);
            ScenarioRecorder.Current!.FailureDescription = "failed";
        });

        capture.Files.ShouldBe(["lockers.event-stores.json"]);
        capture.Read("event-stores.json").Rows("documents").Select(x => (x.Text("type"), x.Text("id"), x.Text("found")))
            .ShouldBe([("Locker", opened.ToString(), "true"), ("Locker", neverOpened.ToString(), "false")]);

        await host.StopAsync(TestContext.Current.CancellationToken);
    }
}
