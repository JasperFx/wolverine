using IntegrationTests;
using JasperFx;
using JasperFx.Core;
using JasperFx.Events;
using JasperFx.Events.Daemon;
using JasperFx.Events.Projections;
using JasperFx.Events.Projections.Definitions;
using Marten;
using Marten.Events.Aggregation;
using Marten.Events.Projections;
using Microsoft.Extensions.DependencyInjection;
using Microsoft.Extensions.Hosting;
using Npgsql;
using Shouldly;
using Weasel.Postgresql;
using Wolverine;
using Wolverine.Marten;
using Wolverine.Runtime.Agents;
using Wolverine.Tracking;
using Xunit;

namespace MartenTests.Distribution;

/// <summary>
/// jasperfx#1569, against what Marten 10.8 really refuses: a shard whose rebuild by identity was interrupted
/// (<see cref="ShardStartFailureReason.RebuildIncomplete" />), one whose projection changed without a new version
/// (<see cref="ShardStartFailureReason.DefinitionChanged" />, marten#6006), and one whose projection had another number of
/// shards before (<see cref="ShardStartFailureReason.ShardCountChanged" />, marten#6005). The agent waits on one node, and
/// starts by itself once somebody has acted.
/// </summary>
public class shards_refused_by_the_store : IAsyncLifetime
{
    private const string Schema = "refused_shards";
    private readonly List<IHost> _hosts = [];

    public async ValueTask InitializeAsync()
    {
        MeterProjection.Poisoned = null;

        await using var conn = new NpgsqlConnection(Servers.PostgresConnectionString);
        await conn.OpenAsync(TestContext.Current.CancellationToken);
        await conn.DropSchemaAsync(Schema, TestContext.Current.CancellationToken);
    }

    public async ValueTask DisposeAsync()
    {
        MeterProjection.Poisoned = null;
        foreach (var host in _hosts.ToArray()) await stopHostAsync(host);
    }

    private async Task<IHost> startHostAsync(Action<StoreOptions> configure)
    {
        var host = await Host.CreateDefaultBuilder()
            .UseWolverine(opts =>
            {
                opts.Durability.HealthCheckPollingTime = 500.Milliseconds();
                opts.Durability.CheckAssignmentPeriod = 500.Milliseconds();

                opts.Services.AddMarten(m =>
                    {
                        m.DisableNpgsqlLogging = true;
                        m.Connection(Servers.PostgresConnectionString);
                        m.DatabaseSchemaName = Schema;

                        configure(m);
                    })
                    .IntegrateWithWolverine(m => m.UseWolverineManagedEventSubscriptionDistribution = true);

                opts.Discovery.DisableConventionalDiscovery();
            }).StartAsync(TestContext.Current.CancellationToken);

        _hosts.Add(host);
        return host;
    }

    private async Task stopHostAsync(IHost host)
    {
        _hosts.Remove(host);
        host.GetRuntime().Agents.DisableHealthChecks();
        await host.StopAsync(CancellationToken.None);
        host.Dispose();
    }

    private static IEventSubscriptionAgent? agentOn(IHost host) => host.GetRuntime().NodeController!.Agents.Values
        .OfType<IEventSubscriptionAgent>().SingleOrDefault();

    private IHost[] owners() => _hosts.Where(x => agentOn(x) != null).ToArray();

    private static async Task<IProjectionDaemon> daemonOfAsync(IHost host)
    {
        var coordinator = host.Services.GetRequiredService<global::Marten.Events.Daemon.Coordination.IProjectionCoordinator>();
        return (await coordinator.AllDaemonsAsync()).Single();
    }

    private static async Task<IReadOnlyList<NodeRecord>> recordsAsync(IHost host, NodeRecordType type)
        => (await host.GetRuntime().Storage.Nodes.FetchRecentRecordsAsync(1000))
            .Where(x => x.RecordType == type).ToArray();

    private static async Task waitForAsync(string what, Func<Task<bool>> condition)
    {
        var deadline = DateTimeOffset.UtcNow.Add(60.Seconds());
        while (!await condition())
        {
            if (DateTimeOffset.UtcNow > deadline) throw new TimeoutException($"Timed out waiting for {what}");
            await Task.Delay(100, TestContext.Current.CancellationToken);
        }
    }

    private static async Task<Guid> aMeterAsync(IHost host, int readings)
    {
        await using var session = host.Services.GetRequiredService<IDocumentStore>().LightweightSession();
        var id = session.Events.StartStream<Meter>(Enumerable.Range(0, readings).Select(object (_) => new MeterRead(1))).Id;
        await session.SaveChangesAsync(TestContext.Current.CancellationToken);
        return id;
    }

    private static async Task<int?> totalAsync(IHost host, Guid id)
    {
        await using var session = host.Services.GetRequiredService<IDocumentStore>().QuerySession();
        return (await session.LoadAsync<Meter>(id, TestContext.Current.CancellationToken))?.Total;
    }

