using IntegrationTests;
using JasperFx.Core;
using Microsoft.Extensions.DependencyInjection;
using Microsoft.Extensions.Hosting;
using Microsoft.Extensions.Logging.Abstractions;
using Microsoft.Extensions.Time.Testing;
using Npgsql;
using NSubstitute;
using Shouldly;
using Weasel.Core;
using Weasel.Postgresql;
using Wolverine;
using Wolverine.ComplianceTests;
using Wolverine.Persistence;
using Wolverine.Postgresql;
using Wolverine.Postgresql.Transport;
using Wolverine.RDBMS;
using Wolverine.RDBMS.Durability;
using Wolverine.RDBMS.Polling;
using Wolverine.Runtime;
using Wolverine.Runtime.Agents;
using Wolverine.Runtime.WorkerQueues;
using Wolverine.Tracking;
using Xunit;

namespace PostgresqlTests;

/// <summary>
/// GH-6821. Every "what time is it now" the PostgreSQL message store and queue transport read goes through the
/// application's TimeProvider: the node heartbeat, the keep_until of a handled envelope and its cleanup, a dead letter's
/// failed_at and expires and its expiry sweep, and the database queue's keep_until delete. The clock here is years away
/// from the real one in both directions of every comparison, so a read of the real clock or of the database's now()
/// anywhere along the way fails the test.
/// </summary>
public class persistence_reads_the_application_clock_6821 : IAsyncLifetime
{
    // Far from the real clock, so nothing the real clock or the database's now() stamps can pass for it
    private static readonly DateTimeOffset Start = new(2031, 1, 1, 0, 0, 0, TimeSpan.Zero);

    private readonly FakeTimeProvider _clock = new(Start);
    private IHost? _host;

    public ValueTask InitializeAsync()
    {
        return ValueTask.CompletedTask;
    }

    public async ValueTask DisposeAsync()
    {
        if (_host != null)
        {
            await _host.StopAsync();
            _host.Dispose();
        }
    }

    private async Task<IWolverineRuntime> startAsync(string schemaName, Action<WolverineOptions>? configure = null)
    {
        await using (var conn = new NpgsqlConnection(Servers.PostgresConnectionString))
        {
            await conn.OpenAsync();
            await conn.DropSchemaAsync(schemaName);
        }

        _host = await Host.CreateDefaultBuilder()
            .UseWolverine(opts =>
            {
                opts.Discovery.DisableConventionalDiscovery();
                opts.Durability.Mode = DurabilityMode.Solo;
                opts.Services.AddSingleton<TimeProvider>(_clock);

                if (configure == null)
                {
                    opts.PersistMessagesWithPostgresql(Servers.PostgresConnectionString, schemaName);
                }
                else
                {
                    configure(opts);
                }
            }).StartAsync(TestContext.Current.CancellationToken);

        return _host.GetRuntime();
    }

    private static async Task<T?> readAsync<T>(string sql, Guid id)
    {
        await using var conn = new NpgsqlConnection(Servers.PostgresConnectionString);
        await conn.OpenAsync(TestContext.Current.CancellationToken);
        var raw = await conn.CreateCommand(sql).With("id", id).ExecuteScalarAsync(TestContext.Current.CancellationToken);
        return raw is null or DBNull ? default : (T)raw;
    }

    [Fact]
    public async Task a_node_heartbeat_stores_the_application_clock()
    {
        var runtime = await startAsync("gh6821_nodes");
        var nodes = runtime.Storage.Nodes;

        var node = new WolverineNode { NodeId = Guid.NewGuid(), ControlUri = new Uri("dbcontrol://gh6821") };
        await nodes.PersistAsync(node, TestContext.Current.CancellationToken);

        // The first health check is the registration's, from the same clock every stale-node cutoff is computed from
        var registered = await nodes.LoadNodeAsync(node.NodeId, TestContext.Current.CancellationToken);
        registered.ShouldNotBeNull().LastHealthCheck.ShouldBe(Start);

        _clock.Advance(5.Minutes());
        (await nodes.MarkHealthCheckAsync(node, TestContext.Current.CancellationToken)).ShouldBeTrue();

        // It used to be the database's now()
        var beat = await nodes.LoadNodeAsync(node.NodeId, TestContext.Current.CancellationToken);
        beat.ShouldNotBeNull().LastHealthCheck.ShouldBe(Start.Add(5.Minutes()));
    }

    [Fact]
    public async Task a_handled_envelope_is_kept_and_cleaned_up_by_the_application_clock()
    {
        const string schemaName = "gh6821_handled";
        var runtime = await startAsync(schemaName);
        var database = (IMessageDatabase)runtime.Storage;
        var keep = runtime.Options.Durability.KeepAfterMessageHandling;

        var envelope = ObjectMother.Envelope();
        await runtime.Storage.Inbox.StoreIncomingAsync(envelope);
        await runtime.Storage.Inbox.MarkIncomingEnvelopeAsHandledAsync(envelope);

        var sql =
            $"select {DatabaseConstants.KeepUntil} from {schemaName}.{DatabaseConstants.IncomingTable} where id = :id";
        (await readAsync<DateTime>(sql, envelope.Id)).ShouldBe(Start.Add(keep).UtcDateTime);

        var cleanup = new DeleteExpiredHandledEnvelopesCommand(database, runtime.Options.Durability,
            NullLogger.Instance);

        // Not yet expired on the application's clock, however long ago that is on the real one
        _clock.Advance(keep.Subtract(1.Seconds()));
        await cleanup.ExecuteAsync(runtime, TestContext.Current.CancellationToken);
        (await readAsync<DateTime?>(sql, envelope.Id)).ShouldNotBeNull();

        // Expired on the application's clock, however far off that is on the real one
        _clock.Advance(2.Seconds());
        await cleanup.ExecuteAsync(runtime, TestContext.Current.CancellationToken);
        (await readAsync<DateTime?>(sql, envelope.Id)).ShouldBeNull();
    }

