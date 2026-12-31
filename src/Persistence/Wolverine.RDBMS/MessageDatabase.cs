using System.Data;
using ImTools;
using JasperFx.Events.Daemon;
using System.Data.Common;
using JasperFx.Core;
using JasperFx.Core.Reflection;
using JasperFx.Descriptors;
using Microsoft.Extensions.Logging;
using Weasel.Core;
using Weasel.Core.Migrations;
using Wolverine.Persistence;
using Wolverine.Persistence.Durability;
using Wolverine.Persistence.Durability.ScheduledMessageManagement;
using Wolverine.Persistence.Sagas;
using Wolverine.RDBMS.Polling;
using Wolverine.RDBMS.Sagas;
using Wolverine.RDBMS.Transport;
using Wolverine.Runtime;
using Wolverine.Runtime.Agents;
using Wolverine.Transports;
using Wolverine.RDBMS.Deduplication;
using Wolverine.RDBMS.Recurring;
using Wolverine.RDBMS.DynamicListeners;
using DbCommandBuilder = Weasel.Core.DbCommandBuilder;

namespace Wolverine.RDBMS;

public abstract partial class MessageDatabase<T> : DatabaseBase<T>,
    IMessageDatabase, IMessageInbox, IMessageOutbox, IMessageStoreAdmin, IDeadLetters, IScheduledMessages, ISagaSupport, ISagaSchemaSupplier, IExternalDbTransportStore, IPortQualifiedAgentUri, IDatabaseClockSql, IReleaseOutgoingOwnership where T : DbConnection, new()
{
    /// <summary>
    /// GH-4375. The most parameters this provider accepts in one command. Batched durability commands
    /// are split so they never exceed it.
    /// </summary>
    /// <remarks>
    /// The default is SQL Server's 2,100 -- the tightest limit of any provider Wolverine ships -- so a
    /// provider that does not override it chunks more than it strictly needs to and is never wrong.
    /// Getting this too LOW costs an extra round trip; getting it too high throws at the driver, so the
    /// default leans the safe way.
    ///
    /// <para>
    /// Measured against the containers in docker-compose, by walking a multi-row insert across the
    /// boundary: SQL Server 2,100 (349 outgoing envelopes, 233 incoming), SQLite 32,766, MySQL at least
    /// 65,536. PostgreSQL's wire protocol caps it at 65,535.
    /// </para>
    /// </remarks>
    public virtual int MaximumParameterCount => 2100;

    /// <summary>
    /// GH-4375. True when this provider's batched builders use a FIXED number of parameters regardless
    /// of batch size, so no amount of batching can approach <see cref="MaximumParameterCount" />.
    /// PostgreSQL sets this, having moved to <c>unnest</c> in GH-4320.
    /// </summary>
    protected virtual bool BuildsFixedArityBatches => false;

    /// <summary>
    /// GH-6817. True when this provider writes a batch of inbox or outbox rows as ONE multi-row insert
    /// (<see cref="DatabasePersistence.BuildMultiRowIncomingStorageCommand" />) instead of one insert per envelope.
    /// SQLite sets this: Microsoft.Data.Sqlite binds every parameter of a command against every statement in it, so
    /// the statement-per-envelope form is quadratic in the batch size. It still chunks by
    /// <see cref="MaximumParameterCount" />.
    /// </summary>
    protected virtual bool BuildsMultiRowBatches => false;

    /// <summary>
    /// GH-4375. Split a batch so each slice stays under <see cref="MaximumParameterCount" />.
    /// </summary>
    /// <remarks>
    /// Always yields at least one envelope per slice: a single envelope that cannot fit is a problem no
    /// amount of chunking solves, and silently yielding nothing would drop messages.
    /// </remarks>
    /// <summary>
    /// Parameters the driver adds to every command on top of the ones Wolverine builds, kept out of the
    /// <see cref="MaximumParameterCount"/> budget when a batch is chunked
    /// </summary>
    protected const int ReservedDriverParameters = 2;

        protected IEnumerable<ArraySegment<Envelope>> chunkByParameterLimit(Envelope[] envelopes,
        int parametersPerEnvelope, int sharedParameters = 0)
    {
        // The shared parameters have to come off the budget BEFORE the division. Leaving them out puts
        // the chunk boundary exactly one envelope past what fits: the outgoing builder is 6N + 1 (owner
        // is shared), so 2100/6 = 350 chunks to precisely the size that was already known to fail.
        //
        // GH-5167: the budget also keeps back the two arguments SqlClient's sp_executesql call carries alongside the
        // command's own parameters (the statement and the parameter definitions), which count against SQL Server's
        // 2,100. With ten incoming columns, 2100 / 10 chunked to exactly 2,100 command parameters, which SQL Server
        // refuses; nine columns had hidden it (2100 / 9 = 233, 2,097 parameters).
        var budget = Math.Max(1, MaximumParameterCount - sharedParameters - ReservedDriverParameters);
        var perChunk = Math.Max(1, budget / Math.Max(1, parametersPerEnvelope));

        if (envelopes.Length <= perChunk)
        {
            yield return new ArraySegment<Envelope>(envelopes);
            yield break;
        }

        for (var offset = 0; offset < envelopes.Length; offset += perChunk)
        {
            yield return new ArraySegment<Envelope>(envelopes, offset,
                Math.Min(perChunk, envelopes.Length - offset));
        }
    }

    // ReSharper disable once InconsistentNaming
    protected readonly CancellationToken _cancellation;
    private readonly string _outgoingEnvelopeSql;
    protected readonly DatabaseSettings _settings;
    private readonly DbDataSource _dataSource;
    private DatabaseBatcher? _batcher;
    private string _schemaName;

    protected MessageDatabase(DatabaseSettings databaseSettings, DbDataSource dataSource, DurabilitySettings settings,
        ILogger logger, Migrator migrator, IDatabaseProvider provider) : this(databaseSettings, dataSource, settings,
        logger, migrator, provider, true)
    {
    }

    /// <summary>
    /// Pass <c>ownsDataSource: false</c> when the data source belongs to the caller, so that disposing this store
    /// leaves it alone. See <see cref="OwnsDataSource"/>
    /// </summary>
    protected MessageDatabase(DatabaseSettings databaseSettings, DbDataSource dataSource, DurabilitySettings settings,
        ILogger logger, Migrator migrator, IDatabaseProvider provider, bool ownsDataSource) : base(new MigrationLogger(logger),
        databaseSettings.AutoCreate, migrator,
        "WolverineEnvelopeStorage", () => (T)dataSource.CreateConnection())
    {
        OwnsDataSource = ownsDataSource;
        Provider = provider;
        _settings = databaseSettings;
        _settings.Durability = settings;
        _dataSource = dataSource ?? throw new ArgumentNullException(nameof(dataSource));
        Logger = logger;
        _schemaName = databaseSettings.SchemaName ?? settings.MessageStorageSchemaName ?? provider.DefaultDatabaseSchemaName;

        IncomingFullName = this.TableNameFor(DatabaseConstants.IncomingTable);
        OutgoingFullName = this.TableNameFor(DatabaseConstants.OutgoingTable);
        DeduplicationFullName = this.TableNameFor(DeduplicationTableNameFor(settings));
        DeduplicatedResponsesFullName = this.TableNameFor(DatabaseConstants.DeduplicatedResponsesTableName);

        Durability = settings;
        _cancellation = settings.Cancellation;

        // GH-4216: deliberately NOT built here. Durability.EnableInboxPartitioning is not reliably set at
        // construction time -- the batched path reads it per call and got the partitioned shape while this
        // one, built in the constructor, silently kept the unpartitioned statement. Built lazily on first
        // use instead, where the setting is settled.

        _incrementIncomingEnvelopeAttempts =
            $"update {this.TableNameFor(DatabaseConstants.IncomingTable)} set attempts = @attempts where id = @id and {DatabaseConstants.ReceivedAt} = @uri";

        // ReSharper disable once VirtualMemberCallInConstructor
        _outgoingEnvelopeSql = determineOutgoingEnvelopeSql(settings);

        // ReSharper disable once VirtualMemberCallInConstructor
        Nodes = buildNodeStorage(databaseSettings, dataSource)!;

        DataSource = dataSource;

        var descriptor = Describe();

        Id = new DatabaseId(descriptor.ServerName, descriptor.DatabaseName);
        
        var parts = new List<string>
        {
            descriptor.Engine.ToLowerInvariant(),
            descriptor.ServerName.Split(',')[0],
            descriptor.DatabaseName,
            _schemaName
        };

        Role = databaseSettings.Role;

        if (databaseSettings.Role == MessageStoreRole.Main)
        {
            SubjectUri = new Uri("wolverine://messages/main");
        }

        Uri = new Uri($"{PersistenceConstants.AgentScheme}://{parts.Where(x => x.IsNotEmpty()).Join("/")}");

        // GH-5435. Kept for the rare case where two tenant databases share the Uri above and only the port
        // tells them apart. SQL Server spells the port into the server name ("host,port")
        _agentUriPort = descriptor.Port ?? portAfterComma(descriptor.ServerName);
        _agentUriParts = parts.ToArray();

        // Dynamic-listener registry (GH-2685). Only the Main store hosts the registry —
        // ancillary / tenant stores keep the no-op default and never see the
        // wolverine_listeners table provisioned. Gated on the opt-in flag so existing
        // apps see no schema migration churn on upgrade.
        if (settings.EnableDynamicListeners && Role == MessageStoreRole.Main)
        {
            // ReSharper disable once VirtualMemberCallInConstructor
            Listeners = BuildListenerStore();
        }

        // GH-4180. Logical deduplication storage, unlike the listener registry above, is built for
        // EVERY store role rather than only Main. A handler chain carrying an AncillaryStoreType
        // claims its id in that store, so that the claim and the work it guards land in one
        // transaction; a claim that went to the Main store instead could commit while the ancillary
        // transaction rolled back.
        if (settings.MessageDeduplicationMode != MessageDeduplicationMode.None)
        {
            // ReSharper disable once VirtualMemberCallInConstructor
            Deduplication = BuildDeduplicationStore();
        }

        // GH-4742. Every store role, like the deduplication store above.
        if (settings.EnableDeduplicatedResponses)
        {
            _deduplicatedResponses = buildDeduplicatedResponseStore();
        }

        // Recurring-message tracking (see IRecurringMessageStore) — Main store only, like the
        // listener registry: the single cluster-wide recurring agent publishes through the main
        // store, so that is where the bookkeeping beside its inbox lives. Gated on the opt-in
        // flag (flipped by registering the first schedule) so existing apps see no schema
        // migration churn on upgrade.
        if (settings.EnableRecurringMessages && Role == MessageStoreRole.Main)
        {
            // ReSharper disable once VirtualMemberCallInConstructor
            RecurringMessages = BuildRecurringMessageStore();
        }

        // GH-6256. The actor registry: Main store only, behind opts.UseActors(), and only on a provider that creates
        // its tables (see ActorsSupported)
        if (settings.EnableActors && Role == MessageStoreRole.Main && ActorsSupported)
        {
            Actors = new Actors.RdbmsActorStore(_dataSource, QuotedTableNameFor(DatabaseConstants.ActorsTableName),
                QuotedTableNameFor(DatabaseConstants.ActorRemindersTableName), IsUniqueConstraintViolation,
                new Actors.ActorSqlDialect
                {
                    PageWithLimit = ActorQueriesPageWithLimit, ReminderDueTolerance = ActorReminderDueTolerance,
                    CompareTimesAsJulianDays = ActorTimesCompareAsJulianDays
                },
                QuotedTableNameFor(DatabaseConstants.ActorLayoutsTableName));
        }

        // GH-3475. The broker's handles on natively scheduled messages: Main store only, behind its opt-in, and only
        // on a provider that creates the table (see NativeScheduledSupported)
        if (settings.TrackNativeScheduledMessages && Role == MessageStoreRole.Main && NativeScheduledSupported)
        {
            NativeScheduledMessages = this;
        }
    }

    /// <summary>
    /// GH-3475. Does this provider create the <c>wolverine_native_scheduled</c> table? Without it, natively scheduled
    /// messages can only be cancelled from the process that scheduled them
    /// </summary>
    protected virtual bool NativeScheduledSupported => false;

    /// <summary>
    /// GH-4757. Which of the two deduplication tables <paramref name="settings" />' mode uses.
    ///
    /// <para>
    /// The modes do not share a table, and that is deliberate: the hash mode's arbitrating key is a
    /// BINARY column, and moving a primary key onto one is the migration Weasel cannot express under
    /// <c>CreateOrUpdate</c>. Two tables means an application that switches modes leaves the other one
    /// intact -- its claims expiring on their own schedule -- and can switch back without losing any.
    /// </para>
    ///
    /// <para>
    /// Returns the original table's name for <see cref="MessageDeduplicationMode.None" /> too. Nothing
    /// reads it in that mode (no store is built and no table is provisioned), and answering with a name
    /// rather than null keeps every caller free of a null check.
    /// </para>
    /// </summary>
    protected static string DeduplicationTableNameFor(DurabilitySettings settings)
    {
        return settings.MessageDeduplicationMode == MessageDeduplicationMode.CompareByHash
            ? DatabaseConstants.HashedDeduplicationTableName
            : DatabaseConstants.DeduplicationTableName;
    }

    /// <summary>
    /// Factory hook for the per-database <see cref="IDeduplicationStore" /> when
    /// <see cref="DurabilitySettings.MessageDeduplicationMode" /> is set. The default returns
    /// <see cref="RdbmsDeduplicationStore" />, which is portable across every provider that uses
    /// <c>@</c>-prefixed bind variables and <see cref="DbDataSource" />-driven command creation
    /// (Postgres, SqlServer, MySQL, SQLite).
    ///
    /// <para>
    /// Oracle has NO logical deduplication: <c>OracleMessageStore</c> does not derive from this class and
    /// supplies no implementation of its own, so it keeps <see cref="NullDeduplicationStore" /> and a
    /// <c>[Deduplicated]</c> chain on it throws at the first message. That is the intended outcome for an
    /// unsupported store — see <see cref="IDeduplicationStore.Enabled" /> — but it is a gap rather than a
    /// design, and it is tracked separately.
    /// </para>
    /// </summary>
    protected virtual IDeduplicationStore BuildDeduplicationStore()
    {
        return new RdbmsDeduplicationStore(_dataSource,
            QuotedTableNameFor(DeduplicationTableNameFor(Durability)), IsUniqueConstraintViolation,
            BatchedDeleteExpiredDeduplicationClaimsSql, Durability.DeduplicationCleanupBatchSize,
            Durability.MessageDeduplicationMode, DeduplicationClaimConflictClause, Logger);
    }

    /// <summary>
    /// GH-5108. Appended to the deduplication claim INSERT when it runs inside a caller's own transaction
    /// (see <see cref="ITransactionalDeduplicationStore" />), so that an id that is already claimed inserts
    /// nothing rather than raising. Only needed on an engine where a failed statement aborts the whole
    /// transaction; null leaves the duplicate-key error to be classified as usual.
    /// </summary>
    protected virtual string? DeduplicationClaimConflictClause => null;

    /// <summary>
    /// GH-5292. How an envelope address -- <c>received_at</c> on the inbox, <c>destination</c> on the outbox -- is
    /// bound when a statement filters on it. SQL Server stores addresses as varchar, and an nvarchar parameter makes
    /// it convert the column rather than the parameter under a SQL collation, so the recovery page loads scan
    /// instead of seeking on their filtered address indexes
    /// </summary>
    protected virtual DbType AddressParameterType => DbType.String;

    /// <inheritdoc />
    public IDeduplicationStore Deduplication { get; private set; } = NullDeduplicationStore.Instance;

    /// <summary>
    /// Factory hook for the per-database <see cref="IRecurringMessageStore" /> when
    /// <see cref="DurabilitySettings.EnableRecurringMessages" /> is set on a
    /// <see cref="MessageStoreRole.Main" /> store. The default returns
    /// <see cref="RdbmsRecurringMessageStore" />, portable across every provider that uses
    /// <c>@</c>-prefixed bind variables and <see cref="DbDataSource" />-driven command creation
    /// (Postgres, SqlServer, MySQL, SQLite).
    /// </summary>
    protected virtual IRecurringMessageStore BuildRecurringMessageStore()
    {
        return new RdbmsRecurringMessageStore(_dataSource,
            QuotedTableNameFor(DatabaseConstants.RecurringMessagesTableName),
            QuotedTableNameFor(DatabaseConstants.IncomingTable),
            IsUniqueConstraintViolation, Durability);
    }

    /// <inheritdoc />
    public IRecurringMessageStore RecurringMessages { get; private set; } = NullRecurringMessageStore.Instance;

    /// <summary>
    /// GH-6256. Does this provider create the actor registry tables? PostgreSQL and SQL Server do
    /// </summary>
    protected virtual bool ActorsSupported => false;

    /// <summary>
    /// GH-6359. Does this provider page the actor registry with <c>limit ... offset</c> rather than the standard
    /// <c>offset ... fetch next</c> that PostgreSQL and SQL Server accept?
    /// </summary>
    protected virtual bool ActorQueriesPageWithLimit => false;

    /// <summary>
    /// How far the stored time of an actor reminder may be from the time that was written: half of the smallest step the
    /// provider's column keeps, and never less than half a millisecond
    /// </summary>
    protected virtual TimeSpan ActorReminderDueTolerance => TimeSpan.FromTicks(TimeSpan.TicksPerMillisecond / 2);

    /// <summary>
    /// GH-7121. Does this provider keep the due time of an actor reminder as text, so that two times are compared as
    /// instants with <c>julianday()</c>? SQLite only
    /// </summary>
    protected virtual bool ActorTimesCompareAsJulianDays => false;

    /// <inheritdoc />
    public Wolverine.Actors.IActorStore Actors { get; private set; } = Wolverine.Actors.NullActorStore.Instance;

    /// <summary>
    /// Factory hook for constructing the per-database <see cref="IListenerStore"/> when
    /// <see cref="DurabilitySettings.EnableDynamicListeners"/> is set on a
    /// <see cref="MessageStoreRole.Main"/> store. The default returns
    /// <see cref="RdbmsListenerStore"/>, which is portable across providers that use
    /// <c>@</c>-prefixed bind variables and <see cref="DbDataSource"/>-driven command
    /// creation (Postgres, SqlServer, MySQL, SQLite). Oracle's
    /// <c>OracleMessageStore</c> does not inherit from <see cref="MessageDatabase{T}"/>
    /// and supplies its own listener-store implementation directly.
    /// </summary>
    protected virtual IListenerStore BuildListenerStore()
    {
        return new RdbmsListenerStore(_dataSource, QuotedTableNameFor(DatabaseConstants.ListenersTableName),
            IsUniqueConstraintViolation);
    }

    public MessageStoreRole Role { get; private set; }

    /// <summary>
    /// GH-4902. Declared here, where the relational stores implement <see cref="IMessageStore"/>, so a provider can
    /// override it: a property declared only on a derived class would not replace the interface's default.
    /// No preference by default.
    /// </summary>
    public virtual EnvelopeIdGeneration? PreferredEnvelopeIdGeneration => null;

    public override string ToString()
    {
        return $"{Uri} ({Name})";
    }

    public IAgent BuildAgent(IWolverineRuntime runtime)
    {
        return new DurabilityAgent(runtime, this)
        {
            // GH-3376: a tenant database's scheduled job polling belongs to this agent, which managed
            // distribution assigns to exactly one node. Main / ancillary stores keep polling from the
            // node-wide fan-out instead - see StartScheduledJobs() below. GH-6441: this is the only rule for
            // who polls; the legacy IAgentFamily in MessageDatabase.Agents.cs builds its agent here too.
            AutoStartScheduledJobPolling = Role == MessageStoreRole.Tenant
        };
    }

    public Uri Uri { get; protected set; } = new Uri("null://null");

    private readonly int? _agentUriPort;
    private readonly string[] _agentUriParts = [];

    int? IPortQualifiedAgentUri.AgentUriPort => _agentUriPort;

    void IPortQualifiedAgentUri.UsePortQualifiedUri()
    {
        // Only built when two databases collide, so nothing about it can affect a store that never does
        if (_agentUriPort == null || _agentUriParts.Length < 2) return;

        var parts = _agentUriParts.ToArray();
        parts[1] = $"{parts[1]}:{_agentUriPort}";
        Uri = new Uri($"{PersistenceConstants.AgentScheme}://{parts.Where(x => x.IsNotEmpty()).Join("/")}");
    }

    private static int? portAfterComma(string serverName)
    {
        var comma = serverName.IndexOf(',');
        return comma >= 0 && int.TryParse(serverName[(comma + 1)..].Trim(), out var port) ? port : null;
    }
    
    public IWolverineAdvisoryLock AdvisoryLock { get; protected set; } = null!;

    public ILogger Logger { get; }

    public bool HasDisposed { get; protected set; }

    public DbDataSource DataSource { get; }

    /// <summary>
    /// Does this store own the lifetime of its <see cref="DataSource"/>? When <c>false</c>, the data source was
    /// supplied by the caller (or belongs to Marten) and <see cref="DisposeAsync"/> will NOT dispose it -- disposing
    /// an <c>NpgsqlDataSource</c> aborts every physical connection rented from it, including those still in use
    /// elsewhere. Defaults to <c>true</c> for backwards compatibility.
    /// </summary>
    public bool OwnsDataSource { get; }

    public string OutgoingFullName { get; private set; }

    public string IncomingFullName { get; private set; }

    /// <summary>
    /// GH-4505. The rendered identifier for the logical deduplication table, on the same terms as
    /// <see cref="IncomingFullName" />. Exposed so that a store integration can write a claim inside its
    /// OWN transaction — Marten queues an INSERT against this name onto the document session's unit of
    /// work — rather than through <see cref="IDeduplicationStore" />, which opens its own connection and
    /// therefore commits independently of whatever the handler is doing.
    /// </summary>
    public string DeduplicationFullName { get; private set; }

    /// <summary>
    /// GH-5160. The rendered identifier for the <c>[DeduplicatedWithResponse]</c> claims table, on the same terms as
    /// <see cref="DeduplicationFullName" /> and for the same reason: so a store integration can write a claim
    /// inside its own transaction.
    /// </summary>
    public string DeduplicatedResponsesFullName { get; private set; }

    public DurabilitySettings Durability { get; }

    /// <summary>
    /// GH-5022. The SET fragment that restarts an inbox row's <see cref="DurabilitySettings.InboxStaleTime" />
    /// clock when a node claims it: recovery reassignment, or promotion of a due scheduled envelope. The stale
    /// sweep releases owned rows by <c>timestamp</c>, which was only ever the insert default, so a claimed row
    /// kept the age of its first write and was released again at once. Empty unless InboxStaleTime is set,
    /// because the column only exists then; read per statement, never baked into a constructor (GH-4216).
    /// </summary>
    protected string restartIncomingStaleClock => Durability.InboxStaleTime.HasValue
        ? $", {DatabaseConstants.Timestamp} = {currentTimestampSql}"
        : string.Empty;

    /// <summary>
    /// The database's current time, as this provider's <c>timestamp</c> column default writes it
    /// </summary>
    protected virtual string currentTimestampSql => "CURRENT_TIMESTAMP";

    /// <summary>
    /// GH-6823. A SQL expression for "the database's current time, less <paramref name="age" />", on the clock
    /// <see cref="currentTimestampSql" /> reads, so the stale inbox and outbox sweeps and the node record retention
    /// compare the database-written <c>timestamp</c> columns with a cutoff on the same clock. Null when the provider
    /// cannot say, in which case the cutoff is computed from the wall clock as before
    /// </summary>
    protected virtual string? databaseCutoffSql(TimeSpan age) => null;

    string? IDatabaseClockSql.CutoffSql(TimeSpan age) => databaseCutoffSql(age);

    public string Name { get; set; } = TransportConstants.Default;
    public void PromoteToMain(IWolverineRuntime runtime)
    {
        Role = MessageStoreRole.Main;
        Initialize(runtime);
    }

    public void DemoteToAncillary()
    {
        Role = MessageStoreRole.Ancillary;
    }

    public DatabaseSettings Settings => _settings;

    public INodeAgentPersistence Nodes { get; }

    /// <summary>
    /// Set by <see cref="Initialize"/> after <see cref="DurabilitySettings.EnableDynamicListeners"/>
    /// is read off the runtime — defaults to <see cref="NullListenerStore.Instance"/>
    /// when the flag is off so the listener-registry table is never provisioned.
    /// </summary>
    public IListenerStore Listeners { get; protected set; } = NullListenerStore.Instance;

    public IMessageInbox Inbox => this;

    public IMessageOutbox Outbox => this;
    public IDeadLetters DeadLetters => this;

    public string SchemaName
    {
        get => _schemaName;
        set
        {
            _schemaName = value;

            IncomingFullName = QuotedTableNameFor(DatabaseConstants.IncomingTable);
            OutgoingFullName = QuotedTableNameFor(DatabaseConstants.OutgoingTable);
            DeduplicationFullName = QuotedTableNameFor(DeduplicationTableNameFor(Durability));
            DeduplicatedResponsesFullName = QuotedTableNameFor(DatabaseConstants.DeduplicatedResponsesTableName);
        }
    }

    /// <summary>
    /// Returns the schema name properly quoted for use in SQL statements.
    /// Override in derived classes for database-specific quoting (e.g., double quotes for PostgreSQL, square brackets for SQL Server).
    /// </summary>
    protected virtual string QuotedSchemaName => SchemaName;

    /// <summary>
    /// True when this engine has no user-defined schemas and <see cref="SchemaName"/> is a table name
    /// prefix rather than a qualifier. Driven by <see cref="DatabaseSettings.SchemaNameIsTablePrefix"/>;
    /// only SQLite sets it. See GH-3943.
    /// </summary>
    protected bool SchemaNameIsTablePrefix => _settings.SchemaNameIsTablePrefix;

    /// <summary>
    /// The <see cref="MessageDatabaseExtensions.TableNameFor"/> rendering, but with the schema name
    /// quoted per this provider's rules. Prefixed names are single identifiers and are never quoted.
    /// </summary>
    protected string QuotedTableNameFor(string tableName)
    {
        if (SchemaNameIsTablePrefix) return TablePrefixing.Apply(SchemaName, tableName);

        return string.IsNullOrEmpty(SchemaName) ? tableName : $"{QuotedSchemaName}.{tableName}";
    }

    // GH-6906. 1 once the first dropped node record has been logged
    private int _droppedNodeRecordsLogged;

    public Task EnqueueAsync(IDatabaseOperation operation)
    {
        // Really probably only an issue w/ testing, but this lets us ignore
        // log record saving
        if (!Durability.DurabilityAgentEnabled)
        {
            // GH-6906. Dropped on purpose, but say so once: a node record read back as nothing gives no clue why
            if (operation is Wolverine.RDBMS.Durability.PersistNodeRecord &&
                Interlocked.Exchange(ref _droppedNodeRecordsLogged, 1) == 0)
            {
                Logger.LogInformation(
                    "Node records for message store {Identifier} are not being persisted because DurabilitySettings.DurabilityAgentEnabled is false. Turning the durability agent off turns off node record persistence too",
                    Identifier);
            }

            return Task.CompletedTask;
        }

        if (_batcher == null)
        {
            throw new InvalidOperationException($"Message database '{Identifier}' has not yet been initialized for node {Durability.AssignedNodeNumber}");
        }

        return _batcher.EnqueueAsync(operation);
    }

    public abstract Task PollForScheduledMessagesAsync(IWolverineRuntime runtime, ILogger runtimeLogger,
        DurabilitySettings durabilitySettings,
        CancellationToken cancellationToken);

    public void Initialize(IWolverineRuntime runtime)
    {
        if (_batcher != null) return;

        _batcher = new DatabaseBatcher(this, runtime, runtime.Options.Durability.Cancellation);

        if (Role == MessageStoreRole.Main && runtime.Options.Transports.NodeControlEndpoint == null && runtime.Options.Durability.Mode == DurabilityMode.Balanced)
        {
            var transport = new DatabaseControlTransport(this, runtime.Options);
            runtime.Options.Transports.Add(transport);

            runtime.Options.Transports.NodeControlEndpoint = transport.ControlEndpoint;
        }
    }

    public Uri SubjectUri { get; set; } = new Uri("wolverine://messages");

    public IMessageStoreAdmin Admin => this;

    public async Task DrainAsync()
    {
        if (_batcher != null)
        {
            try
            {
                await _batcher!.DrainAsync();
            }
            catch (TaskCanceledException)
            {
            }
        }
    }

    public async ValueTask DisposeAsync()
    {
        if (HasDisposed) return;

        if (AdvisoryLock != null)
        {
            await AdvisoryLock.DisposeAsync();
        }

        if (_batcher != null)
        {
            await _batcher.DisposeAsync();
        }

        // A data source the caller supplied may still be in use elsewhere, so it is the caller's to dispose
        if (OwnsDataSource)
        {
            try
            {
                await DataSource.DisposeAsync();
            }
            catch
            {
                // Not letting this fail out of here
            }
        }

        HasDisposed = true;
    }

    public abstract DbCommandBuilder ToCommandBuilder();

    /// <summary>
    /// Default implementation returns null, meaning "this provider cannot bound the
    /// expired-handled-envelope delete". PostgreSQL and SQL Server override this to enable
    /// batched cleanup. See <see cref="IMessageDatabase.BatchedDeleteExpiredHandledEnvelopesSql"/>.
    /// </summary>
    public virtual string? BatchedDeleteExpiredHandledEnvelopesSql(int batchSize) => null;

    /// <summary>
    /// GH-4180. Provider hook for a BOUNDED delete of expired logical deduplication claims. Null means
    /// "this engine cannot bound it", and the reaper falls back to one unbounded statement. Mirrors
    /// <see cref="BatchedDeleteExpiredHandledEnvelopesSql" />.
    /// </summary>
    public virtual string? BatchedDeleteExpiredDeduplicationClaimsSql(int batchSize) => null;

    /// <summary>
    /// GH-3971. Portable default. PostgreSQL and SQL Server override it with a recursive index
    /// skip-scan, which is what keeps the steady-state cost proportional to the number of DISTINCT
    /// owners (a handful) rather than to the number of rows (millions).
    /// </summary>
    public virtual string DistinctOwnerIdsSql(DbObjectName table)
        => $"select distinct {DatabaseConstants.OwnerId} from {table} where {DatabaseConstants.OwnerId} <> 0";

    /// <summary>
    /// GH-3971: default is null, meaning "this provider cannot bound the release update". PostgreSQL
    /// and SQL Server override. See <see cref="IMessageDatabase.BatchedReleaseOwnershipSql"/>.
    /// </summary>
    public virtual string? BatchedReleaseOwnershipSql(DbObjectName table, string deadOwnerList, int batchSize) => null;

    public abstract Task<bool> ExistsAsync(Envelope envelope, CancellationToken cancellation);

    /// <summary>
    /// GH-4739. The redundant-looking `owner_id &lt;&gt; 0` is what makes the GH-3971 owner index usable here.
    /// That index is FILTERED on `owner_id &lt;&gt; 0`, and SQL Server will not use a filtered index for a
    /// parameterized `owner_id = @owner` because the cached plan has to stay correct for @owner = 0 --
    /// so without the extra clause this update was a clustered index scan of the whole inbox regardless
    /// of the data, measured at 6,748 logical reads against 3 with only 20k retained Handled rows. Same
    /// idiom, same reason, as <see cref="Durability.BumpStaleIncomingEnvelopesOperation"/>. Harmless on
    /// the providers whose owner index is unfiltered, and free insurance on PostgreSQL, where constant
    /// folding saves the predicate today but an Npgsql MaxAutoPrepare generic plan would not.
    ///
    /// Deliberately NOT short-circuited for ownerId == 0: the InboxHealthRestarter probe
    /// (<see cref="Wolverine.Transports.ListeningAgent"/>) passes 0 precisely so this stays a real
    /// round-trip that throws when the store is unreachable.
    /// </summary>
    public async Task ReleaseIncomingAsync(int ownerId, Uri receivedAt)
    {
        if (HasDisposed) return;

        var predicate = $"owner_id = @owner and owner_id <> 0 and {DatabaseConstants.ReceivedAt} = @uri";

        // GH-6142: the update below locks the owner index entries first, and deadlocks with a mark-as-handled
        // for the same rows on the providers that lock index entries
        var impacted = releasesOwnershipByKey
            ? await ((IReleaseOwnershipByKey)this).ReleaseOwnershipByKeyAsync(
                new OwnershipRelease(QuotedTableNameFor(DatabaseConstants.IncomingTable), true, predicate)
                    .With("owner", ownerId)
                    .With("uri", receivedAt.ToString(), AddressParameterType), _cancellation)
            : await _dataSource
                .CreateCommand(
                    $"update {QuotedTableNameFor(DatabaseConstants.IncomingTable)} set owner_id = 0 where {predicate}")
                .With("owner", ownerId)
                .With("uri", receivedAt.ToString(), AddressParameterType)
                .ExecuteNonQueryAsync(_cancellation);

        if (impacted == 0) return;

        Logger.LogInformation("Reassigned {Impacted} incoming messages from {Owner} and endpoint at {Uri} to any node in the durable inbox", impacted, ownerId, receivedAt);
    }

    protected abstract INodeAgentPersistence? buildNodeStorage(DatabaseSettings databaseSettings,
        DbDataSource dataSource);

    public DbCommand CreateCommand(string command)
    {
        return _dataSource.CreateCommand(command);
    }

    public DbCommand CallFunction(string functionName)
    {
        var cmd = CreateCommand(SchemaName + "." + functionName);
        cmd.CommandType = CommandType.StoredProcedure;
        return cmd;
    }

    public new abstract IEnumerable<ISchemaObject> AllObjects();

    public IAgent StartScheduledJobs(IWolverineRuntime runtime)
    {
        var agent = new DurabilityAgent(runtime, this);

        // GH-3376: this node-wide fan-out runs on every node for every known database, outside the
        // agent distribution machinery. Starting a poller here meant every node polled every TENANT
        // database every ScheduledJobPollingTime; the per-database advisory lock deduped the work but
        // not the connection, so each losing node still opened a connection, began a transaction, and
        // rolled back - parking `tenants x nodes` connections, and each added node multiplied the
        // polling load instead of dividing it. Tenant polling now rides the distributed durability
        // agent (BuildAgent above), which managed distribution assigns to exactly one node. That
        // mirrors what the RavenDb and CosmosDb stores already do for the same reason (#2623).
        //
        // Main and ancillary stores deliberately keep polling here, on every node:
        //  - There are a handful of them, and every node already holds connections to them anyway for
        //    heartbeats, leader election, and the control queues, so scoping them saves nothing.
        //  - Polling from here starts immediately at boot. Waiting for leader election and agent
        //    assignment instead would delay scheduled messages by >10s on every startup.
        //
        // Hosts with durability agents turned off have no NodeAgentController and so never build a
        // durability agent. For them this fan-out is the only scheduled message pump, whatever the role.
        if (!runtime.Options.Durability.DurabilityAgentEnabled || Role != MessageStoreRole.Tenant)
        {
            agent.StartScheduledJobPolling();
        }

        return agent;
    }

    protected abstract Task<bool> TryAttainLockAsync(int lockId, T connection, CancellationToken token);

    /// <summary>
    /// Releases a previously-acquired session-scoped advisory lock. Default
    /// implementation is a no-op for providers (e.g., SQLite) where the lock
    /// is automatically released when the connection closes.
    /// </summary>
    protected virtual Task ReleaseLockAsync(int lockId, T connection, CancellationToken token)
    {
        return Task.CompletedTask;
    }

    /// <summary>
    ///     GH-5962. The inbox and outbox rows of one handler's durable outgoing messages in one transaction, so
    ///     either all of them are stored or none is. The outbox rows take this store's own outgoing owner, as
    ///     they do in every other transaction this database enlists in
    /// </summary>
    public async Task StoreEnvelopesAsync(IReadOnlyList<Envelope> incoming, IReadOnlyList<Envelope> outgoing,
        int outgoingOwnerId)
    {
        if (incoming.Count == 0 && outgoing.Count == 0) return;

        await using var conn = CreateConnection();
        await conn.OpenAsync(_cancellation);
        await using var tx = await conn.BeginTransactionAsync(_cancellation);

        if (incoming.Count > 0)
        {
            await StoreIncomingAsync(tx, incoming as Envelope[] ?? incoming.ToArray());
        }

        if (outgoing.Count > 0)
        {
            await StoreOutgoingAsync(tx, outgoing as Envelope[] ?? outgoing.ToArray());
        }

        await tx.CommitAsync(_cancellation);

        foreach (var envelope in incoming) envelope.WasPersistedInInbox = true;
    }

    public async ValueTask<ISagaStorage<TId, TSaga>> EnrollAndFetchSagaStorage<TId, TSaga>(MessageContext context) where TSaga : Saga
    {
        if (writesActorWhenSaved<TSaga>()) return await enrollLateAsync(context, SagaSchemaFor<TSaga, TId>());

        var conn = CreateConnection();
        await conn.OpenAsync(_cancellation);
        try
        {
            var tx = await conn.BeginTransactionAsync(_cancellation);
        
            var schema = SagaSchemaFor<TSaga, TId>();

            var transaction = new DatabaseEnvelopeTransaction(this, tx);
            await context.EnlistInOutboxAsync(transaction);
            return new DatabaseSagaStorage<TId, TSaga>(conn, tx, schema) { Database = this, Context = context };
        }
        catch (Exception)
        {
            await conn.CloseAsync();
            throw;
        }
    }

    /// <summary>
    ///     GH-7117. True for a database with a single writer: an actor's message then takes the write lock when the actor
    ///     is saved instead of before its handler runs. See <see cref="LateWriteSagaStorage{TId,TSaga}" />
    /// </summary>
    internal virtual bool HasSingleWriter => false;

    /// <summary>
    ///     GH-7117. Begin the short transaction an actor is loaded in when <see cref="HasSingleWriter" /> is true
    /// </summary>
    internal virtual ValueTask<DbTransaction> BeginLoadingActorAsync(DbConnection connection,
        IDatabaseSagaSchema schema, CancellationToken token) => connection.BeginTransactionAsync(token);

    private bool writesActorWhenSaved<TSaga>() =>
        HasSingleWriter && Wolverine.Actors.ActorTypes.IsActorType(typeof(TSaga));

    private async ValueTask<ISagaStorage<TId, TSaga>> enrollLateAsync<TId, TSaga>(MessageContext context,
        IDatabaseSagaSchema<TId, TSaga> schema) where TSaga : Saga
    {
        var storage = new LateWriteSagaStorage<TId, TSaga>(this, CreateConnection(), schema, BeginLoadingActorAsync)
            { Context = context };
        await context.EnlistInOutboxAsync(storage);
        return storage;
    }

    public abstract IDatabaseSagaSchema<TId, TSaga> SagaSchemaFor<TSaga, TId>() where TSaga : Saga;

    private ImHashMap<Type, SagaTableDefinition> _sagaDefinitions = ImHashMap<Type, SagaTableDefinition>.Empty;

    /// <summary>
    ///     GH-5298. Remember the saga registrations (<c>AddSagaType</c>) so every path that builds a saga
    ///     schema uses the registered table name rather than the convention name.
    /// </summary>
    protected void RegisterSagaDefinition(SagaTableDefinition definition)
    {
        _sagaDefinitions = _sagaDefinitions.AddOrUpdate(definition.SagaType, definition);
    }

    /// <summary>
    ///     The registered definition for a saga type, or the convention-named one if it was not registered.
    /// </summary>
    protected SagaTableDefinition SagaDefinitionFor(Type sagaType)
    {
        return _sagaDefinitions.TryFind(sagaType, out var definition)
            ? definition
            : new SagaTableDefinition(sagaType, null);
    }

    /// <summary>
    ///     GH-4805. Keyed by (saga type, identity type) rather than saga type alone: the per-store
    ///     <c>_sagaStorage</c> caches key on the saga type and then re-check the cast, which silently
    ///     rebuilds on a mismatch. Nothing stops a saga type being asked for under two identity types in
    ///     the same process, and a tuple key makes that cheap instead of pathological.
    /// </summary>
    private ImHashMap<(Type, Type), IDatabaseSagaSchema> _factoryBuiltSagaSchemas =
        ImHashMap<(Type, Type), IDatabaseSagaSchema>.Empty;

    /// <summary>
    ///     GH-4805. The Native AOT-safe twin of <see cref="EnrollAndFetchSagaStorage{TId,TSaga}(MessageContext)" />:
    ///     identical connection, transaction and outbox handling, but the schema comes from a factory the
    ///     caller supplies rather than from the <c>abstract</c> generic <see cref="SagaSchemaFor{TSaga,TId}" />,
    ///     whose generic-virtual dispatch NativeAOT cannot resolve. See <see cref="ISagaSchemaSupplier" />
    ///     for the measurement behind that.
    /// </summary>
    public async ValueTask<ISagaStorage<TId, TSaga>> EnrollAndFetchSagaStorage<TId, TSaga>(
        MessageContext context,
        Func<SagaTableDefinition, DatabaseSettings, IDatabaseSagaSchema<TId, TSaga>> factory) where TSaga : Saga
    {
        if (writesActorWhenSaved<TSaga>()) return await enrollLateAsync(context, sagaSchemaFromFactory(factory));

        var conn = CreateConnection();
        await conn.OpenAsync(_cancellation);
        try
        {
            var tx = await conn.BeginTransactionAsync(_cancellation);

            var schema = sagaSchemaFromFactory(factory);

            var transaction = new DatabaseEnvelopeTransaction(this, tx);
            await context.EnlistInOutboxAsync(transaction);
            return new DatabaseSagaStorage<TId, TSaga>(conn, tx, schema) { Database = this, Context = context };
        }
        catch (Exception)
        {
            await conn.CloseAsync();
            throw;
        }
    }

    private IDatabaseSagaSchema<TId, TSaga> sagaSchemaFromFactory<TId, TSaga>(
        Func<SagaTableDefinition, DatabaseSettings, IDatabaseSagaSchema<TId, TSaga>> factory) where TSaga : Saga
    {
        var key = (typeof(TSaga), typeof(TId));

        if (_factoryBuiltSagaSchemas.TryFind(key, out var cached))
        {
            return (IDatabaseSagaSchema<TId, TSaga>)cached;
        }

        // The table NAME is part of SagaTableDefinition, so a saga registered with AddSagaType<T>(tableName)
        // must reach its registered definition here too, or this path silently uses the convention name
        // (GH-5298). Falls back to the convention for a saga that was never registered.
        var schema = factory(SagaDefinitionFor(typeof(TSaga)), _settings);

        // Plain assignment, not CompareExchange: a race here builds one extra schema object and the loser
        // is discarded, which is exactly how the per-store caches already behave.
        _factoryBuiltSagaSchemas = _factoryBuiltSagaSchemas.AddOrUpdate(key, schema);

        return schema;
    }
}