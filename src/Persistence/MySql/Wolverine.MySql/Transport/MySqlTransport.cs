using JasperFx;
using JasperFx.Core;
using MySqlConnector;
using Spectre.Console;
using Weasel.MySql;
using Wolverine.Configuration;
using Wolverine.RDBMS;
using Wolverine.RDBMS.MultiTenancy;
using Wolverine.Runtime;
using Wolverine.Transports;
using MultiTenantedMessageStore = Wolverine.Persistence.Durability.MultiTenantedMessageStore;

namespace Wolverine.MySql.Transport;

public class MySqlTransport : BrokerTransport<MySqlQueue>
{
    public const string ProtocolName = "mysql";

    public MySqlTransport() : base(ProtocolName, "MySQL Transport", [ProtocolName])
    {
        Queues = new LightweightCache<string, MySqlQueue>(name => new MySqlQueue(name, this));
    }

    public override Uri ResourceUri => new Uri("mysql-transport://");

    private string _transportSchemaName = "wolverine_queues";

    /// <summary>
    /// Schema name for the queue and scheduled message tables
    /// </summary>
    public string TransportSchemaName
    {
        get => _transportSchemaName;
        set
        {
            SchemaNameValidation.AssertValid(value, nameof(TransportSchemaName));
            _transportSchemaName = value;
        }
    }

    private string _messageStorageSchemaName = "wolverine";

    /// <summary>
    /// Schema name for the message storage tables
    /// </summary>
    public string MessageStorageSchemaName
    {
        get => _messageStorageSchemaName;
        set
        {
            SchemaNameValidation.AssertValid(value, nameof(MessageStorageSchemaName));
            _messageStorageSchemaName = value;
        }
    }

    public LightweightCache<string, MySqlQueue> Queues { get; }

    private bool? _enableDeterministicQueueOrdering;

    /// <summary>
    ///     Break timestamp ties when dequeueing MySQL queue messages with a persistent <c>queue_order</c>
    ///     column (an AUTO_INCREMENT with its unique key) and an index on the ready and scheduled queue tables. It applies to queues managed by this transport,
    ///     including tenant databases. Configure it before startup; changing it at runtime is not supported.
    ///     <para>
    ///         GH-5192: on by default from 7.0 for the queue tables Wolverine creates. An existing queue table
    ///         without the column keeps its layout and is dequeued in timestamp order. Setting this to
    ///         <c>true</c> explicitly migrates existing tables as well, as in 6.x. <c>RestoreV6Defaults()</c> or
    ///         <c>DisableDeterministicQueueOrdering()</c> turns it off.
    ///     </para>
    /// </summary>
    public bool EnableDeterministicQueueOrdering
    {
        get => _enableDeterministicQueueOrdering ?? !QueueV6DefaultsRestored;
        set => _enableDeterministicQueueOrdering = value;
    }

    /// <summary>
    ///     GH-5192. Only an explicit <see cref="EnableDeterministicQueueOrdering" /> migrates an existing
    ///     queue table; the 7.0 default adopts it as it stands.
    /// </summary>
    internal bool DeterministicQueueOrderingIsExplicit => _enableDeterministicQueueOrdering.HasValue;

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

    protected override IEnumerable<MySqlQueue> endpoints()
    {
        return Queues;
    }

    public override string SanitizeIdentifier(string identifier)
    {
        return identifier.Replace('-', '_').ToLowerInvariant();
    }

    /// <summary>
    ///     GH-7123. With multi-tenancy by database, the listener registered for a queue is a single
    ///     <c>MultiTenantedQueueListener</c> at the bare "mysql://queue" address, while the per-database listeners
    ///     underneath it stamp "mysql://queue/database" onto every envelope they receive. Map the second shape back to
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

    protected override MySqlQueue findEndpointByUri(Uri uri)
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

        // GH-5511. Before the first queue table is built: RestoreV6Defaults() gives new queue tables the 6.x layout
        ResolveQueueV6Defaults(runtime.Options);

        if (runtime.Storage is MySqlMessageStore store)
        {
            Store = store;
        }
        else if (runtime.Storage is MultiTenantedMessageStore mt && mt.Main is MySqlMessageStore s)
        {
            Store = s;
            Databases = mt;
        }
        else
        {
            throw new ArgumentOutOfRangeException(
                "The MySQL transport can only be used if MySQL is the backing message store");
        }

        // This is de facto a little environment test
        await runtime.Storage.Admin.CheckConnectivityAsync(CancellationToken.None);

        // Configure queues with the store
        AutoProvision = AutoProvision || runtime.Options.AutoBuildMessageStorageOnStartup != AutoCreate.None;

        foreach (var queue in Queues)
        {
            // GH-3859: on a multi-tenanted host the queue tables live in each database rather than in
            // one transport-wide schema, and SetupAsync()/EnsureSchemaExists() provision them per data
            // source. Registering a single set with the main store here would only ever provision one
            // that nothing uses.
            if (Databases == null)
            {
                Store.AddTable(queue.QueueTableFor(Store.MySqlDataSource));
                Store.AddTable(queue.ScheduledTableFor(Store.MySqlDataSource));
            }
        }

        MessageStorageSchemaName = Store.SchemaName;
    }

    internal MultiTenantedMessageStore? Databases { get; set; }

    internal MySqlMessageStore? Store { get; set; }

    public override IEnumerable<PropertyColumn> DiagnosticColumns()
    {
        yield return new PropertyColumn("Name");
        yield return new PropertyColumn("Count", Justify.Right);
        yield return new PropertyColumn("Scheduled", Justify.Right);
    }

    public async Task<DateTimeOffset> SystemTimeAsync()
    {
        MySqlDataSource? dataSource = null;
        if (Store is MySqlMessageStore store)
        {
            dataSource = store.MySqlDataSource;
        }

        await using var conn = await dataSource!.OpenConnectionAsync();
        try
        {
            await using var cmd = conn.CreateCommand();
            cmd.CommandText = "SELECT UTC_TIMESTAMP(6)";
            var raw = (DateTime)(await cmd.ExecuteScalarAsync())!;
            return new DateTimeOffset(raw, TimeSpan.Zero);
        }
        finally
        {
            await conn.CloseAsync();
        }
    }
}
