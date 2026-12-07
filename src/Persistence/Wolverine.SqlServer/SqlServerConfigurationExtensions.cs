using JasperFx.Core;
using JasperFx.Core.Reflection;
using Microsoft.Data.SqlClient;
using Microsoft.Extensions.DependencyInjection;
using Microsoft.Extensions.DependencyInjection.Extensions;
using JasperFx.MultiTenancy;
using Weasel.Core.Migrations;
using Wolverine.Configuration;
using Wolverine.ErrorHandling;
using Wolverine.Persistence.Durability;
using Wolverine.RateLimiting;
using Wolverine.RDBMS;
using Wolverine.RDBMS.MultiTenancy;
using Wolverine.Runtime.Partitioning;
using Wolverine.SqlServer.RateLimiting;
using Wolverine.SqlServer.Schema;
using Wolverine.SqlServer.Transport;

namespace Wolverine.SqlServer;

public static class SqlServerConfigurationExtensions
{
    /// <summary>
    ///     Register sql server backed message persistence to a known connection string
    /// </summary>
    /// <param name="settings"></param>
    /// <param name="connectionString"></param>
    /// <param name="schema">Potentially override the schema name for Wolverine envelope storage. Default is to use WolverineOptions.Durability.MessageStorageSchemaName ?? "dbo". This has to be a single database identifier; a multi-part name like "crm.sales" is rejected. See GH-3997</param>
    public static ISqlServerBackedPersistence PersistMessagesWithSqlServer(this WolverineOptions options, string connectionString,
        string? schema = null, MessageStoreRole role = MessageStoreRole.Main)
    {
        // For clean idempotency checks
        options.OnException<SqlException>(e => e.Message.ContainsIgnoreCase("Violation of PRIMARY KEY constraint") &&
                                               e.Message.ContainsIgnoreCase(".wolverine_incoming_envelopes")).Discard();
        
        var extension = new SqlServerBackedPersistence(options)
        {
            ConnectionString = connectionString,
            Role = role
        };

        if (schema.IsNotEmpty())
        {
            extension.EnvelopeStorageSchemaName = schema;
        }
        else
        {
            extension.EnvelopeStorageSchemaName = options.Durability.MessageStorageSchemaName ?? "dbo";
        }
        
        extension.Configure(options);

        return extension;
    }

    internal static NamedConfigurationDependency NamedConnectionDependency(string connectionStringName) =>
        new("SQL Server", connectionStringName, "AddSqlServer(\"sqlserver\").AddDatabase") { Usage = "message store" };

    /// <summary>
    ///     Register SQL Server backed message persistence to the named connection string from IConfiguration. This
    ///     option is useful for Aspire integration, where the AppHost's <c>builder.AddSqlServer("server").AddDatabase("name")</c>
    ///     plus <c>.WithReference(...)</c> supplies <c>ConnectionStrings:name</c>. The value is resolved once the
    ///     application's container exists, before the message store is built; a missing name fails startup together
    ///     with every other missing named connection string.
    /// </summary>
    /// <param name="options"></param>
    /// <param name="connectionStringName">Key of the expected connection string from IConfiguration</param>
    /// <param name="schema">Potentially override the schema name for Wolverine envelope storage. Default is to use WolverineOptions.Durability.MessageStorageSchemaName ?? "dbo". This has to be a single database identifier; a multi-part name like "crm.sales" is rejected. See GH-3997</param>
    /// <param name="role">Default is Main. Use this to mark some stores as Ancillary to disambiguate the main storage for Wolverine</param>
    public static ISqlServerBackedPersistence PersistMessagesWithSqlServerUsingNamedConnection(this WolverineOptions options,
        string connectionStringName, string? schema = null, MessageStoreRole role = MessageStoreRole.Main)
    {
        ArgumentException.ThrowIfNullOrWhiteSpace(connectionStringName);

        // For clean idempotency checks
        options.OnException<SqlException>(e => e.Message.ContainsIgnoreCase("Violation of PRIMARY KEY constraint") &&
                                               e.Message.ContainsIgnoreCase(".wolverine_incoming_envelopes")).Discard();

        var dependency = NamedConnectionDependency(connectionStringName);
        var extension = new SqlServerBackedPersistence(options)
        {
            NamedConnection = dependency,
            Role = role
        };

        extension.EnvelopeStorageSchemaName = schema.IsNotEmpty()
            ? schema
            : options.Durability.MessageStorageSchemaName ?? "dbo";

        options.ApplyNamedConnectionString(dependency, value => extension.ConnectionString = value);

        extension.Configure(options);

        return extension;
    }

