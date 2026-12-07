using System.Data.Common;
using IntegrationTests;
using Marten;
using Microsoft.Data.SqlClient;
using Microsoft.Data.Sqlite;
using MySqlConnector;
using Npgsql;
using Oracle.ManagedDataAccess.Client;
using Weasel.MySql;
using Weasel.Oracle;
using Weasel.Postgresql;
using Weasel.SqlServer;
using Wolverine;
using Wolverine.Marten;
using Wolverine.MySql;
using Wolverine.Oracle;
using Wolverine.Postgresql;
using Wolverine.Sqlite;
using Wolverine.SqlServer;

namespace MessageStoreUpgrade;

/// <summary>
/// GH-6209. One relational message store under test: how the 6.x seeder and a 7.0 host reach it, how to read its
/// catalog, and the store-specific SQL the upgrade tests need
/// </summary>
public abstract class UpgradeStore
{
    public const string Inbox = "wolverine_incoming_envelopes";
    public const string Outbox = "wolverine_outgoing_envelopes";
    public const string DeadLetters = "wolverine_dead_letters";
    public const string Nodes = "wolverine_nodes";
    public const string NativeScheduled = "wolverine_native_scheduled";
    public const string GroupIdIndex = "idx_wolverine_incoming_envelopes_group_id";

    /// <summary>The store argument of the 6.x seeder</summary>
    public abstract string Name { get; }

    public abstract string ConnectionString { get; }

    public abstract string Schema { get; }

    /// <summary>Oracle has no wolverine_native_scheduled table in 7.0</summary>
    public virtual bool ProvisionsNativeScheduledTable => true;

    /// <summary>Whether building the group_id index ahead of the upgrade means anything on this store</summary>
    public virtual bool CanBuildGroupIdIndexAhead => true;

    /// <summary>Drop everything the previous test left, so each one starts from an empty store</summary>
    public abstract Task ResetAsync();

    /// <summary>The 7.0 message persistence for this store</summary>
    public abstract void ConfigurePersistence(WolverineOptions opts);

    public abstract DbConnection OpenConnection();

    /// <summary>The table name as SQL against this store</summary>
    public abstract string Qualified(string table);

    public abstract Task<SchemaSnapshot> SnapshotAsync();

    /// <summary>
    /// Fill the 6.x inbox with <paramref name="rows"/> rows, one in ten of them Scheduled and the rest Handled, as a
    /// busy inbox that keeps its handled history looks
    /// </summary>
    public abstract string BulkInsertSql(int rows);

    /// <summary>Insert one Incoming row, owned by a node that does not exist so nothing picks it up</summary>
    public abstract string SingleInsertSql();

    /// <summary>
    /// What the migration guide tells a user to run ahead of the first 7.0 node to create the group_id column and its
    /// index without blocking writes, statement by statement
    /// </summary>
    public abstract string[] PreCreateGroupIdIndexSql();

    public async Task ExecuteAsync(string sql, int timeoutSeconds = 600)
    {
        await using var conn = OpenConnection();
        await conn.OpenAsync();
        await using var cmd = conn.CreateCommand();
        cmd.CommandText = sql;
        cmd.CommandTimeout = timeoutSeconds;
        await cmd.ExecuteNonQueryAsync();
    }

    public async Task<long> CountAsync(string table, string? where = null)
    {
        await using var conn = OpenConnection();
        await conn.OpenAsync();
        await using var cmd = conn.CreateCommand();
        cmd.CommandText = $"select count(*) from {Qualified(table)}" + (where == null ? "" : $" where {where}");
        return Convert.ToInt64(await cmd.ExecuteScalarAsync());
    }

    protected async Task<List<object?[]>> queryAsync(string sql)
    {
        await using var conn = OpenConnection();
        await conn.OpenAsync();
        await using var cmd = conn.CreateCommand();
        cmd.CommandText = sql;
        await using var reader = await cmd.ExecuteReaderAsync();
        var rows = new List<object?[]>();
        while (await reader.ReadAsync())
        {
            var row = new object?[reader.FieldCount];
            for (var i = 0; i < reader.FieldCount; i++)
            {
                row[i] = await reader.IsDBNullAsync(i) ? null : reader.GetValue(i);
            }

            rows.Add(row);
        }

        return rows;
    }

    protected static string text(object? value) => value?.ToString()?.Trim() ?? "";

