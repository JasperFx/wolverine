using System.Text.Json;
using System.Data.Common;
using JasperFx;
using JasperFx.Core;
using JasperFx.MultiTenancy;
using Microsoft.Extensions.DependencyInjection;
using Microsoft.Extensions.Logging;
using Weasel.Core.Migrations;
using Wolverine.Configuration;
using Wolverine.ErrorHandling;
using Wolverine.Persistence.Durability;
using Wolverine.Persistence.Sagas;
using Wolverine.RDBMS;
using Wolverine.RDBMS.MultiTenancy;
using Wolverine.RDBMS.Sagas;
using Wolverine.Runtime;
using Wolverine.Sqlite.Transport;

namespace Wolverine.Sqlite;

public interface ISqliteBackedPersistence
{
    /// <summary>
    /// Enable and configure the SQLite backed messaging transport
    /// </summary>
    /// <param name="configure">Optional configuration of the SQLite backed messaging transport</param>
    /// <returns></returns>
    ISqliteBackedPersistence EnableMessageTransport(Action<SqlitePersistenceExpression>? configure = null);

    /// <summary>
    /// Tell Wolverine that the persistence service (EF Core DbContext? Something else?) of the given
    /// type should be enrolled in envelope storage with this SQLite database
    /// </summary>
    /// <param name="type"></param>
    /// <returns></returns>
    ISqliteBackedPersistence Enroll(Type type);

    /// <summary>
    /// Tell Wolverine that the persistence service (EF Core DbContext? Something else?) of the given
    /// type should be enrolled in envelope storage with this SQLite database
    /// </summary>
    /// <param name="type"></param>
    /// <returns></returns>
    ISqliteBackedPersistence Enroll<T>();

    /// <summary>
    /// By default, Wolverine takes the AutoCreate settings from JasperFxOptions, but
    /// you can override the application default for just the SQLite backed queues
    /// and envelope storage tables
    /// </summary>
    /// <param name="autoCreate"></param>
    /// <returns></returns>
    ISqliteBackedPersistence OverrideAutoCreateResources(AutoCreate autoCreate);

    /// <summary>
    ///     Supply <see cref="JsonSerializerOptions" /> for lightweight saga state. Required under Native
    ///     AOT, where reflection-based <c>System.Text.Json</c> is disabled: pass options whose
    ///     <c>TypeInfoResolver</c> is a source-generated <c>JsonSerializerContext</c> covering every saga
    ///     type this application persists.
    /// </summary>
    /// <remarks>
    ///     GH-4805. Before this, saga state went through <c>JsonSerializerOptions.Default</c>, which an
    ///     application cannot configure — so a published native image threw
    ///     <c>Reflection-based serialization has been disabled for this application</c> on the first saga
    ///     insert with no way to intervene.
    /// </remarks>
    ISqliteBackedPersistence UseSagaSerializerOptions(JsonSerializerOptions options);

    /// <summary>
    /// Names the envelope storage tables (the transactional inbox/outbox). SQLite has no schemas, so
    /// this is a <b>table name prefix</b> rather than a qualifier: <c>"reporting"</c> gives you
    /// <c>reporting_wolverine_incoming_envelopes</c> and friends, which is what lets logically
    /// separate Wolverine table sets share one database file. The default is <c>main</c>, which
    /// prefixes nothing. See GH-3943.
    /// </summary>
    /// <param name="schemaName"></param>
    /// <returns></returns>
    ISqliteBackedPersistence SchemaName(string schemaName);

    /// <summary>
    /// Override the database advisory lock number that Wolverine uses to grant temporary, exclusive
    /// access to execute scheduled messages for this application. This is normally done by using a deterministic
    /// hash of the Wolverine envelope schema name
    /// </summary>
    /// <param name="lockId"></param>
    /// <returns></returns>
    ISqliteBackedPersistence OverrideScheduledJobLockId(int lockId);

    /// <summary>
    /// Should Wolverine provision SQLite command queues for this Wolverine application? The default is true,
    /// but these queues are unnecessary if using an external broker for Wolverine command queues
    /// </summary>
    /// <param name="enabled"></param>
    /// <returns></returns>
    ISqliteBackedPersistence EnableCommandQueues(bool enabled);

