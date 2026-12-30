using System.Text.Json;
using System.Data.Common;
using JasperFx;
using JasperFx.Core;
using JasperFx.MultiTenancy;
using Microsoft.Extensions.DependencyInjection;
using Microsoft.Extensions.Logging;
using MySqlConnector;
using Weasel.Core;
using Weasel.Core.Migrations;
using Weasel.MySql;
using Wolverine.Configuration;
using Wolverine.ErrorHandling;
using Wolverine.MySql.Transport;
using Wolverine.Persistence.Durability;
using Wolverine.Persistence.Sagas;
using Wolverine.RDBMS;
using Wolverine.RDBMS.MultiTenancy;
using Wolverine.RDBMS.Sagas;
using Wolverine.Runtime;

namespace Wolverine.MySql;

public interface IMySqlBackedPersistence
{
    /// <summary>
    /// Tell Wolverine that the persistence service (EF Core DbContext? Something else?) of the given
    /// type should be enrolled in envelope storage with this MySQL database
    /// </summary>
    /// <param name="type"></param>
    /// <returns></returns>
    IMySqlBackedPersistence Enroll(Type type);

    /// <summary>
    /// Tell Wolverine that the persistence service (EF Core DbContext? Something else?) of the given
    /// type should be enrolled in envelope storage with this MySQL database
    /// </summary>
    /// <returns></returns>
    IMySqlBackedPersistence Enroll<T>();

    /// <summary>
    /// By default, Wolverine takes the AutoCreate settings from JasperFxOptions, but
    /// you can override the application default for just the MySQL backed
    /// envelope storage tables
    /// </summary>
    /// <param name="autoCreate"></param>
    /// <returns></returns>
    IMySqlBackedPersistence OverrideAutoCreateResources(AutoCreate autoCreate);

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
    IMySqlBackedPersistence UseSagaSerializerOptions(JsonSerializerOptions options);

    /// <summary>
    /// Override the database schema name for the envelope storage tables (the transactional inbox/outbox).
    /// Default is "wolverine"
    /// </summary>
    /// <param name="schemaName"></param>
    /// <returns></returns>
    IMySqlBackedPersistence SchemaName(string schemaName);

    /// <summary>
    /// Override the database advisory lock number that Wolverine uses to grant temporary, exclusive
    /// access to execute scheduled messages for this application.
    /// </summary>
    /// <param name="lockId"></param>
    /// <returns></returns>
    IMySqlBackedPersistence OverrideScheduledJobLockId(int lockId);

    /// <summary>
    /// Should Wolverine provision MySQL command queues for this Wolverine application? The default is true,
    /// but these queues are unnecessary if using an external broker for Wolverine command queues
    /// </summary>
    /// <param name="enabled"></param>
    /// <returns></returns>
    IMySqlBackedPersistence EnableCommandQueues(bool enabled);

    /// <summary>
    /// Opt into using static per-tenant database multi-tenancy. With this option, Wolverine is assuming that
    /// there the number of tenant databases is static and does not change at runtime
    /// </summary>
    /// <param name="configure"></param>
    /// <returns></returns>
    IMySqlBackedPersistence RegisterStaticTenants(Action<StaticConnectionStringSource> configure);

    /// <summary>
    /// Opt into using static per-tenant database multi-tenancy with MySqlDataSource. With this option, Wolverine is assuming that
    /// there the number of tenant databases is static and does not change at runtime. The data sources are owned by
    /// the caller, and Wolverine does not dispose them
    /// </summary>
    /// <param name="configure"></param>
    /// <returns></returns>
    IMySqlBackedPersistence RegisterStaticTenantsByDataSource(Action<StaticTenantSource<MySqlDataSource>> configure);

    /// <summary>
    /// Opt into multi-tenancy with separate databases using your own strategy for finding the right connection string
    /// for a given tenant id
    /// </summary>
    /// <param name="tenantSource"></param>
    /// <returns></returns>
    IMySqlBackedPersistence RegisterTenants(ITenantedSource<string> tenantSource);

    /// <summary>
    /// Opt into multi-tenancy with separate databases using your own strategy for finding the right connection string
    /// for a given tenant id. The data sources it returns are owned by the caller, and Wolverine does not dispose them
    /// </summary>
    /// <param name="tenantSource"></param>
    /// <returns></returns>
    IMySqlBackedPersistence RegisterTenants(ITenantedSource<MySqlDataSource> tenantSource);

    /// <summary>
    /// Opt into multi-tenancy with separate databases using a master table lookup of tenant id to connection string
    /// that is controlled by Wolverine. This supports dynamic addition of new tenant databases at runtime without any
    /// downtime
    /// </summary>
    /// <param name="configure">Register any default tenants and connection strings to seed the table.</param>
    /// <returns></returns>
    IMySqlBackedPersistence UseMasterTableTenancy(Action<StaticConnectionStringSource> configure);