    /// <summary>Only Wolverine's own tables, never Marten's or anything else sharing the schema</summary>
    protected static bool isWolverineTable(string table) => table.StartsWith("wolverine_", StringComparison.OrdinalIgnoreCase);

    protected async Task countRowsAsync(SchemaSnapshot snapshot)
    {
        foreach (var table in snapshot.Tables.Values)
        {
            table.Rows = await CountAsync(table.Name);
        }
    }

    public override string ToString() => Name;
}

public class PostgresqlUpgradeStore : UpgradeStore
{
    public override string Name => "postgresql";
    public override string ConnectionString => Servers.PostgresConnectionString;
    public override string Schema => "wolverine6_upgrade";

    public override async Task ResetAsync()
    {
        await using var conn = new NpgsqlConnection(ConnectionString);
        await conn.OpenAsync();
        await conn.DropSchemaAsync(Schema);
    }

    public override void ConfigurePersistence(WolverineOptions opts)
    {
        opts.PersistMessagesWithPostgresql(ConnectionString, Schema);
    }

    public override DbConnection OpenConnection() => new NpgsqlConnection(ConnectionString);

    public override string Qualified(string table) => $"{Schema}.{table}";

    public override async Task<SchemaSnapshot> SnapshotAsync()
    {
        var snapshot = new SchemaSnapshot();

        foreach (var row in await queryAsync(
                     $"select table_name, column_name, data_type from information_schema.columns where table_schema = '{Schema}' order by table_name, ordinal_position"))
        {
            if (!isWolverineTable(text(row[0]))) continue;
            snapshot.For(text(row[0])).Columns[text(row[1])] = text(row[2]);
        }

        // A partitioned inbox's partitions are tables too; only the parents are Wolverine's model
        foreach (var row in await queryAsync(
                     $"select tablename, indexname, indexdef from pg_indexes where schemaname = '{Schema}'"))
        {
            if (!snapshot.Tables.ContainsKey(text(row[0]))) continue;
            snapshot.For(text(row[0])).Indexes[text(row[1])] = text(row[2]);
        }

        foreach (var row in await queryAsync(
                     $"select tc.table_name, kcu.column_name from information_schema.table_constraints tc " +
                     $"join information_schema.key_column_usage kcu on tc.constraint_name = kcu.constraint_name and tc.table_schema = kcu.table_schema " +
                     $"where tc.table_schema = '{Schema}' and tc.constraint_type = 'PRIMARY KEY' order by tc.table_name, kcu.ordinal_position"))
        {
            if (!snapshot.Tables.ContainsKey(text(row[0]))) continue;
            snapshot.For(text(row[0])).PrimaryKey.Add(text(row[1]));
        }

        await countRowsAsync(snapshot);
        return snapshot;
    }

    /// <summary>The inbox's storage file; a different one means PostgreSQL rewrote or rebuilt the table</summary>
    public async Task<long> InboxFileNodeAsync()
    {
        var rows = await queryAsync(
            $"select c.relfilenode from pg_class c join pg_namespace n on n.oid = c.relnamespace where n.nspname = '{Schema}' and c.relname = '{Inbox}'");
        return Convert.ToInt64(rows.Single()[0]);
    }

    public async Task<bool> InboxIsPartitionedAsync()
    {
        var rows = await queryAsync(
            $"select c.relkind from pg_class c join pg_namespace n on n.oid = c.relnamespace where n.nspname = '{Schema}' and c.relname = '{Inbox}'");
        return text(rows.Single()[0]) == "p";
    }

    public override string BulkInsertSql(int rows) =>
        $"insert into {Qualified(Inbox)} (id, status, owner_id, execution_time, body, message_type, received_at, keep_until) " +
        $"select gen_random_uuid(), case when g % 10 = 0 then 'Scheduled' else 'Handled' end, 0, " +
        $"case when g % 10 = 0 then now() + interval '30 days' else null end, '\\x00'::bytea, " +
        $"'MessageStoreUpgrade.UpgradeReminder', 'local://upgrade/', now() + interval '30 days' from generate_series(1, {rows}) g";

    public override string SingleInsertSql() =>
        $"insert into {Qualified(Inbox)} (id, status, owner_id, body, message_type, received_at) " +
        "values (gen_random_uuid(), 'Incoming', 999999, '\\x00'::bytea, 'MessageStoreUpgrade.UpgradeReminder', 'local://upgrade/')";

