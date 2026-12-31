using System.Collections.Concurrent;
using IntegrationTests;
using JasperFx.Core;
using Microsoft.Data.SqlClient;
using Microsoft.Extensions.Hosting;
using Shouldly;
using Weasel.SqlServer;
using Wolverine;
using Wolverine.Runtime;
using Wolverine.SqlServer;
using Wolverine.SqlServer.Transport;
using Wolverine.Tracking;
using Wolverine.Transports;
using Wolverine.Util;

namespace SqlServerTests.Transport;

/// <summary>
/// GH-7124. A recovery pass reads a page of the slot's inbox and then claims it. The slot can leave this node in between, and
/// nothing waits for the pass, so its claim can land on a node that no longer owns the slot. Those messages must go back
/// to the inbox for the slot's owner: neither stay claimed by this node, nor run on it. The claim is held in the
/// database for as long as the test needs, by a check constraint that reads a locked row: the claim's OUTPUT clause does
/// not work on a table with a trigger.
/// </summary>
[Collection("sqlserver")]
public class a_slot_moves_during_its_inbox_recovery : IAsyncLifetime
{
    private const string Schema = "slotmoves";
    private const string SlotName = "slotmovesslot1";

    // Holds the locked row in its transaction. Nothing else runs on it
    private readonly SqlConnection _gate = unpooled();
    private readonly SqlConnection _queries = unpooled();
    private SqlTransaction? _held;
    private short _claimingSession;
    private IHost? _host;

    public async ValueTask InitializeAsync()
    {
        SqlMovingSlotHandler.Handled.Clear();
        await _gate.OpenAsync();
        await _queries.OpenAsync();
        await dropSchemasAsync();
    }

    public async ValueTask DisposeAsync()
    {
        // Closing the session lets go of the gate, so a claim still waiting cannot hold up the host's stop
        if (_held != null) await _held.DisposeAsync();
        await _gate.DisposeAsync();

        if (_host != null)
        {
            await _host.StopAsync();
            _host.Dispose();
        }

        await dropSchemasAsync();
        await _queries.DisposeAsync();
        SqlMovingSlotHandler.Handled.Clear();
    }

    [Theory]
    [InlineData(false)]
    [InlineData(true)]
    public async Task a_message_claimed_after_the_slot_left_goes_back_to_the_inbox(bool companionQueue)
    {
        var id = await leaveOneToRecoverAsync(companionQueue);
        await holdClaimsAsync();
        await startHostAsync(fenced: false);
        await theClaimIsWaitingAsync();

        // Nothing waits for the pass, so the slot leaves while its claim is still on the way
        // On SQL Server the stop's own update of the inbox may have to wait for the claim, which has the row locked
        var stopping = theAgent.StopAndDrainAsync().AsTask();
        await Task.WhenAny(stopping, Task.Delay(2.Seconds(), TestContext.Current.CancellationToken));
        await releaseClaimsAsync();
        await stopping;

        await theMessageIsBackInTheInboxAsync(id);
        SqlMovingSlotHandler.Handled.ShouldBeEmpty();

        // The slot's next owner finds it there
        await theAgent.StartAsync();
        await waitForAsync(() => Task.FromResult(SqlMovingSlotHandler.Handled.Contains(id)),
            () => Task.FromResult("The slot's next owner did not run the message"));
        SqlMovingSlotHandler.Handled.ShouldBe([id]);
    }

    [Theory]
    [InlineData(false)]
    [InlineData(true)]
    public async Task a_message_claimed_after_another_node_took_the_slots_lock_does_not_run_here(bool companionQueue)
    {
        var id = await leaveOneToRecoverAsync(companionQueue);
        await holdClaimsAsync();
        await startHostAsync(fenced: true);
        await theClaimIsWaitingAsync();

        // This node's session is gone and its lock with it, and another node holds the lock now
        await using var newOwner = unpooled();
        await newOwner.OpenAsync(TestContext.Current.CancellationToken);
        await takeTheSlotsLockFromThisNodeAsync(newOwner);
        await waitForAsync(() => Task.FromResult(theAgent.FenceStatus == ListenerFenceStatus.Lost),
            () => Task.FromResult($"The listener never noticed that it lost its lock: {theAgent.FenceStatus}"));

        await releaseClaimsAsync();

        await theMessageIsBackInTheInboxAsync(id);
        SqlMovingSlotHandler.Handled.ShouldBeEmpty();
    }

    private ListeningAgent theAgent => (ListeningAgent)_host!.GetRuntime().Endpoints.FindListeningAgent(
        _host!.GetRuntime().Options.Transports.OfType<SqlServerTransport>().Single().Queues[SlotName].Uri)!;

