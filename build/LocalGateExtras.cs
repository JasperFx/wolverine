using System;
using System.Collections.Concurrent;
using System.Collections.Generic;
using System.Linq;
using System.Threading.Tasks;
using Nuke.Common;
using Serilog;

// LocalGate's extras beside the suites' tail. The extras (the command-line smoke, the AOT smoke and the Bobcat samples,
// then the codegen pair) used to start only once the last suite had finished. But Bobcat offers the units most work
// first, so by the time the last unit has started, every unit still running is one of the last few and most of the
// worker budget is idle until the slowest of them is done: on 2026-12-24 every unit had started 20.8 minutes in and
// the suites ran until 23.9, while the extras then took another 6 minutes on their own.
//
// So once every unit has started, the gate starts the extras that can run beside a suite, in their usual order, one
// after another. Their targets then only wait for that work and report it, so Nuke's summary still names each with its
// verdict. What can run beside a suite:
//
//   - CICommandLineSmoke runs the Quickstart sample's command line, which never starts its host.
//   - CIAotSmoke builds and publishes its own smoke projects and runs them against the compose PostgreSQL and SQL
//     Server in a schema of their own per run (aot_marten_{guid}, aot_polecat_{guid}), which no suite reads.
//   - BobcatSamples builds the samples and runs their specs in databases of their own on the compose PostgreSQL
//     (cqrs_minimal_api, booking, ...; see RunnableBobcatSamples), which no suite uses, and on a SQLite file.
//
// What cannot, and still runs after every suite: CICodegenTest wipes ConsoleApp's generated code and CICodegenDrift
// regenerates every committed generated tree, including the AOT smoke projects' and the F# app the
// Behavioural.FSharpTests suite regenerates, so the pair runs after the suites and after these extras
// (CICodegenTest is .After all three).
//
// Not beside the suites, and back to after them, when the gate may recreate SQL Server mid-run (GH-5545: one unit on
// SQL Server, so the sqlserver track heals): the AOT smoke's Polecat lane would lose its database to the heal. And
// --gate-extras-after-suites keeps the old order outright.
partial class Build
{
    [Parameter("LocalGate: run the extras after the last suite finishes, as before, instead of beside the suites' tail")]
    readonly bool GateExtrasAfterSuites;

    readonly ConcurrentDictionary<string, Task> _overlappedExtras = new(StringComparer.OrdinalIgnoreCase);

    /// <summary>
    /// The extras that may run beside the suites, in the order LocalGate runs them, with the extra each belongs to for
    /// --affected (build/AffectedGate.cs) and the target it depends on, if any.
    /// </summary>
    (string Target, string Extra, string DependsOn, Action Work)[] overlappableExtras() =>
    [
        (nameof(CICommandLineSmoke), nameof(CICommandLineSmoke), null, ciCommandLineSmoke),
        (nameof(CIAotSmoke), nameof(CIAotSmoke), null, ciAotSmoke),
        (nameof(CompileBobcatSamples), nameof(BobcatSamples), null, compileBobcatSamples),
        (nameof(TestBobcatSamples), nameof(BobcatSamples), nameof(CompileBobcatSamples), testBobcatSamples),
        (nameof(TestBobcatSamplesOnFisher), nameof(BobcatSamples), nameof(CompileBobcatSamples), testBobcatSamplesOnFisher)
    ];

    /// <summary>
    /// The extras this run will start beside the suites' tail: those this invocation runs at all (in Nuke's execution
    /// plan, and selected under --affected), when the suites run in this invocation too. Decided on the main thread
    /// before the gate runs. Empty when the gate may heal SQL Server, or under --gate-extras-after-suites.
    /// </summary>
    (string Target, string DependsOn, Action Work)[] extrasBesideTheSuites(bool healSqlServer)
    {
        if (GateExtrasAfterSuites) return [];

        if (healSqlServer)
        {
            Log.Information("LocalGate: the extras run after the suites, because SQL Server may be recreated mid-gate (GH-5545)");
            return [];
        }

        var planned = ExecutionPlan.Select(x => x.Name).ToHashSet(StringComparer.OrdinalIgnoreCase);
        return overlappableExtras()
            .Where(x => planned.Contains(x.Target) && gateExtraSelected(x.Extra))
            .Select(x => (x.Target, x.DependsOn, x.Work))
            .ToArray();
    }

    /// <summary>
    /// Starts <paramref name="extras"/> one after another, in order, on a thread of their own, and records each so its
    /// target waits for it instead of running it. Like Nuke with ProceedAfterFailure, a failed extra does not stop the
    /// next, but one whose dependency failed does not run.
    /// </summary>
    void startExtrasBesideTheSuites((string Target, string DependsOn, Action Work)[] extras)
    {
        if (extras.Length == 0) return;

        Log.Information("LocalGate: every unit has started, so {Extras} start now, beside the suites' tail",
            string.Join(", ", extras.Select(x => x.Target)));

        Task previous = Task.CompletedTask;
        foreach (var (target, dependsOn, work) in extras)
        {
            var dependency = dependsOn is null ? null : _overlappedExtras.GetValueOrDefault(dependsOn);
            var step = previous.ContinueWith(_ =>
            {
                if (dependency is { IsCompletedSuccessfully: false })
                    throw new InvalidOperationException($"{target} did not run: {dependsOn} failed");

                Log.Information("LocalGate: {Target} (beside the suites)", target);
                work();
            }, TaskScheduler.Default);

            _overlappedExtras[target] = step;
            previous = step;
        }
    }

    /// <summary>
    /// The body of an extra's target: when LocalGate already started its work beside the suites, wait for that work and
    /// report its outcome; otherwise do the work now, as the target always did.
    /// </summary>
    void runOrJoinExtra(string target, Action work)
    {
        if (_overlappedExtras.TryGetValue(target, out var started))
        {
            Log.Information("{Target} ran beside the suites; {State}", target,
                started.IsCompleted ? "reporting its outcome" : "waiting for it to finish");
            started.GetAwaiter().GetResult();
            return;
        }

        work();
    }
}