    public override string[] PreCreateGroupIdIndexSql() =>
    [
        $"alter table {Qualified(Inbox)} add column if not exists group_id varchar",
        $"create index concurrently if not exists {GroupIdIndex} on {Qualified(Inbox)} (group_id) where status = 'Scheduled'"
    ];
}

/// <summary>
/// Marten keeps Wolverine's tables in PostgreSQL, through its own integration (IntegrateWithWolverine)
/// </summary>
public class MartenUpgradeStore : PostgresqlUpgradeStore
{
    public override string Name => "marten";
    public override string Schema => "wolverine6_marten_upgrade";

    public override void ConfigurePersistence(WolverineOptions opts)
    {
        opts.Services.AddMarten(m =>
            {
                m.Connection(ConnectionString);
                m.DatabaseSchemaName = Schema;
            })
            .IntegrateWithWolverine(x => x.MessageStorageSchemaName = Schema);
    }
}

public class SqlServerUpgradeStore : UpgradeStore
{
    public override string Name => "sqlserver";
    public override string ConnectionString => Servers.SqlServerConnectionString;
    public override string Schema => "wolverine6_upgrade";

    public override async Task ResetAsync()
    {
        await using var conn = new SqlConnection(ConnectionString);
        await conn.OpenAsync();
        await conn.DropSchemaAsync(Schema);
    }

    public override void ConfigurePersistence(WolverineOptions opts)
    {
        opts.PersistMessagesWithSqlServer(ConnectionString, Schema);
    }

    public override DbConnection OpenConnection() => new SqlConnection(ConnectionString);

    public override string Qualified(string table) => $"[{Schema}].[{table}]";

    public override async Task<SchemaSnapshot> SnapshotAsync()
    {
        var snapshot = new SchemaSnapshot();

        foreach (var row in await queryAsync(
                     $"select TABLE_NAME, COLUMN_NAME, DATA_TYPE + coalesce('(' + cast(CHARACTER_MAXIMUM_LENGTH as varchar(20)) + ')', '') " +
                     $"from INFORMATION_SCHEMA.COLUMNS where TABLE_SCHEMA = '{Schema}' order by TABLE_NAME, ORDINAL_POSITION"))
        {
            if (!isWolverineTable(text(row[0]))) continue;
            snapshot.For(text(row[0])).Columns[text(row[1])] = text(row[2]);
        }

        foreach (var row in await queryAsync(
                     // The catalog views mix collations, so the definition is put together here rather than in SQL
                     $"select t.name, i.name, i.type_desc, string_agg(c.name, ',') within group (order by ic.key_ordinal), i.filter_definition " +
                     $"from sys.indexes i join sys.tables t on t.object_id = i.object_id join sys.schemas s on s.schema_id = t.schema_id " +
                     $"join sys.index_columns ic on ic.object_id = i.object_id and ic.index_id = i.index_id " +
                     $"join sys.columns c on c.object_id = ic.object_id and c.column_id = ic.column_id " +
                     $"where s.name = '{Schema}' and i.name is not null " +
                     $"group by t.name, i.name, i.type_desc, i.filter_definition"))
        {
            if (!snapshot.Tables.ContainsKey(text(row[0]))) continue;
            var filter = row[4] == null ? "" : $" where {text(row[4])}";
            snapshot.For(text(row[0])).Indexes[text(row[1])] = $"{text(row[2])} ({text(row[3])}){filter}";
        }

        foreach (var row in await queryAsync(
                     $"select tc.TABLE_NAME, kcu.COLUMN_NAME from INFORMATION_SCHEMA.TABLE_CONSTRAINTS tc " +
                     $"join INFORMATION_SCHEMA.KEY_COLUMN_USAGE kcu on tc.CONSTRAINT_NAME = kcu.CONSTRAINT_NAME and tc.TABLE_SCHEMA = kcu.TABLE_SCHEMA " +
                     $"where tc.TABLE_SCHEMA = '{Schema}' and tc.CONSTRAINT_TYPE = 'PRIMARY KEY' order by tc.TABLE_NAME, kcu.ORDINAL_POSITION"))
        {
            if (!snapshot.Tables.ContainsKey(text(row[0]))) continue;
            snapshot.For(text(row[0])).PrimaryKey.Add(text(row[1]));
        }

        await countRowsAsync(snapshot);
        return snapshot;
    }