    private static bool isWaiting(IHost host, ShardStartFailureReason reason) => agentOn(host)?.StartRefusal?.Reason == reason;

    private static bool isRunning(IHost host) => agentOn(host) is { StartRefusal: null, Status: AgentStatus.Running };

    // Many retry periods. Without the wait, the third failed start releases the shard to the other node.
    private async Task staysWithAsync(IHost owner, ShardStartFailureReason reason, string shard)
    {
        for (var i = 0; i < 50; i++)
        {
            owners().ShouldBe([owner]);
            isWaiting(owner, reason).ShouldBeTrue();
            await Task.Delay(200, TestContext.Current.CancellationToken);
        }

        // Node records are stored without the agent's Uri, so the description has to name the shard
        var record = (await recordsAsync(owner, NodeRecordType.AgentStartFailed)).ShouldHaveSingleItem();
        record.Description.ShouldStartWith(reason.ToString());
        record.Description.ShouldContain(shard);
        (await recordsAsync(owner, NodeRecordType.AgentReleased)).ShouldBeEmpty();
    }

    private Task<IHost> startMeterHostAsync() => startHostAsync(m =>
    {
        // A failing meter stops the rebuild. By default Marten parks it and carries on, and it does so when either of
        // these two says so.
        m.Projections.Errors.ApplyErrors = ProjectionErrorAction.Pause;
        m.Projections.RebuildErrors.ApplyErrors = ProjectionErrorAction.Pause;
        m.Projections.Add<MeterProjection>(ProjectionLifecycle.Async);
    });

    // A node of a deployment that refuses to run a projection that changed without a new version
    private Task<IHost> startGaugeHostAsync<T>() where T : SingleStreamProjection<Gauge, Guid>, new()
        => startHostAsync(m =>
        {
            m.Projections.Add(new T(), ProjectionLifecycle.Async);
            m.Projections.TrackDefinitions(ProjectionDefinitionTracking.Throw);
        });

    private Task<IHost> startGaugeHostAsync(int shardCount) => startHostAsync(m => m.Projections.Add(
        new GaugeProjectionBefore(), ProjectionLifecycle.Async, asyncConfiguration: x => x.ShardCount = shardCount));

    private static async Task<Guid> aGaugeAsync(IHost host, params object[] events)
    {
        await using var session = host.Services.GetRequiredService<IDocumentStore>().LightweightSession();
        var id = session.Events.StartStream<Gauge>(events).Id;
        await session.SaveChangesAsync(TestContext.Current.CancellationToken);
        return id;
    }

    private static async Task<int?> levelAsync(IHost host, Guid id)
    {
        await using var session = host.Services.GetRequiredService<IDocumentStore>().QuerySession();
        return (await session.LoadAsync<Gauge>(id, TestContext.Current.CancellationToken))?.Level;
    }

    [Fact]
    public async Task an_unfinished_rebuild_is_waited_on_until_it_is_resumed()
    {
        var first = await startMeterHostAsync();
        var second = await startMeterHostAsync();

        var ids = new List<Guid>();
        for (var i = 1; i <= 4; i++) ids.Add(await aMeterAsync(first, i));
        await waitForAsync("the projection", async () => await totalAsync(first, ids[3]) == 4);

        // Interrupt a rebuild halfway: the newest streams come first, so two are done
        var owner = owners().ShouldHaveSingleItem();
        MeterProjection.Poisoned = ids[1];
        await Should.ThrowAsync<Exception>(async () =>
            await (await daemonOfAsync(owner)).RebuildProjectionAsync("Meter", TestContext.Current.CancellationToken));
        MeterProjection.Poisoned = null;

        await waitForAsync("the refusal", () => Task.FromResult(isWaiting(owner, ShardStartFailureReason.RebuildIncomplete)));
        await staysWithAsync(owner, ShardStartFailureReason.RebuildIncomplete, "Meter:All");

        // The node goes away, and the other one is refused at its very first start
        await stopHostAsync(owner);
        var survivor = owner == first ? second : first;
        await waitForAsync("the refusal on the other node", () => Task.FromResult(isWaiting(survivor, ShardStartFailureReason.RebuildIncomplete)));

        // The node the shard waits on still answers with the daemon to resume the rebuild with
        await (await daemonOfAsync(survivor)).ResumeRebuildAsync("Meter", null, TestContext.Current.CancellationToken);

        await waitForAsync("the shard to run", () => Task.FromResult(isRunning(survivor)));

        for (var i = 0; i < 4; i++) (await totalAsync(survivor, ids[i])).ShouldBe(i + 1);

        // And it goes on from the end of the rebuild
        var later = await aMeterAsync(survivor, 7);
        await waitForAsync("a later event", async () => await totalAsync(survivor, later) == 7);
    }

