using IntegrationTests;
using JasperFx.Core;
using JasperFx.Resources;
using Microsoft.Extensions.DependencyInjection;
using Microsoft.Extensions.Hosting;
using Npgsql;
using Shouldly;
using Weasel.Core;
using Weasel.Postgresql;
using Wolverine;
using Wolverine.Persistence.Durability;
using Wolverine.Postgresql;
using Wolverine.Postgresql.Schema;
using Wolverine.RDBMS;
using Wolverine.Runtime;
using Wolverine.Tracking;

namespace PostgresqlTests;

/// <summary>
/// GH-6894. A ServerlessWithOutbox durability pass recovers the Incoming rows owned by any node and the ones a node
/// claimed whose stale clock has run out: <c>status = 'Incoming' and (owner_id = 0 or timestamp &lt;= cutoff)</c>. No
/// index served the OR, so every page read, and the count the pass runs after each full page, was a sequential scan
/// of an inbox dominated by retained Handled rows. The two halves are now read separately, the unowned rows through
/// the GH-4316 recover index and the stale owned rows through the new stale index.
/// </summary>
public class serverless_inbox_recovery_reads_through_indexes_6894 : IAsyncLifetime
{
    private const string SchemaName = "serverless_recovery_6894";
    private const string StaleIndex = "idx_wolverine_incoming_envelopes_stale";
    private const string RecoverIndex = "idx_wolverine_incoming_envelopes_recover";

    // Every connection that touches the inbox in this test, the store's included, carries this name, so the test can
    // close them all and know their statistics have been reported. See settledScansAsync()
    private const string ApplicationName = "wolverine_gh6894";
    private static readonly string ConnectionString = $"{Servers.PostgresConnectionString};Application Name={ApplicationName}";

    private IHost _host = null!;
    private PostgresqlMessageStore theStore = null!;
    private IDurabilityPassInboxSource theSource = null!;

    public async ValueTask InitializeAsync()
    {
        _host = await Host.CreateDefaultBuilder()
            .UseWolverine(opts =>
            {
                opts.Durability.Mode = DurabilityMode.ServerlessWithOutbox;
                // The metrics poll counts the inbox by status, a sequential scan of its own, every few seconds
                opts.Durability.DurabilityMetricsEnabled = false;
                opts.PersistMessagesWithPostgresql(ConnectionString, SchemaName);
                opts.Services.AddResourceSetupOnStartup(StartupAction.ResetState);
            }).StartAsync();

        theStore = (PostgresqlMessageStore)_host.GetRuntime().Storage;
        theSource = theStore;

        // An inbox like a busy one: mostly retained Handled rows, wide enough that a scan costs thousands of pages,
        // with unowned rows to recover, owned rows whose stale clock ran out, and rows still in flight. An empty body
        // reads back as a placeholder envelope, so the width is in the other columns
        await executeAsync($"""
             insert into {SchemaName}.{DatabaseConstants.IncomingTable}
                 (id, status, owner_id, body, message_type, received_at, group_id, keep_until, "timestamp")
             select gen_random_uuid(), 'Handled', 0, '\x'::bytea, repeat('m', 250), 'local://one/', repeat('g', 400),
                    now() + interval '1 day', now() - interval '2 hours'
             from generate_series(1, 40000);

             insert into {SchemaName}.{DatabaseConstants.IncomingTable}
                 (id, status, owner_id, body, message_type, received_at, group_id, "timestamp")
             select gen_random_uuid(), 'Incoming', case when i % 2 = 0 then 0 else 7 end, '\x'::bytea,
                    repeat('m', 250), 'local://one/', repeat('g', 400), now() - interval '2 hours'
             from generate_series(1, 2000) as i;

             insert into {SchemaName}.{DatabaseConstants.IncomingTable}
                 (id, status, owner_id, body, message_type, received_at)
             select gen_random_uuid(), 'Incoming', 7, '\x'::bytea, 'BenchMessage', 'local://one/'
             from generate_series(1, 50);

             analyze {SchemaName}.{DatabaseConstants.IncomingTable};
             """);
    }

    public async ValueTask DisposeAsync()
    {
        await _host.StopAsync();
        _host.Dispose();
    }

    private static async Task executeAsync(string sql)
    {
        await using var conn = new NpgsqlConnection(ConnectionString);
        await conn.OpenAsync();
        await conn.CreateCommand(sql).ExecuteNonQueryAsync();
    }