    /// <summary>
    /// Enable the MySQL messaging transport for this Wolverine application
    /// </summary>
    /// <param name="configure">Optional configuration for the transport</param>
    /// <returns></returns>
    IMySqlBackedPersistence EnableMessageTransport(Action<MySqlPersistenceExpression>? configure = null);
}

/// <summary>
///     Activates the MySQL backed message persistence
/// </summary>
internal class MySqlBackedPersistence : IMySqlBackedPersistence, IWolverineExtension
{
    private readonly WolverineOptions _options;

    public MySqlBackedPersistence(DurabilitySettings settings, WolverineOptions options)
    {
        _options = options;
        EnvelopeStorageSchemaName = settings.MessageStorageSchemaName ?? "wolverine";
    }

    internal bool AlreadyIncluded { get; set; }

    internal WolverineOptions Options => _options;

    public MySqlDataSource? DataSource { get; set; }
    public string? ConnectionString { get; set; }

    /// <summary>
    /// GH-5127. Set by PersistMessagesWithMySqlUsingNamedConnection(): the connection string is resolved from
    /// IConfiguration once the container exists, so <see cref="ConnectionString"/> is still empty at configuration time
    /// </summary>
    internal NamedConfigurationDependency? NamedConnection { get; set; }

    /// <summary>
    /// GH-5127. Set by PersistMessagesWithMySqlUsingDataSourceFromContainer(): the MySqlDataSource is resolved
    /// from the application's container (e.g. registered by Aspire's AddMySqlDataSource()) when the store is built.
    /// The container owns it, so Wolverine does not dispose it
    /// </summary>
    internal Func<IServiceProvider, MySqlDataSource>? DataSourceSource { get; set; }

    /// <summary>
    /// The connection information is not known until the container exists
    /// </summary>
    private bool resolvesConnectionLater => NamedConnection != null || DataSourceSource != null;

