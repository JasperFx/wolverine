using Npgsql;
using System.Text.Json;

namespace ProjectionRolloutRig;

/// <summary>
///     Looks at the databases once a second, from outside the nodes: how far each version is behind, which agents have no
///     node, and how many connections there are.
/// </summary>
public class Monitor(Func<string> phase, Func<Release> release)
{
    public record Sample(DateTimeOffset At, string Phase, double OldestUnprocessedServed, long BehindServed,
        long BehindNew, int NotAssigned, int Nodes, int Connections, double WorstStandstill, string WorstShard,
        int MovedServed, int MovedNew, int MostBuiltByOneNode, int BuiltAtOnce);

    public List<Sample> Samples { get; } = [];

    private readonly NpgsqlDataSource[] _databases = Topology.AllDatabases
        .Select(x => NpgsqlDataSource.Create(Topology.ConnectionTo(x))).ToArray();

    private readonly NpgsqlDataSource _main = NpgsqlDataSource.Create(Topology.ConnectionTo(Topology.Main));

    // Where each agent was last seen
    private readonly Dictionary<string, string> _nodeOf = new();

    // When each shard last moved, or had nothing to do
    private readonly Dictionary<string, (long Position, DateTimeOffset At)> _moved = new();

    public record Position(string Tenant, uint Version, long Progress, long Last, double OldestSeconds);

    public async Task<List<Position>> PositionsAsync(params uint[] versions)
    {
        var all = await Task.WhenAll(_databases.Select((source, i) => positionsAsync(source, i + 1, versions)));
        return all.SelectMany(x => x).ToList();
    }

    private static async Task<List<Position>> positionsAsync(NpgsqlDataSource source, int database, uint[] versions)
    {
        await using var command = source.CreateCommand($"""
            select t.tenant, v.version, coalesce(p.last_seq_id, 0), coalesce(m.last, 0),
                   coalesce(extract(epoch from now() - (select min(e.timestamp) from {Topology.Schema}.mt_events e
                     where e.tenant_id = t.tenant and e.seq_id > coalesce(p.last_seq_id, 0) and e.type <> 'work_announced')), 0)::float8
            from unnest($1::text[]) t(tenant)
            cross join unnest($2::int[]) v(version)
            left join {Topology.Schema}.mt_event_progression p
              on p.name = case when v.version = 1 then '{WorkLogProjection.ProjectionName}:All:' else '{WorkLogProjection.ProjectionName}:V' || v.version || ':All:' end || t.tenant
            left join lateral (select max(seq_id) as last from {Topology.Schema}.mt_events e where e.tenant_id = t.tenant) m on true
            """);
        command.Parameters.AddWithValue(Topology.TenantsOf(database).ToArray());
        command.Parameters.AddWithValue(versions.Select(x => (int)x).ToArray());

        var list = new List<Position>();
        await using var reader = await command.ExecuteReaderAsync();
        while (await reader.ReadAsync())
        {
            list.Add(new Position(reader.GetString(0), (uint)reader.GetInt32(1), reader.GetInt64(2), reader.GetInt64(3),
                reader.GetDouble(4)));
        }

        return list;
    }

    /// <summary>What the node table says is running where</summary>
    public async Task<(Dictionary<string, string> Agents, int Nodes)> AssignmentsAsync()
    {
        var agents = new Dictionary<string, string>();
        await using (var command = _main.CreateCommand(
                         $"select id, node_id::text from {Topology.WolverineSchema}.wolverine_node_assignments where id like 'event-subscriptions%'"))
        await using (var reader = await command.ExecuteReaderAsync())
        {
            while (await reader.ReadAsync()) agents[reader.GetString(0)] = reader.GetString(1);
        }

        await using var nodes = _main.CreateCommand($"select count(*) from {Topology.WolverineSchema}.wolverine_nodes");
        return (agents, Convert.ToInt32(await nodes.ExecuteScalarAsync()));
    }