    // Sequential scans of the inbox table and scans per index
    private static async Task<(long SeqScans, Dictionary<string, long> IndexScans)> scansAsync()
    {
        await using var conn = new NpgsqlConnection(Servers.PostgresConnectionString);
        await conn.OpenAsync();

        var seqScans = (long)(await conn.CreateCommand(
                "select coalesce(seq_scan, 0) from pg_stat_user_tables where schemaname = :schema and relname = :table")
            .With("schema", SchemaName)
            .With("table", DatabaseConstants.IncomingTable)
            .ExecuteScalarAsync())!;

        var indexScans = new Dictionary<string, long>();
        await using var reader = await conn.CreateCommand(
                "select indexrelname, coalesce(idx_scan, 0) from pg_stat_user_indexes where schemaname = :schema and relname = :table")
            .With("schema", SchemaName)
            .With("table", DatabaseConstants.IncomingTable)
            .ExecuteReaderAsync();

        while (await reader.ReadAsync())
        {
            indexScans[reader.GetString(0)] = reader.GetInt64(1);
        }

        return (seqScans, indexScans);
    }

    // An idle backend can hold its statistics back for up to 10 seconds (PGSTAT_IDLE_INTERVAL), but one that exits
    // reports them before it goes. So the test closes every connection it and the store opened, waits for those backends
    // to be gone, and only then reads the counters
    private async Task<(long SeqScans, Dictionary<string, long> IndexScans)> settledScansAsync()
    {
        theStore.NpgsqlDataSource.Clear();
        NpgsqlConnection.ClearAllPools();

        await using var conn = new NpgsqlConnection(Servers.PostgresConnectionString);
        await conn.OpenAsync();

        for (var attempt = 0; attempt < 100; attempt++)
        {
            var open = (long)(await conn.CreateCommand(
                    "select count(*) from pg_stat_activity where application_name = :name")
                .With("name", ApplicationName)
                .ExecuteScalarAsync())!;

            if (open == 0) break;
            await Task.Delay(50);
        }

        return await scansAsync();
    }

    [Fact]
    public async Task a_page_and_its_count_read_through_the_indexes_instead_of_scanning_the_inbox()
    {
        var before = await settledScansAsync();
        before.IndexScans.Keys.ShouldContain(StaleIndex, "ServerlessWithOutbox provisions the stale index");

        var page = await theSource.LoadRecoverableIncomingAsync(DateTimeOffset.UtcNow, [], 100, CancellationToken.None);
        var count = await theSource.CountRecoverableIncomingAsync(DateTimeOffset.UtcNow, [], CancellationToken.None);

        var after = await settledScansAsync();

        page.Count.ShouldBe(100);
        count.ShouldBe(2000);

        (after.SeqScans - before.SeqScans).ShouldBe(0L,
            "the recovery read or its count scanned the whole inbox, retained Handled rows and all");

        (after.IndexScans[StaleIndex] - before.IndexScans[StaleIndex]).ShouldBeGreaterThan(0L,
            "the stale owned rows were not read through the stale index");
        (after.IndexScans[RecoverIndex] - before.IndexScans[RecoverIndex]).ShouldBeGreaterThan(0L,
            "the unowned rows were not read through the recover index");
    }
}

/// <summary>
/// GH-6894. The stale index goes through Weasel's normal migrations: created with the table or added to an existing one
/// (concurrently, so writes to the inbox go on), and read back from <c>pg_get_indexdef</c> without drift. When it is not
/// provisioned it is ignored rather than dropped, so a Balanced process sharing a schema with ServerlessWithOutbox ones
/// does not take it away from them on every start
/// </summary>
public class serverless_inbox_stale_index_migrations_6894 : IAsyncLifetime
{
    private NpgsqlConnection theConnection = null!;

    public async ValueTask InitializeAsync()
    {
        theConnection = new NpgsqlConnection(Servers.PostgresConnectionString);
        await theConnection.OpenAsync();
    }

    public async ValueTask DisposeAsync()
    {
        await theConnection.DisposeAsync();
    }

    private static DurabilitySettings serverless => new() { Mode = DurabilityMode.ServerlessWithOutbox };

    private async Task<bool> staleIndexExistsAsync(string schemaName)
    {
        var count = (long)(await theConnection.CreateCommand(
                "select count(*) from pg_indexes where schemaname = :schema and indexname = 'idx_wolverine_incoming_envelopes_stale'")
            .With("schema", schemaName)
            .ExecuteScalarAsync())!;

        return count == 1;
    }