    private static void configure(WolverineOptions opts, bool fenced)
    {
        opts.Durability.Mode = DurabilityMode.Solo;
        opts.Durability.FenceExclusiveDatabaseQueueListeners = fenced;

        // One recovery pass per start: the next one is a minute away. With the fence, no pass runs before the listener has
        // its lock, nor after it lost it, and the first look may come too early
        opts.Durability.ScheduledJobPollingTime = fenced ? 250.Milliseconds() : 1.Minutes();
        opts.Durability.ScheduledJobFirstExecution = 1.Minutes();

        opts.UseSqlServerPersistenceAndTransport(Servers.SqlServerConnectionString, Schema,
                transportSchema: $"{Schema}_queues")
            .AutoProvision();

        opts.MessagePartitioning.ByMessage<SqlMovingSlotMessage>(x => x.GroupId.ToString());
        opts.MessagePartitioning.GlobalPartitioned(topology =>
        {
            topology.UseShardedSqlServerQueues("slotmovesslot", 1);
            topology.Message<SqlMovingSlotMessage>();
        });
    }

    private async Task startHostAsync(bool fenced)
    {
        _host = await Host.CreateDefaultBuilder()
            .UseWolverine(opts =>
            {
                configure(opts, fenced);
                opts.Discovery.DisableConventionalDiscovery().IncludeType(typeof(SqlMovingSlotHandler));
            }).StartAsync();
    }

    // A message that the slot's last owner handed back, at the slot's own address or its companion queue's. Any node may
    // claim it. Written by a host that listens to nothing, so only the real host can recover it
    private static async Task<Guid> leaveOneToRecoverAsync(bool companionQueue)
    {
        using var host = await Host.CreateDefaultBuilder()
            .UseWolverine(opts =>
            {
                configure(opts, fenced: false);
                opts.Discovery.DisableConventionalDiscovery();
                opts.DisableAllExternalListeners = true;
            }).StartAsync();

        var runtime = host.GetRuntime();
        var slot = runtime.Options.Transports.OfType<SqlServerTransport>().Single().Queues[SlotName];
        var serializer = runtime.Options.DefaultSerializer!;
        var id = Guid.NewGuid();
        var envelope = new Envelope(new SqlMovingSlotMessage(id))
        {
            Id = id,
            GroupId = id.ToString(),
            Destination = companionQueue ? slot.GlobalPartitionLocalQueueUri.ShouldNotBeNull() : slot.Uri,
            Status = EnvelopeStatus.Incoming,
            OwnerId = TransportConstants.AnyNode,
            ContentType = serializer.ContentType,
            MessageType = typeof(SqlMovingSlotMessage).ToMessageTypeName(),
            SentAt = DateTimeOffset.UtcNow
        };
        envelope.Data = serializer.Write(envelope);
        await runtime.Storage.Inbox.StoreIncomingAsync(envelope);

        await host.StopAsync();
        return id;
    }

    // From here on a claim waits until releaseClaimsAsync. Handing a message back does not
    private async Task holdClaimsAsync()
    {
        await executeAsync(_queries, $"create table {Schema}.gate (id int not null primary key, held int not null)");
        await executeAsync(_queries, $"insert into {Schema}.gate values (1, 0)");
        await executeAsync(_queries, $"""
            create function {Schema}.gate_is_open(@owner int) returns int as
            begin
                if @owner = 0 return 1;
                return (select count(*) from {Schema}.gate with (readcommittedlock) where id = 1);
            end
            """);
        await executeAsync(_queries,
            $"alter table {Schema}.wolverine_incoming_envelopes with nocheck add constraint gate_open check ({Schema}.gate_is_open(owner_id) = 1)");

        _held = (SqlTransaction)await _gate.BeginTransactionAsync(TestContext.Current.CancellationToken);
        await using var hold = _gate.CreateCommand();
        hold.Transaction = _held;
        hold.CommandText = $"update {Schema}.gate set held = 1 where id = 1";
        await hold.ExecuteNonQueryAsync(TestContext.Current.CancellationToken);
    }

    // Over once the claim has been committed: until then the message looks as if it had never been claimed
    private async Task releaseClaimsAsync()
    {
        await _held!.CommitAsync(TestContext.Current.CancellationToken);
        await waitForAsync(async () => await scalarAsync(
                $"select open_transaction_count from sys.dm_exec_sessions where session_id = {_claimingSession}") is null or 0,
            () => Task.FromResult("The claim never landed"));
    }

    private Task theClaimIsWaitingAsync() => waitForAsync(async () =>
        {
            if (await scalarAsync($"select top 1 session_id from sys.dm_exec_requests where blocking_session_id = {_gate.ServerProcessId}")
                is not short session) return false;
            _claimingSession = session;
            return true;
        },
        () => Task.FromResult("No recovery pass tried to claim the message"));

