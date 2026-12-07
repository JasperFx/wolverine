using Microsoft.Data.SqlClient;

namespace Wolverine.SqlServer;

/// <summary>
///     GH-6218. Tells a statement that was cancelled from a real SQL Server failure. When a cancellation token fires
///     while a statement is running, SqlClient sends an attention signal and throws a <see cref="SqlException" />
///     ("Operation cancelled by user."), not an <see cref="OperationCanceledException" />, so a loop that only catches
///     the latter to stop treats an orderly stop as an error.
/// </summary>
internal static class SqlServerCancellation
{
    /// <summary>
    ///     The error SQL Server reports when the client's attention signal aborts the batch: "The request failed to
    ///     run because the batch is aborted, this can be caused by abort signal sent from client..."
    /// </summary>
    internal const int BatchAbortedByClient = 3980;

    /// <summary>
    ///     True when <paramref name="token" /> is cancelled and <paramref name="exception" /> is how that cancellation
    ///     surfaced: an <see cref="OperationCanceledException" />, or a <see cref="SqlException" /> raised by the
    ///     cancelled statement (see <see cref="IsClientCancellation" />). Anywhere in the
    ///     <see cref="Exception.InnerException" /> chain. A real SQL error is never a cancellation, even when it
    ///     arrives after the token fired.
    /// </summary>
    public static bool IsCancelledBy(Exception? exception, CancellationToken token)
    {
        if (!token.IsCancellationRequested) return false;

        for (var e = exception; e != null; e = e.InnerException)
        {
            if (e is OperationCanceledException || IsClientCancellation(e)) return true;
        }

        return false;
    }

    /// <summary>
    ///     True for the <see cref="SqlException" /> SqlClient throws when it cancels a running statement: every error
    ///     it carries is either one SqlClient raised itself (number 0, "A severe error occurred on the current
    ///     command" and "Operation cancelled by user.") or SQL Server's batch-aborted-by-client error 3980. Any other
    ///     error number (a deadlock, a constraint or syntax error) means the server failed the statement, so the
    ///     exception is not a cancellation. Only meaningful when the caller's token was cancelled.
    /// </summary>
    public static bool IsClientCancellation(Exception exception)
    {
        if (exception is not SqlException sql || sql.Errors.Count == 0) return false;

        foreach (SqlError error in sql.Errors)
        {
            if (error.Number != 0 && error.Number != BatchAbortedByClient) return false;
        }

        return true;
    }
}
