using System.Text.Json;
using System.Data.Common;
using JasperFx;
using JasperFx.Core;
using JasperFx.MultiTenancy;
using Microsoft.Extensions.DependencyInjection;
using Microsoft.Extensions.Logging;
using Oracle.ManagedDataAccess.Client;
using Weasel.Core;
using Weasel.Core.Migrations;
using Weasel.Oracle;
using Wolverine.Configuration;
using Wolverine.ErrorHandling;
using Wolverine.Oracle.Transport;
using Wolverine.Persistence.Durability;
using Wolverine.Persistence.Sagas;
using Wolverine.RDBMS;
using Wolverine.RDBMS.MultiTenancy;
using Wolverine.RDBMS.Sagas;
using Wolverine.Runtime;

namespace Wolverine.Oracle;

public interface IOracleBackedPersistence
{
    /// <summary>
    /// Tell Wolverine that the persistence service (EF Core DbContext? Something else?) of the given
    /// type should be enrolled in envelope storage with this Oracle database
    /// </summary>
    IOracleBackedPersistence Enroll(Type type);

    /// <summary>
    /// Tell Wolverine that the persistence service (EF Core DbContext? Something else?) of the given
    /// type should be enrolled in envelope storage with this Oracle database
    /// </summary>
    IOracleBackedPersistence Enroll<T>();

    /// <summary>
    /// By default, Wolverine takes the AutoCreate settings from JasperFxOptions, but
    /// you can override the application default for just the Oracle backed
    /// envelope storage tables
    /// </summary>
    IOracleBackedPersistence OverrideAutoCreateResources(AutoCreate autoCreate);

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
    IOracleBackedPersistence UseSagaSerializerOptions(JsonSerializerOptions options);

    /// <summary>
    /// GH-6397. Configure every Oracle data source Wolverine builds from a connection string: the main message
    /// store and each tenant database. Wolverine then opens its connections from an ODP.NET
    /// <c>OracleDataSource</c> built by this <see cref="OracleDataSourceBuilder"/>. Use it to supply a password
    /// or a token that is not in the connection string, for example with
    /// <see cref="OracleDataSourceBuilder.UseTokenAuthentication"/> or <see cref="OracleDataSourceBuilder.UseAccessToken"/>
    /// </summary>
    /// <param name="configure">Applied to each <see cref="OracleDataSourceBuilder"/> before Wolverine builds it</param>
    /// <returns></returns>
    IOracleBackedPersistence ConfigureDataSource(Action<OracleDataSourceBuilder> configure);

    /// <summary>
    /// Override the database schema name for the envelope storage tables (the transactional inbox/outbox).
    /// Default is "WOLVERINE"
    /// </summary>
    IOracleBackedPersistence SchemaName(string schemaName);

    /// <summary>
    /// Override the database advisory lock number that Wolverine uses to grant temporary, exclusive
    /// access to execute scheduled messages for this application.
    /// </summary>
    IOracleBackedPersistence OverrideScheduledJobLockId(int lockId);

    /// <summary>
    /// Should Wolverine provision Oracle command queues for this Wolverine application? The default is true,
    /// but these queues are unnecessary if using an external broker for Wolverine command queues
    /// </summary>
    IOracleBackedPersistence EnableCommandQueues(bool enabled);

    /// <summary>
    /// Opt into using static per-tenant database multi-tenancy. With this option, Wolverine is assuming that
    /// there the number of tenant databases is static and does not change at runtime
    /// </summary>
    IOracleBackedPersistence RegisterStaticTenants(Action<StaticConnectionStringSource> configure);

    /// <summary>
    /// Opt into multi-tenancy with separate databases using your own strategy for finding the right connection string
    /// for a given tenant id
    /// </summary>
    IOracleBackedPersistence RegisterTenants(ITenantedSource<string> tenantSource);

    /// <summary>
    /// Opt into multi-tenancy with separate databases using a master table lookup of tenant id to connection string
    /// that is controlled by Wolverine. This supports dynamic addition of new tenant databases at runtime without any
    /// downtime
    /// </summary>
    IOracleBackedPersistence UseMasterTableTenancy(Action<StaticConnectionStringSource> configure);

    /// <summary>
    /// Enable the Oracle messaging transport for this Wolverine application
    /// </summary>
    IOracleBackedPersistence EnableMessageTransport(Action<OraclePersistenceExpression>? configure = null);
}

/// <summary>
///     Activates the Oracle backed message persistence
/// </summary>
internal class OracleBackedPersistence : IOracleBackedPersistence, IWolverineExtension
{
    private readonly WolverineOptions _options;

    public OracleBackedPersistence(DurabilitySettings settings, WolverineOptions options)
    {
        _options = options;
        EnvelopeStorageSchemaName = settings.MessageStorageSchemaName ?? "WOLVERINE";
    }

    internal bool AlreadyIncluded { get; set; }

    internal WolverineOptions Options => _options;

    public string? ConnectionString { get; set; }

    /// <summary>
    /// GH-5127. Set by PersistMessagesWithOracleUsingNamedConnection(): the connection string is resolved from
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
        if (ConnectionString.IsEmpty() && !resolvesConnectionLater)
        {
            throw new InvalidOperationException(
                "The Oracle backed persistence needs to have a connection string defined for the main envelope database");
        }

        // Handle duplicate key errors (ORA-00001)
        options.OnException<OracleException>(oracle =>
                oracle.Number == 1)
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

        options.CodeGeneration.AddPersistenceStrategy<LightweightSagaPersistenceFrameProvider>();
        options.CodeGeneration.Sources.Add(new DatabaseBackedPersistenceMarker());
        options.CodeGeneration.Sources.Add(new SagaStorageVariableSource());

        options.Services.AddSingleton<IMessageStore>(s => BuildMessageStore(s.GetRequiredService<IWolverineRuntime>()));

