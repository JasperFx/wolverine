using System.Text.Json;
﻿using System.Data.Common;
using JasperFx;
using JasperFx.CodeGeneration.Model;
using JasperFx.Core;
using JasperFx.Core.Reflection;
using JasperFx.MultiTenancy;
using Microsoft.Data.SqlClient;
using Microsoft.Extensions.DependencyInjection;
using Microsoft.Extensions.DependencyInjection.Extensions;
using Microsoft.Extensions.Logging;
using Weasel.Core;
using Weasel.Core.Migrations;
using Weasel.SqlServer;
using Wolverine.Configuration;
using Wolverine.Persistence.Durability;
using Wolverine.Persistence.Sagas;
using Wolverine.RDBMS;
using Wolverine.RDBMS.MultiTenancy;
using Wolverine.RDBMS.Sagas;
using Wolverine.Runtime;
using Wolverine.SqlServer.Persistence;
using Wolverine.SqlServer.Transport;
using Wolverine.SqlServer.Util;

namespace Wolverine.SqlServer;

public interface ISqlServerBackedPersistence
{
    /// <summary>
    /// Enable and configure the SQL Server backed messaging transport, using this message store's
    /// database (connection string and schema) for the queue tables. This is the fluent equivalent
    /// of <c>UseSqlServerPersistenceAndTransport()</c>. The queue tables go in the envelope storage
    /// schema unless <see cref="SqlServerPersistenceExpression.TransportSchemaName" /> says otherwise
    /// </summary>
    /// <param name="configure">Optional configuration of the SQL Server backed messaging transport</param>
    /// <returns></returns>
    ISqlServerBackedPersistence EnableMessageTransport(Action<SqlServerPersistenceExpression>? configure = null);

    /// <summary>
    /// By default, Wolverine takes the AutoCreate settings from JasperFxOptions, but
    /// you can override the application default for just the PostgreSQL backed queues
    /// and envelope storage tables
    /// </summary>
    /// <param name="autoCreate"></param>
    /// <returns></returns>
    ISqlServerBackedPersistence OverrideAutoCreateResources(AutoCreate autoCreate);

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
    ISqlServerBackedPersistence UseSagaSerializerOptions(JsonSerializerOptions options);

    /// <summary>
    /// GH-6397. Configure every <see cref="SqlConnection"/> Wolverine creates for this message store, its tenant
    /// databases and the SQL Server messaging transport, before the connection is opened. Use this to set
    /// <see cref="SqlConnection.AccessTokenCallback"/> so that each new physical connection asks for a fresh token,
    /// for example from an Azure <c>TokenCredential</c>
    /// </summary>
    /// <param name="configure">Applied to each connection right after it is created</param>
    /// <returns></returns>
    ISqlServerBackedPersistence ConfigureConnections(Action<SqlConnection> configure);

    /// <summary>
    /// Override the database schema name for the envelope storage tables (the transactional inbox/outbox).
    /// Default is "wolverine"
    /// </summary>
    /// <param name="schemaName"></param>
    /// <returns></returns>
    ISqlServerBackedPersistence SchemaName(string schemaName);

    /// <summary>
    /// Override the database advisory lock number that Wolverine uses to grant temporary, exclusive
    /// access to execute scheduled messages for this application. This is normally done by using a deterministic
    /// hash of the Wolverine envelope schema name, but you *might* need to disambiguate different applications
    /// accessing the exact same PostgreSQL database
    /// </summary>
    /// <param name="lockId"></param>
    /// <returns></returns>
    ISqlServerBackedPersistence OverrideScheduledJobLockId(int lockId);

    /// <summary>
    /// Should Wolverine provision PostgreSQL command queues for this Wolverine application? The default is true,
    /// but these queues are unnecessary if using an external broker for Wolverine command queues -- and the Wolverine team does recommend
    /// using external brokers for command queues when that's possible
    /// </summary>
    /// <param name="enabled"></param>
    /// <returns></returns>
    ISqlServerBackedPersistence EnableCommandQueues(bool enabled);

    /// <summary>
    /// Opt into using static per-tenant database multi-tenancy. With this option, Wolverine is assuming that
    /// there the number of tenant databases is static and does not change at runtime
    /// </summary>
    /// <param name="configure"></param>
    /// <returns></returns>
    ISqlServerBackedPersistence RegisterStaticTenants(Action<StaticConnectionStringSource> configure);

    /// <summary>
    /// Opt into multi-tenancy with separate databases using your own strategy for finding the right connection string
    /// for a given tenant id
    /// </summary>
    /// <param name="tenantSource"></param>
    /// <returns></returns>
    ISqlServerBackedPersistence RegisterTenants(ITenantedSource<string> tenantSource);