    /// <summary>
    /// Opt into using static per-tenant database multi-tenancy with separate SQLite files.
    /// </summary>
    /// <param name="configure"></param>
    /// <returns></returns>
    ISqliteBackedPersistence RegisterStaticTenants(Action<StaticConnectionStringSource> configure);

    /// <summary>
    /// Opt into multi-tenancy with separate SQLite files using your own strategy for finding
    /// the right connection string for a given tenant id.
    /// </summary>
    /// <param name="tenantSource"></param>
    /// <returns></returns>
    ISqliteBackedPersistence RegisterTenants(ITenantedSource<string> tenantSource);

    /// <summary>
    /// Opt into multi-tenancy with separate SQLite files using a master table lookup of tenant id
    /// to connection string controlled by Wolverine.
    /// </summary>
    /// <param name="configure">Register default tenant connection strings to seed the table.</param>
    /// <returns></returns>
    ISqliteBackedPersistence UseMasterTableTenancy(Action<StaticConnectionStringSource> configure);
}

/// <summary>
///     Activates the SQLite backed message persistence
/// </summary>
internal class SqliteBackedPersistence : ISqliteBackedPersistence, IWolverineExtension
{
    private readonly WolverineOptions _options;

    public SqliteBackedPersistence(DurabilitySettings settings, WolverineOptions options)
    {
        _options = options;
        EnvelopeStorageSchemaName = settings.MessageStorageSchemaName ?? "main";
    }

    internal bool AlreadyIncluded { get; set; }

    internal WolverineOptions Options => _options;

    public DbDataSource? DataSource { get; set; }
    public string? ConnectionString { get; set; }

    /// <summary>
    /// GH-5127. Set by PersistMessagesWithSqliteUsingNamedConnection(): the connection string is resolved from
    /// IConfiguration once the container exists, so <see cref="ConnectionString"/> is still empty at configuration time
    /// </summary>
    internal NamedConfigurationDependency? NamedConnection { get; set; }

    /// <summary>
    /// The connection information is not known until the container exists
    /// </summary>
    private bool resolvesConnectionLater => NamedConnection != null;

    private void resolveDeferredConnection(IServiceProvider services)
    {
        if (NamedConnection != null)
        {
            services.GetService<IWolverineRuntime>()?.EnsureNamedConnectionStringsApplied();
        }
    }

    private string _envelopeStorageSchemaName = null!;

    public string EnvelopeStorageSchemaName
    {
        get => _envelopeStorageSchemaName;
        set
        {
            SchemaNameValidation.AssertValid(value, nameof(EnvelopeStorageSchemaName));
            _envelopeStorageSchemaName = value;
        }
    }

    public AutoCreate AutoCreate { get; set; } = JasperFx.AutoCreate.CreateOrUpdate;

    /// <summary>
    ///     Is this database exposing command queues?
    /// </summary>
    public bool CommandQueuesEnabled { get; set; } = true;

    private int _scheduledJobLockId = 0;

    public int ScheduledJobLockId
    {
        get
        {
            if (_scheduledJobLockId > 0) return _scheduledJobLockId;

            return $"{EnvelopeStorageSchemaName}:scheduled-jobs".GetDeterministicHashCode();
        }
        set { _scheduledJobLockId = value; }
    }

