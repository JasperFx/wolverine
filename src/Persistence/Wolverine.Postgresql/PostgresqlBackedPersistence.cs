using System.Text.Json;
﻿using System.Data.Common;
using JasperFx;
using JasperFx.Core;
using JasperFx.MultiTenancy;
using Microsoft.Extensions.DependencyInjection;
using Microsoft.Extensions.DependencyInjection.Extensions;
using Microsoft.Extensions.Logging;
using Npgsql;
using Weasel.Core;
using Weasel.Core.Migrations;
using Weasel.Postgresql;
using Wolverine.Configuration;
using Wolverine.ErrorHandling;
using Wolverine.Persistence.Durability;
using Wolverine.Persistence.Sagas;
using Wolverine.Postgresql.Transport;
using Wolverine.RDBMS;
using Wolverine.RDBMS.MultiTenancy;
using Wolverine.RDBMS.Sagas;
using Wolverine.Runtime;

namespace Wolverine.Postgresql;

public interface IPostgresqlBackedPersistence
{
    /// <summary>
    /// Enable and configure the PostgreSQL backed messaging transport
    /// </summary>
    /// <param name="configure">Optional configuration of the PostgreSQL backed messaging transport</param>
    /// <returns></returns>
    IPostgresqlBackedPersistence EnableMessageTransport(Action<PostgresqlPersistenceExpression>? configure = null);

    /// <summary>
    /// Tell Wolverine that the persistence service (Marten? EF Core DbContext? Something else?) of the given
    /// type should be enrolled in envelope storage with this PostgreSQL database
    /// </summary>
    /// <param name="type"></param>
    /// <returns></returns>
    IPostgresqlBackedPersistence Enroll(Type type);
    
    /// <summary>
    /// Tell Wolverine that the persistence service (Marten? EF Core DbContext? Something else?) of the given
    /// type should be enrolled in envelope storage with this PostgreSQL database
    /// </summary>
    /// <param name="type"></param>
    /// <returns></returns>
    IPostgresqlBackedPersistence Enroll<T>();

    /// <summary>
    /// By default, Wolverine takes the AutoCreate settings from JasperFxOptions, but
    /// you can override the application default for just the PostgreSQL backed queues
    /// and envelope storage tables
    /// </summary>
    /// <param name="autoCreate"></param>
    /// <returns></returns>
    IPostgresqlBackedPersistence OverrideAutoCreateResources(AutoCreate autoCreate);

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
    IPostgresqlBackedPersistence UseSagaSerializerOptions(JsonSerializerOptions options);

    /// <summary>
    /// GH-6397. Configure every <see cref="NpgsqlDataSource"/> Wolverine builds from a connection string: the main
    /// message store when it is configured with a connection string, and each tenant database found by connection
    /// string (static, dynamic or master table tenancy). Use this to call
    /// <see cref="NpgsqlDataSourceBuilder.UsePeriodicPasswordProvider"/> for rotating credentials such as Entra ID
    /// or AWS IAM tokens. Data sources you pass to Wolverine yourself are left alone
    /// </summary>
    /// <param name="configure">Applied to each <see cref="NpgsqlDataSourceBuilder"/> before Wolverine builds it</param>
    /// <returns></returns>
    IPostgresqlBackedPersistence ConfigureDataSource(Action<NpgsqlDataSourceBuilder> configure);

    /// <summary>
    /// Override the database schema name for the envelope storage tables (the transactional inbox/outbox).
    /// Default is "wolverine"
    /// </summary>
    /// <param name="schemaName"></param>
    /// <returns></returns>
    IPostgresqlBackedPersistence SchemaName(string schemaName);

    /// <summary>
    /// Override the database advisory lock number that Wolverine uses to grant temporary, exclusive
    /// access to execute scheduled messages for this application. This is normally done by using a deterministic
    /// hash of the Wolverine envelope schema name, but you *might* need to disambiguate different applications
    /// accessing the exact same PostgreSQL database
    /// </summary>
    /// <param name="lockId"></param>
    /// <returns></returns>
    IPostgresqlBackedPersistence OverrideScheduledJobLockId(int lockId);