    /// <summary>
    ///     Register SQL Server backed message persistence to the named connection string from IConfiguration (see
    ///     <see cref="PersistMessagesWithSqlServerUsingNamedConnection(WolverineOptions,string,string?,MessageStoreRole)"/>),
    ///     optionally opting into envelope ids ordered for SQL Server
    /// </summary>
    /// <param name="connectionStringName">Key of the expected connection string from IConfiguration</param>
    /// <param name="optimizeEnvelopeIdsForSqlServer">
    /// GH-4902. Same meaning as on <see cref="PersistMessagesWithSqlServer(WolverineOptions,string,bool,string?,MessageStoreRole)"/>
    /// </param>
    /// <param name="schema">Potentially override the schema name for Wolverine envelope storage. Default is to use WolverineOptions.Durability.MessageStorageSchemaName ?? "dbo". This has to be a single database identifier</param>
    public static ISqlServerBackedPersistence PersistMessagesWithSqlServerUsingNamedConnection(this WolverineOptions options,
        string connectionStringName, bool optimizeEnvelopeIdsForSqlServer, string? schema = null,
        MessageStoreRole role = MessageStoreRole.Main)
    {
        applyEnvelopeIdChoice(options, optimizeEnvelopeIdsForSqlServer);

        return options.PersistMessagesWithSqlServerUsingNamedConnection(connectionStringName, schema, role);
    }

    /// <summary>
    ///     Opt into static per-tenant database multi-tenancy where each tenant database's connection string is
    ///     resolved by name from IConfiguration -- e.g. one Aspire database resource per tenant, each referenced
    ///     from this project. Every name joins the aggregated startup check.
    /// </summary>
    /// <param name="persistence"></param>
    /// <param name="configure">Register each tenant id and the name of its connection string</param>
    public static ISqlServerBackedPersistence RegisterStaticTenantsUsingNamedConnections(
        this ISqlServerBackedPersistence persistence, Action<NamedConnectionStringTenants> configure)
    {
        ArgumentNullException.ThrowIfNull(configure);

        var tenants = new NamedConnectionStringTenants();
        configure(tenants);

        StaticConnectionStringSource source = null!;
        persistence.RegisterStaticTenants(x => source = x);

        tenants.ApplyTo(persistence.As<SqlServerBackedPersistence>().Options, source, "SQL Server", "AddSqlServer(\"sqlserver\").AddDatabase");

        return persistence;
    }

    /// <summary>
    ///     Register sql server backed message persistence to a known connection string, optionally opting
    ///     into envelope ids ordered for SQL Server
    /// </summary>
    /// <param name="connectionString"></param>
    /// <param name="optimizeEnvelopeIdsForSqlServer">
    /// GH-4902. When SQL Server is every message store in the application, Wolverine already switches to
    /// <see cref="EnvelopeIdGeneration.NewIdSqlServerOrder"/> at startup, unless
    /// <see cref="WolverineOptions.EnvelopeIdGeneration"/> was set explicitly. True sets it explicitly anyway,
    /// for example alongside a message store that has no preference. False opts out of the automatic switch and
    /// keeps the default ids -- use that when this application sends messages to services that store their
    /// envelopes in PostgreSQL. Either way an explicit EnvelopeIdGeneration set earlier is left alone when false,
    /// and there is no schema change.
    /// </param>
    /// <param name="schema">Potentially override the schema name for Wolverine envelope storage. Default is to use WolverineOptions.Durability.MessageStorageSchemaName ?? "dbo". This has to be a single database identifier</param>
    public static ISqlServerBackedPersistence PersistMessagesWithSqlServer(this WolverineOptions options, string connectionString,
        bool optimizeEnvelopeIdsForSqlServer, string? schema = null, MessageStoreRole role = MessageStoreRole.Main)
    {
        applyEnvelopeIdChoice(options, optimizeEnvelopeIdsForSqlServer);

        return options.PersistMessagesWithSqlServer(connectionString, schema, role);
    }

    // GH-4902. True forces SQL Server-ordered ids; false pins the default ids so the automatic switch does not
    // apply, unless something was chosen explicitly already
    private static void applyEnvelopeIdChoice(WolverineOptions options, bool optimizeEnvelopeIdsForSqlServer)
    {
        if (optimizeEnvelopeIdsForSqlServer)
        {
            options.EnvelopeIdGeneration = EnvelopeIdGeneration.NewIdSqlServerOrder;
        }
        else if (!options.EnvelopeIdGenerationIsExplicit)
        {
            options.EnvelopeIdGeneration = EnvelopeIdGeneration.NewId;
        }
    }

