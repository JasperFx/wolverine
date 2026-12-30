using Microsoft.Data.SqlClient;
using Weasel.Core.Migrations;
using Wolverine.ErrorHandling;

namespace Wolverine.SqlServer;

/// <summary>
///     Recognizes SQL Server failures that say something about the moment rather than about the message: a
///     deadlock, a lock timeout, a dropped or refused connection, or Azure SQL being busy, failing over or
///     throttling, or another thread still applying the schema. The same message is expected to succeed later. Opt
///     in with
///     <see cref="TransientSqlServerFailureExtensions.OnTransientSqlServerFailure" />.
/// </summary>
public static class TransientSqlServerFailure
{
    /// <summary>
    ///     The SQL Server error numbers treated as transient: -2 (client timeout), 20, 64, 121, 233, 10053, 10054,
    ///     10060 and 10061 (the connection broke or could not be made), 1205 (deadlock victim), 1222 (lock request
    ///     timeout), 4221, 10928, 10929, 40143, 40197, 40501, 40613, 49918, 49919 and 49920 (Azure SQL busy,
    ///     failing over or throttling) and 41301, 41302, 41305, 41325 and 41839 (In-Memory OLTP conflicts). The number
    ///     SqlClient gives a connection failure depends on the platform and can be 0, so <see cref="Is" /> goes by the
    ///     error's class as well.
    /// </summary>
    public static IReadOnlySet<int> ErrorNumbers { get; } = new HashSet<int>
    {
        -2, 20, 64, 121, 233, 1205, 1222, 4221, 10053, 10054, 10060, 10061, 10928,
        10929, 40143, 40197, 40501, 40613, 41301, 41302, 41305, 41325, 41839, 49918, 49919, 49920
    };

    /// <summary>
    ///     True for a <see cref="SqlException" /> that SqlClient reports as transient, that carries one of the
    ///     <see cref="ErrorNumbers" />, or that has an error of class 20 or 21, which is how SqlClient reports a
    ///     connection that could not be made or that broke, whatever its number. Also true for the
    ///     <see cref="ObjectDisposedException" /> on <see cref="SqlTransaction" /> a handler sees after its
    ///     connection broke mid-transaction, and for
    ///     Weasel's <see cref="MigrationLockTimeoutException" />: another thread in this process held the in-process
    ///     migration lock for too long, usually because it is waiting on a slow or paused database. A plain
    ///     <see cref="TimeoutException" /> does not match. Wrapper exceptions, such as the ones Polecat and EF Core
    ///     throw, are unwrapped through <see cref="Exception.InnerException" />. Constraint violations, syntax
    ///     errors, a cancelled command and the classes that report damaged data (22 and up) do not match. A connection
    ///     that can never be made, because the server name is wrong say, looks like one that cannot be made right now,
    ///     and does match.
    /// </summary>
    public static bool Is(Exception? exception)
    {
        for (var e = exception; e != null; e = e.InnerException)
        {
            if (isTransient(e)) return true;
        }

        return false;
    }

    private static bool isTransient(Exception exception)
    {
        switch (exception)
        {
            case SqlException sql:
                if (sql.IsTransient || ErrorNumbers.Contains(sql.Number)) return true;

                foreach (SqlError error in sql.Errors)
                {
                    if (ErrorNumbers.Contains(error.Number) || isConnectionFailure(error)) return true;
                }

                return false;

            case ObjectDisposedException { ObjectName: nameof(SqlTransaction) }:
                return true;

            case MigrationLockTimeoutException:
                return true;

            default:
                return false;
        }
    }

    // A refused or broken connection comes with a different number on each platform, and often with 0, which SqlClient
    // also gives a cancelled command (class 11). The class tells them apart: SqlClient reports its own connection
    // failures with class 20, and the server closes the connection after an error of class 20 or more. Its classes 20
    // and 21 are about the running task or the database's other work; 22 and up report damaged data, which trying again
    // does not repair.
    private static bool isConnectionFailure(SqlError error) => error.Class is 20 or 21;
}

public static class TransientSqlServerFailureExtensions
{
    /// <summary>
    ///     Match transient SQL Server failures (see <see cref="TransientSqlServerFailure.Is" />) and choose
    ///     what to do with them, like any other <c>OnException()</c> rule. Nothing is retried unless you
    ///     add an action. Rules are first match wins, so declare this before a broader rule that would also
    ///     match, such as one for <see cref="SqlException" />.
    /// </summary>
    /// <example>
    ///     <code>
    ///     opts.Policies.OnTransientSqlServerFailure()
    ///         .ScheduleRetry(1.Seconds(), 5.Seconds(), 30.Seconds());
    ///     </code>
    /// </example>
    public static PolicyExpression OnTransientSqlServerFailure(this IWithFailurePolicies policies)
    {
        return policies.OnException(TransientSqlServerFailure.Is, "Transient SQL Server failure");
    }
}