    /// <summary>
    /// Override the PostgreSQL advisory lock identifier that Wolverine uses to serialize
    /// schema migrations across concurrent processes. The default is 4006. Set this to
    /// match Marten's <c>StoreOptions.ApplyChangesLockId</c> (default 4004) when using
    /// <c>IntegrateWithWolverine</c> if you want both frameworks to serialize against
    /// the same lock.
    /// </summary>
    /// <param name="lockId"></param>
    /// <returns></returns>
    IPostgresqlBackedPersistence OverrideMigrationLockId(int lockId);

    /// <summary>
    /// Should Wolverine provision PostgreSQL command queues for this Wolverine application? The default is true,
    /// but these queues are unnecessary if using an external broker for Wolverine command queues -- and the Wolverine team does recommend
    /// using external brokers for command queues when that's possible
    /// </summary>
    /// <param name="enabled"></param>
    /// <returns></returns>
    IPostgresqlBackedPersistence EnableCommandQueues(bool enabled);

    /// <summary>
    /// Opt into using static per-tenant database multi-tenancy. With this option, Wolverine is assuming that
    /// there the number of tenant databases is static and does not change at runtime
    /// </summary>
    /// <param name="configure"></param>
    /// <returns></returns>
    IPostgresqlBackedPersistence RegisterStaticTenants(Action<StaticConnectionStringSource> configure);
    
    /// <summary>
    /// Opt into using static per-tenant database multi-tenancy with NpgsqlDataSource. With this option, Wolverine is assuming that
    /// there the number of tenant databases is static and does not change at runtime. The data sources are owned by
    /// the caller, and Wolverine does not dispose them
    /// </summary>
    /// <param name="configure"></param>
    /// <returns></returns>
    IPostgresqlBackedPersistence RegisterStaticTenantsByDataSource(Action<StaticTenantSource<NpgsqlDataSource>> configure);

    /// <summary>
    /// Opt into multi-tenancy with separate databases using your own strategy for finding the right connection string
    /// for a given tenant id
    /// </summary>
    /// <param name="tenantSource"></param>
    /// <returns></returns>
    IPostgresqlBackedPersistence RegisterTenants(ITenantedSource<string> tenantSource);
    
    /// <summary>
    /// Opt into multi-tenancy with separate databases using your own strategy for finding the right connection string
    /// for a given tenant id. The data sources it returns are owned by the caller, and Wolverine does not dispose them
    /// </summary>
    /// <param name="tenantSource"></param>
    /// <returns></returns>
    IPostgresqlBackedPersistence RegisterTenants(ITenantedSource<NpgsqlDataSource> tenantSource);

    /// <summary>
    /// Opt into multi-tenancy with separate databases using a master table lookup of tenant id to connection string
    /// that is controlled by Wolverine. This supports dynamic addition of new tenant databases at runtime without any
    /// downtime
    /// </summary>
    /// <param name="configure">Register any default tenants and connection strings to seed the table. This might be helpful for testing and local development</param>
    /// <returns></returns>
    IPostgresqlBackedPersistence UseMasterTableTenancy(Action<StaticConnectionStringSource> configure);

}

/// <summary>
///     Activates the Postgresql backed message persistence
/// </summary>
internal class PostgresqlBackedPersistence : IPostgresqlBackedPersistence, IWolverineExtension
{
    private readonly WolverineOptions _options;

    public PostgresqlBackedPersistence(DurabilitySettings settings, WolverineOptions options)
    {
        _options = options;
        EnvelopeStorageSchemaName = settings.MessageStorageSchemaName ?? "wolverine";
    }
    
    internal bool AlreadyIncluded { get; set; }

    internal WolverineOptions Options => _options;

    // Gotta have one or the other. Maybe even just DbDataSource here
    public NpgsqlDataSource? DataSource { get; set; }
    public string? ConnectionString { get; set; }