    /// <summary>
    /// Register SQL Server backed rate limiting storage
    /// </summary>
    public static ISqlServerBackedPersistence UseSqlServerRateLimiting(this ISqlServerBackedPersistence persistence,
        Action<SqlServerRateLimitOptions>? configure = null)
    {
        var options = new SqlServerRateLimitOptions();
        configure?.Invoke(options);

        var concrete = persistence.As<SqlServerBackedPersistence>();
        var schemaName = options.SchemaName ?? concrete.EnvelopeStorageSchemaName;

        concrete.AddStoreConfiguration(store =>
        {
            store.AddTable(new RateLimitTable(schemaName, options.TableName));
        });

        concrete.Options.Services.TryAddSingleton(options);
        concrete.Options.Services.TryAddSingleton<IRateLimitStore, SqlServerRateLimitStore>();

        return persistence;
    }

    /// <summary>
    /// Register Sql Server backed message persistence *and* the Sql Server messaging transport
    /// </summary>
    /// <param name="options"></param>
    /// <param name="connectionString"></param>
    /// <param name="schema">Schema name for the Wolverine envelope storage. A single database identifier, not a multi-part name</param>
    /// <returns></returns>
    public static SqlServerPersistenceExpression UseSqlServerPersistenceAndTransport(this WolverineOptions options,
        string connectionString,
        string? schema = null,
        string? transportSchema = null,
        MessageStoreRole role = MessageStoreRole.Main)
    {
        // GH-3226: forward the message-store role so apps that already have an event-store-backed Main
        // (Marten / Polecat) can register this transport's persistence as Ancillary instead of a second Main.
        options.PersistMessagesWithSqlServer(connectionString, schema, role);

        options.Services.AddTransient<IDatabase, SqlServerTransportDatabase>();

        var transport = new SqlServerTransport(new DatabaseSettings
        {
            ConnectionString = connectionString,
            SchemaName = schema ?? "dbo"
        }, transportSchema);
        
        options.Transports.Add(transport);

        return new SqlServerPersistenceExpression(transport, options);
    }

    /// <summary>
    /// Register Sql Server backed message persistence *and* the Sql Server messaging transport, optionally
    /// opting into envelope ids ordered for SQL Server
    /// </summary>
    /// <param name="connectionString"></param>
    /// <param name="optimizeEnvelopeIdsForSqlServer">
    /// GH-4902. When SQL Server is every message store in the application, Wolverine already switches to
    /// <see cref="EnvelopeIdGeneration.NewIdSqlServerOrder"/> at startup, unless
    /// <see cref="WolverineOptions.EnvelopeIdGeneration"/> was set explicitly. True sets it explicitly anyway,
    /// for example alongside a message store that has no preference. False opts out of the automatic switch and
    /// keeps the default ids -- use that when this application sends messages to services that store their
    /// envelopes in PostgreSQL. Either way an explicit EnvelopeIdGeneration set earlier is left alone when false,
    /// and there is no schema change.
    /// </param>
    /// <param name="schema">Schema name for the Wolverine envelope storage. A single database identifier, not a multi-part name</param>
    public static SqlServerPersistenceExpression UseSqlServerPersistenceAndTransport(this WolverineOptions options,
        string connectionString,
        bool optimizeEnvelopeIdsForSqlServer,
        string? schema = null,
        string? transportSchema = null,
        MessageStoreRole role = MessageStoreRole.Main)
    {
        applyEnvelopeIdChoice(options, optimizeEnvelopeIdsForSqlServer);

        return options.UseSqlServerPersistenceAndTransport(connectionString, schema, transportSchema, role);
    }

    /// <summary>
    ///     Quick access to the Rabbit MQ Transport within this application.
    ///     This is for advanced usage
    /// </summary>
    /// <param name="endpoints"></param>
    /// <returns></returns>
    internal static SqlServerTransport SqlServerTransport(this WolverineOptions endpoints)
    {
        var transports = endpoints.As<WolverineOptions>().Transports;

        try
        {
            return transports.OfType<SqlServerTransport>().Single();
        }
        catch (Exception)
        {
            throw new InvalidOperationException("The Sql Server transport is not registered in this system");
        }
    }