    private async Task takeTheSlotsLockFromThisNodeAsync(SqlConnection newOwner)
    {
        var fence = ((SqlServerQueueListener)theAgent.Listener!).Fence.ShouldNotBeNull();

        // Asked of the server: SqlConnection.ServerProcessId stays 0 on this connection
        await using var who = newOwner.CreateCommand();
        who.CommandText = "select @@spid";
        var session = (short)(await who.ExecuteScalarAsync(TestContext.Current.CancellationToken))!;

        // Waiting for the lock before the session that holds it ends, so the listener cannot take it back first
        await using var take = newOwner.CreateCommand();
        take.CommandText =
            "declare @result int; exec @result = sp_getapplock @Resource = @name, @LockMode = 'Exclusive', @LockOwner = 'Session', @LockTimeout = 15000; select @result";
        take.Parameters.AddWithValue("@name", fence.Resource);
        var taken = take.ExecuteScalarAsync(TestContext.Current.CancellationToken);

        await waitForAsync(async () => (int)(await scalarAsync(
                $"select count(*) from sys.dm_tran_locks where resource_type = 'APPLICATION' and request_status = 'WAIT' and request_session_id = {session}"))! > 0,
            () => Task.FromResult($"The new owner is not waiting for the slot's lock: {taken.Status}"));
        // GH-7132. The session the new owner waits for, asked of the server too: the client's ServerProcessId of the lock's
        // connection stays 0 until a pop has run through it, and a slot still catching up runs none
        var holder = await scalarAsync($"select blocking_session_id from sys.dm_exec_requests where session_id = {session}");
        Convert.ToInt32(holder).ShouldBeGreaterThan(0, "The new owner waits for nobody");
        fence.Connection.ShouldNotBeNull();
        await executeAsync(_queries, $"KILL {holder}");

        ((int)(await taken)!).ShouldBeGreaterThanOrEqualTo(0);
    }

    private async Task dropSchemasAsync()
    {
        await executeAsync(_queries,
            $"if object_id('{Schema}.gate_is_open') is not null and object_id('{Schema}.wolverine_incoming_envelopes') is not null alter table {Schema}.wolverine_incoming_envelopes drop constraint if exists gate_open");
        await executeAsync(_queries, $"drop function if exists {Schema}.gate_is_open");
        await _queries.DropSchemaAsync($"{Schema}_queues");
        await _queries.DropSchemaAsync(Schema);
    }

    private Task theMessageIsBackInTheInboxAsync(Guid id) => waitForAsync(
        async () => await theRowAsync(id) == ("Incoming", 0),
        async () => $"The message is not back in the inbox: {await theRowAsync(id)}, " +
                    $"node {_host!.GetRuntime().DurabilitySettings.AssignedNodeNumber}, handled here: {SqlMovingSlotHandler.Handled.Contains(id)}");

    private async Task<(string Status, int Owner)> theRowAsync(Guid id)
    {
        await using var cmd = _queries.CreateCommand();
        cmd.CommandText = $"select status, owner_id from {Schema}.wolverine_incoming_envelopes where id = @id";
        cmd.Parameters.AddWithValue("@id", id);
        await using var reader = await cmd.ExecuteReaderAsync(TestContext.Current.CancellationToken);
        return await reader.ReadAsync(TestContext.Current.CancellationToken)
            ? (reader.GetString(0), reader.GetInt32(1))
            : ("none", -1);
    }

    private async Task<object?> scalarAsync(string sql)
    {
        await using var cmd = _queries.CreateCommand();
        cmd.CommandText = sql;
        return await cmd.ExecuteScalarAsync(TestContext.Current.CancellationToken);
    }

    private static async Task executeAsync(SqlConnection conn, string sql)
    {
        await using var cmd = conn.CreateCommand();
        cmd.CommandText = sql;
        await cmd.ExecuteNonQueryAsync();
    }

    // Not pooled, so closing it ends the session and its locks
    private static SqlConnection unpooled() =>
        new(new SqlConnectionStringBuilder(Servers.SqlServerConnectionString) { Pooling = false }.ConnectionString);

    private static async Task waitForAsync(Func<Task<bool>> condition, Func<Task<string>> diagnostic)
    {
        var deadline = DateTimeOffset.UtcNow.AddSeconds(15);
        while (DateTimeOffset.UtcNow < deadline)
        {
            if (await condition()) return;
            await Task.Delay(50.Milliseconds(), TestContext.Current.CancellationToken);
        }

        throw new TimeoutException(await diagnostic());
    }
}

public record SqlMovingSlotMessage(Guid GroupId);

public static class SqlMovingSlotHandler
{
    public static readonly ConcurrentQueue<Guid> Handled = new();

    public static void Handle(SqlMovingSlotMessage message) => Handled.Enqueue(message.GroupId);
}