    /// <summary>
    /// GH-5127. Set by PersistMessagesWithPostgresqlUsingNamedConnection(): the connection string is resolved from
    /// IConfiguration once the container exists, so <see cref="ConnectionString"/> is still empty at configuration time
    /// </summary>
    internal NamedConfigurationDependency? NamedConnection { get; set; }

    /// <summary>
    /// GH-5127. Set by PersistMessagesWithPostgresqlUsingDataSourceFromContainer(): the NpgsqlDataSource is resolved
    /// from the application's container (e.g. registered by Aspire's AddNpgsqlDataSource()) when the store is built.
    /// The container owns it, so Wolverine does not dispose it
    /// </summary>
    internal Func<IServiceProvider, NpgsqlDataSource>? DataSourceSource { get; set; }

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
    
    // This needs to be an override, and we use JasperFxOptions first!
    public AutoCreate AutoCreate { get; set; } = JasperFx.AutoCreate.CreateOrUpdate;
    
    /// <summary>
    ///     Is this database exposing command queues?
    /// </summary>
    public bool CommandQueuesEnabled { get; set; } = true;

    private int _scheduledJobLockId = 0;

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

    /// <summary>
    /// Advisory lock id used to serialize Wolverine schema migrations across concurrent
    /// processes. Defaults to 4006. Align with Marten's ApplyChangesLockId (default 4004)
    /// when using IntegrateWithWolverine to share the lock between the two frameworks.
    /// </summary>
    public int MigrationLockId { get; set; } = 4006;
    

    public void Configure(WolverineOptions options)
    {
        if (ConnectionString.IsEmpty() && DataSource == null && !resolvesConnectionLater)
        {
            throw new InvalidOperationException(
                "The PostgreSQL backed persistence needs to at least have either a connection string or NpgsqlDataSource defined for the main envelope database");
        }

        options.OnException<PostgresException>(pg => pg.TableName == DatabaseConstants.IncomingTable && pg.ConstraintName.IsNotEmpty() &&
                                                     pg.ConstraintName.StartsWith("pkey"))
            .Discard();
        
        // This needs to stay in to help w/ EF Core customization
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

        // Weasel-managed tenant partitioning support for conjoined EF Core multi-tenancy
        options.Services.TryAddEnumerable(ServiceDescriptor
            .Singleton<ITenantPartitioningProviderFactory, Wolverine.Postgresql.MultiTenancy.
                PostgresqlTenantPartitioningProviderFactory>());

        options.Services.AddSingleton<IMessageStore>(s => BuildMessageStore(s.GetRequiredService<IWolverineRuntime>()));

        options.Services.AddSingleton<IDatabaseSource, MessageDatabaseDiscovery>();
        
        if (_transportConfigurations.Any())
        {
            var transport = options.Transports.GetOrCreate<PostgresqlTransport>();

            var expression = new PostgresqlPersistenceExpression(transport, options);
            foreach (var transportConfiguration in _transportConfigurations)
            {
                transportConfiguration(expression);
            }
        }

        options.Services.AddSingleton<Migrator, PostgresqlMigrator>();

        // CritterWatch / saga-explorer diagnostic surface — every saga
        // persisted via Wolverine's lightweight (Postgres-backed)
        // saga storage is owned by this provider. Registered singleton
        // here so the runtime aggregator picks it up alongside any
        // Marten / EF Core / RavenDB diagnostics in mixed-storage hosts.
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
        // PersistMessagesWithPostgresql(NpgsqlDataSource) belongs to the caller, and one taken from the container
        // belongs to the container (GH-5127)
        var ownsMainSource = DataSource == null;
        var mainSource = DataSource ?? BuildDataSource(ConnectionString!);
        var logger = runtime.LoggerFactory.CreateLogger<PostgresqlMessageStore>();

        if (ownsMainSource && DataSourceConfiguration != null)
        {
            // GH-6397. The saga storage opens its connections from the settings' data source when there is one,
            // and from the bare connection string otherwise, which would skip the callback
            settings.DataSource = mainSource;
        }

        if (UseMasterTableTenancy)
        {
            var defaultStore = new PostgresqlMessageStore(settings, runtime.DurabilitySettings, mainSource,
                logger, sagaTables, ownsMainSource);
            
            ConnectionStringTenancy = new MasterTenantSource(defaultStore, runtime.Options);
            
            return new MultiTenantedMessageStore(defaultStore, runtime,
                new PostgresqlTenantedMessageStore(runtime, this, sagaTables){});
        }

        if (ConnectionStringTenancy != null || DataSourceTenancy != null)
        {
            var defaultStore = new PostgresqlMessageStore(settings, runtime.DurabilitySettings, mainSource,
                logger, sagaTables, ownsMainSource);
            
            return new MultiTenantedMessageStore(defaultStore, runtime,
                new PostgresqlTenantedMessageStore(runtime, this, sagaTables));
        }

        return new PostgresqlMessageStore(settings, runtime.DurabilitySettings, mainSource,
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
            MigrationLockId = MigrationLockId,
            SchemaName = EnvelopeStorageSchemaName,
            AddTenantLookupTable = UseMasterTableTenancy || _options.Durability.TenantRegistryRequired,
            TenantConnections = TenantConnections,
            // Propagate the AutoCreate override (see #2780). Without this,
            // OverrideAutoCreateResources(autoCreate) mutated the wrapper's
            // own field but never made it into DatabaseSettings, which is
            // what MessageDatabase.Admin / MessageDatabase.Tenants /
            // Migrator.ApplyAllAsync actually read.
            AutoCreate = AutoCreate,
            // GH-4805. The saga schemas read their serializer options from here and nowhere else.
            SagaSerializerOptions = SagaSerializerOptions
        };
        return settings;
    }

