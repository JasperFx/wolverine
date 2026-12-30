using Bobcat;
using IntegrationTests;
using JasperFx.Core;
using Npgsql;
using Wolverine;
using Wolverine.Actors;
using Wolverine.Postgresql;
using Wolverine.Postgresql.Transport;
using Wolverine.RDBMS;
using Wolverine.RDBMS.Transport;
using Wolverine.Transports;
using Wolverine.Util;

namespace ActorTests.Specs;

// The steps about the database lock that fences the owner of a database queue slot
public abstract partial class ActorSpec
{
    [Then("this node owns {count} slots, and the database fence of each slot's listener is {status}")]
    public async Task ThenSlotsOwnedWithFence(int count, ListenerFenceStatus status)
    {
        var owned = theRuntime.ActorRuntime()!.AllSlots().Where(x => x.IsOwned).ToArray();
        SpecAssert.Check("slots owned", owned.Length, count);

        foreach (var slot in owned)
        {
            // A fenced listener takes its lock as it starts polling
            await SpecAssert.EventuallyAsync($"fence of {slot.External.Uri}",
                () => theRuntime.Endpoints.FindListeningAgent(slot.External.Uri)?.FenceStatus.ToString() ?? "(no listener)",
                status.ToString(), timeout: Timeout);
        }
    }

    // The session that took a slot's lock away from this node, until the specification lets it go
    private NpgsqlConnection? _lockHolder;

    private ListenerFenceStatus fenceOfSlotOf(Guid gauge)
    {
        var slot = mailboxSlotOf(typeof(Gauge), gauge);
        return theRuntime.Endpoints.FindListeningAgent(slot.External.Uri)?.FenceStatus ?? ListenerFenceStatus.NotFenced;
    }

    [Given("{message} is waiting in its gauge's mailbox")]
    public async Task GivenWaitingInTheMailbox(RecordPressure message)
    {
        await App.Host.MessageBus().SendAsync(message);
        await SpecAssert.EventuallyAsync("messages waiting in the mailbox",
            () => mailboxSlotOf(typeof(Gauge), message.GaugeId).TryFind(UriOf(typeof(Gauge), message.GaugeId).ToString(),
                out var activation)
                ? activation.QueueCount
                : 0,
            1, timeout: Timeout);
    }

    [When("the connection that holds the database lock of the gauge {id}'s slot fails, and another session takes the lock")]
    public async Task WhenTheSlotsLockIsTakenAway(Guid id)
    {
        await SpecAssert.EventuallyAsync("fence before", () => fenceOfSlotOf(id).ToString(), nameof(ListenerFenceStatus.Held),
            timeout: Timeout);

        // The lock is PostgreSQL's advisory lock for the slot's queue table, held by a session of the slot's listener
        var queue = (PostgresqlQueue)mailboxSlotOf(typeof(Gauge), id).External;
        var schema = theRuntime.Options.Transports.GetOrCreate<PostgresqlTransport>().TransportSchemaName;
        var key = DatabaseQueueFence<NpgsqlConnection>.StableLockKey($"wolverine-queue-fence:{schema}.wolverine_queue_{queue.Name}");

        // Not pooled: closing a pooled connection keeps its session, and the session keeps the advisory lock
        var unpooled = new NpgsqlConnectionStringBuilder(Servers.PostgresConnectionString) { Pooling = false };
        _lockHolder = new NpgsqlConnection(unpooled.ConnectionString);
        await _lockHolder.OpenAsync();
        _longRunningCleanUp.Add(async () =>
        {
            if (_lockHolder != null) await _lockHolder.DisposeAsync();
            _lockHolder = null;
        });

        // Kill the session that holds the lock, and take the lock in its place before the listener asks for it again.
        // pg_terminate_backend with a timeout waits for the backend to exit, so its lock is gone by then
        await using (var kill = _lockHolder.CreateCommand())
        {
            kill.CommandText = "select pg_terminate_backend(pid, 5000) from pg_locks where locktype = 'advisory' " +
                               "and objsubid = 1 and ((classid::bigint << 32) | objid::bigint) = @key " +
                               "and database = (select oid from pg_database where datname = current_database())";
            kill.Parameters.AddWithValue("key", key);
            await kill.ExecuteNonQueryAsync();
        }

        await SpecAssert.EventuallyAsync("lock taken", async () =>
        {
            await using var take = _lockHolder.CreateCommand();
            take.CommandText = "select pg_try_advisory_lock(@key)";
            take.Parameters.AddWithValue("key", key);
            return (bool)(await take.ExecuteScalarAsync())!;
        }, true, timeout: Timeout);

        // The listener finds out at its next poll
        await SpecAssert.EventuallyAsync("fence", () => fenceOfSlotOf(id).ToString(), nameof(ListenerFenceStatus.Lost),
            timeout: Timeout);
    }