    public void Configure(WolverineOptions options)
    {
        if (ConnectionString.IsEmpty() && DataSource == null && !resolvesConnectionLater)
        {
            throw new InvalidOperationException(
                "The SQLite backed persistence needs to at least have either a connection string or DbDataSource defined for the main envelope database");
        }

        if (resolvesConnectionLater)
        {
            // GH-5127. The connection information only exists once the container does
            options.Services.AddSingleton(s =>
            {
                resolveDeferredConnection(s);
                return buildMainDatabaseSettings();
            });
        }
        else
        {
            options.Services.AddSingleton(buildMainDatabaseSettings());
        }

        // GH-7095. A lightweight saga's or an actor's generated handler names this package's DatabaseSagaSchema, and the
        // application's own assemblies do not have to reference this one: a module or a test library may configure it
        options.CodeGeneration.ReferenceAssembly(GetType().Assembly);

        options.CodeGeneration.AddPersistenceStrategy<LightweightSagaPersistenceFrameProvider>();
        options.CodeGeneration.Sources.Add(new DatabaseBackedPersistenceMarker());
        options.CodeGeneration.Sources.Add(new SagaStorageVariableSource());

        options.Services.AddSingleton<IMessageStore>(s => BuildMessageStore(s.GetRequiredService<IWolverineRuntime>()));

        options.Services.AddSingleton<IDatabaseSource, MessageDatabaseDiscovery>();

        if (_transportConfigurations.Any())
        {
            var transport = options.Transports.GetOrCreate<SqliteTransport>();

            var expression = new SqlitePersistenceExpression(transport, options);
            foreach (var transportConfiguration in _transportConfigurations)
            {
                transportConfiguration(expression);
            }
        }

        // CritterWatch / saga-explorer diagnostic surface — every saga
        // persisted via Wolverine's lightweight (SQLite-backed) saga
        // storage is owned by this provider. The runtime aggregator
        // picks this up alongside any Marten / EF Core / RavenDB
        // diagnostics in mixed-storage hosts.
        options.Services.AddSingleton<Wolverine.Persistence.Sagas.ISagaStoreDiagnostics>(s =>
            Wolverine.RDBMS.Sagas.DatabaseSagaStoreDiagnostics.For(
                s.GetRequiredService<IWolverineRuntime>(),
                s.GetRequiredService<IMessageStore>()));
    }

    public IMessageStore BuildMessageStore(IWolverineRuntime runtime)
    {
        resolveDeferredConnection(runtime.Services);
        var settings = buildMainDatabaseSettings();

        var sagaTables = runtime.Services.GetServices<SagaTableDefinition>().ToArray();

        // Only a data source built here from the connection string is Wolverine's to dispose. One passed to
        // PersistMessagesWithSqlite(DbDataSource) belongs to the caller
        var ownsMainSource = DataSource == null;
        var mainSource = DataSource ?? new WolverineSqliteDataSource(ConnectionString!);
        var logger = runtime.LoggerFactory.CreateLogger<SqliteMessageStore>();

        if (UseMasterTableTenancy)
        {
            var defaultStore = new SqliteMessageStore(settings, runtime.DurabilitySettings, mainSource,
                logger, sagaTables, ownsMainSource);

            ConnectionStringTenancy = new MasterTenantSource(defaultStore, runtime.Options);

            return new MultiTenantedMessageStore(defaultStore, runtime,
                new SqliteTenantedMessageStore(runtime, this, sagaTables));
        }

        if (ConnectionStringTenancy != null)
        {
            var defaultStore = new SqliteMessageStore(settings, runtime.DurabilitySettings, mainSource,
                logger, sagaTables, ownsMainSource);

            return new MultiTenantedMessageStore(defaultStore, runtime,
                new SqliteTenantedMessageStore(runtime, this, sagaTables));
        }

        return new SqliteMessageStore(settings, runtime.DurabilitySettings, mainSource,
            logger, sagaTables, ownsMainSource);
    }

    public MessageStoreRole Role { get; set; } = MessageStoreRole.Main;

    private DatabaseSettings buildMainDatabaseSettings()
    {
        var settings = new DatabaseSettings
        {
            CommandQueuesEnabled = CommandQueuesEnabled,
            Role = Role,
            ConnectionString = ConnectionString,
            DataSource = DataSource,
            ScheduledJobLockId = ScheduledJobLockId,
            SchemaName = EnvelopeStorageSchemaName,
            // GH-3943: SQLite has no schemas. The name is folded into the table names as a prefix.
            SchemaNameIsTablePrefix = true,
            AddTenantLookupTable = UseMasterTableTenancy,
            TenantConnections = TenantConnections,
            // Propagate the AutoCreate override (see #2780).
            AutoCreate = AutoCreate,
            // GH-4805. The saga schemas read their serializer options from here and nowhere else.
            SagaSerializerOptions = SagaSerializerOptions
        };
        return settings;
    }