    /// <summary>
    /// Opt into multi-tenancy with separate databases using a master table lookup of tenant id to connection string
    /// that is controlled by Wolverine. This supports dynamic addition of new tenant databases at runtime without any
    /// downtime
    /// </summary>
    /// <param name="configure">Register any default tenants and connection strings to seed the table. This might be helpful for testing and local development</param>
    /// <returns></returns>
    ISqlServerBackedPersistence UseMasterTableTenancy(Action<StaticConnectionStringSource> configure);

    /// <summary>
    /// Tell Wolverine that the persistence service (Marten? EF Core DbContext? Something else?) of the given
    /// type should be enrolled in envelope storage with this PostgreSQL database
    /// </summary>
    /// <param name="serviceType"></param>
    ISqlServerBackedPersistence Enroll(Type serviceType);
    
    /// <summary>
    /// Tell Wolverine that the persistence service (Marten? EF Core DbContext? Something else?) of the given
    /// type should be enrolled in envelope storage with this PostgreSQL database
    /// </summary>
    /// <param name="serviceType"></param>
    ISqlServerBackedPersistence Enroll<T>();
}

/// <summary>
///     Activates the Sql Server backed message persistence
/// </summary>
internal class SqlServerBackedPersistence : IWolverineExtension, ISqlServerBackedPersistence
{
    private readonly WolverineOptions _options;
    private readonly List<Action<SqlServerMessageStore>> _storeConfigurations = new();

    public SqlServerBackedPersistence(WolverineOptions options)
    {
        _options = options;
    }

    internal WolverineOptions Options => _options;

    internal void AddStoreConfiguration(Action<SqlServerMessageStore> configuration)
    {
        _storeConfigurations.Add(configuration);
    }

    public string? ConnectionString { get; set; }

    /// <summary>
    /// GH-5127. Set by PersistMessagesWithSqlServerUsingNamedConnection(): the connection string is resolved from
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
    
    private string _envelopeStorageSchemaName = "wolverine";

    public string EnvelopeStorageSchemaName
    {
        get => _envelopeStorageSchemaName;
        set
        {
            SchemaNameValidation.AssertValid(value, nameof(EnvelopeStorageSchemaName));
            _envelopeStorageSchemaName = value;
        }
    }
    
    // This needs to be an override, and we use JasperFxOptions first!
    public AutoCreate AutoCreate { get; set; } = JasperFx.AutoCreate.CreateOrUpdate;
    
    /// <summary>
    ///     Is this database exposing command queues?
    /// </summary>
    public bool CommandQueuesEnabled { get; set; } = true;
    
    public bool UseMasterTableTenancy { get; set; }


    private int _scheduledJobLockId = 0;
    
    public ITenantedSource<string>? ConnectionStringTenancy { get; set; }
    
    // This would be an override
    public int ScheduledJobLockId
    {
        get
        {
            if (_scheduledJobLockId > 0) return _scheduledJobLockId;

            return $"{EnvelopeStorageSchemaName}:scheduled-jobs".GetDeterministicHashCode();
        }
        set
        {
            _scheduledJobLockId = value;
        }
    }

    public void Configure(WolverineOptions options)
    {
        if (ConnectionString.IsEmpty() && !resolvesConnectionLater)
        {
            throw new InvalidOperationException(
                "The Sql Server backed persistence needs to at least have a main connection string for the main envelope database");
        }

        // This needs to stay in to help w/ EF Core customization
        if (resolvesConnectionLater)
        {
            // GH-5127. The connection string only exists once the container does
            options.Services.AddSingleton(s =>
            {
                resolveDeferredConnection(s);
                return buildMainDatabaseSettings();
            });
        }
        else
        {
            _containerSettings = buildMainDatabaseSettings();
            options.Services.AddSingleton(_containerSettings);
        }
        // GH-7095. A lightweight saga's or an actor's generated handler names this package's DatabaseSagaSchema, and the
        // application's own assemblies do not have to reference this one: a module or a test library may configure it
        options.CodeGeneration.ReferenceAssembly(GetType().Assembly);

        options.CodeGeneration.AddPersistenceStrategy<LightweightSagaPersistenceFrameProvider>();
        options.CodeGeneration.Sources.Add(new DatabaseBackedPersistenceMarker());
        options.CodeGeneration.Sources.Add(new SagaStorageVariableSource());

        // Weasel-managed tenant partitioning support for conjoined EF Core multi-tenancy
        options.Services.TryAddEnumerable(ServiceDescriptor
            .Singleton<ITenantPartitioningProviderFactory, Wolverine.SqlServer.MultiTenancy.
                SqlServerTenantPartitioningProviderFactory>());

        // GH-6497. EF Core tenancy creates a missing tenant database through this migrator, so the connections it
        // opens itself carry the ConfigureConnections() callback. Read when resolved, after configuration is done
        options.Services.AddSingleton<Migrator>(_ =>
            new ConnectionConfiguringSqlServerMigrator(SqlServerConnections.Wrap(ConnectionConfiguration)));
        
        options.Services.AddSingleton<IMessageStore>(s => BuildMessageStore(s.GetRequiredService<IWolverineRuntime>()));

        options.Services.AddSingleton<IDatabaseSource, MessageDatabaseDiscovery>();

        // CritterWatch / saga-explorer diagnostic surface — every saga
        // persisted via Wolverine's lightweight (SQL Server-backed) saga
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
        
        var logger = runtime.LoggerFactory.CreateLogger<SqlServerMessageStore>();
        
        if (UseMasterTableTenancy)
        {
            var defaultStore = new SqlServerMessageStore(settings, runtime.DurabilitySettings,
                logger, sagaTables);
            applyStoreConfigurations(defaultStore);
            
            ConnectionStringTenancy = new MasterTenantSource(defaultStore, runtime.Options);
            
            return new MultiTenantedMessageStore(defaultStore, runtime,
                new SqlServerTenantedMessageStore(runtime, this, sagaTables){DataSource = ConnectionStringTenancy});
        }

        if (ConnectionStringTenancy != null)
        {
            var defaultStore = new SqlServerMessageStore(settings, runtime.DurabilitySettings,
                logger, sagaTables);
            applyStoreConfigurations(defaultStore);
            
            return new MultiTenantedMessageStore(defaultStore, runtime,
                new SqlServerTenantedMessageStore(runtime, this, sagaTables){DataSource = ConnectionStringTenancy});
        }
        
        var store = new SqlServerMessageStore(settings, runtime.DurabilitySettings,
            logger, sagaTables);
        applyStoreConfigurations(store);
        return store;
    }

