using IntegrationTests;
using JasperFx.Core;
using Microsoft.Extensions.Logging.Abstractions;
using Shouldly;
using Microsoft.Data.SqlClient;
using Wolverine.RDBMS;
using Wolverine.SqlServer.Transport;

namespace SqlServerTests.Transport;

/// <summary>
/// GH-7095. A listener that stops while its fence is taking the queue's application lock cancels the attempt, and the database may
/// have granted the lock by then. That session must not outlive the listener: while it was open, the next listener of the
/// queue, in the same process or in another, waited for the lock and read nothing
/// </summary>
[Collection("sqlserver")]
public class fence_stopped_while_it_takes_its_lock_7095
{
    [Fact]
    public async Task the_next_owner_of_the_queue_gets_the_lock()
    {
        var token = TestContext.Current.CancellationToken;
        var database = new DatabaseSettings { ConnectionString = Servers.SqlServerConnectionString, SchemaName = "fence7095" };
        var queue = new SqlServerTransport(database).Queues["stopped7095"];

        using var stopping = new CancellationTokenSource();
        var stopped = new StoppedWhileItTakesItsLock(queue, database, stopping);
        await Should.ThrowAsync<OperationCanceledException>(() => stopped.EnterAsync(stopping.Token));
        await stopped.ReleaseAsync();

        // It tries again as the listener's poll loop does: the database may take a moment to notice the closed session
        await using var next = new SqlServerQueueFence(queue, database, NullLogger.Instance, 5.Seconds());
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

    private class StoppedWhileItTakesItsLock(SqlServerQueue queue, DatabaseSettings database, CancellationTokenSource stopping)
        : SqlServerQueueFence(queue, database, NullLogger.Instance, 5.Seconds())
    {
        private SqlConnection? _taken;

        // The database grants the lock, and the client only sees that it was cancelled
        protected override async Task<bool> tryAcquireAsync(SqlConnection connection, CancellationToken token)
        {
            _taken = connection;
            (await base.tryAcquireAsync(connection, CancellationToken.None)).ShouldBeTrue();
            await stopping.CancelAsync();
            throw new OperationCanceledException(token);
        }
    }
}