    private List<Action<SqlitePersistenceExpression>> _transportConfigurations = new();

    public ISqliteBackedPersistence EnableMessageTransport(Action<SqlitePersistenceExpression>? configure = null)
    {
        if (configure != null)
        {
            if (AlreadyIncluded)
            {
                var transport = _options.Transports.GetOrCreate<SqliteTransport>();

                var expression = new SqlitePersistenceExpression(transport, _options);
                configure(expression);
            }
            else
            {
                _transportConfigurations.Add(configure);
            }
        }
        return this;
    }

    public ISqliteBackedPersistence Enroll(Type type)
    {
        _options.Services.AddSingleton<AncillaryMessageStore>(s => new(type, BuildMessageStore(s.GetRequiredService<IWolverineRuntime>())));

        return this;
    }

    public ISqliteBackedPersistence Enroll<T>()
    {
        return Enroll(typeof(T));
    }

    ISqliteBackedPersistence ISqliteBackedPersistence.OverrideAutoCreateResources(AutoCreate autoCreate)
    {
        AutoCreate = autoCreate;
        return this;
    }

    ISqliteBackedPersistence ISqliteBackedPersistence.UseSagaSerializerOptions(JsonSerializerOptions options)
    {
        SagaSerializerOptions = options ?? throw new ArgumentNullException(nameof(options));
        return this;
    }

    /// <summary>
    ///     GH-4805. Stamped onto <see cref="DatabaseSettings.SagaSerializerOptions" /> when the store is
    ///     built, which is the only object the saga schemas can read it from.
    /// </summary>
    internal JsonSerializerOptions? SagaSerializerOptions { get; private set; }

    ISqliteBackedPersistence ISqliteBackedPersistence.SchemaName(string schemaName)
    {
        EnvelopeStorageSchemaName = schemaName;
        return this;
    }

    ISqliteBackedPersistence ISqliteBackedPersistence.OverrideScheduledJobLockId(int lockId)
    {
        _scheduledJobLockId = lockId;
        return this;
    }

    ISqliteBackedPersistence ISqliteBackedPersistence.EnableCommandQueues(bool enabled)
    {
        CommandQueuesEnabled = enabled;
        return this;
    }

    public ITenantedSource<string>? ConnectionStringTenancy { get; set; }

    public bool UseMasterTableTenancy { get; set; }

    public StaticConnectionStringSource? TenantConnections { get; set; }

    ISqliteBackedPersistence ISqliteBackedPersistence.RegisterStaticTenants(Action<StaticConnectionStringSource> configure)
    {
        var source = new StaticConnectionStringSource();
        configure(source);

        validateTenantConnectionStrings(source);

        ConnectionStringTenancy = source;

        return this;
    }

    ISqliteBackedPersistence ISqliteBackedPersistence.RegisterTenants(ITenantedSource<string> tenantSource)
    {
        validateTenantConnectionStrings(tenantSource);

        ConnectionStringTenancy = tenantSource;
        return this;
    }

    ISqliteBackedPersistence ISqliteBackedPersistence.UseMasterTableTenancy(
        Action<StaticConnectionStringSource> configure)
    {
        UseMasterTableTenancy = true;
        var source = new StaticConnectionStringSource();
        configure(source);

        validateTenantConnectionStrings(source);

        TenantConnections = source;
        return this;
    }

    private static void validateTenantConnectionStrings(ITenantedSource<string> tenantSource)
    {
        foreach (var assignment in tenantSource.AllActiveByTenant())
        {
            SqliteConnectionStringPolicy.AssertFileBased(assignment.Value, $"tenant '{assignment.TenantId}'");
        }

        foreach (var connectionString in tenantSource.AllActive())
        {
            SqliteConnectionStringPolicy.AssertFileBased(connectionString, "tenant connection string");
        }
    }
}