    /// <summary>Whether the version before this one is gone for good, according to the store</summary>
    private async Task<bool> IsRetiredAsync(uint version)
    {
        await using var command = _main.CreateCommand(
            $"select count(*) from {Topology.Schema}.mt_event_projection_rollouts where version = {version} and scope = '' and state = 'Retired'");

        try
        {
            return Convert.ToInt32(await command.ExecuteScalarAsync()) > 0;
        }
        catch (PostgresException e) when (e.SqlState == PostgresErrorCodes.UndefinedTable)
        {
            return false;
        }
    }

    public async Task RunAsync(CancellationToken token)
    {
        await using var file = new StreamWriter(Path.Combine(Topology.RunDirectory, "monitor.jsonl")) { AutoFlush = true };
        using var timer = new PeriodicTimer(TimeSpan.FromSeconds(1));
        while (!token.IsCancellationRequested)
        {
            try
            {
                var sample = await SampleAsync();
                Samples.Add(sample);
                await file.WriteLineAsync(JsonSerializer.Serialize(sample));
                await timer.WaitForNextTickAsync(token);
            }
            catch (OperationCanceledException)
            {
                return;
            }
            catch (Exception e)
            {
                await file.WriteLineAsync(JsonSerializer.Serialize(new { At = DateTimeOffset.UtcNow, Error = e.Message }));
            }
        }
    }

    private async Task<Sample> SampleAsync()
    {
        // A prior version that isn't needed any more doesn't run, although the release still registers it
        var current = release();
        if (current.Prior != null && await IsRetiredAsync(current.Version)) current = current with { Prior = null };

        uint[] versions = current.Prior is { } prior ? [prior, current.Version] : [current.Version];
        var positions = await PositionsAsync(versions);
        var now = DateTimeOffset.UtcNow;

        // The shards of the new version that did a page since the last look and are not done yet, whatever node they are on
        var builtAtOnce = current.Prior == null
            ? 0
            : positions.Count(x => x.Version == current.Version && x.Last - x.Progress > Topology.BatchSize * 2 &&
                                   _moved.TryGetValue($"{x.Version}/{x.Tenant}", out var before) && before.Position < x.Progress);

        var worst = (Seconds: 0.0, Shard: "");
        foreach (var x in positions)
        {
            var key = $"{x.Version}/{x.Tenant}";
            if (x.OldestSeconds == 0 || !_moved.TryGetValue(key, out var moved) || moved.Position != x.Progress)
            {
                _moved[key] = (x.Progress, now);
                continue;
            }

            if (x.Version == current.Version && current.Held) continue;
            var still = (now - moved.At).TotalSeconds;
            if (still > worst.Seconds) worst = (still, key);
        }

        var (agents, nodes) = await AssignmentsAsync();
        var expected = current.Held ? Topology.AllTenants.Length : versions.Length * Topology.AllTenants.Length;
        var wanted = versions.Where(x => !current.Held || x == current.Served).Select(x => $"/v{x}/").ToArray();
        var assigned = agents.Keys.Count(x => wanted.Any(x.Contains));

        var movedServed = 0;
        var movedNew = 0;
        foreach (var (agent, node) in agents)
        {
            if (_nodeOf.TryGetValue(agent, out var last) && last != node)
            {
                if (agent.Contains($"/v{current.Served}/")) movedServed++;
                else movedNew++;
            }

            _nodeOf[agent] = node;
        }

        var building = current.Prior == null ? null : $"/v{current.Version}/";
        var mostBuilt = building == null
            ? 0
            : agents.Where(x => x.Key.Contains(building)).GroupBy(x => x.Value).Select(x => x.Count()).DefaultIfEmpty().Max();

        await using var command = _main.CreateCommand(
            $"select count(*) from pg_stat_activity where starts_with(datname, '{Topology.Prefix}_') and application_name <> 'rig'");
        var connections = Convert.ToInt32(await command.ExecuteScalarAsync());

        var served = positions.Where(x => x.Version == current.Served).ToArray();
        return new Sample(now, phase(), served.Max(x => x.OldestSeconds), served.Sum(x => x.Last - x.Progress),
            current.Prior == null ? 0 : positions.Where(x => x.Version == current.Version).Sum(x => x.Last - x.Progress),
            Math.Max(0, expected - assigned), nodes, connections, worst.Seconds, worst.Shard,
            movedServed, movedNew, mostBuilt, builtAtOnce);
    }
}