    [Fact]
    public async Task a_dead_letter_fails_and_expires_by_the_application_clock()
    {
        const string schemaName = "gh6821_dead_letters";
        var runtime = await startAsync(schemaName);
        var database = (IMessageDatabase)runtime.Storage;
        var durability = runtime.Options.Durability;
        durability.DeadLetterQueueExpirationEnabled.ShouldBeTrue();

        var envelope = ObjectMother.Envelope();
        envelope.DeliverBy = null;
        await runtime.Storage.Inbox.StoreIncomingAsync(envelope);
        await runtime.Storage.Inbox.MoveToDeadLetterStorageAsync(envelope, new DivideByZeroException());

        var table = $"{schemaName}.{DatabaseConstants.DeadLetterTable}";
        (await readAsync<DateTime>($"select {DatabaseConstants.FailedAt} from {table} where id = :id", envelope.Id))
            .ShouldBe(Start.UtcDateTime);

        var expiresSql = $"select {DatabaseConstants.Expires} from {table} where id = :id";
        (await readAsync<DateTime>(expiresSql, envelope.Id))
            .ShouldBe(Start.Add(durability.DeadLetterQueueExpiration).UtcDateTime);

        async Task sweepAsync()
        {
            // The durability agent's expiration sweep, with the "now" it hands the operation
            var sweep = new DeleteExpiredDeadLetterMessagesOperation(database, NullLogger.Instance,
                durability.Clock.GetUtcNow(), durability);
            await new DatabaseOperationBatch(database, [sweep]).ExecuteAsync(runtime,
                TestContext.Current.CancellationToken);
        }

        // Expired long ago on the real clock, when the expiry used to be stamped from it
        await sweepAsync();
        (await readAsync<DateTime?>(expiresSql, envelope.Id)).ShouldNotBeNull();

        _clock.Advance(durability.DeadLetterQueueExpiration.Add(1.Minutes()));
        await sweepAsync();
        (await readAsync<DateTime?>(expiresSql, envelope.Id)).ShouldBeNull();
    }

    [Fact]
    public async Task the_queue_transport_expires_keep_until_by_the_application_clock()
    {
        const string schemaName = "gh6821_queue";
        var runtime = await startAsync(schemaName, opts =>
        {
            opts.UsePostgresqlPersistenceAndTransport(Servers.PostgresConnectionString, schemaName,
                transportSchema: schemaName).AutoProvision().AutoPurgeOnStartup();

            // Published to, never listened to by the host, so nothing but the test's own listener touches the queue
            opts.PublishAllMessages().ToPostgresqlQueue("gh6821");
        });

        var transport = runtime.Options.Transports.GetOrCreate<PostgresqlTransport>();
        var queue = transport.Queues["gh6821"];
        await queue.SetupAsync(NullLogger.Instance);

        // keep_until comes from DeliverBy, which the application computes from its own clock. An hour ago on that
        // clock is years in the future on the database's now()
        var expired = ObjectMother.Envelope();
        expired.DeliverBy = Start.Subtract(1.Hours());
        await queue.SendAsync(expired);

        var live = ObjectMother.Envelope();
        live.DeliverBy = Start.Add(1.Hours());
        await queue.SendAsync(live);

        var receiver = new DurableReceiver(queue, runtime, Substitute.For<IHandlerPipeline>());
        await using var listener = new PostgresqlQueueListener(queue, runtime, receiver, queue.DataSource, null);

        await listener.DeleteExpiredAsync(TestContext.Current.CancellationToken);
        (await queue.CountAsync()).ShouldBe(1);

        _clock.Advance(2.Hours());
        await listener.DeleteExpiredAsync(TestContext.Current.CancellationToken);
        (await queue.CountAsync()).ShouldBe(0);
    }
    [Fact]
    public async Task a_deduplication_window_runs_on_the_application_clock()
    {
        var runtime = await startAsync("gh6821_dedup", opts =>
        {
            opts.PersistMessagesWithPostgresql(Servers.PostgresConnectionString, "gh6821_dedup");
            opts.Durability.DeduplicationWindow = 1.Hours();
        });

        var deduplicator = _host!.Services.GetRequiredService<IMessageDeduplicator>();
        var store = runtime.Storage.Deduplication;

        // The claim expires an hour after the application's clock. Stamped from the real clock (years before Start),
        // it would already be expired when the sweep below runs on the application's clock
        (await deduplicator.TryClaimAsync("gh6821", (Type?)null, TestContext.Current.CancellationToken)).ShouldBeTrue();
        (await deduplicator.TryClaimAsync("gh6821", (Type?)null, TestContext.Current.CancellationToken)).ShouldBeFalse();

        var sweep = new DeleteExpiredDeduplicationClaimsCommand((IMessageDatabase)runtime.Storage, NullLogger.Instance);

        _clock.Advance(59.Minutes());
        await sweep.ExecuteAsync(runtime, TestContext.Current.CancellationToken);
        (await store.TryClaimAsync("gh6821", Start.Add(2.Hours()), TestContext.Current.CancellationToken))
            .ShouldBeFalse("Still inside the window on the application's clock");

        _clock.Advance(2.Minutes());
        await sweep.ExecuteAsync(runtime, TestContext.Current.CancellationToken);
        (await store.TryClaimAsync("gh6821", Start.Add(2.Hours()), TestContext.Current.CancellationToken))
            .ShouldBeTrue("The window closed on the application's clock, so the sweep released the claim");
    }
}
