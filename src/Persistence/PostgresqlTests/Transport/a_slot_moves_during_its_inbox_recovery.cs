using System.Collections.Concurrent;
using IntegrationTests;
using JasperFx.Core;
using Microsoft.Extensions.Hosting;
using Npgsql;
using NpgsqlTypes;
using Shouldly;
using Wolverine;
using Wolverine.Postgresql;
using Wolverine.Postgresql.Transport;
using Wolverine.Runtime;
using Wolverine.Tracking;
using Wolverine.Transports;
using Wolverine.Util;

namespace PostgresqlTests.Transport;

/// <summary>
/// GH-7124. A recovery pass reads a page of the slot's inbox and then claims it. The slot can leave this node in between, and
/// nothing waits for the pass, so its claim can land on a node that no longer owns the slot. Those messages must go back
/// to the inbox for the slot's owner: neither stay claimed by this node, nor run on it. The claim is held in the
/// database for as long as the test needs, by a trigger that waits for a lock.
/// </summary>
[Collection("Postgresql")]
public class a_slot_moves_during_its_inbox_recovery : IAsyncLifetime
{
    private const string Schema = "slotmoves";
    private const string SlotName = "slotmovesslot1";

    // The advisory lock the claim waits for
    private const long ClaimGate = 71130001;

    private readonly NpgsqlConnection _gate = unpooled();
    private IHost? _host;

    public async ValueTask InitializeAsync()
    {
        MovingSlotHandler.Handled.Clear();
        await _gate.OpenAsync();
        await executeAsync(_gate, $"drop schema if exists {Schema}_queues cascade; drop schema if exists {Schema} cascade;");
    }

    public async ValueTask DisposeAsync()
    {
        // Closing the session lets go of the gate, so a claim still waiting cannot hold up the host's stop
        await _gate.DisposeAsync();

        if (_host != null)
        {
            await _host.StopAsync();
            _host.Dispose();
        }

        MovingSlotHandler.Handled.Clear();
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
        await theAgent.StopAndDrainAsync();
        await releaseClaimsAsync();

        await theMessageIsBackInTheInboxAsync(id);
        MovingSlotHandler.Handled.ShouldBeEmpty();

        // The slot's next owner finds it there
        await theAgent.StartAsync();
        await waitForAsync(() => Task.FromResult(MovingSlotHandler.Handled.Contains(id)),
            () => Task.FromResult("The slot's next owner did not run the message"));
        MovingSlotHandler.Handled.ShouldBe([id]);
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
        MovingSlotHandler.Handled.ShouldBeEmpty();
    }

    [Fact]
    public async Task a_message_goes_back_to_the_inbox_even_when_handing_it_back_fails_at_first()
    {
        var id = await leaveOneToRecoverAsync(companionQueue: false);
        await holdClaimsAsync(failingHandBacks: 2);
        await startHostAsync(fenced: false);
        await theClaimIsWaitingAsync();

        await theAgent.StopAndDrainAsync();
        await releaseClaimsAsync();

        await theMessageIsBackInTheInboxAsync(id);
        MovingSlotHandler.Handled.ShouldBeEmpty();
    }

    private ListeningAgent theAgent => (ListeningAgent)_host!.GetRuntime().Endpoints.FindListeningAgent(
        _host!.GetRuntime().Options.Transports.GetOrCreate<PostgresqlTransport>().Queues[SlotName].Uri)!;

    private static void configure(WolverineOptions opts, bool fenced)
    {
        opts.Durability.Mode = DurabilityMode.Solo;
        opts.Durability.FenceExclusiveDatabaseQueueListeners = fenced;

        // One recovery pass per start: the next one is a minute away. With the fence, no pass runs before the listener has
        // its lock, nor after it lost it, and the first look may come too early
        opts.Durability.ScheduledJobPollingTime = fenced ? 250.Milliseconds() : 1.Minutes();
        opts.Durability.ScheduledJobFirstExecution = 1.Minutes();

        opts.UsePostgresqlPersistenceAndTransport(Servers.PostgresConnectionString, Schema,
                transportSchema: $"{Schema}_queues")
            .AutoProvision();

        opts.MessagePartitioning.ByMessage<MovingSlotMessage>(x => x.GroupId.ToString());
        opts.MessagePartitioning.GlobalPartitioned(topology =>
        {
            topology.UseShardedPostgresqlQueues("slotmovesslot", 1);
            topology.Message<MovingSlotMessage>();
        });
    }