    [Fact]
    public async Task a_definition_that_changed_without_a_new_version_is_waited_on_until_it_is_accepted()
    {
        // The deployment before the change
        var before = await startGaugeHostAsync<GaugeProjectionBefore>();
        var old = await aGaugeAsync(before, new GaugeRead(3), new GaugeReset());
        await waitForAsync("the projection", async () => await levelAsync(before, old) == 3);
        await stopHostAsync(before);

        // Now it handles GaugeReset as well, still as version 1
        var first = await startGaugeHostAsync<GaugeProjectionAfter>();
        var second = await startGaugeHostAsync<GaugeProjectionAfter>();

        await waitForAsync("the refusal",
            () => Task.FromResult(_hosts.Any(x => isWaiting(x, ShardStartFailureReason.DefinitionChanged))));
        var owner = owners().ShouldHaveSingleItem();
        agentOn(owner)!.StartRefusal!.InnerException.ShouldBeOfType<ProjectionDefinitionChangedException>();

        var later = await aGaugeAsync(first, new GaugeRead(5), new GaugeReset(), new GaugeRead(2));
        await staysWithAsync(owner, ShardStartFailureReason.DefinitionChanged, "Gauge:All");
        (await levelAsync(first, later)).ShouldBeNull();

        // Accepted on the node that does not have the shard. Nobody starts it
        var other = owner == first ? second : first;
        (await other.Services.GetRequiredService<IDocumentStore>().Advanced
            .AcceptProjectionDefinitionAsync("Gauge", TestContext.Current.CancellationToken)).ShouldBe(1);

        await waitForAsync("the shard to run", () => Task.FromResult(isRunning(owner)));
        await waitForAsync("the later events", async () => await levelAsync(owner, later) == 2);
        owners().ShouldBe([owner]);
    }

    [Fact]
    public async Task a_changed_shard_count_is_waited_on_until_the_projection_is_rebuilt()
    {
        // The deployment before the change runs the projection in two shards
        var before = await startGaugeHostAsync(shardCount: 2);
        var old = new List<Guid>();
        for (var i = 1; i <= 6; i++) old.Add(await aGaugeAsync(before, new GaugeRead(i)));
        for (var i = 0; i < 6; i++)
        {
            var (id, level) = (old[i], i + 1);
            await waitForAsync("the projection", async () => await levelAsync(before, id) == level);
        }

        await stopHostAsync(before);

        // Now it is one shard again, still as version 1
        var first = await startGaugeHostAsync(shardCount: 1);
        var second = await startGaugeHostAsync(shardCount: 1);

        await waitForAsync("the refusal",
            () => Task.FromResult(_hosts.Any(x => isWaiting(x, ShardStartFailureReason.ShardCountChanged))));
        var owner = owners().ShouldHaveSingleItem();
        agentOn(owner)!.StartRefusal!.InnerException.ShouldBeOfType<ShardCountChangedException>();

        var later = await aGaugeAsync(first, new GaugeRead(5));
        await staysWithAsync(owner, ShardStartFailureReason.ShardCountChanged, "Gauge:All");
        (await levelAsync(first, later)).ShouldBeNull();

        await (await daemonOfAsync(owner)).RebuildProjectionAsync("Gauge", TestContext.Current.CancellationToken);

        await waitForAsync("the shard to run", () => Task.FromResult(isRunning(owner)));
        for (var i = 0; i < 6; i++) (await levelAsync(owner, old[i])).ShouldBe(i + 1);
        (await levelAsync(owner, later)).ShouldBe(5);

        // And it goes on from the end of the rebuild
        var last = await aGaugeAsync(second, new GaugeRead(7));
        await waitForAsync("a later event", async () => await levelAsync(second, last) == 7);
        owners().ShouldBe([owner]);
    }
}

public record MeterRead(int Units);

public class Meter
{
    public Guid Id { get; set; }
    public int Total { get; set; }
}

public partial class MeterProjection : SingleStreamProjection<Meter, Guid>
{
    // The stream whose events don't apply for now
    public static Guid? Poisoned;

    public MeterProjection()
    {
        Name = "Meter";
        Options.RebuildStrategy = RebuildStrategy.ByIdentity;
        Options.RebuildByIdentityPageSize = 1;
    }

    public void Apply(IEvent<MeterRead> e, Meter meter)
    {
        if (e.StreamId == Poisoned) throw new InvalidOperationException("This meter is broken");
        meter.Total += e.Data.Units;
    }
}

public record GaugeRead(int Units);

public record GaugeReset;

public class Gauge
{
    public Guid Id { get; set; }
    public int Level { get; set; }
}

public partial class GaugeProjectionBefore : SingleStreamProjection<Gauge, Guid>
{
    public GaugeProjectionBefore() => Name = "Gauge";

    public void Apply(GaugeRead e, Gauge gauge) => gauge.Level += e.Units;
}

public partial class GaugeProjectionAfter : SingleStreamProjection<Gauge, Guid>
{
    public GaugeProjectionAfter() => Name = "Gauge";

    public void Apply(GaugeRead e, Gauge gauge) => gauge.Level += e.Units;

    public void Apply(GaugeReset e, Gauge gauge) => gauge.Level = 0;
}