    public override string BulkInsertSql(int rows) =>
        $"with n as (select top ({rows}) row_number() over (order by (select null)) as g from sys.all_objects a cross join sys.all_objects b cross join sys.all_objects c) " +
        $"insert into {Qualified(Inbox)} (id, status, owner_id, execution_time, body, message_type, received_at, keep_until) " +
        $"select newid(), case when g % 10 = 0 then 'Scheduled' else 'Handled' end, 0, " +
        $"case when g % 10 = 0 then dateadd(day, 30, sysdatetimeoffset()) else null end, 0x00, " +
        $"'MessageStoreUpgrade.UpgradeReminder', 'local://upgrade/', dateadd(day, 30, sysdatetimeoffset()) from n";

    public override string SingleInsertSql() =>
        $"insert into {Qualified(Inbox)} (id, status, owner_id, body, message_type, received_at) " +
        "values (newid(), 'Incoming', 999999, 0x00, 'MessageStoreUpgrade.UpgradeReminder', 'local://upgrade/')";

    // ONLINE = ON needs Enterprise or Developer edition (and Azure SQL); on Standard leave the option off
    public override string[] PreCreateGroupIdIndexSql() =>
    [
        $"if col_length('{Schema}.{Inbox}', 'group_id') is null alter table {Qualified(Inbox)} add group_id varchar(500) null",
        $"create index {GroupIdIndex} on {Qualified(Inbox)} (group_id) where [status]='Scheduled' with (online = on)"
    ];
}

public class MySqlUpgradeStore : UpgradeStore
{
    public override string Name => "mysql";
    public override string ConnectionString => Servers.MySqlConnectionString;

    // In MySQL a schema is a database
    public override string Schema => "wolverine6_upgrade";

    public override async Task ResetAsync()
    {
        await using var conn = new MySqlConnection(ConnectionString);
        await conn.OpenAsync();
        await conn.DropSchemaAsync(Schema);
    }

    public override void ConfigurePersistence(WolverineOptions opts)
    {
        opts.PersistMessagesWithMySql(ConnectionString, Schema);
    }

    public override DbConnection OpenConnection() => new MySqlConnection(ConnectionString);

    public override string Qualified(string table) => $"`{Schema}`.`{table}`";

    public override async Task<SchemaSnapshot> SnapshotAsync()
    {
        var snapshot = new SchemaSnapshot();

        foreach (var row in await queryAsync(
                     $"select table_name, column_name, column_type from information_schema.columns where table_schema = '{Schema}' order by table_name, ordinal_position"))
        {
            if (!isWolverineTable(text(row[0]))) continue;
            snapshot.For(text(row[0])).Columns[text(row[1])] = text(row[2]);
        }

        foreach (var row in await queryAsync(
                     $"select table_name, index_name, concat(case when max(non_unique) = 0 then 'unique ' else '' end, group_concat(column_name order by seq_in_index)) " +
                     $"from information_schema.statistics where table_schema = '{Schema}' group by table_name, index_name"))
        {
            if (!snapshot.Tables.ContainsKey(text(row[0]))) continue;
            snapshot.For(text(row[0])).Indexes[text(row[1])] = text(row[2]);
        }

        foreach (var row in await queryAsync(
                     $"select table_name, column_name from information_schema.statistics where table_schema = '{Schema}' and index_name = 'PRIMARY' order by table_name, seq_in_index"))
        {
            if (!snapshot.Tables.ContainsKey(text(row[0]))) continue;
            snapshot.For(text(row[0])).PrimaryKey.Add(text(row[1]));
        }

        await countRowsAsync(snapshot);
        return snapshot;
    }

    public override string BulkInsertSql(int rows) =>
        // The digits cross join reaches a million rows without leaning on cte_max_recursion_depth
        $"insert into {Qualified(Inbox)} (id, status, owner_id, execution_time, body, message_type, received_at, keep_until) " +
        $"select uuid(), case when g % 10 = 0 then 'Scheduled' else 'Handled' end, 0, " +
        $"case when g % 10 = 0 then date_add(utc_timestamp(6), interval 30 day) else null end, x'00', " +
        $"'MessageStoreUpgrade.UpgradeReminder', 'local://upgrade/', date_add(utc_timestamp(6), interval 30 day) " +
        $"from (select a.d + b.d * 10 + c.d * 100 + d.d * 1000 + e.d * 10000 + f.d * 100000 + 1 as g " +
        $"from (select 0 d union all select 1 union all select 2 union all select 3 union all select 4 union all select 5 union all select 6 union all select 7 union all select 8 union all select 9) a " +
        $"cross join (select 0 d union all select 1 union all select 2 union all select 3 union all select 4 union all select 5 union all select 6 union all select 7 union all select 8 union all select 9) b " +
        $"cross join (select 0 d union all select 1 union all select 2 union all select 3 union all select 4 union all select 5 union all select 6 union all select 7 union all select 8 union all select 9) c " +
        $"cross join (select 0 d union all select 1 union all select 2 union all select 3 union all select 4 union all select 5 union all select 6 union all select 7 union all select 8 union all select 9) d " +
        $"cross join (select 0 d union all select 1 union all select 2 union all select 3 union all select 4 union all select 5 union all select 6 union all select 7 union all select 8 union all select 9) e " +
        $"cross join (select 0 d union all select 1 union all select 2 union all select 3 union all select 4 union all select 5 union all select 6 union all select 7 union all select 8 union all select 9) f) n " +
        $"where g <= {rows}";

