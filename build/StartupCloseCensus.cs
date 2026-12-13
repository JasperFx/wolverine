using System;
using System.Collections.Generic;
using System.Diagnostics;
using System.Diagnostics.Tracing;
using System.IO;
using System.Linq;
using System.Text;
using System.Threading;
using System.Threading.Tasks;
using Microsoft.Diagnostics.NETCore.Client;
using Microsoft.Diagnostics.Tracing.Etlx;
using Nuke.Common.IO;
using Serilog;

// GH-4810. The startup close census: a CI-time gate for the AOT reflective-generics bug class that needs no
// native image and infers nothing from method bodies. It OBSERVES a JIT run of each smoke instead.
//
// Every bug in this class (#4752, #4778, #4803, #4805, #4847, #4848) was a generic closed REFLECTIVELY --
// MakeGenericType / MakeGenericMethod, usually through CloseAndBuildAs -- while a native image ran, which ILC
// either trimmed (a constructor) or never generated code for (a value-type or token-less instantiation). The
// trim analyzers missed all of them, because the sites were suppressed with "codegen time only"
// justifications that were false, and because four of the nine failures were entered from a chain constructor
// or WolverineRuntime.StartAsync rather than from anything that looks like a policy. The measurements are in
// .claude/docs/aot_suppression_audit.md.
//
// So instead of deciding statically where a close CAN run, this records where one DID: the CoreCLR runtime
// emits TypeLoadStart/Stop events (keyword TypeDiagnostic), and EventPipe records a managed stack with each.
// A generic whose FIRST load sits directly under RuntimeType.MakeGenericType or MakeGenericMethod was closed
// reflectively, and the first frame below that which is not BCL names the member that did it. Each (open
// generic, calling member) pair must be listed in build/aot-startup-closes.txt with the reason it is safe in a
// native image; a pair that is not listed fails CIAotSmoke.
//
// Known blind spot, stated so nobody mistakes the census for more than it is: first-load attribution. A
// reflective close of a type something else already loaded fires no event. That is mostly the safe case -- a
// static reference is what ILC compiles too -- but it is not proof.
static class StartupCloseCensus
{
    /// <summary>The checked-in census, repository-relative.</summary>
    public const string CensusFile = "build/aot-startup-closes.txt";

    // TypeDiagnostic: TypeLoadStart / TypeLoadStop, which carry the loaded type's name.
    const long TypeDiagnosticKeyword = 0x8000000000;

    // Below this many generic type loads, the trace did not see the application start -- a session attached
    // too late, a provider that was never enabled, a runtime that stopped emitting the events. An empty trace
    // finds no closes and would pass, which is worse than no gate at all: it looks like coverage.
    const int MinimumGenericTypeLoads = 1000;

    static readonly string[] CritterStackNamespaces =
        ["Wolverine.", "JasperFx.", "Fisher.", "Marten.", "Polecat.", "Weasel."];

    public record ObservedClose(string OpenGeneric, string Caller, string ClosedType, bool UnderCodegen);

    public record SmokeCensus(string Smoke, int ExitCode, int GenericTypeLoads, IReadOnlyList<ObservedClose> Closes);

    public record CensusEntry(string OpenGeneric, string Caller, string Reason, int Line);

