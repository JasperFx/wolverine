using System.IO.Pipelines;

namespace Wolverine.Persistence.ClaimCheck.Internal;

/// <summary>
/// Lets what writes to a stream and what reads from one run side by side, with only a pipe's buffer between them.
/// </summary>
internal static class WriterPipe
{
    public static async Task<T> ReadAsync<T>(
        Func<Stream, CancellationToken, Task> writer,
        Func<Stream, CancellationToken, Task<T>> reader,
        CancellationToken cancellationToken)
    {
        var writing = CancellationTokenSource.CreateLinkedTokenSource(cancellationToken);
        var pipe = new Pipe();

        // On another thread, since a writer may do a good deal before its first await and the reader has to be
        // emptying the pipe by then. Run is given no token: one cancelled already would leave the pipe with no end.
        var written = Task.Run(() => writeAsync(writer, pipe.Writer, writing.Token), CancellationToken.None);
        var source = pipe.Reader.AsStream();

        T result;
        try
        {
            result = await reader(source, cancellationToken).ConfigureAwait(false);
        }
        catch
        {
            // Nothing will empty the pipe now. Stop the writer, and do not wait for one that takes no notice: the
            // caller has to hear of this failure. Cancelling the flush goes first, since once the reader is done
            // with the pipe a writer's output is thrown away and it would run to its end.
            pipe.Writer.CancelPendingFlush();
            await writing.CancelAsync().ConfigureAwait(false);
            await source.DisposeAsync().ConfigureAwait(false);
            letGo(written, writing);
            throw;
        }

        await source.DisposeAsync().ConfigureAwait(false);

        // The reader came to the end, so the writer has finished, and has not failed: that would have been read
        await written.ConfigureAwait(false);
        writing.Dispose();
        return result;
    }

    private static async Task writeAsync(Func<Stream, CancellationToken, Task> writer, PipeWriter target,
        CancellationToken cancellationToken)
    {
        Exception? failure = null;
        try
        {
            await writer(target.AsStream(leaveOpen: true), cancellationToken).ConfigureAwait(false);
        }
        catch (Exception e)
        {
            failure = e;
            throw;
        }
        finally
        {
            // With the failure, which the reader is then given in place of an end, and so does not save half a file
            await target.CompleteAsync(failure).ConfigureAwait(false);
        }
    }

    /// <summary>
    /// Tidy up after a writer that is no longer waited for, once it does end. Its exception has to be looked at, or
    /// it is raised again later as an unobserved one, and its token stays registered with the caller's until disposed.
    /// </summary>
    private static void letGo(Task written, CancellationTokenSource writing)
    {
        _ = written.ContinueWith(x =>
        {
            _ = x.Exception;
            writing.Dispose();
        }, CancellationToken.None, TaskContinuationOptions.ExecuteSynchronously, TaskScheduler.Default);
    }
}
