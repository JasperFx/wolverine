using IntegrationTests;

namespace SqlServerTests;

/// <summary>
///     GH-6375: a second SqlServerTests run on the same catalog waits for the first, and a run on another catalog of the
///     same server (another lane) does not. See <see cref="OneRunAtATime" />.
/// </summary>
public class one_run_at_a_time_6375(OneRunAtATime guard) : TestRunGuardCompliance(guard)
{
    protected override TestRunGuard AnotherRunOfThisSuite() =>
        new OneRunAtATime { MaximumWait = TimeSpan.Zero, Log = TextWriter.Null };

    protected override RunLock NewLock() =>
        new SqlServerRunLock(Servers.SqlServerConnectionString, RunLockScope.Database);

    [Fact]
    public async Task a_run_on_another_catalog_of_the_same_server_does_not_wait()
    {
        // Another lane: the same server, a catalog of its own
        var anotherLane = new Microsoft.Data.SqlClient.SqlConnectionStringBuilder(Servers.SqlServerConnectionString)
        {
            InitialCatalog = Servers.SqlServerDatabaseName + "_another_lane"
        };

        // Gives up at its first refusal, so a lane that waited on this run would fail the test. The lock lives in
        // master, so the other catalog does not have to exist.
        var lane = new LaneRun(new SqlServerRunLock(anotherLane.ConnectionString, RunLockScope.Database))
        {
            MaximumWait = TimeSpan.Zero
        };

        await lane.InitializeAsync();
        await lane.DisposeAsync();
    }

    private sealed class LaneRun(RunLock runLock) : TestRunGuard("SqlServerTests", runLock);
}