    /// <summary>
    ///     Run one built smoke (<c>dotnet &lt;dll&gt;</c>) under an in-process EventPipe session, and return the
    ///     reflective closes it performed.
    /// </summary>
    /// <remarks>
    ///     The child starts suspended (<c>DOTNET_DefaultDiagnosticPortSuspend=1</c>) and is resumed only once the
    ///     session is live, so the trace sees the host from its first type load. Attaching to a running process
    ///     would miss exactly the startup closes this exists to find.
    /// </remarks>
    public static SmokeCensus Run(string smoke, AbsolutePath dll, AbsolutePath workingDirectory, AbsolutePath traceDirectory)
    {
        traceDirectory.CreateDirectory();
        var tracePath = traceDirectory / $"{smoke}.nettrace";
        tracePath.DeleteFile();

        var startInfo = new ProcessStartInfo("dotnet", $"\"{dll}\"")
        {
            WorkingDirectory = workingDirectory,
            UseShellExecute = false,
            RedirectStandardOutput = true,
            RedirectStandardError = true
        };
        startInfo.Environment["DOTNET_DefaultDiagnosticPortSuspend"] = "1";

        using var process = Process.Start(startInfo)
                            ?? throw new InvalidOperationException($"Could not start {dll}");
        process.OutputDataReceived += (_, e) => { if (e.Data != null) Console.WriteLine($"[{smoke}] {e.Data}"); };
        process.ErrorDataReceived += (_, e) => { if (e.Data != null) Console.WriteLine($"[{smoke}] {e.Data}"); };
        process.BeginOutputReadLine();
        process.BeginErrorReadLine();

        try
        {
            var client = waitForDiagnosticPort(process);

            var providers = new[]
            {
                new EventPipeProvider("Microsoft-Windows-DotNETRuntime", EventLevel.Verbose, TypeDiagnosticKeyword)
            };

            // requestRundown (the default) is what names the frames: method rundown at session end maps every
            // address on the recorded stacks to a method, without the JIT keyword's per-method events.
            using var session = client.StartEventPipeSession(providers, requestRundown: true, circularBufferMB: 512);

            var copy = Task.Run(async () =>
            {
                await using var file = File.Create(tracePath);
                await session.EventStream.CopyToAsync(file);
            });

            client.ResumeRuntime();

            if (!process.WaitForExit(TimeSpan.FromMinutes(3)))
            {
                process.Kill(entireProcessTree: true);
                throw new TimeoutException($"{smoke} did not exit within 3 minutes under the startup close census");
            }

            process.WaitForExit();

            // The stream ends when the runtime shuts the session down at process exit, after its rundown.
            if (!copy.Wait(TimeSpan.FromMinutes(1)))
            {
                throw new TimeoutException($"The EventPipe stream for {smoke} did not end after the process exited");
            }
        }
        catch
        {
            if (!process.HasExited) process.Kill(entireProcessTree: true);
            throw;
        }

        var (loads, closes) = Read(tracePath);
        return new SmokeCensus(smoke, process.ExitCode, loads, closes);
    }

    static DiagnosticsClient waitForDiagnosticPort(Process process)
    {
        var deadline = DateTime.UtcNow.AddSeconds(30);
        while (DateTime.UtcNow < deadline)
        {
            if (process.HasExited)
            {
                throw new InvalidOperationException(
                    $"The smoke exited with {process.ExitCode} before its diagnostic port opened");
            }

            if (DiagnosticsClient.GetPublishedProcesses().Contains(process.Id))
            {
                return new DiagnosticsClient(process.Id);
            }

            Thread.Sleep(50);
        }

        throw new TimeoutException($"Process {process.Id} never published a diagnostic port");
    }