    private List<Action<PostgresqlPersistenceExpression>> _transportConfigurations = new();

    public IPostgresqlBackedPersistence EnableMessageTransport(Action<PostgresqlPersistenceExpression>? configure = null)
    {
        if (configure != null)
        {
            if (AlreadyIncluded)
            {
                var transport = _options.Transports.GetOrCreate<PostgresqlTransport>();

                var expression = new PostgresqlPersistenceExpression(transport, _options);
                configure(expression);
            }
            else
            {
                _transportConfigurations.Add(configure);
            }
        }
        return this;
    }

    public IPostgresqlBackedPersistence Enroll(Type type)
    {
        _options.Services.AddSingleton<AncillaryMessageStore>(s => new (type,BuildMessageStore(s.GetRequiredService<IWolverineRuntime>())));

        return this;
    }

    public IPostgresqlBackedPersistence Enroll<T>()
    {
        return Enroll(typeof(T));
    }

    IPostgresqlBackedPersistence IPostgresqlBackedPersistence.OverrideAutoCreateResources(AutoCreate autoCreate)
    {
        AutoCreate = autoCreate;
        return this;
    }

    /// <summary>
    ///     GH-6397. Applied to every data source Wolverine builds from a connection string for this store
    /// </summary>
    internal Action<NpgsqlDataSourceBuilder>? DataSourceConfiguration { get; private set; }

    /// <summary>
    ///     GH-6397. The one place this provider builds an <see cref="NpgsqlDataSource"/> from a connection string
    /// </summary>
    internal NpgsqlDataSource BuildDataSource(string connectionString)
    {
        var builder = new NpgsqlDataSourceBuilder(connectionString);
        DataSourceConfiguration?.Invoke(builder);
        return builder.Build();
    }

    IPostgresqlBackedPersistence IPostgresqlBackedPersistence.ConfigureDataSource(Action<NpgsqlDataSourceBuilder> configure)
    {
        DataSourceConfiguration = configure ?? throw new ArgumentNullException(nameof(configure));
        return this;
    }

    IPostgresqlBackedPersistence IPostgresqlBackedPersistence.UseSagaSerializerOptions(JsonSerializerOptions options)
    {
        SagaSerializerOptions = options ?? throw new ArgumentNullException(nameof(options));
        return this;
    }

