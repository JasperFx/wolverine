using JasperFx;
using JasperFx.Core;
using Microsoft.Data.Sqlite;
using Spectre.Console;
using Weasel.Core;
using Wolverine.Configuration;
using Wolverine.RDBMS;
using Wolverine.RDBMS.MultiTenancy;
using Wolverine.Runtime;
using Wolverine.Runtime.Agents;
using Wolverine.Transports;
using MultiTenantedMessageStore = Wolverine.Persistence.Durability.MultiTenantedMessageStore;

namespace Wolverine.Sqlite.Transport;

public class SqliteTransport : BrokerTransport<SqliteQueue>, ITransportConfiguresRuntime
{
    public const string ProtocolName = "sqlite";

    private string? _prefixName;

    public SqliteTransport() : base(ProtocolName, "SQLite Transport", ["sqlite"])
    {
        Queues = new LightweightCache<string, SqliteQueue>(name => new SqliteQueue(name, this));
    }

    public override Uri ResourceUri => new Uri("sqlite-transport://");

    public async ValueTask ConfigureAsync(IWolverineRuntime runtime)
    {
        // GH-5511. Before the first queue table is built: RestoreV6Defaults() gives new queue tables the 6.x layout
        ResolveQueueV6Defaults(runtime.Options);

        // This is important, let the SQLite queues get built automatically
        AutoProvision = AutoProvision || runtime.Options.AutoBuildMessageStorageOnStartup != AutoCreate.None;
        var stores = await runtime.Stores.FindAllAsync<SqliteMessageStore>();
        if (!stores.Any())
        {
            throw new InvalidOperationException(
                $"The SQLite transport is configured for usage, but the envelope storage is incompatible: {runtime.Storage}");
        }

        foreach (var store in stores)
        {
            foreach (var queue in Queues)
            {
                store.AddTable(queue.QueueTable);
                store.AddTable(queue.ScheduledTable);
            }
        }

        if (runtime.Storage is SqliteMessageStore s)
        {
            Store = s;
        }
        else if (runtime.Storage is MultiTenantedMessageStore mt)
        {
            if (mt.Main is SqliteMessageStore p)
            {
                Store = p;
                Databases = mt;
            }
        }

        if (Store == null)
        {
            throw new InvalidOperationException(
                $"The SQLite transport is configured for usage, but the envelope storage is incompatible: {runtime.Storage}");
        }
    }

    public LightweightCache<string, SqliteQueue> Queues { get; }

    private bool? _enableDeterministicQueueOrdering;

    /// <summary>
    ///     Uses SQLite's implicit rowid to break timestamp ties when dequeueing SQLite queue
    ///     messages, and promotes scheduled messages in execution time order with the same
    ///     tie-breaker. No column is added, but this adds an index to each of the ready and
    ///     scheduled queue tables. It applies to queues managed by this transport, including
    ///     tenant databases. Configure it before startup; changing it at runtime is not supported.
    ///     <para>
    ///         GH-5192: on by default from 7.0. Every SQLite table already has a rowid, so unlike the other
    ///         databases nothing is rebuilt: an existing queue table only gains the index.
    ///         <c>RestoreV6Defaults()</c> or <c>DisableDeterministicQueueOrdering()</c> turns it off.
    ///     </para>
    /// </summary>
    public bool EnableDeterministicQueueOrdering
    {
        get => _enableDeterministicQueueOrdering ?? !QueueV6DefaultsRestored;
        set => _enableDeterministicQueueOrdering = value;
    }

    /// <summary>
    ///     GH-5192. Whether the application restored the Wolverine 6.x defaults for the queue tables. Named apart from
    ///     <c>BrokerTransport.V6DefaultsRestored</c> (GH-5196), which this transport inherits.
    ///     <para>
    ///         GH-5511. Resolved from <see cref="WolverineOptions.V6DefaultsRestored" /> when the transport starts
    ///         (<see cref="ResolveQueueV6Defaults" />), never at registration, because <c>RestoreV6Defaults()</c> may come
    ///         after the transport is configured. Until then it falls back to the flag <c>BrokerTransport</c> reads in
    ///         <c>InitializeAsync()</c>. An explicit setting of either queue-table option still wins over both.
    ///     </para>
    /// </summary>
    internal bool QueueV6DefaultsRestored
    {
        get => _queueV6DefaultsRestored ?? V6DefaultsRestored;
        set => _queueV6DefaultsRestored = value;
    }

    private bool? _queueV6DefaultsRestored;

    /// <summary>
    ///     GH-5511. Read <see cref="WolverineOptions.V6DefaultsRestored" /> before the first queue table is built. The
    ///     tables are built once and cached, so this runs ahead of anything that registers or provisions them.
    /// </summary>
    internal void ResolveQueueV6Defaults(WolverineOptions options)
    {
        _queueV6DefaultsRestored ??= options.V6DefaultsRestored;
    }

