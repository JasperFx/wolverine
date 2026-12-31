using ImTools;
using JasperFx.Core;
using Microsoft.Extensions.Logging;
using Oracle.ManagedDataAccess.Client;
using Weasel.Core;
using Weasel.Oracle;
using Weasel.Oracle.Tables;
using Wolverine.Configuration;
using Wolverine.Runtime;
using Wolverine.Transports;
using Wolverine.Transports.Sending;

namespace Wolverine.Oracle.Transport;

public class OracleQueue : Endpoint, IBrokerQueue, IDatabaseBackedEndpoint, IStorageBackedQueue
{
    internal static Uri ToUri(string name, string? databaseName)
    {
        return databaseName.IsEmpty()
            ? new Uri($"{OracleTransport.ProtocolName}://{name}")
            : new Uri($"{OracleTransport.ProtocolName}://{name}/{databaseName}");
    }

    private bool _hasInitialized;
    private IOracleQueueSender? _sender;
    private ImHashMap<string, bool> _checkedDatabases = ImHashMap<string, bool>.Empty;
    private ImHashMap<string, bool> _queueOrdering = ImHashMap<string, bool>.Empty;
    private readonly Lazy<QueueTable> _queueTable;
    private readonly Lazy<ScheduledMessageTable> _scheduledMessageTable;

    public OracleQueue(string name, OracleTransport parent, EndpointRole role = EndpointRole.Application,
        string? databaseName = null) :
        base(ToUri(name, databaseName), role)
    {
        Parent = parent;
        var queueTableName = $"wolverine_queue_{name}";
        var scheduledTableName = $"wolverine_queue_{name}_scheduled";

        Mode = EndpointMode.Durable;
        Name = name;
        EndpointName = name;
        BrokerRole = "queue";

        _queueTable = new Lazy<QueueTable>(() => new QueueTable(Parent, queueTableName));
        _scheduledMessageTable =
            new Lazy<ScheduledMessageTable>(() => new ScheduledMessageTable(Parent, scheduledTableName));
    }

    public string Name { get; }