    // GH-7124. The claim of a waiting message is held up in the database, by a trigger that waits for a lock this session
    // holds, for as long as the specification needs
    private const long ClaimGate = 71130002;
    private NpgsqlConnection? _claimGate;
    private Guid _waitingMessage;

    private string messageSchema => ((IMessageDatabase)theRuntime.Storage).SchemaName;

    private async Task<object?> onTheClaimGateAsync(string sql)
    {
        await using var cmd = _claimGate!.CreateCommand();
        cmd.CommandText = sql;
        return await cmd.ExecuteScalarAsync();
    }

    [Given("the database is slow to let a node claim a waiting message")]
    public async Task GivenClaimsAreHeldUp()
    {
        var unpooled = new NpgsqlConnectionStringBuilder(Servers.PostgresConnectionString) { Pooling = false };
        _claimGate = new NpgsqlConnection(unpooled.ConnectionString);
        await _claimGate.OpenAsync();
        _longRunningCleanUp.Add(async () =>
        {
            await onTheClaimGateAsync($"select pg_advisory_unlock_all(); drop function if exists {messageSchema}.claim_gate cascade;");
            await _claimGate.DisposeAsync();
        });

        await onTheClaimGateAsync($"""
            create or replace function {messageSchema}.claim_gate() returns trigger language plpgsql as $gate$
            begin
                if old.owner_id = 0 and new.owner_id <> 0 then perform pg_advisory_xact_lock({ClaimGate}); end if;
                return new;
            end $gate$;
            create or replace trigger claim_gate before update on {messageSchema}.wolverine_incoming_envelopes
                for each row execute function {messageSchema}.claim_gate();
            select pg_advisory_lock({ClaimGate});
            """);
    }

    [Given("{message} is waiting in the inbox of its slot, for any node to take")]
    public async Task GivenWaitingInTheSlotsInbox(RecordPressure message)
    {
        var identity = UriOf(typeof(Gauge), message.GaugeId).ToString();
        var serializer = theRuntime.Options.DefaultSerializer!;
        var envelope = new Envelope(message)
        {
            Id = _waitingMessage = Guid.NewGuid(),
            GroupId = identity,
            Destination = mailboxSlotOf(typeof(Gauge), message.GaugeId).External.Uri,
            Status = EnvelopeStatus.Incoming,
            OwnerId = TransportConstants.AnyNode,
            ContentType = serializer.ContentType,
            MessageType = typeof(RecordPressure).ToMessageTypeName(),
            SentAt = DateTimeOffset.UtcNow
        };
        envelope.Headers[EnvelopeConstants.ActorIdKey] = identity;
        envelope.Data = serializer.Write(envelope);
        await theRuntime.Storage.Inbox.StoreIncomingAsync(envelope);
    }

    [Given("the slot has read the message and is claiming it")]
    public Task GivenTheSlotIsClaimingIt() =>
        SpecAssert.EventuallyAsync("claims waiting", async () => (long)(await onTheClaimGateAsync(
            $"select count(*) from pg_locks where locktype = 'advisory' and not granted and objid = {ClaimGate}"))! > 0,
            true, timeout: 30.Seconds());

    // The claim is only seen once it is committed, so this waits until no session holds or waits for the gate's lock
    [When("the claim goes through after all")]
    public async Task WhenTheClaimGoesThrough()
    {
        await onTheClaimGateAsync($"select pg_advisory_unlock({ClaimGate})");
        await SpecAssert.EventuallyAsync("claims waiting", async () => (long)(await onTheClaimGateAsync(
            $"select count(*) from pg_locks where locktype = 'advisory' and objid = {ClaimGate}"))!, 0L, timeout: 30.Seconds());
    }