    /// <summary>
    ///     GH-3947: an optional prefix for the native SQLite queue and scheduled-message tables.
    ///     SQLite has no schemas, so <c>"reporting"</c> names the tables for an <c>orders</c> queue
    ///     <c>reporting_wolverine_queue_orders</c> and <c>reporting_wolverine_queue_orders_scheduled</c>,
    ///     which lets separate sets of Wolverine queue tables share one database file. The default is
    ///     no prefix, which keeps the historical table names, and SQLite's built-in schema name
    ///     <c>main</c> also means no prefix. Configure this before startup; changing it later points
    ///     the queues at new, empty tables, and nothing copies messages across.
    /// </summary>
    public string? PrefixName
    {
        get => _prefixName;
        set
        {
            SchemaNameValidation.AssertValid(value, nameof(PrefixName));
            _prefixName = value?.ToLowerInvariant();
        }
    }

    internal string QueueTableNameFor(string tableName)
    {
        return TablePrefixing.Apply(PrefixName, tableName);
    }

    protected override IEnumerable<SqliteQueue> endpoints()
    {
        return Queues;
    }

    public override string SanitizeIdentifier(string identifier)
    {
        return identifier.Replace('-', '_').ToLowerInvariant();
    }

    /// <summary>
    ///     GH-7123. With multi-tenancy by database, the listener registered for a queue is a single
    ///     <c>MultiTenantedQueueListener</c> at the bare "sqlite://queue" address, while the per-database listeners
    ///     underneath it stamp "sqlite://queue/database" onto every envelope they receive. Map the second shape back to
    ///     the first, so that back pressure counts batched messages against the queue's listener and inbox recovery
    ///     finds the listener an orphaned row belongs to (as GH-4296 did for PostgreSQL and SQL Server).
    /// </summary>
    public override Uri? TryResolveListenerAddress(Uri receivedAt)
    {
        if (Databases == null) return null;
        if (receivedAt.Scheme != Protocol) return null;

        var queueName = SanitizeIdentifier(receivedAt.Host);
        if (!Queues.Contains(queueName)) return null;

        var queue = Queues[queueName];

        // Already the address the queue endpoint itself is registered under, so there is nothing to translate
        return queue.Uri == receivedAt ? null : queue.Uri;
    }

    protected override SqliteQueue findEndpointByUri(Uri uri)
    {
        // Same correction as the SQL Server / Postgresql / Oracle (GH-3820) transports: a queue
        // reached only by Uri bypasses the fluent API's MaybeCorrectName, and a dash in the raw
        // name reaches the wolverine_queue_* table DDL. SanitizeIdentifier (idempotent), not
        // MaybeCorrectName (would double-apply an IdentifierPrefix).
        var queueName = SanitizeIdentifier(uri.Host);
        return Queues[queueName];
    }

    /// <summary>
    ///     GH-6181. The application's clock (<see cref="DurabilitySettings.Clock" />), which decides whether a message
    ///     sent to one of these queues goes to its scheduled table
    /// </summary>
    internal TimeProvider Clock { get; private set; } = TimeProvider.System;

    public override async ValueTask ConnectAsync(IWolverineRuntime runtime)
    {
        Clock = runtime.DurabilitySettings?.Clock ?? TimeProvider.System;

        if (runtime.Storage is SqliteMessageStore store)
        {
            Store = store;
        }
        else if (runtime.Storage is MultiTenantedMessageStore mt && mt.Main is SqliteMessageStore s)
        {
            Store = s;
            Databases = mt;
        }
        else
        {
            throw new ArgumentOutOfRangeException(
                "The SQLite transport can only be used if SQLite is the backing message store");
        }

        // This is de facto a little environment test
        await runtime.Storage.Admin.CheckConnectivityAsync(CancellationToken.None);
    }

    internal MultiTenantedMessageStore? Databases { get; set; }

    internal SqliteMessageStore? Store { get; set; }

    public override IEnumerable<PropertyColumn> DiagnosticColumns()
    {
        yield return new PropertyColumn("Name");
        yield return new PropertyColumn("Count", Justify.Right);
        yield return new PropertyColumn("Scheduled", Justify.Right);
    }

    public async Task<DateTimeOffset> SystemTimeAsync()
    {
        if (Store?.DataSource == null)
        {
            throw new InvalidOperationException("SQLite store is not initialized");
        }

        await using var conn = await Store.DataSource.OpenConnectionAsync().ConfigureAwait(false);

        await using var timeCmd = conn.CreateCommand("select datetime('now')");
        var raw = (string?)await timeCmd.ExecuteScalarAsync();
        return new DateTimeOffset(DateTime.SpecifyKind(DateTime.Parse(raw!), DateTimeKind.Utc));
    }
}
