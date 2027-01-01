using JasperFx;
using JasperFx.Core;
using Npgsql;
using Spectre.Console;
using Weasel.Postgresql;
using Wolverine.Configuration;
using Wolverine.RDBMS;
using Wolverine.RDBMS.MultiTenancy;
using Wolverine.Runtime;
using Wolverine.Runtime.Agents;
using Wolverine.Transports;
using MultiTenantedMessageStore = Wolverine.Persistence.Durability.MultiTenantedMessageStore;

namespace Wolverine.Postgresql.Transport;

public class PostgresqlTransport : BrokerTransport<PostgresqlQueue>, ITransportConfiguresRuntime, IAgentFamilySource,
    IResolveSingleNodeListenerAddress
{
    public const string ProtocolName = "postgresql";

    public PostgresqlTransport() : base(ProtocolName, "PostgreSQL Transport", [ProtocolName])
    {
        Queues = new LightweightCache<string, PostgresqlQueue>(name => new PostgresqlQueue(name, this));
    }

    public override Uri ResourceUri => new Uri("postgresql-transport://");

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

    private string _messageStorageSchemaName = "public";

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

    /// <summary>
    ///     Enables PostgreSQL LISTEN/NOTIFY wakeups for native queues. This holds one dedicated
    ///     PostgreSQL connection per active Npgsql data source (typically one per queue database) and
    ///     application process. Queue polling remains enabled as a recovery path. Configure before startup.
    /// </summary>
    public bool EnableQueueNotifications { get; set; }

    internal PostgresqlQueueNotificationManager QueueNotificationManager { get; } = new();

    public async ValueTask ConfigureAsync(IWolverineRuntime runtime)
    {
        // GH-5511. Before the first queue table is built: RestoreV6Defaults() gives new queue tables the 6.x layout
        ResolveQueueV6Defaults(runtime.Options);

        // This is important, let the Postgres queues get built automatically
        AutoProvision = AutoProvision || runtime.Options.AutoBuildMessageStorageOnStartup != AutoCreate.None;
        var stores = await runtime.Stores.FindAllAsync<PostgresqlMessageStore>();
        if (!stores.Any())
        {
            throw new InvalidOperationException(
                $"The PostgreSQL transport is configured for usage, but the envelope storage is incompatible: {runtime.Storage}");
        }

        foreach (var store in stores)
        {
            foreach (var queue in Queues)
            {
                store.AddTable(queue.QueueTable);
                store.AddTable(queue.ScheduledTable);
            }
        }

        if (runtime.Storage is PostgresqlMessageStore s)
        {
            Store = s;
        }
        else if (runtime.Storage is MultiTenantedMessageStore mt)
        {
            if (mt.Main is PostgresqlMessageStore p)
            {
                Store = p;
                Databases = mt;
            }
        }

        // #3248 — the Main envelope store is a different engine (e.g. a host that persists to SQL Server
        // but wires a PostgreSQL queue transport). Bind to a same-engine store registered as Ancillary
        // instead of throwing — the transport's queue tables only need a PostgreSQL database, not the Main
        // store, and the loop above already provisioned them in every same-engine store. A host can carry
        // several same-engine stores (e.g. a primary + ancillary document store on the same server); they
        // are co-located in practice, so the first is a safe binding. Same fallback as ConnectAsync.
        if (Store == null && stores.Count > 0)
        {
            Store = stores[0];
        }

        if (Store == null)
        {
            throw new InvalidOperationException(
                "The PostgreSQL transport requires at least one PostgreSQL-backed message store (the Main store, " +
                "or an Ancillary store registered with role: MessageStoreRole.Ancillary), but the envelope " +
                $"storage is incompatible: {runtime.Storage}");
        }

        // The senders and listeners read and write the inbox and outbox of the store the transport is bound
        // to. This used to take the schema of whichever PostgreSQL store came LAST, so a host with an
        // ancillary store in another schema moved its outgoing rows from a table they were never written to
        // ("No matching outgoing envelope") -- found while reproducing GH-5040
        MessageStorageSchemaName = Store.SchemaName;
    }

    public LightweightCache<string, PostgresqlQueue> Queues { get; }

    private bool? _enableDeterministicQueueOrdering;

    /// <summary>
    ///     Use persistent sequence values to break timestamp ties when dequeueing PostgreSQL queue
    ///     messages, through a <c>queue_order</c> identity column and index on the ready and scheduled
    ///     queue tables. It applies to queues managed by this transport, including tenant databases.
    ///     Configure it before startup; changing it at runtime is not supported.
    ///     <para>
    ///         GH-5192: on by default from 7.0 for the queue tables Wolverine creates. An existing queue
    ///         table without the column keeps its layout and is dequeued in timestamp order, because adding
    ///         an identity to it rewrites the table under an exclusive lock. Setting this to <c>true</c>
    ///         explicitly migrates existing tables as well, as in 6.x. <c>RestoreV6Defaults()</c> or
    ///         <see cref="PostgresqlPersistenceExpression.DisableDeterministicQueueOrdering" /> turns it off.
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

    protected override IEnumerable<PostgresqlQueue> endpoints()
    {
        return Queues;
    }

    public override string SanitizeIdentifier(string identifier)
    {
        return identifier.Replace('-', '_').ToLowerInvariant();
    }

    /// <summary>
    ///     GH-4296. With multi-tenancy by database, the listener registered for a queue is a single
    ///     <see cref="MultiTenantedQueueListener"/> sitting at the bare "postgresql://queue" address, while the
    ///     per-database listeners underneath it stamp "postgresql://queue/database" onto every envelope they
    ///     receive. Map the second shape back to the first so that inbox recovery can find the listener an
    ///     orphaned row belongs to. Exclusive queues are excluded on purpose: those listen through the sticky
    ///     per-tenant agents, which DO register the per-database address themselves.
    /// </summary>
    public override Uri? TryResolveListenerAddress(Uri receivedAt)
    {
        if (Databases == null) return null;
        if (receivedAt.Scheme != Protocol) return null;

        var queueName = SanitizeIdentifier(receivedAt.Host);
        if (!Queues.Contains(queueName)) return null;

        var queue = Queues[queueName];
        if (queue.ListenerScope == ListenerScope.Exclusive) return null;

        // Already the address the queue endpoint itself is registered under, so there is nothing to translate
        return queue.Uri == receivedAt ? null : queue.Uri;
    }

    /// <summary>
    ///     GH-7163. The per-database address of an exclusive queue belongs to the queue: its sticky listener agent for
    ///     that database is a single node listener that recovers those rows itself, on whichever node runs it. Without
    ///     this, the durability agent on a node that does not run it recovered them into a local queue
    /// </summary>
    Uri? IResolveSingleNodeListenerAddress.TryResolveSingleNodeListenerAddress(Uri receivedAt)
    {
        if (Databases == null) return null;
        if (receivedAt.Scheme != Protocol) return null;

        var queueName = SanitizeIdentifier(receivedAt.Host);
        if (!Queues.Contains(queueName)) return null;

        var queue = Queues[queueName];
        if (queue is not { IsListener: true, ListenerScope: ListenerScope.Exclusive }) return null;

        return queue.Uri == receivedAt ? null : queue.Uri;
    }

    protected override PostgresqlQueue findEndpointByUri(Uri uri)
    {
        // A queue reached ONLY by Uri (e.g. ListenForMessagesFrom on "postgresql://my-queue-name")
        // bypasses the fluent API's MaybeCorrectName, and the raw name is interpolated into the
        // wolverine_queue_* table names — a dash produced invalid, unquoted DDL. Correct the name
        // at lookup like the Oracle transport does (GH-3820): SanitizeIdentifier, NOT
        // MaybeCorrectName, which would prepend an IdentifierPrefix a second time on a Uri built
        // from an already-corrected name. SanitizeIdentifier is idempotent for fluent-registered
        // queues.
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

        if (runtime.Storage is PostgresqlMessageStore store)
        {
            Store = store;
        }
        else if (runtime.Storage is MultiTenantedMessageStore mt && mt.Main is PostgresqlMessageStore s)
        {
            Store = s;
            Databases = mt;
        }
        else
        {
            // #3248 — the Main envelope store is a different engine (e.g. a host that persists to SQL
            // Server but wires a PostgreSQL queue transport). The transport's queue tables only need a
            // PostgreSQL database, not the Main store, so bind to a same-engine store registered as
            // Ancillary (see MessageStoreRole.Ancillary / role: passthrough) instead of throwing.
            var postgresStores = await runtime.Stores.FindAllAsync<PostgresqlMessageStore>();
            if (postgresStores.Count > 0)
            {
                Store = postgresStores[0];
            }
            else
            {
                throw new ArgumentOutOfRangeException(
                    "The PostgreSQL transport requires at least one PostgreSQL-backed message store (the Main " +
                    "store, or an Ancillary store registered with role: MessageStoreRole.Ancillary), but found none.");
            }
        }

        // This is de facto a little environment test
        await runtime.Storage.Admin.CheckConnectivityAsync(CancellationToken.None);
    }

    internal MultiTenantedMessageStore? Databases { get; set; }

    internal PostgresqlMessageStore? Store { get; set; }

    public override IEnumerable<PropertyColumn> DiagnosticColumns()
    {
        yield return new PropertyColumn("Name");
        yield return new PropertyColumn("Count", Justify.Right);
        yield return new PropertyColumn("Scheduled", Justify.Right);

    }

    public async Task<DateTimeOffset> SystemTimeAsync()
    {
        NpgsqlDataSource? dataSource = null;
        if (Store is PostgresqlMessageStore store)
        {
            dataSource = store.NpgsqlDataSource;
        }

        await using var conn = await dataSource!.OpenConnectionAsync();
        try
        {
            // GH-4663: `(now())::timestamp` drops the offset and yields the session's *local* wall clock,
            // which this then relabelled as UTC. Read the timestamptz instead, so the instant survives a
            // server whose time zone is not UTC. Read through GetFieldValue<DateTimeOffset> rather than
            // ExecuteScalar: Npgsql materialises timestamptz as a DateTime with Kind = Utc by default,
            // which the cast would reject.
            await using var cmd = conn.CreateCommand("select now()");
            await using var reader = await cmd.ExecuteReaderAsync();
            await reader.ReadAsync();
            return (await reader.GetFieldValueAsync<DateTimeOffset>(0)).ToUniversalTime();
        }
        finally
        {
            await conn.CloseAsync();
        }
    }

    IEnumerable<IAgentFamily> IAgentFamilySource.BuildAgentFamilySources(IWolverineRuntime runtime)
    {
        if (runtime.Storage is not MultiTenantedMessageStore)
        {
            yield break;
        }

        if (Queues.Any(x => x is { IsListener: true, ListenerScope: ListenerScope.Exclusive }))
        {
            yield return new StickyPostgresqlQueueListenerAgentFamily(runtime);
        }
    }
}
