using System;
using System.Collections.Generic;
using System.Linq;
using Bobcat.Supervisor;

// GH-6938. Some tests of a gate suite run only when asked for, as an opt-in suite does (OptIn in build/LocalGate.cs):
// ActorTransportTests' Azure Service Bus slot classes, which need the emulator. Kept free of Nuke so BuildTests can test it.

/// <summary>
/// Tests of a suite whose class carries the trait <paramref name="Trait"/> = <paramref name="Value"/>: left out of the
/// suite's unit unless --gate-with or --gate-only names <paramref name="OptInName"/>, and when named they bring
/// <paramref name="Services"/>, which then hold their tracks.
/// </summary>
sealed record OptInTestGroup(string Trait, string Value, string OptInName, string[] Services);

static class GateOptIn
{
    /// <summary>Whether --gate-with or --gate-only names the group</summary>
    public static bool IsOptedIn(OptInTestGroup group, string[] gateWith, string[] gateOnly) =>
        (gateWith ?? []).Concat(gateOnly ?? [])
        .Any(name => group.OptInName.Contains(name, StringComparison.OrdinalIgnoreCase));

    /// <summary>Whether a test belongs to the group</summary>
    public static bool IsIn(OptInTestGroup group, WorkerTest test) =>
        test.Traits.TryGetValue(group.Trait, out var value) && value.Contains(group.Value);

    /// <summary>A filter that leaves out the tests of every group not asked for; null when every group was asked for</summary>
    public static Func<WorkerTest, bool> FilterFor(IReadOnlyList<OptInTestGroup> groups, string[] gateWith, string[] gateOnly)
    {
        var left = groups.Where(x => !IsOptedIn(x, gateWith, gateOnly)).ToArray();
        if (left.Length == 0) return null;

        return test => !left.Any(group => IsIn(group, test));
    }

    /// <summary>The services of the groups asked for</summary>
    public static string[] ServicesOf(IReadOnlyList<OptInTestGroup> groups, string[] gateWith, string[] gateOnly) =>
        groups.Where(x => IsOptedIn(x, gateWith, gateOnly)).SelectMany(x => x.Services).Distinct().ToArray();
}