    /// <summary>
    ///     Read a <c>.nettrace</c> taken with the TypeDiagnostic keyword and return the number of generic type
    ///     loads it saw and every reflective close at a Critter Stack call site, noise filtered out.
    /// </summary>
    public static (int GenericTypeLoads, IReadOnlyList<ObservedClose> Closes) Read(AbsolutePath tracePath)
    {
        var etlx = TraceLog.CreateFromEventPipeDataFile(tracePath);
        using var log = new TraceLog(etlx);

        var loads = 0;
        var closes = new List<ObservedClose>();
        var seen = new HashSet<string>();

        foreach (var ev in log.Events)
        {
            if (!ev.EventName.Contains("TypeLoad", StringComparison.OrdinalIgnoreCase) ||
                !ev.EventName.Contains("Stop", StringComparison.OrdinalIgnoreCase))
            {
                continue;
            }

            var typeName = ev.PayloadByName("TypeName") as string ?? "";
            if (!typeName.Contains('<')) continue;
            loads++;

            if (isNoise(typeName)) continue;

            var frames = new List<string>();
            for (var stack = ev.CallStack(); stack != null; stack = stack.Caller)
            {
                frames.Add(stack.CodeAddress.FullMethodName ?? "");
            }

            var reflective = frames.FindIndex(f =>
                f.Contains(".MakeGenericType(") || f.Contains(".MakeGenericMethod("));
            if (reflective < 0) continue;

            // The load has to be caused BY the reflective call: only runtime and BCL frames above it. A type the
            // JIT loads while compiling some method that a reflective call happens to be underneath is not one.
            if (frames.Take(reflective).Any(f => f.Length > 0 && f != "?" && !f.StartsWith("System."))) continue;

            // A close the BCL or Microsoft.Extensions makes on its own behalf -- dependency injection resolving
            // IEnumerable<T>, System.Text.Json building converters in reflection mode (off in a native image),
            // RegexOptions.Compiled -- is that library's AOT story, not ours. Decided by which library made the
            // reflective call, so a close Wolverine makes through CloseAndBuildAs still lands on its caller.
            var madeBy = frames.Skip(reflective + 1).FirstOrDefault(f =>
                f.Length > 0 && f != "?" && !f.StartsWith("System.Reflection.") && !f.StartsWith("System.RuntimeType") &&
                !f.StartsWith("System.Type."));
            if (madeBy == null || madeBy.StartsWith("System.") || madeBy.StartsWith("Microsoft.")) continue;

            var caller = frames.Skip(reflective + 1).FirstOrDefault(isCallSite);
            if (caller == null) continue;

            var member = NormalizeMember(caller);
            if (!CritterStackNamespaces.Any(member.StartsWith)) continue;

            var openGeneric = OpenDefinition(typeName);
            if (!seen.Add(openGeneric + "|" + member + "|" + typeName)) continue;

            closes.Add(new ObservedClose(openGeneric, member, typeName,
                frames.Any(f => f.Contains("AssembleTypes"))));
        }

        return (loads, closes);
    }

    // The runtime closes IEquatable<T> / IComparable<T> itself to build EqualityComparer<T>.Default and
    // Comparer<T>.Default, and ILC handles both intrinsically. Microsoft.Extensions closes Logger<T>,
    // OptionsFactory<T> and the like through dependency injection's own open-generic support, which is
    // annotated for trimming and is not Critter Stack code -- including when JasperFx's container is the one
    // asking for them.
    static bool isNoise(string typeName) =>
        typeName.StartsWith("System.IEquatable`1<") ||
        typeName.StartsWith("System.IComparable`1<") ||
        typeName.StartsWith("Microsoft.Extensions.");

    static bool isCallSite(string frame) =>
        frame.Length > 0 && frame != "?" &&
        !frame.StartsWith("System.") &&
        !frame.StartsWith("Microsoft.Extensions.") &&
        !frame.StartsWith("JasperFx.Core.Reflection.");

    /// <summary><c>Foo`1&lt;Bar&gt;</c> → <c>Foo`1</c>.</summary>
    public static string OpenDefinition(string typeName)
    {
        var index = typeName.IndexOf('<');
        return index < 0 ? typeName : typeName[..index];
    }

    /// <summary>
    ///     A stack frame's method name without its parameter list or generic instantiations:
    ///     <c>Wolverine.Configuration.Chain`2[System.__Canon,System.__Canon].tryApplyResponseAware()</c> →
    ///     <c>Wolverine.Configuration.Chain`2.tryApplyResponseAware</c>.
    /// </summary>
    public static string NormalizeMember(string frame)
    {
        var builder = new StringBuilder();
        var depth = 0;
        foreach (var c in frame)
        {
            if (c == '(' && depth == 0) break;
            if (c == '[') { depth++; continue; }
            if (c == ']') { depth--; continue; }
            if (depth == 0) builder.Append(c);
        }

        return builder.ToString().Trim();
    }

    /// <summary>
    ///     Lines are <c>open generic | calling member | reason</c>; blank lines and <c>#</c> comments are ignored.
    ///     A reason is required, because an entry nobody can justify is the "codegen time only" suppression all
    ///     over again.
    /// </summary>
    public static IReadOnlyList<CensusEntry> ReadCensus(AbsolutePath path)
    {
        var entries = new List<CensusEntry>();
        var lines = File.ReadAllLines(path);
        for (var i = 0; i < lines.Length; i++)
        {
            var line = lines[i].Trim();
            if (line.Length == 0 || line.StartsWith('#')) continue;

            var parts = line.Split('|', 3, StringSplitOptions.TrimEntries);
            if (parts.Length != 3 || parts.Any(string.IsNullOrWhiteSpace))
            {
                throw new FormatException(
                    $"{CensusFile}:{i + 1} must read 'open generic | calling member | reason', with all three present: {line}");
            }

            entries.Add(new CensusEntry(parts[0], parts[1], parts[2], i + 1));
        }

        return entries;
    }

