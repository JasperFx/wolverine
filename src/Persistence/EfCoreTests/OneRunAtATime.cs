using IntegrationTests;
using Xunit;
using EfCoreTests;

[assembly: AssemblyFixture(typeof(OneRunAtATime))]

namespace EfCoreTests;

/// <summary>
///     GH-6375: one EfCoreTests run per PostgreSQL and SQL Server at a time. Its classes use fixed schema names on both and create
///     sibling databases beside the main one, so two runs on one server drop and clear each other's tables.
///     A second run waits for the first instead. See <see cref="TestRunGuard" />.
/// </summary>
public sealed class OneRunAtATime() : TestRunGuard("EfCoreTests",
    new PostgresRunLock(Servers.PostgresConnectionString),
    new SqlServerRunLock(Servers.SqlServerConnectionString));