    private async Task startHostAsync(bool fenced)
    {
        _host = await Host.CreateDefaultBuilder()
            .UseWolverine(opts =>
            {
                configure(opts, fenced);
                opts.Discovery.DisableConventionalDiscovery().IncludeType(typeof(MovingSlotHandler));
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
        var slot = runtime.Options.Transports.GetOrCreate<PostgresqlTransport>().Queues[SlotName];
        var serializer = runtime.Options.DefaultSerializer!;
        var id = Guid.NewGuid();
        var envelope = new Envelope(new MovingSlotMessage(id))
        {
            Id = id,
            GroupId = id.ToString(),
            Destination = companionQueue ? slot.GlobalPartitionLocalQueueUri.ShouldNotBeNull() : slot.Uri,
            Status = EnvelopeStatus.Incoming,
            OwnerId = TransportConstants.AnyNode,
            ContentType = serializer.ContentType,
            MessageType = typeof(MovingSlotMessage).ToMessageTypeName(),
            SentAt = DateTimeOffset.UtcNow
        };
        envelope.Data = serializer.Write(envelope);
        await runtime.Storage.Inbox.StoreIncomingAsync(envelope);

        await host.StopAsync();
        return id;
    }

    // From here on a claim waits until releaseClaimsAsync, and the first hand-backs fail when asked to. Handing a message
    // back never waits, so it holds up neither the slot's stop nor its drain
    private async Task holdClaimsAsync(int failingHandBacks = 0)
    {
        await executeAsync(_gate, $"""
            create table {Schema}.claims (owner_id int);
            create sequence {Schema}.hand_backs;
            create function {Schema}.gate() returns trigger language plpgsql as $gate$
            begin
                if old.owner_id = 0 and new.owner_id <> 0 then
                    perform pg_advisory_xact_lock({ClaimGate});
                    insert into {Schema}.claims values (new.owner_id);
                elsif old.owner_id <> 0 and new.owner_id = 0 and nextval('{Schema}.hand_backs') <= {failingHandBacks} then
                    raise exception 'The test fails this hand-back';
                end if;
                return new;
            end $gate$;
            create trigger gate before update on {Schema}.wolverine_incoming_envelopes
                for each row execute function {Schema}.gate();
            select pg_advisory_lock({ClaimGate});
            """);
    }

    // Over once the claim has been committed: until then the message looks as if it had never been claimed
    private async Task releaseClaimsAsync()
    {
        await executeAsync(_gate, $"select pg_advisory_unlock({ClaimGate})");
        await waitForAsync(async () => (long)(await scalarAsync($"select count(*) from {Schema}.claims"))! > 0,
            () => Task.FromResult("The claim never landed"));
    }

    private Task theClaimIsWaitingAsync() => waitForAsync(async () =>
        (long)(await scalarAsync(
            $"select count(*) from pg_locks where locktype = 'advisory' and not granted and objid = {ClaimGate}"))! > 0,
        () => Task.FromResult("No recovery pass tried to claim the message"));

    private async Task takeTheSlotsLockFromThisNodeAsync(NpgsqlConnection newOwner)
    {
        var slot = _host!.GetRuntime().Options.Transports.GetOrCreate<PostgresqlTransport>().Queues[SlotName];
        var key = PostgresqlQueueFence.LockKeyFor(slot);

        // Waiting for the lock before the session that holds it ends, so the listener cannot take it back first
        await using var take = newOwner.CreateCommand();
        take.CommandText = "select pg_advisory_lock(@key)";
        take.Parameters.AddWithValue("key", NpgsqlDbType.Bigint, key);
        var taken = take.ExecuteNonQueryAsync(TestContext.Current.CancellationToken);

        const string theLock = "locktype = 'advisory' and objsubid = 1 and ((classid::bigint << 32) | objid::bigint) =";
        await waitForAsync(async () => (long)(await scalarAsync($"select count(*) from pg_locks where not granted and {theLock} {key}"))! > 0,
            () => Task.FromResult("The new owner is not waiting for the slot's lock"));
        (await scalarAsync($"select pg_terminate_backend(pid) from pg_locks where granted and {theLock} {key}")).ShouldBe(true);

        await taken;
    }

    private Task theMessageIsBackInTheInboxAsync(Guid id) => waitForAsync(
        async () => await theRowAsync(id) == ("Incoming", 0),
        async () => $"The message is not back in the inbox: {await theRowAsync(id)}, " +
                    $"node {_host!.GetRuntime().DurabilitySettings.AssignedNodeNumber}, handled here: {MovingSlotHandler.Handled.Contains(id)}");

    private async Task<(string Status, int Owner)> theRowAsync(Guid id)
    {
        await using var cmd = _gate.CreateCommand();
        cmd.CommandText = $"select status, owner_id from {Schema}.wolverine_incoming_envelopes where id = @id";
        cmd.Parameters.AddWithValue("id", id);
        await using var reader = await cmd.ExecuteReaderAsync(TestContext.Current.CancellationToken);
        return await reader.ReadAsync(TestContext.Current.CancellationToken)
            ? (reader.GetString(0), reader.GetInt32(1))
            : ("none", -1);
    }

    private async Task<object?> scalarAsync(string sql)
    {
        await using var cmd = _gate.CreateCommand();
        cmd.CommandText = sql;
        return await cmd.ExecuteScalarAsync(TestContext.Current.CancellationToken);
    }

    private static async Task executeAsync(NpgsqlConnection conn, string sql)
    {
        await using var cmd = conn.CreateCommand();
        cmd.CommandText = sql;
        await cmd.ExecuteNonQueryAsync();
    }

    // Not pooled, so closing it ends the session and its locks
    private static NpgsqlConnection unpooled() =>
        new(new NpgsqlConnectionStringBuilder(Servers.PostgresConnectionString) { Pooling = false }.ConnectionString);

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

public record MovingSlotMessage(Guid GroupId);

public static class MovingSlotHandler
{
    public static readonly ConcurrentQueue<Guid> Handled = new();

    public static void Handle(MovingSlotMessage message) => Handled.Enqueue(message.GroupId);
}
