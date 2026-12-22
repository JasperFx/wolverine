using System.Data;
using IntegrationTests;
using JasperFx.Resources;
using Microsoft.Data.SqlClient;
using Microsoft.Extensions.Hosting;
using Shouldly;
using Weasel.Core;
using Wolverine;
using Wolverine.RDBMS;
using Wolverine.Runtime;
using Wolverine.Runtime.Serialization;
using Wolverine.SqlServer;
using Wolverine.Tracking;
using Wolverine.Transports;

namespace SqlServerTests;

/// <summary>
/// GH-6888. The outbox twin of GH-6860. Outbox recovery reads the unowned rows of one destination a page at a time.
/// Written as one <c>select top N ... where owner_id = 0 and destination = @destination</c>, the plan SQL Server
/// compiles while the outbox holds one destination's backlog is a clustered index scan that stops at the first N
/// matches, and that plan is reused for every destination. Recovered rows are deleted once they are sent, so with one
/// destination the scan only passes the rows deleted since the last ghost cleanup; with other destinations' rows, or
/// rows a live node owns, it passes every one of them, page after page. The page now takes its ids from the GH-4316
/// recover index (destination, filtered on owner_id = 0), which covers that inner query, and reads the rows through
/// the primary key. That inner query is hinted to seek: unhinted, this very outbox planned it as the same clustered
/// scan two times in three ("good enough plan found", both plans costing next to nothing).
/// </summary>
[Collection("sqlserver")]
public class outbox_recovery_page_read_uses_the_recover_index_6888 : IAsyncLifetime
{
    private const string SchemaName = "outbox_page_6888";
    private const int RecoverableRows = 20_000;
    private const int AnotherOwner = 7;

    private static readonly Uri TheDestination = new("tcp://localhost:2345/one");
    private static readonly Uri TheOtherDestination = new("tcp://localhost:2345/two");

    private IHost _host = null!;
    private IMessageDatabase theDatabase = null!;

    // Rows the page read of TheDestination must never return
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

        // A backlog that is entirely recoverable at one destination, the state the plan is compiled in when recovery
        // starts. Wide rows, so a scan of the outbox costs thousands of pages
        var rows = newRows();
        for (var i = 0; i < RecoverableRows; i++)
        {
            addRow(rows, Guid.NewGuid(), TransportConstants.AnyNode, TheDestination);
        }

        // In flight on another node at the same destination, and unowned at another destination
        for (var i = 0; i < 5; i++)
        {
            theDecoys.Add(addRow(rows, Guid.NewGuid(), AnotherOwner, TheDestination));
            theDecoys.Add(addRow(rows, Guid.NewGuid(), TransportConstants.AnyNode, TheOtherDestination));
        }

        await using var conn = await openAsync();

        using (var copy = new SqlBulkCopy(conn))
        {
            copy.DestinationTableName = $"{SchemaName}.{DatabaseConstants.OutgoingTable}";
            foreach (DataColumn column in rows.Columns)
            {
                copy.ColumnMappings.Add(column.ColumnName, column.ColumnName);
            }

            await copy.WriteToServerAsync(rows);
        }

        await conn.CreateCommand(
                $"update statistics {SchemaName}.{DatabaseConstants.OutgoingTable} with fullscan")
            .ExecuteNonQueryAsync(CancellationToken.None);

        // A plan cached by an earlier run is reused as it was compiled then, whatever this run's data looks like. Evict
        // this schema's plans only (never the whole server's cache: other suites share it), so the page read is
        // compiled here, against an outbox that is entirely recoverable, as it is when recovery starts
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

    private static DataTable newRows()
    {
        var table = new DataTable();
        table.Columns.Add(DatabaseConstants.Id, typeof(Guid));
        table.Columns.Add(DatabaseConstants.OwnerId, typeof(int));
        table.Columns.Add(DatabaseConstants.Destination, typeof(string));
        table.Columns.Add(DatabaseConstants.Body, typeof(byte[]));
        table.Columns.Add(DatabaseConstants.Attempts, typeof(int));
        table.Columns.Add(DatabaseConstants.MessageType, typeof(string));
        return table;
    }

