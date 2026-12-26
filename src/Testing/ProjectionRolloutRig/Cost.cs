using System.Diagnostics;
using JasperFx.Core;
using Microsoft.Extensions.DependencyInjection;
using Microsoft.Extensions.Hosting;
using Microsoft.Extensions.Logging;
using Npgsql;
using Wolverine;
using Wolverine.Postgresql;
using Wolverine.Runtime;
using Wolverine.Runtime.Agents;

namespace ProjectionRolloutRig;

/// <summary>
///     What a second version costs the cluster itself when there are tens of thousands of agents: what every node reads on
///     each heartbeat, and what the leader does with it. The nodes are only rows, so this needs one process.
/// </summary>
public static class Cost
{
    private static readonly int Nodes = Topology.Number("COST_NODES", 8);
    private static readonly int Databases = Topology.Number("COST_DATABASES", 200);
    private static readonly int Tenants = Topology.Number("COST_TENANTS", 3000);
    private static readonly int Projections = Topology.Number("COST_PROJECTIONS", 20);
    private static readonly string Database = $"{Topology.Prefix}_cost";

    public static async Task<int> RunAsync()
    {
        await using (var admin = new NpgsqlConnection(Topology.ConnectionTo("postgres")))
        {
            await admin.OpenAsync();
            await using var drop = new NpgsqlCommand($"drop database if exists {Database} with (force)", admin);
            await drop.ExecuteNonQueryAsync();
            await using var create = new NpgsqlCommand($"create database {Database}", admin);
            await create.ExecuteNonQueryAsync();
        }

        // Only for its storage: it is not part of the cluster it measures
        using var host = await Host.CreateDefaultBuilder()
            .ConfigureLogging(x => x.ClearProviders())
            .UseWolverine(opts =>
            {
                opts.PersistMessagesWithPostgresql(Topology.ConnectionTo(Database), "wolverine");
                opts.Durability.Mode = DurabilityMode.Solo;
                opts.Discovery.DisableConventionalDiscovery();
            }).StartAsync();
        var storage = host.Services.GetRequiredService<IWolverineRuntime>().Storage.Nodes;

        Console.WriteLine($"{Nodes} nodes, {Databases} databases, {Tenants} tenants, {Projections} projections");
        Console.WriteLine("| versions next to the served one | agents | capabilities of a node | stored for all nodes | reading the nodes on a heartbeat | allocated | leader divides | allocated |");
        Console.WriteLine("| --- | --- | --- | --- | --- | --- | --- | --- |");
        foreach (var building in new[] { 0, 1, 3 }) await measureAsync(storage, building);

        await host.StopAsync();
        return 0;
    }

    private static async Task measureAsync(INodeAgentPersistence storage, int building)
    {
        var agents = Enumerable.Range(0, Tenants).SelectMany(tenant => Enumerable.Range(1, Projections)
                .Select(p => uri(tenant, p, 52))
                .Concat(Enumerable.Range(1, building).Select(p => uri(tenant, p, 53))))
            .ToArray();
        var capabilities = agents
            .Concat(Enumerable.Range(1, building).Select(p => new Uri($"wolverine://projection-building/marten/main/projection-{p}/all/v53")))
            .ToArray();

        await storage.ClearAllAsync(CancellationToken.None);
        for (var i = 0; i < Nodes; i++)
        {
            var node = new WolverineNode { NodeId = Guid.NewGuid(), ControlUri = new Uri($"tcp://node{i}"), Version = new Version(1, 0) };
            node.Capabilities.AddRange(capabilities);
            await storage.PersistAsync(node, CancellationToken.None);
        }

        // Where the leader puts them, and then they run there
        var (nodes, _) = await storage.LoadNodeAgentStateAsync(CancellationToken.None);
        var grid = distribute(nodes);
        foreach (var node in grid.Nodes)
        {
            foreach (var page in node.Agents.Select(x => x.Uri).Chunk(5000))
            {
                await storage.AssignAgentsAsync(node.NodeId, page, CancellationToken.None);
            }
        }

        var reading = await medianAsync(async () => (nodes, _) = await storage.LoadNodeAgentStateAsync(CancellationToken.None));
        var dividing = await medianAsync(() =>
        {
            distribute(nodes);
            return Task.CompletedTask;
        });

        await using var conn = new NpgsqlConnection(Topology.ConnectionTo(Database));
        await conn.OpenAsync();
        await using var size = new NpgsqlCommand(
            "select sum(octet_length(array_to_string(capabilities, ','))), max(cardinality(capabilities)) from wolverine.wolverine_nodes", conn);
        await using var reader = await size.ExecuteReaderAsync();
        await reader.ReadAsync();
        Console.WriteLine(
            $"| {building} | {agents.Length} | {reader.GetInt32(1)} | {reader.GetInt64(0) / 1e6:F1} MB | {reading.Time.TotalMilliseconds:F0} ms | {reading.Allocated / 1e6:F0} MB | {dividing.Time.TotalMilliseconds:F0} ms | {dividing.Allocated / 1e6:F0} MB |");
    }

    private static AssignmentGrid distribute(IReadOnlyList<WolverineNode> nodes)
    {
        var grid = new AssignmentGrid();
        grid.WithAgents(nodes.SelectMany(x => x.Capabilities).Where(x => x.Scheme != "wolverine").Distinct().ToArray());
        foreach (var node in nodes) grid.WithNode(node);
        grid.DistributeByGroupAffinity(EventSubscriptionAgentFamily.SchemeName, EventSubscriptionAgentFamily.DatabaseKeyOf);
        return grid;
    }

    private static async Task<(TimeSpan Time, long Allocated)> medianAsync(Func<Task> action)
    {
        var runs = new List<(TimeSpan Time, long Allocated)>();
        for (var i = 0; i < 5; i++)
        {
            var allocated = GC.GetTotalAllocatedBytes(true);
            var stopwatch = Stopwatch.StartNew();
            await action();
            runs.Add((stopwatch.Elapsed, GC.GetTotalAllocatedBytes(true) - allocated));
        }

        return runs.OrderBy(x => x.Time).ElementAt(2);
    }

    private static Uri uri(int tenant, int projection, int version) => new(
        $"{EventSubscriptionAgentFamily.SchemeName}://marten/main/database-server.tenants-{tenant % Databases:D3}/projection-{projection}/all/v{version}/{1_050_000 + tenant:D8}");
}
