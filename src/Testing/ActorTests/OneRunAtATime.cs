using IntegrationTests;
using Xunit;
using ActorTests;

[assembly: AssemblyFixture(typeof(OneRunAtATime))]

namespace ActorTests;

/// <summary>
///     GH-6375: one ActorTests run per PostgreSQL and SQL Server at a time. Its actor state lives under fixed schema names, and
///     the EF Core classes create tenant databases under fixed, server-wide names (efcore_actors_*), so two runs on one
///     server clear each other's state and race each other's slot agents.
///     A second run waits for the first instead. See <see cref="TestRunGuard" />.
/// </summary>
public sealed class OneRunAtATime() : TestRunGuard("ActorTests",
    new PostgresRunLock(Servers.PostgresConnectionString),
    new SqlServerRunLock(Servers.SqlServerConnectionString));