    private void resolveDeferredConnection(IServiceProvider services)
    {
        if (NamedConnection != null)
        {
            services.GetService<IWolverineRuntime>()?.EnsureNamedConnectionStringsApplied();
        }

        if (DataSource == null && DataSourceSource != null)
        {
            DataSource = DataSourceSource(services);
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

    private int _scheduledJobLockId;

    public int ScheduledJobLockId
    {
        get
        {
            if (_scheduledJobLockId > 0) return _scheduledJobLockId;

            return $"{EnvelopeStorageSchemaName}:scheduled-jobs".GetDeterministicHashCode();
        }
        set => _scheduledJobLockId = value;
    }


    public void Configure(WolverineOptions options)
    {
        if (ConnectionString.IsEmpty() && DataSource == null && !resolvesConnectionLater)
        {
            throw new InvalidOperationException(
                "The MySQL backed persistence needs to at least have either a connection string or MySqlDataSource defined for the main envelope database");
        }

        // Handle duplicate key errors
        options.OnException<MySqlException>(mysql =>
                mysql.Number == 1062) // 1062 is MySQL duplicate entry error
            .Discard();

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
        
        options.Services.AddSingleton<Migrator, MySqlMigrator>();

        // CritterWatch / saga-explorer diagnostic surface — every saga
        // persisted via Wolverine's lightweight (MySQL-backed) saga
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
        // PersistMessagesWithMySql(MySqlDataSource) belongs to the caller, and one taken from the container
        // belongs to the container (GH-5127)
        var ownsMainSource = DataSource == null;
        var mainSource = DataSource ?? MySqlDataSourceFactory.Create(ConnectionString!);
        var logger = runtime.LoggerFactory.CreateLogger<MySqlMessageStore>();

        if (UseMasterTableTenancy)
        {
            var defaultStore = new MySqlMessageStore(settings, runtime.DurabilitySettings, mainSource,
                logger, sagaTables, ownsMainSource);

            ConnectionStringTenancy = new MasterTenantSource(defaultStore, runtime.Options);

            return new MultiTenantedMessageStore(defaultStore, runtime,
                new MySqlTenantedMessageStore(runtime, this, sagaTables));
        }

        if (ConnectionStringTenancy != null || DataSourceTenancy != null)
        {
            var defaultStore = new MySqlMessageStore(settings, runtime.DurabilitySettings, mainSource,
                logger, sagaTables, ownsMainSource);

            return new MultiTenantedMessageStore(defaultStore, runtime,
                new MySqlTenantedMessageStore(runtime, this, sagaTables));
        }

        return new MySqlMessageStore(settings, runtime.DurabilitySettings, mainSource,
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
            AddTenantLookupTable = UseMasterTableTenancy,
            TenantConnections = TenantConnections,
            // Propagate the AutoCreate override (see #2780).
            AutoCreate = AutoCreate,
            // GH-4805. The saga schemas read their serializer options from here and nowhere else.
            SagaSerializerOptions = SagaSerializerOptions
        };
        return settings;
    }

    public IMySqlBackedPersistence Enroll(Type type)
    {
        _options.Services.AddSingleton<AncillaryMessageStore>(s =>
            new AncillaryMessageStore(type, BuildMessageStore(s.GetRequiredService<IWolverineRuntime>())));

        return this;
    }

    public IMySqlBackedPersistence Enroll<T>()
    {
        return Enroll(typeof(T));
    }

    IMySqlBackedPersistence IMySqlBackedPersistence.OverrideAutoCreateResources(AutoCreate autoCreate)
    {
        AutoCreate = autoCreate;
        return this;
    }

    IMySqlBackedPersistence IMySqlBackedPersistence.UseSagaSerializerOptions(JsonSerializerOptions options)
    {
        SagaSerializerOptions = options ?? throw new ArgumentNullException(nameof(options));
        return this;
    }

    /// <summary>
    ///     GH-4805. Stamped onto <see cref="DatabaseSettings.SagaSerializerOptions" /> for the main
    ///     database and every tenant database, which is the only place the saga schemas read it from.
    /// </summary>
    internal JsonSerializerOptions? SagaSerializerOptions { get; private set; }

    IMySqlBackedPersistence IMySqlBackedPersistence.SchemaName(string schemaName)
    {
        // MySQL is case-insensitive for database names on some platforms
        if (schemaName.IsEmpty())
            throw new ArgumentNullException(nameof(schemaName), "Schema Name cannot be empty or null");

        EnvelopeStorageSchemaName = schemaName;
        return this;
    }

    IMySqlBackedPersistence IMySqlBackedPersistence.OverrideScheduledJobLockId(int lockId)
    {
        _scheduledJobLockId = lockId;
        return this;
    }

    IMySqlBackedPersistence IMySqlBackedPersistence.EnableCommandQueues(bool enabled)
    {
        CommandQueuesEnabled = enabled;
        return this;
    }

    IMySqlBackedPersistence IMySqlBackedPersistence.RegisterStaticTenants(Action<StaticConnectionStringSource> configure)
    {
        var source = new StaticConnectionStringSource();
        configure(source);
        ConnectionStringTenancy = source;

        return this;
    }

    public ITenantedSource<string>? ConnectionStringTenancy { get; set; }
    public ITenantedSource<MySqlDataSource>? DataSourceTenancy { get; set; }

    public bool UseMasterTableTenancy { get; set; }

    IMySqlBackedPersistence IMySqlBackedPersistence.RegisterStaticTenantsByDataSource(
        Action<StaticTenantSource<MySqlDataSource>> configure)
    {
        var tenants = new StaticTenantSource<MySqlDataSource>();
        configure(tenants);
        DataSourceTenancy = tenants;
        return this;
    }

    IMySqlBackedPersistence IMySqlBackedPersistence.RegisterTenants(ITenantedSource<string> tenantSource)
    {
        ConnectionStringTenancy = tenantSource;
        return this;
    }

    IMySqlBackedPersistence IMySqlBackedPersistence.RegisterTenants(ITenantedSource<MySqlDataSource> tenantSource)
    {
        DataSourceTenancy = tenantSource;
        return this;
    }

    IMySqlBackedPersistence IMySqlBackedPersistence.UseMasterTableTenancy(
        Action<StaticConnectionStringSource> configure)
    {
        UseMasterTableTenancy = true;
        var source = new StaticConnectionStringSource();
        configure(source);

        TenantConnections = source;
        return this;
    }

    /// <summary>
    /// This is any default connection strings by tenant that should be loaded at start up time
    /// </summary>
    public StaticConnectionStringSource? TenantConnections { get; set; }

    private List<Action<MySqlPersistenceExpression>> _transportConfigurations = new();

    public IMySqlBackedPersistence EnableMessageTransport(Action<MySqlPersistenceExpression>? configure = null)
    {
        if (configure != null)
        {
            if (AlreadyIncluded)
            {
                var transport = _options.Transports.GetOrCreate<MySqlTransport>();

                var expression = new MySqlPersistenceExpression(transport, _options);
                configure(expression);
            }
            else
            {
                _transportConfigurations.Add(configure);
            }
        }
        return this;
    }
}

internal static class MySqlDataSourceFactory
{
    public static MySqlDataSource Create(string connectionString)
    {
        return new MySqlDataSourceBuilder(connectionString).Build();
    }
}