    [Fact]
    public void only_provisioned_by_default_under_serverless_with_outbox()
    {
        new IncomingEnvelopeTable(serverless, "x").Indexes.ShouldContain(x => x.Name.EndsWith("_stale"));
        new IncomingEnvelopeTable(new DurabilitySettings(), "x").Indexes.ShouldNotContain(x => x.Name.EndsWith("_stale"));
        new IncomingEnvelopeTable(new DurabilitySettings { ProvisionInboxStaleTimeIndex = true }, "x").Indexes
            .ShouldContain(x => x.Name.EndsWith("_stale"));
        new IncomingEnvelopeTable(new DurabilitySettings { Mode = DurabilityMode.ServerlessWithOutbox, ProvisionInboxStaleTimeIndex = false }, "x")
            .Indexes.ShouldNotContain(x => x.Name.EndsWith("_stale"));
    }

    [Fact]
    public async Task created_with_the_table_and_stable()
    {
        await theConnection.ResetSchemaAsync("stale_idx_create", ct: TestContext.Current.CancellationToken);

        var table = new IncomingEnvelopeTable(serverless, "stale_idx_create");
        await table.ApplyChangesAsync(theConnection, ct: TestContext.Current.CancellationToken);

        (await staleIndexExistsAsync("stale_idx_create")).ShouldBeTrue();

        var delta = await table.FindDeltaAsync(theConnection, TestContext.Current.CancellationToken);
        delta.Difference.ShouldBe(SchemaPatchDifference.None);
    }

    [Fact]
    public async Task stable_with_inbox_partitioning()
    {
        await theConnection.ResetSchemaAsync("stale_idx_part", ct: TestContext.Current.CancellationToken);

        var durability = serverless;
        durability.EnableInboxPartitioning = true;
        var table = new IncomingEnvelopeTable(durability, "stale_idx_part");
        await table.ApplyChangesAsync(theConnection, ct: TestContext.Current.CancellationToken);

        var delta = await table.FindDeltaAsync(theConnection, TestContext.Current.CancellationToken);
        delta.Difference.ShouldBe(SchemaPatchDifference.None);
    }

    [Fact]
    public async Task added_to_an_existing_inbox_by_the_hosts_migration_and_left_alone_by_a_balanced_one()
    {
        const string schemaName = "stale_idx_upgrade";
        await theConnection.ResetSchemaAsync(schemaName, ct: TestContext.Current.CancellationToken);

        // The inbox as 7.3 left it, with rows in it
        await new IncomingEnvelopeTable(new DurabilitySettings(), schemaName)
            .ApplyChangesAsync(theConnection, ct: TestContext.Current.CancellationToken);
        await theConnection.CreateCommand($"""
             insert into {schemaName}.{DatabaseConstants.IncomingTable} (id, status, owner_id, body, message_type, received_at)
             select gen_random_uuid(), 'Handled', 0, '\x00'::bytea, 'm', 'local://one/' from generate_series(1, 1000)
             """).ExecuteNonQueryAsync(TestContext.Current.CancellationToken);

        // What a ServerlessWithOutbox node writes for it on its first start
        var upgraded = new IncomingEnvelopeTable(serverless, schemaName);
        var delta = await upgraded.FindDeltaAsync(theConnection, TestContext.Current.CancellationToken);
        delta.Difference.ShouldBe(SchemaPatchDifference.Update);

        var writer = new StringWriter();
        delta.WriteUpdate(new PostgresqlMigrator(), writer);
        var ddl = writer.ToString();
        TestContext.Current.TestOutputHelper?.WriteLine(ddl);
        ddl.ShouldContain("CREATE INDEX CONCURRENTLY idx_wolverine_incoming_envelopes_stale");

        // Applied the way AutoCreate and db-apply apply it, through a host
        using (var host = await Host.CreateDefaultBuilder()
                   .UseWolverine(opts =>
                   {
                       opts.Durability.Mode = DurabilityMode.ServerlessWithOutbox;
                       opts.PersistMessagesWithPostgresql(Servers.PostgresConnectionString, schemaName);
                   }).StartAsync(TestContext.Current.CancellationToken))
        {
            await host.GetRuntime().Storage.Admin.MigrateAsync();
            await host.StopAsync(TestContext.Current.CancellationToken);
        }

        (await staleIndexExistsAsync(schemaName)).ShouldBeTrue();
        (await upgraded.FindDeltaAsync(theConnection, TestContext.Current.CancellationToken)).Difference
            .ShouldBe(SchemaPatchDifference.None);

        // A Balanced process of the same application does not provision it, and must not drop it either
        var balanced = new IncomingEnvelopeTable(new DurabilitySettings(), schemaName);
        (await balanced.FindDeltaAsync(theConnection, TestContext.Current.CancellationToken)).Difference
            .ShouldBe(SchemaPatchDifference.None);

        await balanced.ApplyChangesAsync(theConnection, ct: TestContext.Current.CancellationToken);
        (await staleIndexExistsAsync(schemaName)).ShouldBeTrue();
    }
}
