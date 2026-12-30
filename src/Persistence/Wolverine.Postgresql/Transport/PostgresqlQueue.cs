using ImTools;
using JasperFx.Core;
using Microsoft.Extensions.Logging;
using Npgsql;
using Weasel.Core;
using Weasel.Postgresql;
using Weasel.Postgresql.Tables;
using Wolverine.Configuration;
using Wolverine.Runtime;
using Wolverine.Transports;
using Wolverine.Transports.Sending;

namespace Wolverine.Postgresql.Transport;

public class PostgresqlQueue : Endpoint, IBrokerQueue, IDatabaseBackedEndpoint, IStorageBackedQueue
{
    internal static Uri ToUri(string name, string? databaseName)
    {
        return databaseName.IsEmpty()
            ? new Uri($"{PostgresqlTransport.ProtocolName}://{name}")
            : new Uri($"{PostgresqlTransport.ProtocolName}://{name}/{databaseName}");
    }

    private bool _hasInitialized;
    private IPostgresqlQueueSender? _sender;
    private ImHashMap<string, bool> _checkedDatabases = ImHashMap<string, bool>.Empty;
    private ImHashMap<string, bool> _queueOrdering = ImHashMap<string, bool>.Empty;
    private readonly Lazy<QueueTable> _queueTable;
    private readonly Lazy<ScheduledMessageTable> _scheduledMessageTable;

    public PostgresqlQueue(string name, PostgresqlTransport parent, EndpointRole role = EndpointRole.Application,
        string? databaseName = null) :
        base(ToUri(name, databaseName), role)
    {
        Parent = parent;
        // GH-2942: PostgreSQL silently truncates identifiers longer than NAMEDATALEN (63 chars
        // by default), which made the schema-diff fail with "Missing known broker resources"
        // because the in-memory model carried the full name and the DB had the truncated one.
        // PostgresqlIdentifier.Shorten() is the canonical Weasel helper for this - it returns the
        // name unchanged if it fits, otherwise truncates to 58 chars + a deterministic 4-char
        // FNV-1a hex hash so two similar long queue names cannot collide on the same table name.
        var queueTableName = PostgresqlIdentifier.Shorten($"wolverine_queue_{name}");
        var scheduledTableName = PostgresqlIdentifier.Shorten($"wolverine_queue_{name}_scheduled");

        Mode = EndpointMode.Durable;
        Name = name;
        EndpointName = name;
        BrokerRole = "queue";

        // Gotta be lazy so the schema names get set
        _queueTable = new Lazy<QueueTable>(() => new QueueTable(Parent, queueTableName));
        _scheduledMessageTable =
            new Lazy<ScheduledMessageTable>(() => new ScheduledMessageTable(Parent, scheduledTableName));
    }

    public string Name { get; }

    internal PostgresqlTransport Parent { get; }

    internal Table QueueTable => _queueTable.Value;

    internal Table ScheduledTable => _scheduledMessageTable.Value;

    protected override bool supportsMode(EndpointMode mode)
    {
        return mode == EndpointMode.Durable || mode == EndpointMode.BufferedInMemory;
    }

    /// <summary>
    ///     The maximum number of messages to receive in a single batch when listening
    ///     in either buffered or durable modes. The default is 20.
    /// </summary>
    public int MaximumMessagesToReceive { get; set; } = 20;

    /// <summary>
    ///     How often to poll for new messages when the queue is idle.
    ///     If null, falls back to DurabilitySettings.ScheduledJobPollingTime (default 5s).
    ///     The queue of an actor slot is read every 250 milliseconds instead, unless you set this or queue
    ///     notifications are on.
    /// </summary>
    public TimeSpan? PollingInterval { get; set; }

    /// <summary>
    ///     How often the listener's scheduled message loop moves due scheduled messages into this queue
    ///     and deletes expired rows. If null, falls back to <see cref="PollingInterval"/>, and then to
    ///     DurabilitySettings.ScheduledJobPollingTime (default 5s).
    /// </summary>
    public TimeSpan? ScheduledMessagePollingInterval { get; set; }

