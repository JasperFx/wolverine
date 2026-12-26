using Npgsql;
using System.Text.Json;
using System.Text.RegularExpressions;

namespace ProjectionRolloutRig;

/// <summary>What is left in the databases after a run, compared with what should be there</summary>
public static class Report
{
    private sealed record Effects(int Expected, int Missing, int Twice, string Where);

    public static async Task<int> WriteAsync(IReadOnlyList<(string Name, DateTimeOffset At)> phases, Monitor? monitor,
        uint[] versions, TextWriter to)
    {
        string phaseAt(DateTimeOffset at) => phases.LastOrDefault(x => x.At <= at).Name ?? "seed";

        var logged = new Dictionary<(string, int), DateTimeOffset>();
        var announced = new List<((string, int) Work, DateTimeOffset At)>();
        var wrongDocuments = new List<string>();

        foreach (var database in Topology.AllDatabases)
        {
            await using var source = NpgsqlDataSource.Create(Topology.ConnectionTo(database));
            await using (var command = source.CreateCommand(
                             $"select tenant_id, (data ->> 'Number')::int, timestamp, type from {Topology.Schema}.mt_events where type in ('work_logged', 'work_announced')"))
            await using (var reader = await command.ExecuteReaderAsync())
            {
                while (await reader.ReadAsync())
                {
                    var key = (reader.GetString(0), reader.GetInt32(1));
                    var at = await reader.GetFieldValueAsync<DateTimeOffset>(2);
                    if (reader.GetString(3) == "work_logged") logged.Add(key, at);
                    else announced.Add((key, at));
                }
            }

            string[] counting = CompositeModel.IsUsed ? CompositeModel.CountingTables : ["worklog"];
            foreach (var (version, table) in versions.SelectMany(_ => counting, (x, table) => (x, table)))
            {
                await using var command = source.CreateCommand($"""
                    select e.tenant_id || '/' || e.stream_id || ': ' || e.expected || ' events, document has ' || coalesce(d.data ->> 'Count', 'nothing')
                    from (select tenant_id, stream_id, count(*) expected from {Topology.Schema}.mt_events
                          where type in ('work_logged', 'work_imported') group by 1, 2) e
                    left join {Topology.Schema}.mt_doc_{table}_{version} d on d.tenant_id = e.tenant_id and d.id = e.stream_id
                    where coalesce((d.data ->> 'Count')::int, 0) <> e.expected
                    """);
                await using var reader = await command.ExecuteReaderAsync();
                while (await reader.ReadAsync()) wrongDocuments.Add($"V{version} {table} {reader.GetString(0)}");
            }

            string[] overviews = CompositeModel.IsUsed ? CompositeModel.OverviewTables : [];
            foreach (var (version, table) in versions.SelectMany(_ => overviews, (x, table) => (x, table)))
            {
                await using var command = source.CreateCommand($"""
                    select e.tenant_id || ': ' || e.expected || ' events, document has ' || coalesce(d.data ->> 'Count', 'nothing')
                    from (select tenant_id, count(*) expected from {Topology.Schema}.mt_events
                          where type in ('work_logged', 'work_imported') group by 1) e
                    left join {Topology.Schema}.mt_doc_{table}_{version} d on d.tenant_id = e.tenant_id and d.id = 'all'
                    where coalesce((d.data ->> 'Count')::int, 0) <> e.expected
                    """);
                await using var reader = await command.ExecuteReaderAsync();
                while (await reader.ReadAsync()) wrongDocuments.Add($"V{version} {table} {reader.GetString(0)}");
            }
        }

        var messages = new List<((string, int) Work, DateTimeOffset At, string Member)>();
        await using (var main = NpgsqlDataSource.Create(Topology.ConnectionTo(Topology.Main)))
        await using (var command = main.CreateCommand("select tenant, number, at, member from messages"))
        await using (var reader = await command.ExecuteReaderAsync())
        {
            while (await reader.ReadAsync())
            {
                messages.Add(((reader.GetString(0), reader.GetInt32(1)), await reader.GetFieldValueAsync<DateTimeOffset>(2), reader.GetString(3)));
            }
        }

        // A composite replays the history it starts with, and that has no side effects
        if (CompositeModel.IsUsed) foreach (var work in logged.Where(x => phaseAt(x.Value) == "seed").ToArray()) logged.Remove(work.Key);

        var appended = compare(announced);
        string[] announcing = CompositeModel.IsUsed ? CompositeModel.Announcing : CompositeModel.Announcing[..1];
        var published = announcing.Select(member =>
            (Member: member, Effects: compare(messages.Where(x => x.Member == member).Select(x => (x.Work, x.At)).ToList()))).ToArray();

        await to.WriteLineAsync("| | expected | missing | twice or more | in which phase |");
        await to.WriteLineAsync("| --- | --- | --- | --- | --- |");
        await to.WriteLineAsync($"| appended events | {appended.Expected} | {appended.Missing} | {appended.Twice} | {appended.Where} |");
        foreach (var (member, effects) in published)
        {
            await to.WriteLineAsync($"| messages of {member} | {effects.Expected} | {effects.Missing} | {effects.Twice} | {effects.Where} |");
        }

        await to.WriteLineAsync();
        await to.WriteLineAsync($"Documents that don't match their events at the end: {wrongDocuments.Count}");
        foreach (var wrong in wrongDocuments.Take(5)) await to.WriteLineAsync("- " + wrong);
        await to.WriteLineAsync();

        var reads = readReads().ToArray();
        await to.WriteLineAsync(
            "| phase | seconds | reads | incomplete | oldest event a reader missed (max s) | slowest read of a second (ms): median, max | read errors | oldest event the served version still had to do (max s) | shard stood still (max s) | agents without a node (max, seconds > 0) | connections (max) | moves of served agents | moves of building agents | most agents one node builds | most shards built at once |");
        await to.WriteLineAsync("| --- | --- | --- | --- | --- | --- | --- | --- | --- | --- | --- | --- | --- | --- | --- |");
        for (var i = 0; i < phases.Count; i++)
        {
            var from = phases[i].At;
            var until = i + 1 < phases.Count ? phases[i + 1].At : DateTimeOffset.MaxValue;
            var here = reads.Where(x => x.At >= from && x.At < until).ToArray();
            var samples = monitor?.Samples.Where(x => x.At >= from && x.At < until).ToArray() ?? [];
            if (samples.Length == 0) continue;
            var still = samples.MaxBy(x => x.WorstStandstill)!;
            await to.WriteLineAsync(
                $"| {phases[i].Name} | {samples.Length} | {here.Where(x => x.Kind == "reads").Sum(x => x.Count)} | {here.Count(x => x.Kind == "incomplete")} | {here.Select(x => x.Age).DefaultIfEmpty().Max():F0} | {Median(here.Where(x => x.Kind == "reads").Select(x => x.Slowest)):F0}, {here.Select(x => x.Slowest).DefaultIfEmpty().Max():F0} | {here.Count(x => x.Kind == "error")} | {samples.Max(x => x.OldestUnprocessedServed):F0} | {still.WorstStandstill:F0} {still.WorstShard} | {samples.Max(x => x.NotAssigned)}, {samples.Count(x => x.NotAssigned > 0)} s | {samples.Max(x => x.Connections)} | {samples.Sum(x => x.MovedServed)} | {samples.Sum(x => x.MovedNew)} | {samples.Max(x => x.MostBuiltByOneNode)} | {samples.Max(x => x.BuiltAtOnce)} |");
        }

        await to.WriteLineAsync();
        await to.WriteLineAsync("Errors and warnings in the logs of the nodes:");
        var problems = Directory.GetFiles(Topology.RunDirectory, "node-*.log").SelectMany(File.ReadLines)
            .Where(x => Regex.IsMatch(x, @"\b(warn|fail|crit): "))
            .Select(x => Regex.Replace(Regex.Replace(x, @"^\S+ ", ""), @"[0-9a-f]{8}-[0-9a-f-]{27}|t\d+-\d+|\d+", "#"))
            .Select(x => x[..Math.Min(x.Length, 190)])
            .GroupBy(x => x).OrderByDescending(x => x.Count()).Take(20);
        foreach (var problem in problems) await to.WriteLineAsync($"- {problem.Count()}x {problem.Key}");

        return appended.Missing + appended.Twice + published.Sum(x => x.Effects.Missing + x.Effects.Twice) + wrongDocuments.Count +
               reads.Count(x => x.Kind == "incomplete" && x.At >= phases[Math.Min(1, phases.Count - 1)].At);

        Effects compare(List<((string, int) Work, DateTimeOffset At)> happened)
        {
            var byWork = happened.GroupBy(x => x.Work).ToDictionary(x => x.Key, x => x.OrderBy(e => e.At).ToArray());
            var missing = logged.Where(x => !byWork.ContainsKey(x.Key)).Select(x => "missing: " + phaseAt(x.Value)).ToArray();
            var twice = byWork.Where(x => x.Value.Length > 1).Select(x => "twice: " + phaseAt(x.Value[^1].At)).ToArray();
            var where = string.Join(", ", missing.Concat(twice).GroupBy(x => x).Select(x => $"{x.Key} ({x.Count()})"));
            return new Effects(logged.Count, missing.Length, twice.Length, where);
        }
    }

    private static double Median(IEnumerable<double> values)
    {
        var sorted = values.Order().ToArray();
        return sorted.Length == 0 ? 0 : sorted[sorted.Length / 2];
    }

    private sealed record Read(DateTimeOffset At, string Kind, int Count, double Age, double Slowest);

    private static IEnumerable<Read> readReads()
    {
        foreach (var line in Directory.GetFiles(Topology.RunDirectory, "reads-*.jsonl").SelectMany(File.ReadLines))
        {
            JsonDocument json;
            try
            {
                json = JsonDocument.Parse(line);
            }
            catch (JsonException)
            {
                continue; // cut off by a kill
            }

            using (json)
            {
                var root = json.RootElement;
                yield return new Read(root.GetProperty("at").GetDateTimeOffset(), root.GetProperty("kind").GetString()!,
                    root.TryGetProperty("count", out var count) ? count.GetInt32() : 0,
                    root.TryGetProperty("age", out var age) ? age.GetDouble() : 0,
                    root.TryGetProperty("slowest", out var slowest) ? slowest.GetDouble() : 0);
            }
        }
    }
}