    /// <summary>
    ///     GH-4805. Stamped onto <see cref="DatabaseSettings.SagaSerializerOptions" /> for the main
    ///     database and every tenant database, which is the only place the saga schemas read it from.
    /// </summary>
    internal JsonSerializerOptions? SagaSerializerOptions { get; private set; }

    IPostgresqlBackedPersistence IPostgresqlBackedPersistence.SchemaName(string schemaName)
    {
        schemaName.AssertValidSchemaName();
        EnvelopeStorageSchemaName = schemaName;
        return this;
    }

    IPostgresqlBackedPersistence IPostgresqlBackedPersistence.OverrideScheduledJobLockId(int lockId)
    {
        _scheduledJobLockId = lockId;
        return this;
    }

    IPostgresqlBackedPersistence IPostgresqlBackedPersistence.OverrideMigrationLockId(int lockId)
    {
        MigrationLockId = lockId;
        return this;
    }

    IPostgresqlBackedPersistence IPostgresqlBackedPersistence.EnableCommandQueues(bool enabled)
    {
        CommandQueuesEnabled = enabled;
        return this;
    }

    IPostgresqlBackedPersistence IPostgresqlBackedPersistence.RegisterStaticTenants(Action<StaticConnectionStringSource> configure)
    {
        var source = new StaticConnectionStringSource();
        configure(source);
        ConnectionStringTenancy = source;

        return this;
    }

    public ITenantedSource<string>? ConnectionStringTenancy { get; set; }
    public ITenantedSource<NpgsqlDataSource>? DataSourceTenancy { get; set; }
    
    public bool UseMasterTableTenancy { get; set; }

    IPostgresqlBackedPersistence IPostgresqlBackedPersistence.RegisterStaticTenantsByDataSource(Action<StaticTenantSource<NpgsqlDataSource>> configure)
    {
        var tenants = new StaticTenantSource<NpgsqlDataSource>();
        configure(tenants);
        DataSourceTenancy = tenants;
        return this;
    }

    IPostgresqlBackedPersistence IPostgresqlBackedPersistence.RegisterTenants(ITenantedSource<string> tenantSource)
    {
        ConnectionStringTenancy = tenantSource;
        return this;
    }

    IPostgresqlBackedPersistence IPostgresqlBackedPersistence.RegisterTenants(ITenantedSource<NpgsqlDataSource> tenantSource)
    {
        DataSourceTenancy = tenantSource;
        return this;
    }

    IPostgresqlBackedPersistence IPostgresqlBackedPersistence.UseMasterTableTenancy(
        Action<StaticConnectionStringSource> configure)
    {
        UseMasterTableTenancy = true;
        var source = new StaticConnectionStringSource();
        configure(source);

        TenantConnections = source;

        // GH-3016: surface the MasterTenantSource through DI so store-agnostic admin consumers
        // (e.g. CritterWatch's tenant-management handler set) can drive the Add/Disable/Enable/
        // Remove lifecycle via GetServices<IDynamicTenantSource<string>>() without sniffing for
        // the concrete MasterTenantSource type. This must be registered here — at config time,
        // before the container is built — rather than in BuildMessageStore (which runs lazily off
        // the IMessageStore factory, after the container is built) or in Configure() (which
        // Include() invokes eagerly, before this fluent call sets UseMasterTableTenancy). The
        // factory defers to IMessageStore resolution, which is what constructs the
        // MasterTenantSource and assigns it to ConnectionStringTenancy. Mirrors the conditional
        // shape Marten landed in JasperFx/marten#4605.
        _options.Services.AddSingleton<IDynamicTenantSource<string>>(s =>
        {
            _ = s.GetRequiredService<IMessageStore>();
            return (IDynamicTenantSource<string>)ConnectionStringTenancy!;
        });

        return this;
    }

    /// <summary>
    /// This is any default connection strings by tenant that should be loaded at start up time
    /// </summary>
    public StaticConnectionStringSource? TenantConnections { get; set; }

    
}