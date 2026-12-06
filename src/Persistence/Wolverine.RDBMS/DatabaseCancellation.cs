namespace Wolverine.RDBMS;

/// <summary>
///     GH-6218. Implemented by a message database whose driver reports a statement cancelled by its token as a
///     database exception rather than an <see cref="OperationCanceledException" />, as SqlClient does.
/// </summary>
internal interface IRecognizeClientCancellation
{
    /// <summary>
    ///     True when <paramref name="exception" /> is the driver's report of a statement the client cancelled, and
    ///     not a failure of the statement itself
    /// </summary>
    bool IsClientCancellation(Exception exception);
}

/// <summary>
///     GH-6218. The one test for "this exception is the orderly stop I asked for", shared by the loops and commands
///     that run against a message database and stop on a cancellation token.
/// </summary>
internal static class DatabaseCancellation
{
    /// <summary>
    ///     True when <paramref name="token" /> is cancelled and <paramref name="exception" />, or one of its inner
    ///     exceptions, is an <see cref="OperationCanceledException" /> or what <paramref name="database" />'s driver
    ///     throws for a cancelled statement (<see cref="IRecognizeClientCancellation" />). Real database errors are
    ///     never treated as a cancellation, even when they arrive after the token fired.
    /// </summary>
    public static bool IsCancelledBy(this IMessageDatabase? database, Exception? exception, CancellationToken token)
    {
        if (!token.IsCancellationRequested) return false;

        var recognizer = database as IRecognizeClientCancellation;
        for (var e = exception; e != null; e = e.InnerException)
        {
            if (e is OperationCanceledException) return true;
            if (recognizer != null && recognizer.IsClientCancellation(e)) return true;
        }

        return false;
    }
}