        options.Services.AddSingleton<IDatabaseSource, MessageDatabaseDiscovery>();

        options.Services.AddSingleton<Migrator, OracleMigrator>();

        // CritterWatch / saga-explorer diagnostic surface — every saga
        // persisted via Wolverine's lightweight (Oracle-backed) saga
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

        var dataSource = BuildDataSource(ConnectionString!);
        var logger = runtime.LoggerFactory.CreateLogger<OracleMessageStore>();

        // GH-6397. The saga storage opens its connections from this data source when it has a callback
        if (dataSource.IsConfigured) settings.DataSource = dataSource;

        if (UseMasterTableTenancy)
        {
            var defaultStore = new OracleMessageStore(settings, runtime.DurabilitySettings, dataSource,
                logger, sagaTables);

            ConnectionStringTenancy = new MasterTenantSource(defaultStore, runtime.Options);

            return new MultiTenantedMessageStore(defaultStore, runtime,
                new OracleTenantedMessageStore(runtime, this, sagaTables));
        }

        if (ConnectionStringTenancy != null)
        {
            var defaultStore = new OracleMessageStore(settings, runtime.DurabilitySettings, dataSource,
                logger, sagaTables);

            return new MultiTenantedMessageStore(defaultStore, runtime,
                new OracleTenantedMessageStore(runtime, this, sagaTables));
        }

        return new OracleMessageStore(settings, runtime.DurabilitySettings, dataSource,
            logger, sagaTables);
    }

    public MessageStoreRole Role { get; set; } = MessageStoreRole.Main;

    private DatabaseSettings buildMainDatabaseSettings()
    {
        var settings = new DatabaseSettings
        {
            CommandQueuesEnabled = CommandQueuesEnabled,
            Role = Role,
            ConnectionString = ConnectionString,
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

    public IOracleBackedPersistence Enroll(Type type)
    {
        _options.Services.AddSingleton<AncillaryMessageStore>(s =>
            new AncillaryMessageStore(type, BuildMessageStore(s.GetRequiredService<IWolverineRuntime>())));

        return this;
    }

    public IOracleBackedPersistence Enroll<T>()
    {
        return Enroll(typeof(T));
    }

    IOracleBackedPersistence IOracleBackedPersistence.OverrideAutoCreateResources(AutoCreate autoCreate)
    {
        AutoCreate = autoCreate;
        return this;
    }

    /// <summary>
    ///     GH-6397. Applied to every data source Wolverine builds from a connection string for this store
    /// </summary>
    internal Action<OracleDataSourceBuilder>? DataSourceConfiguration { get; private set; }

    /// <summary>
    ///     GH-6397. The one place this provider builds a data source from a connection string
    /// </summary>
    internal OracleDataSource BuildDataSource(string connectionString)
    {
        return new OracleDataSource(connectionString, DataSourceConfiguration);
    }

    IOracleBackedPersistence IOracleBackedPersistence.ConfigureDataSource(Action<OracleDataSourceBuilder> configure)
    {
        DataSourceConfiguration = configure ?? throw new ArgumentNullException(nameof(configure));
        return this;
    }

    IOracleBackedPersistence IOracleBackedPersistence.UseSagaSerializerOptions(JsonSerializerOptions options)
    {
        SagaSerializerOptions = options ?? throw new ArgumentNullException(nameof(options));
        return this;
    }

    /// <summary>
    ///     GH-4805. Stamped onto <see cref="DatabaseSettings.SagaSerializerOptions" /> for the main
    ///     database and every tenant database, which is the only place the saga schemas read it from.
    /// </summary>
    internal JsonSerializerOptions? SagaSerializerOptions { get; private set; }

    IOracleBackedPersistence IOracleBackedPersistence.SchemaName(string schemaName)
    {
        if (schemaName.IsEmpty())
            throw new ArgumentNullException(nameof(schemaName), "Schema Name cannot be empty or null");

        EnvelopeStorageSchemaName = schemaName.ToUpperInvariant();
        return this;
    }

    IOracleBackedPersistence IOracleBackedPersistence.OverrideScheduledJobLockId(int lockId)
    {
        _scheduledJobLockId = lockId;
        return this;
    }

    IOracleBackedPersistence IOracleBackedPersistence.EnableCommandQueues(bool enabled)
    {
        CommandQueuesEnabled = enabled;
        return this;
    }

    IOracleBackedPersistence IOracleBackedPersistence.RegisterStaticTenants(Action<StaticConnectionStringSource> configure)
    {
        var source = new StaticConnectionStringSource();
        configure(source);
        ConnectionStringTenancy = source;

        return this;
    }

    public ITenantedSource<string>? ConnectionStringTenancy { get; set; }

    public bool UseMasterTableTenancy { get; set; }

    IOracleBackedPersistence IOracleBackedPersistence.RegisterTenants(ITenantedSource<string> tenantSource)
    {
        ConnectionStringTenancy = tenantSource;
        return this;
    }

    IOracleBackedPersistence IOracleBackedPersistence.UseMasterTableTenancy(
        Action<StaticConnectionStringSource> configure)
    {
        UseMasterTableTenancy = true;
        var source = new StaticConnectionStringSource();
        configure(source);

        TenantConnections = source;
        return this;
    }

    public StaticConnectionStringSource? TenantConnections { get; set; }

    private List<Action<OraclePersistenceExpression>> _transportConfigurations = new();

    public IOracleBackedPersistence EnableMessageTransport(Action<OraclePersistenceExpression>? configure = null)
    {
        if (configure != null)
        {
            if (AlreadyIncluded)
            {
                var transport = _options.Transports.GetOrCreate<OracleTransport>();

                var expression = new OraclePersistenceExpression(transport, _options);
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
