using IntegrationTests;
using JasperFx.Resources;
using Microsoft.Data.SqlClient;
using Microsoft.Extensions.DependencyInjection;
using Microsoft.Extensions.Hosting;
using Shouldly;
using Weasel.Core;
using Wolverine;
using Wolverine.RDBMS;
using Wolverine.Runtime;
using Wolverine.SqlServer;
using Wolverine.Tracking;

namespace SqlServerTests;

/// <summary>
/// GH-6860. Inbox recovery reads the recoverable rows of a listener a page at a time. Written as one
/// <c>select top (@limit) ... where owner_id = 0 and status = 'Incoming' and received_at = @address</c>, the plan
/// SQL Server compiles while the whole backlog is recoverable is a clustered index scan that stops at the first
/// @limit matches, not the GH-4316 filtered recover index. Every page claims the rows nearest the front of the key
/// order, so every later page scans past every row recovery has already taken: on the recovery bench a page near the
/// end of a 100k drain read the whole inbox (7,703 pages) to return 100 rows. The page now takes its ids from the
/// recover index, which covers that inner query, and reads the rows through the primary key.
/// </summary>
[Collection("sqlserver")]
public class recovery_page_read_uses_the_recover_index_6860 : IAsyncLifetime
{
    private const string SchemaName = "recovery_page_6860";
    private const int RecoverableRows = 20_000;
    private const int AnotherOwner = 7;

    private static readonly Uri TheAddress = new("local://one");
    private static readonly Uri TheOtherAddress = new("local://two");

    private IHost _host = null!;
    private IMessageDatabase theDatabase = null!;

    // Rows at the same address the page read must never return
    private readonly List<Guid> theDecoys = [];

    public async ValueTask InitializeAsync()
    {
        _host = await Host.CreateDefaultBuilder()
            .UseWolverine(opts =>
            {
                opts.Durability.Mode = DurabilityMode.Balanced;
                opts.Durability.DurabilityAgentEnabled = false;

                opts.PersistMessagesWithSqlServer(Servers.SqlServerConnectionString, SchemaName);
                opts.Services.AddResourceSetupOnStartup(StartupAction.ResetState);
            }).StartAsync();

        theDatabase = (IMessageDatabase)_host.GetRuntime().Storage;

        await using var conn = await openAsync();

        // A backlog that is entirely recoverable, the state the plan is compiled in when recovery starts. Wide rows,
        // so a scan of the inbox costs thousands of pages. An empty body reads back as a placeholder envelope
        await conn.CreateCommand(
                $"""
                 with n as (select top (@rows) row_number() over (order by (select null)) as i
                            from sys.all_objects a cross join sys.all_objects b)
                 insert into {SchemaName}.{DatabaseConstants.IncomingTable}
                     (id, status, owner_id, body, message_type, received_at, group_id)
                 select newid(), 'Incoming', 0, 0x, replicate('m', 250), @uri, replicate('g', 500)
                 from n
                 """)
            .With("rows", RecoverableRows)
            .With("uri", TheAddress.ToString())
            .ExecuteNonQueryAsync(CancellationToken.None);

        // In flight on another node, and already handled, at the same address
        for (var i = 0; i < 5; i++)
        {
            theDecoys.Add(await insertAsync(conn, "Incoming", AnotherOwner, TheAddress));
            theDecoys.Add(await insertAsync(conn, "Handled", 0, TheAddress));
        }

        // Recoverable, but at another listener
        for (var i = 0; i < 5; i++)
        {
            theDecoys.Add(await insertAsync(conn, "Incoming", 0, TheOtherAddress));
        }

        await conn.CreateCommand(
                $"update statistics {SchemaName}.{DatabaseConstants.IncomingTable} with fullscan")
            .ExecuteNonQueryAsync(CancellationToken.None);

        // A plan cached by an earlier run is reused as it was compiled then, whatever this run's data looks like. Evict
        // this schema's plans only (never the whole server's cache: other suites share it), so the page read is
        // compiled here, against a backlog that is entirely recoverable, as it is when recovery starts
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

    private static async Task<Guid> insertAsync(SqlConnection conn, string status, int owner, Uri address)
    {
        var id = Guid.NewGuid();
        await conn.CreateCommand(
                $"insert into {SchemaName}.{DatabaseConstants.IncomingTable} (id, status, owner_id, body, message_type, received_at) values (@id, @status, @owner, 0x, 'test', @uri)")
            .With("id", id)
            .With("status", status)
            .With("owner", owner)
            .With("uri", address.ToString())
            .ExecuteNonQueryAsync(CancellationToken.None);

        return id;
    }

    // Seeks and scans per index on the inbox table, as in release_incoming_uses_the_owner_index_4739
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
    public async Task a_page_seeks_the_recover_index_instead_of_scanning_the_inbox()
    {
        var clusteredIndex = await clusteredIndexNameAsync();
        var recoverIndex = $"idx_{DatabaseConstants.IncomingTable}_recover";

        var before = await indexAccessAsync();
        before.Keys.ShouldContain(recoverIndex, "the GH-4316 recover index has to exist for any of this to mean anything");

        // Nothing but the page read touches the inbox between the two snapshots: the durability agent is off
        var page = await theDatabase.LoadPageOfGloballyOwnedIncomingAsync(TheAddress, 100);

        var after = await indexAccessAsync();

        page.Count.ShouldBe(100);

        (after[recoverIndex].Seeks - before[recoverIndex].Seeks).ShouldBe(1L,
            $"the page read did not seek {recoverIndex}");

        (after[clusteredIndex].Scans - before[clusteredIndex].Scans).ShouldBe(0L,
            "the page read scanned the inbox, so every page costs more as recovery takes the rows at the front of the key order");
    }

    [Fact]
    public async Task a_page_holds_only_the_rows_recoverable_at_that_listener()
    {
        var page = await theDatabase.LoadPageOfGloballyOwnedIncomingAsync(TheAddress, 100);

        page.Count.ShouldBe(100);
        page.ShouldAllBe(x => x.OwnerId == 0 && x.Status == EnvelopeStatus.Incoming && x.Destination == TheAddress);
        page.Select(x => x.Id).Intersect(theDecoys).ShouldBeEmpty();
        page.Select(x => x.Id).Distinct().Count().ShouldBe(100);

        // A page larger than what is left takes all of it and nothing else
        var everything = await theDatabase.LoadPageOfGloballyOwnedIncomingAsync(TheOtherAddress, 100);
        everything.Count.ShouldBe(5);
        everything.ShouldAllBe(x => x.Destination == TheOtherAddress);
    }
}
