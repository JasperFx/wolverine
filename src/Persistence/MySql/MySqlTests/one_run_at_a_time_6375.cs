using IntegrationTests;

namespace MySqlTests;

/// <summary>
///     GH-6375: a second MySqlTests run on the same MySQL server waits for the first. See <see cref="OneRunAtATime" />.
/// </summary>
public class one_run_at_a_time_6375(OneRunAtATime guard) : TestRunGuardCompliance(guard)
{
    protected override TestRunGuard AnotherRunOfThisSuite() =>
        new OneRunAtATime { MaximumWait = TimeSpan.Zero, Log = TextWriter.Null };

    protected override RunLock NewLock() => new MySqlRunLock(Servers.MySqlConnectionString);
}
