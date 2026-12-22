using IntegrationTests;
using JasperFx.Resources;
using Microsoft.Data.SqlClient;
using Microsoft.Extensions.DependencyInjection;
using Microsoft.Extensions.Hosting;
using Shouldly;
using Weasel.Core;
using Weasel.SqlServer;
using Wolverine;
using Wolverine.Persistence.Durability;
using Wolverine.RDBMS;
using Wolverine.Runtime;
using Wolverine.SqlServer;
using Wolverine.SqlServer.Schema;
using Wolverine.Tracking;

namespace SqlServerTests;

/// <summary>
/// GH-6894. A ServerlessWithOutbox durability pass recovers the Incoming rows owned by any node and the ones a node
/// claimed whose stale clock has run out: <c>status = 'Incoming' and (owner_id = 0 or timestamp &lt;= cutoff)</c>. No
/// index served the OR, so every page read, and the count the pass runs after each full page, was a clustered index
/// scan of an inbox dominated by retained Handled rows (modelled at 4,121 reads per page and 7,700 per count for 10k
/// recoverable rows behind 100k Handled ones). The ids now come from two index-only branches, the unowned rows from
/// the GH-4316 recover index and the stale owned rows from the new stale index, and the rows through the primary key.
/// </summary>
[Collection("sqlserver")]
public class serverless_inbox_recovery_reads_through_indexes_6894 : IAsyncLifetime
{
    private const string SchemaName = "serverless_recovery_6894";
    private const string StaleIndex = "idx_wolverine_incoming_envelopes_stale";
    private const string RecoverIndex = "idx_wolverine_incoming_envelopes_recover";

    private IHost _host = null!;
    private IDurabilityPassInboxSource theSource = null!;

    public async ValueTask InitializeAsync()
    {
        _host = await Host.CreateDefaultBuilder()
            .UseWolverine(opts =>
            {
                opts.Durability.Mode = DurabilityMode.ServerlessWithOutbox;
                opts.PersistMessagesWithSqlServer(Servers.SqlServerConnectionString, SchemaName);
                opts.Services.AddResourceSetupOnStartup(StartupAction.ResetState);
            }).StartAsync();

        theSource = (IDurabilityPassInboxSource)_host.GetRuntime().Storage;

        await using var conn = await openAsync();

        // An inbox like a busy one: mostly retained Handled rows, wide enough that a scan costs thousands of pages,
        // with unowned rows to recover, owned rows whose stale clock ran out, and rows still in flight. An empty body
        // reads back as a placeholder envelope, so the width is in the other columns
        await conn.CreateCommand(
                $"""
                 with n as (select top (@rows) row_number() over (order by (select null)) as i
                            from sys.all_objects a cross join sys.all_objects b)
                 insert into {SchemaName}.{DatabaseConstants.IncomingTable}
                     (id, status, owner_id, body, message_type, received_at, group_id, keep_until, [timestamp])
                 select newid(),
                        case when i <= 40000 then 'Handled' else 'Incoming' end,
                        case when i <= 40000 then 0 when i % 2 = 0 then 0 else 7 end,
                        0x, replicate('m', 250), 'local://one/', replicate('g', 400),
                        case when i <= 40000 then dateadd(day, 1, sysdatetimeoffset()) end,
                        dateadd(hour, -2, sysdatetimeoffset())
                 from n;

                 insert into {SchemaName}.{DatabaseConstants.IncomingTable} (id, status, owner_id, body, message_type, received_at)
                 select top (50) newid(), 'Incoming', 7, 0x, 'BenchMessage', 'local://one/' from sys.all_objects;

                 update statistics {SchemaName}.{DatabaseConstants.IncomingTable} with fullscan;
                 """)
            .With("rows", 42000)
            .ExecuteNonQueryAsync(CancellationToken.None);

        // A plan cached by an earlier run is reused as it was compiled then, whatever this run's data looks like.
        // Evict this schema's plans only (never the whole server's cache: other suites share it), as GH-6860's test does
        await conn.CreateCommand(
                """
                declare @handle varbinary(64);
                declare plans cursor local fast_forward for
                    select cp.plan_handle from sys.dm_exec_cached_plans cp
                    cross apply sys.dm_exec_sql_text(cp.plan_handle) st
                    where st.text like '%' + @schema + '.%' and st.text not like '%dm_exec_cached_plans%';
                open plans;
                fetch next from plans into @handle;
                while @@fetch_status = 0
                begin
                    dbcc freeproccache(@handle) with no_infomsgs;
                    fetch next from plans into @handle;
                end
                close plans;
                deallocate plans;
                """)
            .With("schema", SchemaName)
            .ExecuteNonQueryAsync(CancellationToken.None);
    }

    public async ValueTask DisposeAsync()
    {
        await _host.StopAsync();
        _host.Dispose();
    }

    private static async Task<SqlConnection> openAsync()
    {
        var conn = new SqlConnection(Servers.SqlServerConnectionString);
        await conn.OpenAsync();
        return conn;
    }

    // Seeks and scans per index on the inbox table, as in recovery_page_read_uses_the_recover_index_6860
    private static async Task<Dictionary<string, (long Seeks, long Scans)>> indexAccessAsync()
    {
        await using var conn = await openAsync();

        var access = new Dictionary<string, (long Seeks, long Scans)>();

        await using var reader = await conn.CreateCommand(
                """
                select i.name, isnull(s.user_seeks, 0), isnull(s.user_scans, 0)
                from sys.indexes i
                left join sys.dm_db_index_usage_stats s
                    on s.object_id = i.object_id and s.index_id = i.index_id and s.database_id = db_id()
                where i.object_id = object_id(@table) and i.name is not null
                """)
            .With("table", $"{SchemaName}.{DatabaseConstants.IncomingTable}")
            .ExecuteReaderAsync(CancellationToken.None);

        while (await reader.ReadAsync(CancellationToken.None))
        {
            access[reader.GetString(0)] = (reader.GetInt64(1), reader.GetInt64(2));
        }

        return access;
    }

