using System;
using System.Linq;
using Bobcat.Supervisor;
using Nuke.Common;
using Nuke.Common.IO;
using Serilog;

// The local gate for actor work: every test that exercises actors, as one Bobcat gate, through the same machinery
// as LocalGate (build/LocalGate.cs): build once, the suites' own Docker services, tracks, databases and supervisors.
//
//   ./build.sh ActorGate                           ActorTests, and the actor classes of the other suites below
//   ./build.sh ActorGate --gate-only ActorTests    only the units whose project name contains one of these
//   ./build.sh ActorGate --gate-only ActorTransportTests   the actor tests on every slot transport but PostgreSQL and SQL Server
//   ./build.sh ActorGate --gate-with AzureServiceBus  also ActorTransportTests' Azure Service Bus classes, which are opt-in
//                                                  (GateSuite.OptInTests, build/GateOptIn.cs) and need the emulator
//   ./build.sh ActorGate --framework net11.0       every unit on net11.0, the way local gating runs (12/28): each of the
//                                                  suites below targets net10.0;net11.0 and has no Frameworks pin
//
// A unit here is a suite of LocalGate's table, whole or narrowed by a test filter. The suites and their filters are
// ActorGateSuites below: add a suite there when actor tests land in another test project. The durations of its units
// are kept apart from LocalGate's (a slice of PolecatTests is not PolecatTests), so neither gate misorders the other.
partial class Build
{
    /// <summary>
    /// The suites whose tests exercise actors, each with the filter that picks its actor tests (null: the whole suite).
    /// Every name is a suite of <see cref="GateSuites"/>, so its services, databases and tracks are LocalGate's.
    /// </summary>
    static readonly (string Suite, Func<WorkerTest, bool> Filter)[] ActorGateSuites =
    [
        // Every actor specification and backend test
        ("ActorTests", null),
        // GH-7095: the backend-neutral ones on every other slot transport
        ("ActorTransportTests", null),
        // Actors stored in Polecat and Fisher (GH-6359)
        ("PolecatTests", includeNamespaces("PolecatTests.Actors")),
        ("FisherTests", includeNamespaces("FisherTests.Actors")),
        // Bobcat's own specifications of actor reminders under a test's clock (GH-6900, GH-6901)
        ("Wolverine.Bobcat.Tests",
            includeNamespaces("Wolverine.Bobcat.Tests.ActorReminders6900", "Wolverine.Bobcat.Tests.ActorReminders6901")),
        // The actors tutorial's code (docs/tutorials)
        ("TutorialSamples", includeNamespaces("TutorialSamples.Actors")),
        // [ActorState], an actor's saved state over HTTP (GH-6941)
        ("Wolverine.Http.Tests", includeNamespaces("Wolverine.Http.Tests.Actors"))
    ];

    static AbsolutePath actorGateDurationsPath()
    {
        var commonDirectory = gitCommonDirectory();
        return commonDirectory is null
            ? RootDirectory / ".bobcat" / "actor-gate-durations.json"
            : commonDirectory / "bobcat" / "actor-gate-durations.json";
    }

    Target ActorGate => _ => _
        .Description("Every test that exercises actors (ActorTests, ActorTransportTests, and the actor classes of PolecatTests, FisherTests, " +
                     "Wolverine.Bobcat.Tests, TutorialSamples and Wolverine.Http.Tests) as one Bobcat gate, through LocalGate's machinery")
        .Executes(async () =>
        {
            var selected = ActorGateSuites
                .Where(x => GateOnly is not { Length: > 0 } ||
                            GateOnly.Any(name => x.Suite.Contains(name, StringComparison.OrdinalIgnoreCase)))
                .ToArray();
            if (selected.Length == 0)
                throw new InvalidOperationException($"--gate-only {string.Join(" ", GateOnly)} matched no ActorGate suite.");

            var suites = selected
                .Select(x => GateSuites.SingleOrDefault(s => s.Name.Equals(x.Suite, StringComparison.OrdinalIgnoreCase))
                             ?? throw new InvalidOperationException(
                                 $"ActorGate names {x.Suite}, which is not a suite of LocalGate's table (build/LocalGate.cs)"))
                .ToArray();

            var filters = selected.ToDictionary(x => x.Suite, x => x.Filter, StringComparer.OrdinalIgnoreCase);
            Log.Information("ActorGate: {Suites}", string.Join(", ",
                selected.Select(x => x.Filter is null ? x.Suite : x.Suite + " (actor classes)")));

            await runGateSuites(suites, new GateRun(nameof(ActorGate), nameof(ActorGate), actorGateDurationsPath(),
                SeedDurations: false, FilterFor: suite => filters[suite.Name]));
        });
}
