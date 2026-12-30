using System.Data;
using System.Data.Common;
using Microsoft.Extensions.Logging.Abstractions;
using NSubstitute;
using Shouldly;
using Wolverine.RDBMS.Transport;
using Xunit;

namespace PersistenceTests.Transport;

/// <summary>
/// GH-7095. A listener that is stopped while its fence is taking the queue's lock cancels the attempt. The session may
/// have the lock by then, so the connection has to go with the attempt: left open, it kept the lock, and the listener's
/// next owner never read the queue
/// </summary>
public class fence_stopped_while_it_takes_its_lock_7095
{
    [Fact]
    public async Task the_connection_of_a_cancelled_attempt_is_discarded_and_closed()
    {
        using var stopping = new CancellationTokenSource();
        var fence = new CancelledFence(stopping);

        await Should.ThrowAsync<OperationCanceledException>(() => fence.EnterAsync(stopping.Token));

        fence.Discarded.ShouldBeSameAs(fence.Opened);
        await fence.Opened.Received().DisposeAsync();

        // And the fence can still be released, which the listener does next
        await fence.ReleaseAsync().WaitAsync(TimeSpan.FromSeconds(5), TestContext.Current.CancellationToken);
    }

    private class CancelledFence(CancellationTokenSource stopping)
        : DatabaseQueueFence<DbConnection>("one", NullLogger.Instance, TimeSpan.FromSeconds(1))
    {
        public DbConnection Opened { get; } = Substitute.For<DbConnection>();
        public DbConnection? Discarded { get; private set; }

        protected override Task<DbConnection> openConnectionAsync(CancellationToken token)
        {
            Opened.State.Returns(ConnectionState.Open);
            return Task.FromResult(Opened);
        }

        // The database granted the lock, and the client saw only the cancellation
        protected override async Task<bool> tryAcquireAsync(DbConnection connection, CancellationToken token)
        {
            await stopping.CancelAsync();
            throw new OperationCanceledException(token);
        }

        protected override Task releaseAsync(DbConnection connection, CancellationToken token) => Task.CompletedTask;

        protected override void discardConnection(DbConnection connection) => Discarded = connection;
    }
}
