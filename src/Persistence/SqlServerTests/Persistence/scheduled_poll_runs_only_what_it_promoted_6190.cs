using IntegrationTests;
using JasperFx.Core;
using Microsoft.Data.SqlClient;
using Microsoft.Extensions.DependencyInjection;
using Microsoft.Extensions.Hosting;
using Microsoft.Extensions.Logging.Abstractions;
using NSubstitute;
using Shouldly;
using Weasel.SqlServer;
using Wolverine;
using Wolverine.ComplianceTests;
using Wolverine.Persistence.Durability;
using Wolverine.RDBMS;
using Wolverine.Runtime;
using Wolverine.SqlServer;

namespace SqlServerTests.Persistence;

/// <summary>
/// GH-6190. The scheduled-message poll reads the due rows without locking them, then promotes them in a separate
/// statement. It used to enqueue every row it read, so a row cancelled (deleted) or rescheduled (moved later) between
/// the read and the promotion still ran. The test holds an update lock on the row, which the poll's READPAST read is
/// compatible with but its promotion has to wait for, and changes the row while the promotion waits.
/// </summary>
public class scheduled_poll_runs_only_what_it_promoted_6190 : IAsyncLifetime
{
    private const string Schema = "gh6190";
    private IHost _host = null!;
    private IMessageStore _store = null!;

    public async ValueTask InitializeAsync()
    {
        await using (var conn = new SqlConnection(Servers.SqlServerConnectionString))
        {
            await conn.OpenAsync(TestContext.Current.CancellationToken);
            await conn.DropSchemaAsync(Schema, TestContext.Current.CancellationToken);
        }

        _host = await Host.CreateDefaultBuilder()
            .UseWolverine(opts =>
            {
                opts.Durability.Mode = DurabilityMode.Solo;

                // The test drives the poll itself
                opts.Durability.ScheduledJobFirstExecution = 1.Hours();
                opts.Durability.ScheduledJobPollingTime = 1.Hours();

                opts.PersistMessagesWithSqlServer(Servers.SqlServerConnectionString, Schema);
            }).StartAsync(TestContext.Current.CancellationToken);

        _store = _host.Services.GetRequiredService<IMessageStore>();
    }

    public async ValueTask DisposeAsync()
    {
        await _host.StopAsync();
        _host.Dispose();
    }

    [Fact]
    public Task a_row_cancelled_while_the_promotion_waits_does_not_run()
        => changeWhileThePromotionWaitsAsync($"delete from {Schema}.{DatabaseConstants.IncomingTable} where id = @id");

    [Fact]
    public Task a_row_rescheduled_while_the_promotion_waits_does_not_run()
        => changeWhileThePromotionWaitsAsync(
            $"update {Schema}.{DatabaseConstants.IncomingTable} set {DatabaseConstants.ExecutionTime} = dateadd(hour, 1, sysdatetimeoffset()) where id = @id");

    private async Task changeWhileThePromotionWaitsAsync(string change)
    {
        var cancellation = TestContext.Current.CancellationToken;

        var changed = await scheduleAsync();
        var untouched = await scheduleAsync();

        // Another transaction holds an update lock on one row: the poll can read it, but not promote it yet
        await using var holder = new SqlConnection(Servers.SqlServerConnectionString);
        await holder.OpenAsync(cancellation);
        var holderSession = await sessionIdAsync(holder);
        await using var tx = (SqlTransaction)await holder.BeginTransactionAsync(cancellation);
        await using (var cmd = holder.CreateCommand())
        {
            cmd.Transaction = tx;
            cmd.CommandText =
                $"select id from {Schema}.{DatabaseConstants.IncomingTable} with (updlock, rowlock) where id = @id";
            cmd.Parameters.AddWithValue("id", changed.Id);
            await cmd.ExecuteScalarAsync(cancellation);
        }

        var enqueued = new List<Envelope>();
        var runtime = Substitute.For<IWolverineRuntime>();
        runtime.EnqueueDirectlyAsync(Arg.Do<IReadOnlyList<Envelope>>(x => enqueued.AddRange(x)))
            .Returns(ValueTask.CompletedTask);

        var poll = ((IMessageDatabase)_store).PollForScheduledMessagesAsync(runtime, NullLogger.Instance,
            _host.Services.GetRequiredService<DurabilitySettings>(), cancellation);

        await waitUntilBlockedByAsync(holderSession);

        // The cancel or reschedule commits while the promotion waits for the row
        await using (var cmd = holder.CreateCommand())
        {
            cmd.Transaction = tx;
            cmd.CommandText = change;
            cmd.Parameters.AddWithValue("id", changed.Id);
            await cmd.ExecuteNonQueryAsync(cancellation);
        }

        await tx.CommitAsync(cancellation);

        await poll.WaitAsync(30.Seconds(), cancellation);

        enqueued.Select(x => x.Id).ShouldBe([untouched.Id]);
    }

    private async Task<Envelope> scheduleAsync()
    {
        var envelope = ObjectMother.Envelope();
        envelope.Status = EnvelopeStatus.Incoming;
        envelope.ScheduledTime = DateTimeOffset.UtcNow.AddMinutes(-1);

        await _store.Inbox.StoreIncomingAsync(envelope);
        await _store.Inbox.ScheduleExecutionAsync(envelope);

        return envelope;
    }

    private static async Task<short> sessionIdAsync(SqlConnection conn)
    {
        await using var cmd = conn.CreateCommand();
        cmd.CommandText = "select @@SPID";
        return (short)(await cmd.ExecuteScalarAsync())!;
    }

    private static async Task waitUntilBlockedByAsync(short blockingSession)
    {
        await using var conn = new SqlConnection(Servers.SqlServerConnectionString);
        await conn.OpenAsync();

        var deadline = DateTime.UtcNow.AddSeconds(15);
        while (DateTime.UtcNow < deadline)
        {
            await using var cmd = conn.CreateCommand();
            cmd.CommandText = "select count(*) from sys.dm_exec_requests where blocking_session_id = @spid";
            cmd.Parameters.AddWithValue("spid", blockingSession);
            if ((int)(await cmd.ExecuteScalarAsync())! > 0) return;

            await Task.Delay(50);
        }

        throw new TimeoutException("The poll's promotion never waited on the held row");
    }
}
