using IntegrationTests;

namespace OracleTests;

/// <summary>
///     GH-6375: a second OracleTests run on the same Oracle database waits for the first. See <see cref="OneRunAtATime" />.
/// </summary>
public class one_run_at_a_time_6375(OneRunAtATime guard) : TestRunGuardCompliance(guard)
{
    protected override TestRunGuard AnotherRunOfThisSuite() =>
        new OneRunAtATime { MaximumWait = TimeSpan.Zero, Log = TextWriter.Null };

    protected override RunLock NewLock() => new OracleRunLock(Servers.OracleConnectionString);
}
