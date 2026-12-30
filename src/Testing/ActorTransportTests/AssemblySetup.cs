global using Xunit;
global using ActorTests;
global using ActorTests.Backends;
global using ActorTests.Specs;
global using ActorTransportTests.Backends;
using ActorTransportTests;
using IntegrationTests;

// As in ActorTests: the actor types of these specifications keep static records of what they did, and every backend runs
// the same actor types, so the whole assembly runs one test at a time
[assembly: CollectionBehavior(CollectionBehavior.CollectionPerAssembly)]
[assembly: AssemblyFixture(typeof(OneTransportRunAtATime))]

namespace ActorTransportTests;

/// <summary>
///     GH-7095. One run of this suite per PostgreSQL database at a time, as ActorTests has one of its own
///     (<see cref="OneRunAtATime" />). Only PostgreSQL: no class here uses SQL Server, and every name outside the database
///     is derived from it by <see cref="RunScope" />
/// </summary>
public sealed class OneTransportRunAtATime() : TestRunGuard("ActorTransportTests",
    new PostgresRunLock(Servers.PostgresConnectionString, RunLockScope.Database));