    internal void ApplyStoreConfigurations(SqlServerMessageStore store)
    {
        applyStoreConfigurations(store);
    }

    private void applyStoreConfigurations(SqlServerMessageStore store)
    {
        foreach (var configuration in _storeConfigurations)
        {
            configuration(store);
        }
    }

    private DatabaseSettings buildMainDatabaseSettings()
    {
        return new DatabaseSettings
        {
            CommandQueuesEnabled = CommandQueuesEnabled,
            Role = Role,
            ConnectionString = ConnectionString,
            ScheduledJobLockId = ScheduledJobLockId,
            SchemaName = EnvelopeStorageSchemaName,
            AddTenantLookupTable = UseMasterTableTenancy || _options.Durability.TenantRegistryRequired,
            TenantConnections = TenantConnections,
            // Propagate the AutoCreate override (see #2780).
            AutoCreate = AutoCreate,
            // GH-4805. The saga schemas read their serializer options from here and nowhere else.
            SagaSerializerOptions = SagaSerializerOptions,
            // GH-6397
            ConfigureConnection = SqlServerConnections.Wrap(ConnectionConfiguration)
        };
    }

    ISqlServerBackedPersistence ISqlServerBackedPersistence.EnableMessageTransport(Action<SqlServerPersistenceExpression>? configure)
    {
        // GH-6287. Unlike the PostgreSQL transport, the SQL Server transport is not created lazily by
        // ListenToSqlServerQueue() / ToSqlServerQueue(), so it has to be registered here even without a
        // configuration callback
        var transport = findOrAddMessageTransport();

        configure?.Invoke(new SqlServerPersistenceExpression(transport, _options));

        return this;
    }

    private SqlServerTransport findOrAddMessageTransport()
    {
        // Calling EnableMessageTransport() more than once, or alongside UseSqlServerPersistenceAndTransport(),
        // configures the one transport
        var existing = _options.Transports.OfType<SqlServerTransport>().FirstOrDefault();
        if (existing != null)
        {
            if (existing.Persistence == null) AttachTransport(existing);
            return existing;
        }

        // Same database and schema as this message store, as UseSqlServerPersistenceAndTransport() does. The
        // transport rebinds to the message store's own settings when it connects at startup
        var settings = new DatabaseSettings
        {
            ConnectionString = ConnectionString,
            SchemaName = EnvelopeStorageSchemaName
        };

        if (NamedConnection != null)
        {
            // GH-5127. The connection string is only known once IConfiguration can be read, and the transport
            // database (SqlServerTransportDatabase) can be built from these settings before the transport connects
            _options.ApplyNamedConnectionString(NamedConnection, value => settings.ConnectionString = value);
        }

        var transport = new SqlServerTransport(settings);
        AttachTransport(transport);

        _options.Services.AddTransient<IDatabase, SqlServerTransportDatabase>();
        _options.Transports.Add(transport);

        return transport;
    }

    ISqlServerBackedPersistence ISqlServerBackedPersistence.OverrideAutoCreateResources(AutoCreate autoCreate)
    {
        AutoCreate = autoCreate;
        return this;
    }