    /// <summary>
    ///     Compare what the smokes did with the census. Returns the failures; an empty list is a pass. A close that
    ///     is not listed fails, and so does a listed entry that no smoke observed.
    /// </summary>
    public static IReadOnlyList<string> Compare(IReadOnlyList<SmokeCensus> runs, IReadOnlyList<CensusEntry> census)
    {
        var failures = new List<string>();

        foreach (var run in runs)
        {
            if (run.ExitCode != 0)
            {
                failures.Add($"{run.Smoke} exited with {run.ExitCode} under the census; its own output is above");
            }

            if (run.GenericTypeLoads < MinimumGenericTypeLoads)
            {
                failures.Add(
                    $"{run.Smoke}: the trace saw only {run.GenericTypeLoads} generic type loads (at least {MinimumGenericTypeLoads} expected), so it did not watch the application start and its empty census proves nothing");
            }
        }

        var known = census.ToDictionary(x => key(x.OpenGeneric, x.Caller), StringComparer.Ordinal);
        var observedKeys = new HashSet<string>(StringComparer.Ordinal);

        var unknown = runs
            .SelectMany(run => run.Closes.Select(close => (run.Smoke, Close: close)))
            .GroupBy(x => key(x.Close.OpenGeneric, x.Close.Caller))
            .ToList();

        foreach (var group in unknown)
        {
            observedKeys.Add(group.Key);
            if (known.ContainsKey(group.Key)) continue;

            var first = group.First();
            var smokes = string.Join(", ", group.Select(x => x.Smoke).Distinct());
            failures.Add(
                $"NEW startup close: {first.Close.OpenGeneric} | {first.Close.Caller}{Environment.NewLine}" +
                $"      e.g. {first.Close.ClosedType}{(first.Close.UnderCodegen ? " (under AssembleTypes)" : "")}, in {smokes}");
        }

        // A stale entry fails too. It pre-approves a close that no longer happens, so if that close ever comes
        // back -- the fix for a NOT SAFE entry reverted, say -- the census would pass it in silence. The set of
        // observed pairs has been identical run to run (first-load attribution is deterministic for a given
        // smoke), so this does not flake; if a smoke stops exercising a shape, the answer is to restore the
        // shape or delete the entry, not to keep an approval nothing checks.
        foreach (var entry in census.Where(x => !observedKeys.Contains(key(x.OpenGeneric, x.Caller))))
        {
            failures.Add(
                $"STALE census entry, {CensusFile}:{entry.Line}: {entry.OpenGeneric} | {entry.Caller} was not observed in any smoke. " +
                "Delete it if the close is gone; if a smoke stopped exercising that shape, restore the shape.");
        }

        return failures;
    }

    public const string Guidance =
        "A generic is now closed reflectively (MakeGenericType / MakeGenericMethod, usually through CloseAndBuildAs) " +
        "while a TypeLoadMode.Static application runs -- which is exactly what a native image does at the same point, " +
        "and what crashed #4752, #4778, #4803, #4805, #4847 and #4848 in production or in a native lane. In order of " +
        "preference: de-genericize the type so nothing is closed (GH-4805, GH-4848); guard the close with " +
        "RuntimeFeature.IsDynamicCodeSupported if it really is codegen-only (GH-4811); or root it so ILC generates the " +
        "instantiation (IAotRootSource, and remember a [DynamicDependency] over a value-type instantiation generates " +
        "nothing). Then add the pair to " + CensusFile + " with the reason it is safe. See " +
        ".claude/docs/aot_suppression_audit.md.";

    static string key(string openGeneric, string caller) => openGeneric + " | " + caller;
}