    public override async ValueTask<IListener> BuildListenerAsync(IWolverineRuntime runtime, IReceiver receiver)
    {
        if (Parent.AutoProvision)
        {
            await SetupAsync(runtime.LoggerFactory.CreateLogger<PostgresqlQueue>());
        }

        if (Parent.Databases != null)
        {
            var mtListener = new MultiTenantedQueueListener(
                runtime.LoggerFactory.CreateLogger<MultiTenantedQueueListener>(), this, Parent.Databases, runtime,
                receiver);

            await mtListener.StartAsync();
            return mtListener;
        }

        var listener = new PostgresqlQueueListener(this, runtime, receiver, DataSource, null);
        await listener.StartAsync();
        return listener;
    }

    private void buildSenderIfMissing(ILogger? logger = null)
    {
        if (Parent.Databases != null)
        {
            _sender = new MultiTenantedQueueSender(this, Parent.Databases, logger);
        }
        else
        {
            _sender = new PostgresqlQueueSender(this, DataSource, null, logger);
        }
    }

    protected override ISender CreateSender(IWolverineRuntime runtime)
    {
        buildSenderIfMissing(runtime.LoggerFactory.CreateLogger<PostgresqlQueueSender>());
        return _sender!;
    }

    public override async ValueTask InitializeAsync(ILogger logger)
    {
        if (_hasInitialized)
        {
            return;
        }

        if (Parent.AutoProvision)
        {
            await SetupAsync(logger);
        }

        if (Parent.AutoPurgeAllQueues)
        {
            await PurgeAsync(logger);
        }

        _hasInitialized = true;
    }

    internal NpgsqlDataSource DataSource => Parent.Store?.NpgsqlDataSource ?? throw new InvalidOperationException("The PostgreSQL transport has not been successfully initialized");

    public ValueTask SendAsync(Envelope envelope)
    {
        buildSenderIfMissing();
        return _sender!.SendAsync(envelope);
    }

    /// <summary>
    /// GH-3815. These two sources overlap: <c>MultiTenantedMessageStore.ActiveDatabases()</c> yields
    /// <c>Main</c> first, and <see cref="PostgresqlTransport.Databases"/> is only ever assigned alongside
    /// <c>Store = mt.Main</c>. Visiting both therefore hit the main database twice — doubling
    /// <see cref="CountAsync"/>/<see cref="ScheduledCountAsync"/>, which <see cref="GetAttributesAsync"/>
    /// reports as user visible queue depth, and running every schema check against it twice. The
    /// SqlServer and Sqlite queues already branch this way.
    /// </summary>
    private async ValueTask forEveryDatabase(Func<NpgsqlDataSource, string, Task> action)
    {
        if (Parent?.Databases != null)
        {
            foreach (var database in Parent.Databases.ActiveDatabases().OfType<PostgresqlMessageStore>())
            {
                await action(database.NpgsqlDataSource, database.Identifier);
            }
        }
        else if (Parent?.Store?.NpgsqlDataSource != null)
        {
            await action(Parent.Store.NpgsqlDataSource, Parent.Store.Identifier);
        }
    }

    public ValueTask PurgeAsync(ILogger logger)
    {
        return forEveryDatabase(async (source, _) =>
        {
            var builder = new BatchBuilder();
            builder.Append($"delete from {QueueTable.Identifier}");
            builder.StartNewCommand();
            builder.Append($"delete from {ScheduledTable.Identifier}");

            await using var batch = builder.Compile();
            await using var conn = await source.OpenConnectionAsync();
            try
            {
                batch.Connection = conn;
                await batch.ExecuteNonQueryAsync();
            }
            finally
            {
                await conn.CloseAsync();
            }
        });
    }

    public override IDictionary<string, object> DescribeProperties()
    {
        var dict = base.DescribeProperties();

        // Surface the resolved transport-queue schema so `wolverine describe` / endpoint
        // diagnostics make it visible. Two hosts sharing one Postgres database must set an
        // identical TransportSchemaName; if they diverge the queue tables live in different
        // schemas and messages strand silently. This is visibility only - no assertion here.
        dict[nameof(PostgresqlTransport.TransportSchemaName)] = Parent.TransportSchemaName;

        return dict;
    }

    public async ValueTask<Dictionary<string, string>> GetAttributesAsync()
    {
        var count = await CountAsync();
        var scheduled = await ScheduledCountAsync();

        return new Dictionary<string, string>
            { { "Name", Name }, { "Count", count.ToString() }, { "Scheduled", scheduled.ToString() } };
    }