    /// <summary>
    ///     GH-6397. Applied to every connection Wolverine creates for this store, its tenant databases and the
    ///     transport bound to it
    /// </summary>
    internal Action<SqlConnection>? ConnectionConfiguration { get; private set; }

    // The DatabaseSettings registered in the container when the connection string is known at configuration time.
    // Built before ConfigureConnections() can run, so it is updated there
    private DatabaseSettings? _containerSettings;

    // The messaging transport that uses this store's database
    private SqlServerTransport? _transport;

    /// <summary>
    ///     GH-6397. The transport keeps its own settings until it connects and rebinds to the message store's, and
    ///     those are what resource setup and the command line use, so they get the connection callback too
    /// </summary>
    internal void AttachTransport(SqlServerTransport transport)
    {
        _transport = transport;
        transport.Persistence = this;
        transport.Settings.ConfigureConnection ??= SqlServerConnections.Wrap(ConnectionConfiguration);
    }

    ISqlServerBackedPersistence ISqlServerBackedPersistence.ConfigureConnections(Action<SqlConnection> configure)
    {
        ConfigureConnections(configure);
        return this;
    }

    internal void ConfigureConnections(Action<SqlConnection> configure)
    {
        ConnectionConfiguration = configure ?? throw new ArgumentNullException(nameof(configure));

        var wrapped = SqlServerConnections.Wrap(configure);
        if (_containerSettings != null) _containerSettings.ConfigureConnection = wrapped;
        if (_transport != null) _transport.Settings.ConfigureConnection = wrapped;
    }

    ISqlServerBackedPersistence ISqlServerBackedPersistence.UseSagaSerializerOptions(JsonSerializerOptions options)
    {
        SagaSerializerOptions = options ?? throw new ArgumentNullException(nameof(options));
        return this;
    }

    /// <summary>
    ///     GH-4805. Stamped onto <see cref="DatabaseSettings.SagaSerializerOptions" /> for the main
    ///     database and every tenant database, which is the only place the saga schemas read it from.
    /// </summary>
    internal JsonSerializerOptions? SagaSerializerOptions { get; private set; }

    ISqlServerBackedPersistence ISqlServerBackedPersistence.SchemaName(string schemaName)
    {
        EnvelopeStorageSchemaName = schemaName;
        return this;
    }

    ISqlServerBackedPersistence ISqlServerBackedPersistence.OverrideScheduledJobLockId(int lockId)
    {
        _scheduledJobLockId = lockId;
        return this;
    }

    ISqlServerBackedPersistence ISqlServerBackedPersistence.EnableCommandQueues(bool enabled)
    {
        CommandQueuesEnabled = enabled;
        return this;
    }

    ISqlServerBackedPersistence ISqlServerBackedPersistence.RegisterStaticTenants(Action<StaticConnectionStringSource> configure)
    {
        var source = new StaticConnectionStringSource();
        configure(source);
        ConnectionStringTenancy = source;

        return this;
    }

    ISqlServerBackedPersistence ISqlServerBackedPersistence.RegisterTenants(ITenantedSource<string> tenantSource)
    {
        ConnectionStringTenancy = tenantSource;
        return this;
    }

    ISqlServerBackedPersistence ISqlServerBackedPersistence.UseMasterTableTenancy(Action<StaticConnectionStringSource> configure)
    {
        UseMasterTableTenancy = true;
        var source = new StaticConnectionStringSource();
        configure(source);

        TenantConnections = source;

        // GH-3023: surface the MasterTenantSource through DI as IDynamicTenantSource<string> so
        // store-agnostic admin consumers can drive the dynamic-tenancy lifecycle through the
        // abstraction — parity with the PostgreSQL provider (GH-3016). Registered at config time
        // (before the container is built); the factory defers to IMessageStore resolution, which is
        // what constructs the MasterTenantSource and assigns ConnectionStringTenancy.
        _options.Services.AddSingleton<IDynamicTenantSource<string>>(s =>
        {
            _ = s.GetRequiredService<IMessageStore>();
            return (IDynamicTenantSource<string>)ConnectionStringTenancy!;
        });

        return this;
    }

    public ISqlServerBackedPersistence Enroll(Type serviceType)
    {
        _options.Services.AddSingleton<AncillaryMessageStore>(s => new (serviceType,BuildMessageStore(s.GetRequiredService<IWolverineRuntime>())));
        return this;
    }

    public ISqlServerBackedPersistence Enroll<T>()
    {
        return Enroll(typeof(T));
    }

    /// <summary>
    /// This is any default connection strings by tenant that should be loaded at start up time
    /// </summary>
    public StaticConnectionStringSource? TenantConnections { get; set; }

    public MessageStoreRole Role { get; set; } = MessageStoreRole.Main;
}