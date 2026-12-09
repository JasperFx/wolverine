using IntegrationTests;

namespace PostgresqlTests;

/// <summary>
///     GH-6375: a second PostgresqlTests run on the same PostgreSQL server waits for the first. See
///     <see cref="OneRunAtATime" />.
/// </summary>
public class one_run_at_a_time_6375(OneRunAtATime guard) : TestRunGuardCompliance(guard)
{
    protected override TestRunGuard AnotherRunOfThisSuite() =>
        new OneRunAtATime { MaximumWait = TimeSpan.Zero, Log = TextWriter.Null };

    protected override RunLock NewLock() => new PostgresRunLock(Servers.PostgresConnectionString);
}
