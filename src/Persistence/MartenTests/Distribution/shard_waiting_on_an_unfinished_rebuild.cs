using IntegrationTests;
using JasperFx;
using JasperFx.Core;
using JasperFx.Events;
using JasperFx.Events.Daemon;
using JasperFx.Events.Projections;
using Marten;
using Marten.Events.Aggregation;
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
/// jasperfx#1569, against a real rebuild by identity (Marten 10.8) that is interrupted: Marten refuses the shard with
/// <see cref="ShardStartFailureReason.RebuildIncomplete" /> on every node until the rebuild is resumed.
/// </summary>
public class shard_waiting_on_an_unfinished_rebuild : IAsyncLifetime
{
    private const string Schema = "unfinished_rebuild";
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

    private async Task<IHost> startHostAsync()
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

                        // A failing meter stops the rebuild. By default Marten parks it and carries on, and it does so
                        // when either of these two says so.
                        m.Projections.Errors.ApplyErrors = ProjectionErrorAction.Pause;
                        m.Projections.RebuildErrors.ApplyErrors = ProjectionErrorAction.Pause;
                        m.Projections.Add<MeterProjection>(ProjectionLifecycle.Async);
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

    private static bool isWaiting(IHost host)
        => agentOn(host)?.StartRefusal?.Reason == ShardStartFailureReason.RebuildIncomplete;

    [Fact]
    public async Task the_shard_waits_on_one_node_and_runs_again_once_the_rebuild_is_resumed()
    {
        var first = await startHostAsync();
        var second = await startHostAsync();

        var ids = new List<Guid>();
        for (var i = 1; i <= 4; i++) ids.Add(await aMeterAsync(first, i));
        await waitForAsync("the projection", async () => await totalAsync(first, ids[3]) == 4);

        // Interrupt a rebuild halfway: the newest streams come first, so two are done
        var owner = owners().ShouldHaveSingleItem();
        MeterProjection.Poisoned = ids[1];
        await Should.ThrowAsync<Exception>(async () =>
            await (await daemonOfAsync(owner)).RebuildProjectionAsync("Meter", TestContext.Current.CancellationToken));
        MeterProjection.Poisoned = null;

        await waitForAsync("the refusal", () => Task.FromResult(isWaiting(owner)));

        // Many retry periods. Without the wait, the third failed start releases the shard to the other node.
        for (var i = 0; i < 50; i++)
        {
            owners().ShouldBe([owner]);
            isWaiting(owner).ShouldBeTrue();
            await Task.Delay(200, TestContext.Current.CancellationToken);
        }

        // Node records are stored without the agent's Uri, so the description has to name the shard
        var record = (await recordsAsync(owner, NodeRecordType.AgentStartFailed)).ShouldHaveSingleItem();
        record.Description.ShouldStartWith("RebuildIncomplete");
        record.Description.ShouldContain("Meter:All");
        (await recordsAsync(owner, NodeRecordType.AgentReleased)).ShouldBeEmpty();

        // The node goes away, and the other one is refused at its very first start
        await stopHostAsync(owner);
        var survivor = owner == first ? second : first;
        await waitForAsync("the refusal on the other node", () => Task.FromResult(isWaiting(survivor)));

        // The node the shard waits on still answers with the daemon to resume the rebuild with
        await (await daemonOfAsync(survivor)).ResumeRebuildAsync("Meter", null, TestContext.Current.CancellationToken);

        await waitForAsync("the shard to run",
            () => Task.FromResult(agentOn(survivor) is { StartRefusal: null, Status: AgentStatus.Running }));

        for (var i = 0; i < 4; i++) (await totalAsync(survivor, ids[i])).ShouldBe(i + 1);

        // And it goes on from the end of the rebuild
        var later = await aMeterAsync(survivor, 7);
        await waitForAsync("a later event", async () => await totalAsync(survivor, later) == 7);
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
