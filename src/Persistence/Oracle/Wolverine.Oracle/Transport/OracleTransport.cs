using JasperFx;
using JasperFx.Core;
using Oracle.ManagedDataAccess.Client;
using Spectre.Console;
using Weasel.Oracle;
using Wolverine.Configuration;
using Wolverine.RDBMS;
using Wolverine.RDBMS.MultiTenancy;
using Wolverine.Runtime;
using Wolverine.Transports;
using MultiTenantedMessageStore = Wolverine.Persistence.Durability.MultiTenantedMessageStore;

namespace Wolverine.Oracle.Transport;

public class OracleTransport : BrokerTransport<OracleQueue>
{
    public const string ProtocolName = "oracle";

    public OracleTransport() : base(ProtocolName, "Oracle Transport", [ProtocolName])
    {
        Queues = new LightweightCache<string, OracleQueue>(name => new OracleQueue(name, this));
    }

    public override Uri ResourceUri => new Uri("oracle-transport://");

    private string _transportSchemaName = "WOLVERINE_QUEUES";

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

    private string _messageStorageSchemaName = "WOLVERINE";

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

    public LightweightCache<string, OracleQueue> Queues { get; }

    private bool? _enableDeterministicQueueOrdering;

    /// <summary>
    ///     Break timestamp ties when dequeueing Oracle queue messages with a persistent <c>queue_order</c>
    ///     column (an identity) and an index on the ready and scheduled queue tables. It applies to queues managed by this transport,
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

    protected override IEnumerable<OracleQueue> endpoints()
    {
        return Queues;
    }

    public override string SanitizeIdentifier(string identifier)
    {
        return identifier.Replace('-', '_').ToUpperInvariant();
    }

    /// <summary>
    ///     GH-7123. With multi-tenancy by database, the listener registered for a queue is a single
    ///     <c>MultiTenantedQueueListener</c> at the bare "oracle://queue" address, while the per-database listeners
    ///     underneath it stamp "oracle://queue/database" onto every envelope they receive. Map the second shape back to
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

    protected override OracleQueue findEndpointByUri(Uri uri)
    {
        // GH-3820. Unlike the Postgres and SQL Server transports this was copied from, Oracle
        // upper-cases identifiers (see SanitizeIdentifier) while System.Uri normalises the
        // authority to lower case. A bare Queues[uri.Host] therefore never matches the key the
        // queue was registered under, and LightweightCache quietly mints a *second* OracleQueue
        // over the same physical tables. Correcting the name here is safe and idempotent: the
        // host segment already went through SanitizeIdentifier when the Uri was built, so the
        // only thing left to undo is Uri's lower-casing. Note SanitizeIdentifier rather than
        // MaybeCorrectName -- the host already carries any IdentifierPrefix, which
        // MaybeCorrectName would prepend a second time.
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

        if (runtime.Storage is OracleMessageStore store)
        {
            Store = store;
        }
        else if (runtime.Storage is MultiTenantedMessageStore mt && mt.Main is OracleMessageStore s)
        {
            Store = s;
            Databases = mt;
        }
        else
        {
            throw new ArgumentOutOfRangeException(
                "The Oracle transport can only be used if Oracle is the backing message store");
        }

        // This is de facto a little environment test
        await runtime.Storage.Admin.CheckConnectivityAsync(CancellationToken.None);

        AutoProvision = AutoProvision || runtime.Options.AutoBuildMessageStorageOnStartup != AutoCreate.None;

        foreach (var queue in Queues)
        {
            Store.AddTable(queue.QueueTable);
            Store.AddTable(queue.ScheduledTable);
        }

        MessageStorageSchemaName = Store.SchemaName;

        // GH-7056. A fenced listener without EXECUTE on SYS.DBMS_LOCK would start and never read its queue, so the
        // grant is checked here, once, and a node without it fails to start
        var fenced = Queues
            .Where(x => x.IsListener && x.ListenerScope != ListenerScope.CompetingConsumers &&
                        runtime.Options.Durability.FencesListenerOn(x))
            .Select(x => x.Name)
            .ToArray();

        if (fenced.Length > 0)
        {
            await OracleQueueFence.AssertDatabaseUserMayHoldTheFenceAsync(Store.OracleDataSource, fenced,
                runtime.Cancellation);
        }
    }

    internal MultiTenantedMessageStore? Databases { get; set; }

    internal OracleMessageStore? Store { get; set; }

    public override IEnumerable<PropertyColumn> DiagnosticColumns()
    {
        yield return new PropertyColumn("Name");
        yield return new PropertyColumn("Count", Justify.Right);
        yield return new PropertyColumn("Scheduled", Justify.Right);
    }

    public async Task<DateTimeOffset> SystemTimeAsync()
    {
        OracleDataSource? dataSource = null;
        if (Store is OracleMessageStore store)
        {
            dataSource = store.OracleDataSource;
        }

        await using var conn = await dataSource!.OpenConnectionAsync();
        try
        {
            await using var cmd = conn.CreateCommand("SELECT SYSTIMESTAMP AT TIME ZONE 'UTC' FROM DUAL");
            var raw = await cmd.ExecuteScalarAsync();
            return (DateTimeOffset)raw!;
        }
        finally
        {
            await conn.CloseAsync();
        }
    }
}
