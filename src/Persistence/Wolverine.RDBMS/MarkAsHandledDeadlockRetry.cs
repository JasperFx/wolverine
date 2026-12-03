using Microsoft.Extensions.Logging;

namespace Wolverine.RDBMS;

/// <summary>
///     GH-6142. A mark-as-handled that loses a deadlock is retried here, and logged at Information, rather than in
///     DurableReceiver's retry block, which logs every failure at Error. A deadlock victim's work is rolled back, and
///     marking a row Handled again changes nothing that matters, so the statements are safe to repeat. A deadlock on
///     the last attempt, and any other failure, goes back to the caller as before.
/// </summary>
internal static class MarkAsHandledDeadlockRetry
{
    /// <summary>
    ///     How many times a mark-as-handled that was chosen as a deadlock victim is tried before the failure goes back
    ///     to the caller
    /// </summary>
    public const int Attempts = 3;

    public static async Task ExecuteAsync(int count, string database, Func<Task> mark, Func<Exception, bool> isDeadlock,
        ILogger logger, CancellationToken token)
    {
        for (var attempt = 1;; attempt++)
        {
            try
            {
                await mark().ConfigureAwait(false);
                return;
            }
            catch (Exception e) when (attempt < Attempts && !token.IsCancellationRequested && isOrWraps(e, isDeadlock))
            {
                logger.LogInformation(
                    "Marking {Count} envelope(s) as handled in database {Database} was chosen as a deadlock victim; retrying (attempt {Attempt} of {Attempts}): {Message}",
                    count, database, attempt, Attempts, e.Message);

                await Task.Delay(attempt * 25, token).ConfigureAwait(false);
            }
        }
    }

    private static bool isOrWraps(Exception? exception, Func<Exception, bool> isDeadlock)
    {
        for (var e = exception; e != null; e = e.InnerException)
        {
            if (isDeadlock(e)) return true;
        }

        return false;
    }
}
