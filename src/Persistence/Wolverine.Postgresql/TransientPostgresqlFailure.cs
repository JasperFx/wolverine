using Npgsql;
using Weasel.Core.Migrations;
using Wolverine.ErrorHandling;

namespace Wolverine.Postgresql;

/// <summary>
///     Recognizes PostgreSQL failures that say something about the moment rather than about the message: the database
///     was unreachable, restarting or dropped the connection, the transaction was a deadlock's victim, or another thread
///     was still applying the schema. The same message is expected to succeed later. Opt in with
///     <see cref="TransientPostgresqlFailureExtensions.OnTransientPostgresqlFailure" />.
/// </summary>
public static class TransientPostgresqlFailure
{
    /// <summary>
    ///     True for a <see cref="NpgsqlException" /> that Npgsql reports as transient, including a connection the server
    ///     ended because it was shut down or an administrator ended it, for the <see cref="ObjectDisposedException" /> on
    ///     <see cref="NpgsqlTransaction" /> a handler sees after its connection broke mid-transaction, and for Weasel's
    ///     <see cref="MigrationLockTimeoutException" />: another thread in this process held the in-process migration lock
    ///     for too long, usually because it is waiting on a slow or paused database. A plain
    ///     <see cref="TimeoutException" /> does not match. Wrapper exceptions, such as the ones Marten and EF Core throw,
    ///     are unwrapped through <see cref="Exception.InnerException" />. An <see cref="AggregateException" /> matches only
    ///     when every exception in it does, because the others would fail the message again. Constraint violations, syntax
    ///     errors and a cancelled command do not match. If the connection broke during the commit itself, the first attempt
    ///     may have committed, so a retry is at-least-once.
    /// </summary>
    public static bool Is(Exception? exception)
    {
        for (var e = exception; e != null; e = e.InnerException)
        {
            // Its InnerException is only the first of them
            if (e is AggregateException { InnerExceptions: var all }) return all.Count > 0 && all.All(Is);

            if (isTransient(e)) return true;
        }

        return false;
    }

    private static bool isTransient(Exception exception) => exception switch
    {
        NpgsqlException npgsql => npgsql.IsTransient,
        ObjectDisposedException { ObjectName: nameof(NpgsqlTransaction) } => true,
        MigrationLockTimeoutException => true,
        _ => false
    };
}

public static class TransientPostgresqlFailureExtensions
{
    /// <summary>
    ///     Match transient PostgreSQL failures (see <see cref="TransientPostgresqlFailure.Is" />) and choose
    ///     what to do with them, like any other <c>OnException()</c> rule. Nothing is retried unless you
    ///     add an action. Rules are first match wins, so declare this before a broader rule that would also
    ///     match, such as one for <see cref="NpgsqlException" />.
    /// </summary>
    /// <example>
    ///     <code>
    ///     opts.Policies.OnTransientPostgresqlFailure()
    ///         .ScheduleRetry(1.Seconds(), 5.Seconds(), 30.Seconds());
    ///     </code>
    /// </example>
    public static PolicyExpression OnTransientPostgresqlFailure(this IWithFailurePolicies policies)
    {
        return policies.OnException(TransientPostgresqlFailure.Is, "Transient PostgreSQL failure");
    }
}