    /// <summary>
    /// Listen for incoming messages at the designated Sql Server queue by name
    /// </summary>
    /// <param name="endpoints"></param>
    /// <param name="queueName"></param>
    /// <returns></returns>
    public static SqlServerListenerConfiguration ListenToSqlServerQueue(this WolverineOptions endpoints, string queueName)
    {
        var transport = endpoints.SqlServerTransport();
        var corrected = transport.MaybeCorrectName(queueName);
        var queue = transport.Queues[corrected];
        queue.EndpointName = queueName;
        queue.IsListener = true;

        return new SqlServerListenerConfiguration(queue);
    }

    /// <summary>
    ///     Publish matching messages straight to a Sql Server queue using the queue name
    /// </summary>
    /// <param name="publishing"></param>
    /// <param name="queueName"></param>
    /// <returns></returns>
    public static SqlServerSubscriberConfiguration ToSqlServerQueue(this IPublishToExpression publishing,
        string queueName)
    {
        var transports = publishing.As<PublishingExpression>().Parent.Transports;
        var transport = transports.OfType<SqlServerTransport>().Single();

        var corrected = transport.MaybeCorrectName(queueName);
        var queue = transport.Queues[corrected];
        queue.EndpointName = queueName;

        // This is necessary unfortunately to hook up the subscription rules
        publishing.To(queue.Uri);

        return new SqlServerSubscriberConfiguration(queue);
    }

    /// <summary>
    /// Shard message publishing across a set of SQL Server queues named baseName1, baseName2, and so on
    /// using the global message grouping rules. This is the publishing-only variant -- see
    /// UseShardedSqlServerQueues() for the full global partitioning topology that also shards the
    /// message *execution* across companion local queues.
    /// </summary>
    /// <param name="rules"></param>
    /// <param name="baseName"></param>
    /// <param name="numberOfEndpoints"></param>
    /// <param name="configure"></param>
    /// <returns></returns>
    public static MessagePartitioningRules PublishToShardedSqlServerQueues(this MessagePartitioningRules rules,
        string baseName, int numberOfEndpoints, Action<PartitionedMessageTopologyWithDatabaseQueues> configure)
    {
        rules.AddPublishingTopology((opts, _) =>
        {
            var topology =
                new PartitionedMessageTopologyWithDatabaseQueues(opts, PartitionSlots.Five, baseName, numberOfEndpoints);
            topology.ConfigureListening(x => { });
            configure(topology);
            topology.AssertValidity();

            return topology;
        });

        return rules;
    }

    /// <summary>
    /// Use sharded SQL Server queues for global partitioned message processing.
    /// Queues will be named baseName1, baseName2, etc.
    /// </summary>
    /// <param name="topology"></param>
    /// <param name="baseName"></param>
    /// <param name="numberOfEndpoints"></param>
    /// <param name="configure"></param>
    /// <returns></returns>
    public static GlobalPartitionedMessageTopology UseShardedSqlServerQueues(
        this GlobalPartitionedMessageTopology topology, string baseName, int numberOfEndpoints,
        Action<PartitionedMessageTopologyWithDatabaseQueues>? configure = null)
    {
        topology.SetExternalTopology(opts =>
        {
            var t = new PartitionedMessageTopologyWithDatabaseQueues(opts, PartitionSlots.Five, baseName,
                numberOfEndpoints);
            t.ConfigureListening(x => { });
            configure?.Invoke(t);
            return t;
        }, baseName);

        return topology;
    }

    /// <summary>
    /// GH-6255. Place actors on SQL Server queues named baseName1, baseName2, and so on, one queue per actor slot.
    /// Each slot is owned by one node at a time through its actors:// agent; no message broker is needed.
    /// </summary>
    /// <param name="actors"></param>
    /// <param name="baseName">The prefix of the slot queues</param>
    /// <param name="numberOfSlots">How many slots the actors are spread over</param>
    /// <returns></returns>
    public static Wolverine.Actors.ActorOptions UseShardedSqlServerQueues(this Wolverine.Actors.ActorOptions actors,
        string baseName, int numberOfSlots)
    {
        return actors.UseShardedTopology(opts =>
            new PartitionedMessageTopologyWithDatabaseQueues(opts, PartitionSlots.Five, baseName, numberOfSlots));
    }

    /// <summary>
    /// GH-6259. Give one actor type slots of its own on SqlServer queues named baseName1, baseName2, and so on, for
    /// example a few slots running one heavy actor each
    /// </summary>
    public static Wolverine.Actors.ActorTypeOptions UseShardedSqlServerQueues(this Wolverine.Actors.ActorTypeOptions actorType,
        string baseName, int numberOfSlots)
    {
        return actorType.UseShardedTopology(opts =>
            new PartitionedMessageTopologyWithDatabaseQueues(opts, PartitionSlots.Five, baseName, numberOfSlots));
    }
}