    public async ValueTask<bool> CheckAsync()
    {
        var returnValue = true;
        await forEveryDatabase(async (source, _) =>
        {
            await using var conn = await source.OpenConnectionAsync();
            try
            {
                // GH-5192: through CreateDeltaAsync, not Table.FindDeltaAsync, so an adopted classic table
                // is not reported as a pending change
                var migration = await SchemaMigration.DetermineAsync(conn, CancellationToken.None, QueueTable, ScheduledTable);
                returnValue = returnValue && migration.Difference == SchemaPatchDifference.None;
            }
            finally
            {
                await conn.CloseAsync();
            }
        });

        return returnValue;
    }

    public async ValueTask TeardownAsync(ILogger logger)
    {
        await forEveryDatabase(async (source, _) =>
        {
            await using var conn = await source.OpenConnectionAsync();

            await QueueTable.DropAsync(conn);
            await ScheduledTable.DropAsync(conn);

            await conn.CloseAsync();
        });
    }

    public async ValueTask SetupAsync(ILogger logger)
    {
        // Deliberately bypasses the _checkedDatabases memo. SetupAsync is the explicit
        // "make sure these tables exist right now" call - resource setup, and
        // IHost.ClearAllWolverineStorageAsync() - so it has to re-apply against a database
        // whose queue tables were dropped after we last looked.
        await forEveryDatabase(applySchemaChangesAsync);
    }

    internal async Task EnsureSchemaExists(string identifier, NpgsqlDataSource source)
    {
        if (_checkedDatabases.Contains(identifier)) return;

        await applySchemaChangesAsync(source, identifier);
    }

    private async Task applySchemaChangesAsync(NpgsqlDataSource source, string identifier)
    {
        await using (var conn = await source.OpenConnectionAsync())
        {
            await QueueTable.ApplyChangesAsync(conn);
            await ScheduledTable.ApplyChangesAsync(conn);

            await conn.CloseAsync();
        }

        _checkedDatabases = _checkedDatabases.AddOrUpdate(identifier, true);
    }

    /// <summary>
    ///     GH-5192. Does this database dequeue with the <c>queue_order</c> tie-breaker? Only when it is
    ///     enabled and neither queue table exists without the column: 7.0 adopts an existing classic table
    ///     as it stands, and a database may hold a classic table next to one created after the upgrade.
    /// </summary>
    internal async Task<bool> UsesQueueOrderingAsync(string identifier, NpgsqlDataSource source)
    {
        if (!Parent.EnableDeterministicQueueOrdering) return false;
        if (_queueOrdering.TryFind(identifier, out var known)) return known;

        await using var conn = await source.OpenConnectionAsync();
        try
        {
            await using var cmd = conn.CreateCommand(
                $"select table_name, bool_or(column_name = '{Postgresql.Transport.QueueTable.QueueOrderColumn}') from information_schema.columns " +
                "where table_schema = :schema and table_name = any(:names) group by table_name");
            cmd.With("schema", QueueTable.Identifier.Schema);
            cmd.With("names", new[] { QueueTable.Identifier.Name, ScheduledTable.Identifier.Name });

            var ordered = true;
            await using var reader = await cmd.ExecuteReaderAsync();
            while (await reader.ReadAsync())
            {
                ordered = ordered && await reader.GetFieldValueAsync<bool>(1);
            }

            _queueOrdering = _queueOrdering.AddOrUpdate(identifier, ordered);
            return ordered;
        }
        finally
        {
            await conn.CloseAsync();
        }
    }

    public async Task<long> CountAsync()
    {
        var count = 0L;
        await forEveryDatabase(async (source, _) =>
        {
            await using var conn = await source.OpenConnectionAsync();

            try
            {
                await using var countCmd = conn.CreateCommand($"select count(*) from {QueueTable.Identifier}");
                count += (long)(await countCmd.ExecuteScalarAsync())!;
            }
            finally
            {
                await conn.CloseAsync();
            }
        });

        return count;
    }

    public async Task<long> ScheduledCountAsync()
    {
        var count = 0L;
        await forEveryDatabase(async (source, _) =>
        {
            await using var conn = await source.OpenConnectionAsync();
            try
            {
                await using var countCmd = conn.CreateCommand($"select count(*) from {ScheduledTable.Identifier}");
                count += (long)(await countCmd.ExecuteScalarAsync())!;
            }
            finally
            {
                await conn.CloseAsync();
            }
        });

        return count;
    }

    public Task ScheduleRetryAsync(Envelope envelope, CancellationToken cancellation)
    {
        buildSenderIfMissing();
        return _sender!.ScheduleRetryAsync(envelope, cancellation);
    }
}



