using IntegrationTests;
using Xunit;
using SqlServerTests;

[assembly: AssemblyFixture(typeof(OneRunAtATime))]

namespace SqlServerTests;

/// <summary>
///     GH-6375: one SqlServerTests run per SQL Server catalog at a time. Its classes use fixed schema names in the catalog its
///     connection string names, and its sibling databases are named after that catalog (<see cref="LaneDatabases" />),
///     so two runs on one catalog clear each other's tables. Per catalog, not per server: CISqlServer and LocalGate run
///     four lanes side by side on one SQL Server, each on a catalog of its own (wolverine_w0..3), and they must not
///     wait for each other.
///     A second run waits for the first instead. See <see cref="TestRunGuard" />.
/// </summary>
public sealed class OneRunAtATime() : TestRunGuard("SqlServerTests", new SqlServerRunLock(Servers.SqlServerConnectionString, RunLockScope.Database));
