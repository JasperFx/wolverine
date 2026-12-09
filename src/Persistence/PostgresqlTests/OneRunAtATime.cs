using IntegrationTests;
using Xunit;
using PostgresqlTests;

[assembly: AssemblyFixture(typeof(OneRunAtATime))]

namespace PostgresqlTests;

/// <summary>
///     GH-6375: one PostgresqlTests run per PostgreSQL server at a time. Its classes use fixed schema names and create sibling
///     databases under fixed, server-wide names (db1, db2, the tenant databases, ...), so two runs on one server drop and clear each
///     other's tables.
///     A second run waits for the first instead. See <see cref="TestRunGuard" />.
/// </summary>
public sealed class OneRunAtATime() : TestRunGuard("PostgresqlTests", new PostgresRunLock(Servers.PostgresConnectionString));
