using IntegrationTests;
using PolecatTests;

[assembly: AssemblyFixture(typeof(OneRunPerServer))]

namespace PolecatTests;

/// <summary>
///     GH-6363: one PolecatTests run per SQL Server at a time. The suite owns its server: every class hard-codes its
///     schema names (and the polecat_* sibling databases are server-wide), so a second run started from another
///     worktree or session works the same tables as the first. Two async daemons then share one shard; one of them
///     fails its first commit with ProgressionProgressOutOfOrderException ("Expected floor 0 but it had already
///     moved"), and the other publishes the first run's events as well as its own. Neither failure says anything about
///     the code under test.
///     <para>
///         The run takes a session-owned application lock in <c>master</c> for its whole length, so a second run on the
///         same server waits for the first instead. SQL Server releases the lock when the connection goes, so a killed
///         run never leaves it behind. CI runs each Polecat shard against a SQL Server of its own, where the lock is
///         always free. GH-6375 moved the mechanism into the shared <see cref="TestRunGuard" />, which the other
///         database suites use too, under the same resource name.
///     </para>
/// </summary>
public sealed class OneRunPerServer() : TestRunGuard("PolecatTests", new SqlServerRunLock(Servers.SqlServerConnectionString))
{
    internal const string Resource = "wolverine-tests:PolecatTests";

    /// <summary>
    ///     The server PolecatTests runs against, opened on <c>master</c> and unpooled, as the lock's own session is:
    ///     application locks are per database, and the suite collides across catalogs as well as within one.
    /// </summary>
    internal static string MasterConnectionString()
    {
        return new SqlServerRunLock(Servers.SqlServerConnectionString).LockConnectionString(Resource);
    }
}