    public override string SingleInsertSql() =>
        $"insert into {Qualified(Inbox)} (id, status, owner_id, body, message_type, received_at) " +
        "values (uuid(), 'Incoming', 999999, x'00', 'MessageStoreUpgrade.UpgradeReminder', 'local://upgrade/')";

    // InnoDB adds a nullable column instantly and builds a secondary index in place, without blocking writes
    public override string[] PreCreateGroupIdIndexSql() =>
    [
        $"alter table {Qualified(Inbox)} add column group_id varchar(500) null, algorithm = instant",
        $"create index {GroupIdIndex} on {Qualified(Inbox)} (group_id) algorithm = inplace lock = none"
    ];
}

public class OracleUpgradeStore : UpgradeStore
{
    public override string Name => "oracle";
    public override string ConnectionString => Servers.OracleConnectionString;

    // In Oracle a schema is a user, and the container's init script lets the wolverine user create and drop them
    public override string Schema => "WOLVERINE6_UPGRADE";

    public override bool ProvisionsNativeScheduledTable => false;

    public override async Task ResetAsync()
    {
        await using var conn = new OracleConnection(ConnectionString);
        await conn.OpenAsync();
        await conn.DropSchemaAsync(Schema);
    }

    public override void ConfigurePersistence(WolverineOptions opts)
    {
        opts.PersistMessagesWithOracle(ConnectionString, Schema);
    }

    public override DbConnection OpenConnection() => new OracleConnection(ConnectionString);

    public override string Qualified(string table) => $"{Schema}.{table.ToUpperInvariant()}";

    public override async Task<SchemaSnapshot> SnapshotAsync()
    {
        var snapshot = new SchemaSnapshot();

        foreach (var row in await queryAsync(
                     $"select table_name, column_name, data_type || '(' || data_length || ')' from all_tab_columns where owner = '{Schema}' order by table_name, column_id"))
        {
            if (!isWolverineTable(text(row[0]))) continue;
            snapshot.For(text(row[0]).ToLowerInvariant()).Columns[text(row[1]).ToLowerInvariant()] = text(row[2]);
        }

        // LOB indexes are the database's own, with generated names
        foreach (var row in await queryAsync(
                     $"select i.table_name, i.index_name, listagg(c.column_name, ',') within group (order by c.column_position) " +
                     $"from all_indexes i join all_ind_columns c on c.index_owner = i.owner and c.index_name = i.index_name " +
                     $"where i.owner = '{Schema}' and i.index_type <> 'LOB' group by i.table_name, i.index_name"))
        {
            var table = text(row[0]).ToLowerInvariant();
            if (!snapshot.Tables.ContainsKey(table)) continue;
            snapshot.For(table).Indexes[text(row[1]).ToLowerInvariant()] = text(row[2]).ToLowerInvariant();
        }

        foreach (var row in await queryAsync(
                     $"select c.table_name, cc.column_name from all_constraints c join all_cons_columns cc " +
                     $"on cc.owner = c.owner and cc.constraint_name = c.constraint_name " +
                     $"where c.owner = '{Schema}' and c.constraint_type = 'P' order by c.table_name, cc.position"))
        {
            var table = text(row[0]).ToLowerInvariant();
            if (!snapshot.Tables.ContainsKey(table)) continue;
            snapshot.For(table).PrimaryKey.Add(text(row[1]).ToLowerInvariant());
        }

        await countRowsAsync(snapshot);
        return snapshot;
    }

