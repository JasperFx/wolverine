using IntegrationTests;
using Xunit;
using EfCoreTests.MultiTenancy;

[assembly: AssemblyFixture(typeof(OneRunAtATime))]

namespace EfCoreTests.MultiTenancy;

/// <summary>
///     GH-6375: one EfCoreTests.MultiTenancy run per PostgreSQL and SQL Server at a time. Its tenant databases have fixed,
///     server-wide names on both servers (db1-3 on SQL Server), so two runs on one server drop and clear each other's
///     tenants.
///     A second run waits for the first instead. See <see cref="TestRunGuard" />.
/// </summary>
public sealed class OneRunAtATime() : TestRunGuard("EfCoreTests.MultiTenancy",
    new PostgresRunLock(Servers.PostgresConnectionString),
    new SqlServerRunLock(Servers.SqlServerConnectionString));