    internal OracleTransport Parent { get; }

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
    ///     The queue of an actor slot is read every 250 milliseconds instead, unless you set this.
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
            await SetupAsync(runtime.LoggerFactory.CreateLogger<OracleQueue>());
        }

        if (Parent.Databases != null)
        {
            var mtListener = new MultiTenantedQueueListener(
                runtime.LoggerFactory.CreateLogger<MultiTenantedQueueListener>(), this, Parent.Databases, runtime,
                receiver);

            await mtListener.StartAsync();
            return mtListener;
        }

        var listener = new OracleQueueListener(this, runtime, receiver, DataSource, null);
        await listener.StartAsync();
        return listener;
    }

    private Wolverine.Persistence.Durability.PerDatabaseInboxAddresses? _inboxAddresses;

    // GH-7162
    internal override bool InboxAddressesVaryByDatabase => Parent.Databases != null;

    /// <summary>
    /// GH-7159. With a database per tenant, the MultiTenantedQueueListener above listens to each database through a
    /// listener of its own that stamps that database's address on its rows. An exclusive queue recovers its own inbox, so
    /// it has to look there as well as at the queue's address
    /// </summary>
    internal override IReadOnlyList<Uri> InboxAddressesIn(Wolverine.Persistence.Durability.IMessageStore store)
    {
        // The MultiTenantedQueueListener only ever listens through Oracle message stores
        if (Parent.Databases == null || store is not OracleMessageStore) return base.InboxAddressesIn(store);

        _inboxAddresses ??=
            new Wolverine.Persistence.Durability.PerDatabaseInboxAddresses(Uri, database => ToUri(Name, database));
        return _inboxAddresses.For(store, listenedStores);
    }

    // The message stores the MultiTenantedQueueListener listens through
    private IEnumerable<Wolverine.Persistence.Durability.IMessageStore> listenedStores()
    {
        if (Parent.Store != null) yield return Parent.Store;

        foreach (var database in Parent.Databases!.Source.AllActive().OfType<OracleMessageStore>())
        {
            yield return database;
        }
    }

    private void buildSenderIfMissing()
    {
        if (Parent.Databases != null)
        {
            _sender = new MultiTenantedQueueSender(this, Parent.Databases);
        }
        else
        {
            _sender = new OracleQueueSender(this, DataSource, null);
        }
    }

    protected override ISender CreateSender(IWolverineRuntime runtime)
    {
        buildSenderIfMissing();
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

    internal OracleDataSource DataSource => Parent.Store?.OracleDataSource ?? throw new InvalidOperationException("The Oracle transport has not been successfully initialized");

    public ValueTask SendAsync(Envelope envelope)
    {
        buildSenderIfMissing();
        return _sender!.SendAsync(envelope);
    }

    /// <summary>
    /// GH-3815. These two sources overlap: <c>MultiTenantedMessageStore.ActiveDatabases()</c> yields
    /// <c>Main</c> first, and <see cref="OracleTransport.Databases"/> is only ever assigned alongside
    /// <c>Store = mt.Main</c>. Visiting both therefore hit the main database twice — doubling
    /// <see cref="CountAsync"/>/<see cref="ScheduledCountAsync"/>, which <see cref="GetAttributesAsync"/>
    /// reports as user visible queue depth, and running every schema check against it twice. The
    /// SqlServer and Sqlite queues already branch this way.
    /// </summary>
    private async ValueTask forEveryDatabase(Func<OracleDataSource, string, Task> action)
    {
        if (Parent?.Databases != null)
        {
            foreach (var database in Parent.Databases.ActiveDatabases().OfType<OracleMessageStore>())
            {
                await action(database.OracleDataSource, database.Name);
            }
        }
        else if (Parent?.Store?.OracleDataSource != null)
        {
            await action(Parent.Store.OracleDataSource, Parent.Store.Name);
        }
    }

    public ValueTask PurgeAsync(ILogger logger)
    {
        return forEveryDatabase(async (source, _) =>
        {
            await using var conn = await source.OpenConnectionAsync();
            try
            {
                await using var cmd1 = conn.CreateCommand($"DELETE FROM {QueueTable.Identifier.QualifiedName}");
                await cmd1.ExecuteNonQueryAsync();

                await using var cmd2 = conn.CreateCommand($"DELETE FROM {ScheduledTable.Identifier.QualifiedName}");
                await cmd2.ExecuteNonQueryAsync();
            }
            finally
            {
                await conn.CloseAsync();
            }
        });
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
                // GH-5192: through CreateDeltaAsync, not Table.FindDeltaAsync, so an adopted classic table is
                // not reported as a pending change. Oracle runs one statement per command, so through its own
                // command builder, as Weasel's Oracle ApplyChangesAsync does
                var migration = await SchemaMigration.DetermineAsync(conn, new OracleDbCommandBuilder(), CancellationToken.None,
                    QueueTable, ScheduledTable);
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
            // Retry to handle ORA-00054 (resource busy) when a listener is still polling
            for (var attempt = 0; attempt < 3; attempt++)
            {
                try
                {
                    await using var conn = await source.OpenConnectionAsync();

                    await QueueTable.Drop(conn);
                    await ScheduledTable.Drop(conn);

                    await conn.CloseAsync();
                    return;
                }
                catch (OracleException e) when (e.Number == 54 && attempt < 2)
                {
                    await Task.Delay(500 * (attempt + 1));
                }
            }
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

    internal async Task EnsureSchemaExists(string identifier, OracleDataSource source)
    {
        if (_checkedDatabases.Contains(identifier)) return;

        await applySchemaChangesAsync(source, identifier);
    }

    private async Task applySchemaChangesAsync(OracleDataSource source, string identifier)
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
    ///     GH-5192. Does this database dequeue with the <c>queue_order</c> tie-breaker? Only when it is enabled and
    ///     neither queue table exists without the column: 7.0 adopts an existing classic table as it stands, and
    ///     each tenant database may differ.
    /// </summary>
    internal async Task<bool> UsesQueueOrderingAsync(string identifier, OracleDataSource source)
    {
        if (!Parent.EnableDeterministicQueueOrdering) return false;
        if (_queueOrdering.TryFind(identifier, out var known)) return known;

        await using var conn = await source.OpenConnectionAsync();
        try
        {
            await using var cmd = conn.CreateCommand(
                "SELECT TABLE_NAME, MAX(CASE WHEN COLUMN_NAME = 'QUEUE_ORDER' THEN 1 ELSE 0 END) FROM ALL_TAB_COLUMNS " +
                "WHERE OWNER = :owner AND TABLE_NAME IN (:ready, :scheduled) GROUP BY TABLE_NAME");
            cmd.Parameters.Add(new OracleParameter("owner", QueueTable.Identifier.Schema));
            cmd.Parameters.Add(new OracleParameter("ready", QueueTable.Identifier.Name));
            cmd.Parameters.Add(new OracleParameter("scheduled", ScheduledTable.Identifier.Name));

            var ordered = true;
            await using var reader = await cmd.ExecuteReaderAsync();
            while (await reader.ReadAsync())
            {
                ordered = ordered && Convert.ToInt32(reader.GetValue(1)) == 1;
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
                await using var cmd = conn.CreateCommand($"SELECT COUNT(*) FROM {QueueTable.Identifier.QualifiedName}");
                count += Convert.ToInt64(await cmd.ExecuteScalarAsync());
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
                await using var cmd = conn.CreateCommand($"SELECT COUNT(*) FROM {ScheduledTable.Identifier.QualifiedName}");
                count += Convert.ToInt64(await cmd.ExecuteScalarAsync());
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
