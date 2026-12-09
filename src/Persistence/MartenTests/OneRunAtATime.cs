using IntegrationTests;
using Xunit;
using MartenTests;

[assembly: AssemblyFixture(typeof(OneRunAtATime))]

namespace MartenTests;

/// <summary>
///     GH-6375: one MartenTests run per PostgreSQL server at a time. Its classes use fixed schema names and create tenant
///     databases under fixed, server-wide names (tenant1-4), so two runs on one server drop and clear each other's tables and share
///     each other's async daemons.
///     A second run waits for the first instead. See <see cref="TestRunGuard" />.
/// </summary>
public sealed class OneRunAtATime() : TestRunGuard("MartenTests", new PostgresRunLock(Servers.PostgresConnectionString));
