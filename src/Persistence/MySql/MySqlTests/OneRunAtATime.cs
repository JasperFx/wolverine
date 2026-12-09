using IntegrationTests;
using Xunit;
using MySqlTests;

[assembly: AssemblyFixture(typeof(OneRunAtATime))]

namespace MySqlTests;

/// <summary>
///     GH-6375: one MySqlTests run per MySQL server at a time. Wolverine's MySQL schemas are databases, and the suite drops and
///     recreates them under fixed names, so two runs on one server drop each other's tables mid-test.
///     A second run waits for the first instead. See <see cref="TestRunGuard" />.
/// </summary>
public sealed class OneRunAtATime() : TestRunGuard("MySqlTests", new MySqlRunLock(Servers.MySqlConnectionString));