    private static Guid addRow(DataTable table, Guid id, int owner, Uri destination)
    {
        var envelope = new Envelope
        {
            Id = id,
            Destination = destination,
            MessageType = "test",
            ContentType = "application/json",
            Data = new byte[500]
        };

        table.Rows.Add(id, owner, destination.ToString(), EnvelopeSerializer.Serialize(envelope), 0, "test");
        return id;
    }

    // Seeks and scans per index on the outbox table, as in recovery_page_read_uses_the_recover_index_6860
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
            .With("table", $"{SchemaName}.{DatabaseConstants.OutgoingTable}")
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
            .With("table", $"{SchemaName}.{DatabaseConstants.OutgoingTable}")
            .ExecuteScalarAsync(CancellationToken.None);

        return (string)raw!;
    }

    [Fact]
    public async Task a_page_seeks_the_recover_index_instead_of_scanning_the_outbox()
    {
        var clusteredIndex = await clusteredIndexNameAsync();
        var recoverIndex = $"idx_{DatabaseConstants.OutgoingTable}_recover";

        var before = await indexAccessAsync();
        before.Keys.ShouldContain(recoverIndex, "the GH-4316 recover index has to exist for any of this to mean anything");

        // Nothing but the page read touches the outbox between the two snapshots: the durability agent is off
        var page = await theDatabase.Outbox.LoadOutgoingAsync(TheDestination);

        var after = await indexAccessAsync();

        page.Count.ShouldBe(100);

        (after[recoverIndex].Seeks - before[recoverIndex].Seeks).ShouldBe(1L,
            $"the page read did not seek {recoverIndex}");

        (after[clusteredIndex].Scans - before[clusteredIndex].Scans).ShouldBe(0L,
            "the page read scanned the outbox, so every page passes every row of every other destination and owner");
    }

    [Fact]
    public async Task a_page_holds_only_the_unowned_rows_of_that_destination()
    {
        var page = await theDatabase.Outbox.LoadOutgoingAsync(TheDestination);

        page.Count.ShouldBe(100);
        page.ShouldAllBe(x => x.OwnerId == TransportConstants.AnyNode && x.Destination == TheDestination);
        page.Select(x => x.Id).Intersect(theDecoys).ShouldBeEmpty();
        page.Select(x => x.Id).Distinct().Count().ShouldBe(100);

        // A page larger than what is left takes all of it and nothing else
        var everything = await theDatabase.Outbox.LoadOutgoingAsync(TheOtherDestination);
        everything.Count.ShouldBe(5);
        everything.ShouldAllBe(x => x.Destination == TheOtherDestination);
    }

    [Fact]
    public async Task an_outbox_without_the_recover_index_is_still_recovered()
    {
        // A schema the migrations never reached. The page read is hinted to seek the recover index, which cannot be
        // planned without it, so the store reads its pages without the hint instead
        await using (var conn = await openAsync())
        {
            await conn.CreateCommand(
                    $"drop index idx_{DatabaseConstants.OutgoingTable}_recover on {SchemaName}.{DatabaseConstants.OutgoingTable}")
                .ExecuteNonQueryAsync(CancellationToken.None);
        }

        var page = await theDatabase.Outbox.LoadOutgoingAsync(TheDestination);
        page.Count.ShouldBe(100);
        page.ShouldAllBe(x => x.OwnerId == TransportConstants.AnyNode && x.Destination == TheDestination);
        page.Select(x => x.Id).Intersect(theDecoys).ShouldBeEmpty();

        var everything = await theDatabase.Outbox.LoadOutgoingAsync(TheOtherDestination);
        everything.Count.ShouldBe(5);
        everything.ShouldAllBe(x => x.Destination == TheOtherDestination);
    }
}