    public override string BulkInsertSql(int rows) =>
        $"insert into {Qualified(Inbox)} (id, status, owner_id, execution_time, body, message_type, received_at, keep_until) " +
        $"select sys_guid(), case when mod(level, 10) = 0 then 'Scheduled' else 'Handled' end, 0, " +
        $"case when mod(level, 10) = 0 then systimestamp + interval '30' day else null end, hextoraw('00'), " +
        $"'MessageStoreUpgrade.UpgradeReminder', 'local://upgrade/', systimestamp + interval '30' day from dual connect by level <= {rows}";

    public override string SingleInsertSql() =>
        $"insert into {Qualified(Inbox)} (id, status, owner_id, body, message_type, received_at) " +
        "values (sys_guid(), 'Incoming', 999999, hextoraw('00'), 'MessageStoreUpgrade.UpgradeReminder', 'local://upgrade/')";

    // ONLINE needs Enterprise Edition (Oracle Database Free has it); without it leave the keyword off
    public override string[] PreCreateGroupIdIndexSql() =>
    [
        $"alter table {Qualified(Inbox)} add (group_id varchar2(500))",
        $"create index {Schema}.{GroupIdIndex.ToUpperInvariant()} on {Qualified(Inbox)} (group_id) online"
    ];
}

public class SqliteUpgradeStore : UpgradeStore
{
    private readonly string _file = Path.Combine(Path.GetTempPath(), "wolverine6_upgrade.db");

    public override string Name => "sqlite";
    public override string ConnectionString => $"Data Source={_file}";
    public override string Schema => "main";

    public override Task ResetAsync()
    {
        SqliteConnection.ClearAllPools();
        foreach (var suffix in new[] { "", "-wal", "-shm" })
        {
            if (File.Exists(_file + suffix)) File.Delete(_file + suffix);
        }

        return Task.CompletedTask;
    }

    public override void ConfigurePersistence(WolverineOptions opts)
    {
        opts.PersistMessagesWithSqlite(ConnectionString);
    }

    public override DbConnection OpenConnection() => new SqliteConnection(ConnectionString);

    public override string Qualified(string table) => table;

    public override async Task<SchemaSnapshot> SnapshotAsync()
    {
        var snapshot = new SchemaSnapshot();
        var tables = (await queryAsync("select name from sqlite_master where type = 'table'"))
            .Select(x => text(x[0])).Where(isWolverineTable).ToArray();

        foreach (var table in tables)
        {
            var pk = new SortedDictionary<long, string>();
            foreach (var row in await queryAsync($"select name, type, pk from pragma_table_info('{table}')"))
            {
                snapshot.For(table).Columns[text(row[0])] = text(row[1]);
                var position = Convert.ToInt64(row[2]);
                if (position > 0) pk[position] = text(row[0]);
            }

            snapshot.For(table).PrimaryKey.AddRange(pk.Values);
        }

        foreach (var row in await queryAsync("select tbl_name, name, coalesce(sql, name) from sqlite_master where type = 'index'"))
        {
            if (!snapshot.Tables.ContainsKey(text(row[0]))) continue;
            snapshot.For(text(row[0])).Indexes[text(row[1])] = text(row[2]);
        }

        await countRowsAsync(snapshot);
        return snapshot;
    }

    public override string BulkInsertSql(int rows) =>
        $"with recursive n(g) as (select 1 union all select g + 1 from n where g < {rows}) " +
        $"insert into {Inbox} (id, status, owner_id, execution_time, body, message_type, received_at, keep_until) " +
        $"select lower(hex(randomblob(16))), case when g % 10 = 0 then 'Scheduled' else 'Handled' end, 0, " +
        $"case when g % 10 = 0 then datetime('now', '+30 days') else null end, x'00', " +
        $"'MessageStoreUpgrade.UpgradeReminder', 'local://upgrade/', datetime('now', '+30 days') from n";

    public override string SingleInsertSql() =>
        $"insert into {Inbox} (id, status, owner_id, body, message_type, received_at) " +
        "values (lower(hex(randomblob(16))), 'Incoming', 999999, x'00', 'MessageStoreUpgrade.UpgradeReminder', 'local://upgrade/')";

    // SQLite has one writer at a time, so no index build leaves writes alone, and the first 7.0 start rebuilds the inbox
    // anyway to add its timestamp column (GH-6210), which builds every index of the table again
    public override bool CanBuildGroupIdIndexAhead => false;

    public override string[] PreCreateGroupIdIndexSql() => [];
}
