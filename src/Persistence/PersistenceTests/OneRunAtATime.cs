using IntegrationTests;
using Xunit;
using PersistenceTests;

[assembly: AssemblyFixture(typeof(OneRunAtATime))]

namespace PersistenceTests;

/// <summary>
///     GH-6375: one PersistenceTests run per PostgreSQL and SQL Server at a time. Its classes use fixed schema names on both, and
///     create sibling Postgres databases under fixed, server-wide names (things, database1-4, ...), so two runs on one
///     server drop and clear each other's tables.
///     A second run waits for the first instead. See <see cref="TestRunGuard" />.
/// </summary>
public sealed class OneRunAtATime() : TestRunGuard("PersistenceTests",
    new PostgresRunLock(Servers.PostgresConnectionString),
    new SqlServerRunLock(Servers.SqlServerConnectionString));
