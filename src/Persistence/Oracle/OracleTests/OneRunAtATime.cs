using IntegrationTests;
using Xunit;
using OracleTests;

[assembly: AssemblyFixture(typeof(OneRunAtATime))]

namespace OracleTests;

/// <summary>
///     GH-6375: one OracleTests run per Oracle database at a time. Wolverine's Oracle schemas are users, and the suite drops and
///     recreates them under fixed names, so two runs on one database drop each other's tables mid-test.
///     A second run waits for the first instead. See <see cref="TestRunGuard" />.
/// </summary>
public sealed class OneRunAtATime() : TestRunGuard("OracleTests", new OracleRunLock(Servers.OracleConnectionString));
