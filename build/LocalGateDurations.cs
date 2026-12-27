using System;
using System.Collections.Generic;
using System.Diagnostics;
using System.IO;
using System.Linq;
using System.Text.Json;
using Bobcat.Supervisor;
using Nuke.Common.IO;
using Serilog;

// What orders LocalGate's units. Bobcat's GateScheduler offers a unit it has no prediction for FIRST, in the declaration
// order of the GateSuites table, then the rest by predicted work (wall clock x workers), most first. Predictions come
// from the gate's durations file, the mean of each unit's last few runs on this machine.
//
// Until now that file was <worktree>/.bobcat/gate-durations.json, and --affected and --gate-only ran with none at all.
// Almost every gate runs in a fresh worktree, so almost every gate started its units in table order: on 2026-12-21
// Wolverine.RabbitMQ.Tests (~16 minutes on its one lane, the longest unit) started 10m40s in, and the suites took
// 28:51 when ~19 minutes was possible.
//
// So:
//   - the file lives in the git common directory (<repo>/.git/bobcat/gate-durations.json), which every worktree of the
//     repository shares, so one worktree's runs order the next worktree's gate;
//   - --affected and --gate-only read and record it too (Bobcat records only the units a run ran, and keeps the rest);
//   - a unit with no recorded run gets its first prediction from build/gate-durations.seed.json, committed, so even a
//     new machine orders the gate longest first. The seed is one recorded run among the unit's last few, so it ages
//     out as the unit's own runs come in.
partial class Build
{
    static AbsolutePath GateDurationsSeedPath => RootDirectory / "build" / "gate-durations.seed.json";

    /// <summary>The durations file every worktree of this repository shares, or the worktree's own when git cannot say.</summary>
    static AbsolutePath gateDurationsPath()
    {
        var commonDirectory = gitCommonDirectory();
        return commonDirectory is null
            ? RootDirectory / ".bobcat" / "gate-durations.json"
            : commonDirectory / "bobcat" / "gate-durations.json";
    }

    static AbsolutePath gitCommonDirectory()
    {
        try
        {
            var start = new ProcessStartInfo("git", "rev-parse --git-common-dir")
            {
                WorkingDirectory = RootDirectory,
                RedirectStandardOutput = true,
                RedirectStandardError = true,
                UseShellExecute = false
            };

            using var process = Process.Start(start);
            if (process is null) return null;

            var output = process.StandardOutput.ReadToEnd().Trim();
            process.WaitForExit();
            if (process.ExitCode != 0 || output.Length == 0) return null;

            // Relative (".git") in the main checkout, absolute in a linked worktree
            return Path.IsPathRooted(output) ? (AbsolutePath)output : RootDirectory / output;
        }
        catch (Exception e)
        {
            Log.Warning(e, "Could not find the git common directory; LocalGate keeps its durations in this worktree");
            return null;
        }
    }

    /// <summary>
    /// The seed's predictions, by suite (test project) name. Empty, not an error, when the file is missing or unreadable:
    /// the gate then orders as it always did.
    /// </summary>
    static IReadOnlyDictionary<string, TimeSpan> readGateDurationsSeed()
    {
        try
        {
            if (!File.Exists(GateDurationsSeedPath)) return new Dictionary<string, TimeSpan>();

            using var document = JsonDocument.Parse(File.ReadAllText(GateDurationsSeedPath));
            return document.RootElement.GetProperty("seconds").EnumerateObject()
                .ToDictionary(p => p.Name, p => TimeSpan.FromSeconds(p.Value.GetDouble()), StringComparer.OrdinalIgnoreCase);
        }
        catch (Exception e)
        {
            Log.Warning(e, "Could not read {Seed}; units with no recorded run start first, in table order", GateDurationsSeedPath);
            return new Dictionary<string, TimeSpan>();
        }
    }

    /// <summary>
    /// The gate's durations, with a prediction filled in from the seed for every unit of <paramref name="units"/> that has
    /// no recorded run. A unit the seed does not know either keeps no prediction, and Bobcat starts it first, which is its
    /// rule for a unit it knows nothing about.
    /// </summary>
    static GateDurations loadSeededGateDurations(AbsolutePath path, IReadOnlyList<GateUnit> units, out int seeded)
    {
        var durations = GateDurations.Load(path);
        var seed = readGateDurationsSeed();

        seeded = 0;
        foreach (var unit in units)
        {
            if (durations.Predict(unit) is not null) continue;
            if (!seed.TryGetValue(unit.Project.Name, out var predicted)) continue;

            durations.Record(unit.Name, predicted);
            seeded++;
        }

        return durations;
    }

    /// <summary>
    /// Writes the seed's predictions for <paramref name="units"/> into the durations file at <paramref name="path"/>, which
    /// the gate then reads before its run. Never fails the gate: ordering is an optimisation.
    /// </summary>
    static void seedGateDurations(AbsolutePath path, IReadOnlyList<GateUnit> units)
    {
        try
        {
            var durations = loadSeededGateDurations(path, units, out var seeded);
            if (seeded == 0) return;

            durations.Save(path);
            Log.Information("LocalGate: {Count} unit(s) had no recorded run here; seeded their predictions from {Seed} into {Path}",
                seeded, RootDirectory.GetRelativePathTo(GateDurationsSeedPath), path);
        }
        catch (Exception e)
        {
            Log.Warning(e, "Could not seed the gate durations at {Path}; units with no recorded run start first", path);
        }
    }

    /// <summary>
    /// The order the gate will offer <paramref name="units"/> to its worker budget, with each unit's prediction, from what
    /// the gate would read (seed included). Writes nothing. Bobcat's GateScheduler is internal, so this is its documented
    /// rule: units with no prediction first, in declaration order, then by predicted work (wall clock times the workers
    /// the unit gets under the budget), most first.
    /// </summary>
    static IReadOnlyList<(GateUnit Unit, TimeSpan? Predicted)> predictedGateOrder(IReadOnlyList<GateUnit> units, int budget)
    {
        var durations = loadSeededGateDurations(gateDurationsPath(), units, out _);
        var predicted = units.Select(unit => (Unit: unit, Predicted: durations.Predict(unit))).ToArray();

        return predicted.Where(x => x.Predicted is null)
            .Concat(predicted.Where(x => x.Predicted is not null)
                .OrderByDescending(x => x.Predicted!.Value.Ticks * Math.Max(1, Math.Min(x.Unit.Workers, budget))))
            .ToArray();
    }
}
