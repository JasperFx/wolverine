using IntegrationTests;
using Xunit;
using ActorTests;

[assembly: AssemblyFixture(typeof(OneRunAtATime))]

namespace ActorTests;

/// <summary>
///     GH-6375: one ActorTests run per PostgreSQL database and SQL Server catalog at a time. Its actor state lives under
///     fixed schema names, so two runs on one database clear each other's state and race each other's slot agents. A
///     second run waits for the first instead. See <see cref="TestRunGuard" />.
///     <para>
///         GH-6983: the lock is per database, not per server. Every name the suite uses outside its own database (the
///         EF Core and Marten tenant databases beside it, the MySQL databases, the slot queues and topics on every broker)
///         is derived from the run's PostgreSQL database by <see cref="RunScope" />, so two runs on two databases (a
///         LocalGate unit and a run from an IDE, or two lanes of one unit) never meet and need not wait for each other.
///     </para>
/// </summary>
public sealed class OneRunAtATime() : TestRunGuard(SuiteName,
    LocksFor(Servers.PostgresConnectionString, Servers.SqlServerConnectionString))
{
    public const string SuiteName = "ActorTests";

    /// <summary>The locks of a run on the databases these connection strings name</summary>
    public static RunLock[] LocksFor(string postgresConnectionString, string sqlServerConnectionString) =>
    [
        new PostgresRunLock(postgresConnectionString, RunLockScope.Database),
        new SqlServerRunLock(sqlServerConnectionString, RunLockScope.Database)
    ];
}