    private static async Task<string> clusteredIndexNameAsync()
    {
        await using var conn = await openAsync();

        var raw = await conn.CreateCommand(
                "select name from sys.indexes where object_id = object_id(@table) and index_id = 1")
            .With("table", $"{SchemaName}.{DatabaseConstants.IncomingTable}")
            .ExecuteScalarAsync(CancellationToken.None);

        return (string)raw!;
    }

    [Fact]
    public async Task a_page_and_its_count_read_through_the_indexes_instead_of_scanning_the_inbox()
    {
        var clusteredIndex = await clusteredIndexNameAsync();

        var before = await indexAccessAsync();
        before.Keys.ShouldContain(StaleIndex, "ServerlessWithOutbox provisions the stale index");

        // Nothing but these two statements touches the inbox between the snapshots: no durability agent runs
        // under ServerlessWithOutbox
        var page = await theSource.LoadRecoverableIncomingAsync(DateTimeOffset.UtcNow, [], 100, CancellationToken.None);
        var count = await theSource.CountRecoverableIncomingAsync(DateTimeOffset.UtcNow, [], CancellationToken.None);

        var after = await indexAccessAsync();

        page.Count.ShouldBe(100);
        count.ShouldBe(2000);

        (after[clusteredIndex].Scans - before[clusteredIndex].Scans).ShouldBe(0L,
            "the recovery read or its count scanned the whole inbox, retained Handled rows and all");

        var staleUses = after[StaleIndex].Seeks + after[StaleIndex].Scans - before[StaleIndex].Seeks - before[StaleIndex].Scans;
        staleUses.ShouldBeGreaterThan(0L, "the stale owned rows were not read through the stale index");

        var recoverUses = after[RecoverIndex].Seeks + after[RecoverIndex].Scans - before[RecoverIndex].Seeks - before[RecoverIndex].Scans;
        recoverUses.ShouldBeGreaterThan(0L, "the unowned rows were not read through the recover index");
    }
}

/// <summary>
/// GH-6894. The stale index goes through Weasel's normal migrations: created with the table or added to an existing
/// one, and its filter read back from <c>sys.indexes</c> (as <c>([status]='Incoming' AND [owner_id]&lt;&gt;(0))</c>)
/// without drift. When it is not provisioned it is ignored rather than dropped, so a Balanced process sharing a schema
/// with ServerlessWithOutbox ones does not take it away from them on every start
/// </summary>
[Collection("sqlserver")]
public class serverless_inbox_stale_index_migrations_6894 : IAsyncLifetime
{
    private SqlConnection theConnection = null!;

    public async ValueTask InitializeAsync()
    {
        theConnection = new SqlConnection(Servers.SqlServerConnectionString);
        await theConnection.OpenAsync();
    }

    public async ValueTask DisposeAsync()
    {
        await theConnection.DisposeAsync();
    }

    private static DurabilitySettings serverless => new() { Mode = DurabilityMode.ServerlessWithOutbox };

    private async Task<bool> staleIndexExistsAsync(string schemaName)
    {
        var count = (int)(await theConnection.CreateCommand(
                "select count(*) from sys.indexes where object_id = object_id(@table) and name = 'idx_wolverine_incoming_envelopes_stale'")
            .With("table", $"{schemaName}.{DatabaseConstants.IncomingTable}")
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
    public async Task added_to_an_existing_inbox_by_the_hosts_migration_and_left_alone_by_a_balanced_one()
    {
        const string schemaName = "stale_idx_upgrade";
        await theConnection.ResetSchemaAsync(schemaName, ct: TestContext.Current.CancellationToken);

        // The inbox as 7.3 left it, with rows in it
        await new IncomingEnvelopeTable(new DurabilitySettings(), schemaName)
            .ApplyChangesAsync(theConnection, ct: TestContext.Current.CancellationToken);
        await theConnection.CreateCommand($"""
             insert into {schemaName}.{DatabaseConstants.IncomingTable} (id, status, owner_id, body, message_type, received_at)
             select top (1000) newid(), 'Handled', 0, 0x00, 'm', 'local://one/' from sys.all_objects
             """).ExecuteNonQueryAsync(TestContext.Current.CancellationToken);

        // What a ServerlessWithOutbox node writes for it on its first start
        var upgraded = new IncomingEnvelopeTable(serverless, schemaName);
        var delta = await upgraded.FindDeltaAsync(theConnection, TestContext.Current.CancellationToken);
        delta.Difference.ShouldBe(SchemaPatchDifference.Update);

        var writer = new StringWriter();
        delta.WriteUpdate(new SqlServerMigrator(), writer);
        var ddl = writer.ToString();
        TestContext.Current.TestOutputHelper?.WriteLine(ddl);
        ddl.ShouldContain("idx_wolverine_incoming_envelopes_stale");

        // Applied the way AutoCreate and db-apply apply it, through a host
        using (var host = await Host.CreateDefaultBuilder()
                   .UseWolverine(opts =>
                   {
                       opts.Durability.Mode = DurabilityMode.ServerlessWithOutbox;
                       opts.PersistMessagesWithSqlServer(Servers.SqlServerConnectionString, schemaName);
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
