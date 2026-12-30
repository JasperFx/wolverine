using IntegrationTests;
using JasperFx.Core;
using Microsoft.Extensions.Logging.Abstractions;
using Shouldly;
using Oracle.ManagedDataAccess.Client;
using Wolverine.Oracle;
using Wolverine.Oracle.Transport;

namespace OracleTests.Transport;

/// <summary>
/// GH-7095. A listener that stops while its fence is taking the queue's DBMS_LOCK lock cancels the attempt, and the database may
/// have granted the lock by then. That session must not outlive the listener: while it was open, the next listener of the
/// queue, in the same process or in another, waited for the lock and read nothing
/// </summary>
[Collection("oracle")]
public class fence_stopped_while_it_takes_its_lock_7095
{
    [Fact]
    public async Task the_next_owner_of_the_queue_gets_the_lock()
    {
        var token = TestContext.Current.CancellationToken;
        await using var database = new OracleDataSource(Servers.OracleConnectionString);
        var queue = new OracleTransport().Queues["stopped7095"];

        using var stopping = new CancellationTokenSource();
        var stopped = new StoppedWhileItTakesItsLock(queue, database, stopping);
        await Should.ThrowAsync<OperationCanceledException>(() => stopped.EnterAsync(stopping.Token));
        await stopped.ReleaseAsync();

        // It tries again as the listener's poll loop does: the database may take a moment to notice the closed session
        await using var next = new OracleQueueFence(queue, database, NullLogger.Instance, 5.Seconds());
        var deadline = DateTimeOffset.UtcNow.AddSeconds(5);
        var connection = await next.EnterAsync(token);
        while (connection == null && DateTimeOffset.UtcNow < deadline)
        {
            await Task.Delay(100.Milliseconds(), token);
            connection = await next.EnterAsync(token);
        }

        // The garbage collector would close a forgotten session in the end, and hide this
        GC.KeepAlive(stopped);

        connection.ShouldNotBeNull(next.Description);
        await next.ExitAsync(null);
    }

    private class StoppedWhileItTakesItsLock(OracleQueue queue, OracleDataSource database, CancellationTokenSource stopping)
        : OracleQueueFence(queue, database, NullLogger.Instance, 5.Seconds())
    {
        private OracleConnection? _taken;

        // The database grants the lock, and the client only sees that it was cancelled
        protected override async Task<bool> tryAcquireAsync(OracleConnection connection, CancellationToken token)
        {
            _taken = connection;
            (await base.tryAcquireAsync(connection, CancellationToken.None)).ShouldBeTrue();
            await stopping.CancelAsync();
            throw new OperationCanceledException(token);
        }
    }
}