    [Then("the message is in the slot's inbox, for any node to take")]
    public Task ThenAnyNodeCanTakeTheMessage() =>
        SpecAssert.EventuallyAsync("message", async () => (string?)await onTheClaimGateAsync(
                $"select status || ', owned by ' || owner_id from {messageSchema}.wolverine_incoming_envelopes where id = '{_waitingMessage}'")
            ?? "(gone)", "Incoming, owned by 0", timeout: Timeout);

    [When("the gauge {id}'s RecordPressureSlowly is let through, and {time} passes")]
    public async Task WhenTheValveOpensAndTimePasses(Guid id, string time)
    {
        Valve.Open(id);
        await SpecAssert.EventuallyAsync("pressure recorded slowly", async () => (await pressuresOfAsync(id)).Length > 0,
            true, timeout: Timeout);

        // Nothing is meant to happen in the meantime, so this waits a fixed time and no longer
        await Task.Delay(Elapsed.Parse(time));
    }

    [When("the other session lets the lock go")]
    public async Task WhenTheLockIsLetGo()
    {
        if (_lockHolder != null) await _lockHolder.DisposeAsync();
        _lockHolder = null;
    }

    [Then("the database fence of the gauge {id}'s slot is {status}")]
    public async Task ThenSlotFenceIs(Guid id, ListenerFenceStatus status) =>
        await SpecAssert.EventuallyAsync("fence", () => fenceOfSlotOf(id).ToString(), status.ToString(), timeout: Timeout);

    [Given("this node gave up the slot of the gauge {id}")]
    public async Task GivenTheSlotGivenUp(Guid id)
    {
        var slot = mailboxSlotOf(typeof(Gauge), id);
        await theRuntime.Endpoints.StopListenerAsync(slot.External, CancellationToken.None);
        SpecAssert.Check("slot owned", slot.IsOwned, false);
    }

    // What the slot's listener does first when it starts again, and nothing more: the listener itself comes after it
    [When("the slot of the gauge {id} is given back to this node, and its listener is not built yet")]
    public async Task WhenTheSlotIsGivenBackBeforeItsListenerIsBuilt(Guid id)
    {
        await mailboxSlotOf(typeof(Gauge), id).AcquiredAsync(theRuntime);

        // Nothing is meant to happen in the meantime, so this waits a fixed time: several reads of the fence
        await Task.Delay(1.Seconds());
    }

    [Then("the slot of the gauge {id} has loaded nothing, and holds no actor in memory")]
    public void ThenTheSlotHasLoadedNothing(Guid id)
    {
        var slot = mailboxSlotOf(typeof(Gauge), id);
        SpecAssert.Check("registered actors loaded", slot.Loaded.IsCompleted, false);
        SpecAssert.Check("actors in memory", slot.LoadedCount, 0);
    }

    [When("the listener of the gauge {id}'s slot is built")]
    public Task WhenTheSlotsListenerIsBuilt(Guid id) =>
        theRuntime.Endpoints.StartListenerAsync(mailboxSlotOf(typeof(Gauge), id).External, CancellationToken.None);

    [Then("the gauge {id} is soon held in memory")]
    public async Task ThenSoonInMemory(Guid id) =>
        await SpecAssert.EventuallyAsync("held in memory", () => isInMemory(typeof(Gauge), id), true, timeout: Timeout);

    [Then("the gauge {id} is soon not held in memory")]
    public async Task ThenSoonNotInMemory(Guid id) =>
        await SpecAssert.EventuallyAsync("held in memory", () => isInMemory(typeof(Gauge), id), false, timeout: 5.Seconds());

    // The listener tries for its lock, and then looks through the inbox, each once per ScheduledJobPollingTime (5 seconds)
    [Then("the gauge {id} stores the pressures {pressures} once the slot has its lock back and has read its inbox")]
    public async Task ThenStoresPressuresAfterTheNextPass(Guid id, string pressures) =>
        await SpecAssert.EventuallyAsync("pressures", () => pressuresOfAsync(id), pressures,
            timeout: 2 * theRuntime.DurabilitySettings.ScheduledJobPollingTime + Timeout);

    [Then("the gauge {id} goes on to store the pressures {pressures}")]
    public async Task ThenGoesOnToStorePressures(Guid id, string pressures) =>
        await SpecAssert.EventuallyAsync("pressures", () => pressuresOfAsync(id), pressures, timeout: Timeout);
}
