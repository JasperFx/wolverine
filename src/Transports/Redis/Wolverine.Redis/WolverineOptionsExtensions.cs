using JasperFx.Core.Reflection;
using Microsoft.Extensions.DependencyInjection;
using StackExchange.Redis;
using Wolverine;
using Wolverine.Configuration;
using Wolverine.Redis.Internal;
using Wolverine.Runtime;
using Wolverine.Runtime.Partitioning;

namespace Wolverine.Redis;

/// <summary>
/// Determines the starting position for new Redis Stream consumer groups
/// </summary>
public enum StartFrom
{
    /// <summary>
    /// Start consuming from the beginning of the stream (equivalent to "0-0")
    /// Similar to Kafka's AutoOffsetReset.Earliest
    /// </summary>
    Beginning,
    
    /// <summary>
    /// Start consuming only new messages added after group creation (equivalent to "$")
    /// Similar to Kafka's AutoOffsetReset.Latest
    /// </summary>
    NewMessages
}

public static class WolverineOptionsExtensions
{
    /// <summary>
    /// Adds Redis Streams transport to Wolverine with the specified connection string
    /// </summary>
    /// <param name="options">Wolverine configuration options</param>
    /// <param name="connectionString">Redis connection string (StackExchange.Redis format)</param>
    /// <returns>RedisTransport for fluent configuration</returns>
    public static RedisTransportExpression UseRedisTransport(this WolverineOptions options, string connectionString)
    {
        var transport = options.defaultRedisTransport(() => new RedisTransport(connectionString),
            t => t.ReplaceConnectionSource(connectionString: connectionString));

        return new RedisTransportExpression(transport, options);
    }

    /// <summary>
    /// Adds the Redis Streams transport to Wolverine using caller-supplied StackExchange.Redis
    /// <see cref="ConfigurationOptions"/> instead of a connection string. Wolverine builds and owns the
    /// underlying <c>ConnectionMultiplexer</c>. Use this to wire up StackExchange.Redis extensions — for
    /// example <a href="https://github.com/Azure/Microsoft.Azure.StackExchangeRedis">Microsoft.Azure.StackExchangeRedis</a>
    /// for Azure Managed Redis with Entra ID / Managed Identity token refresh. GH-3110.
    /// </summary>
    /// <param name="options">Wolverine configuration options</param>
    /// <param name="configurationOptions">Pre-configured StackExchange.Redis connection options</param>
    /// <returns>RedisTransport for fluent configuration</returns>
    public static RedisTransportExpression UseRedisTransport(this WolverineOptions options, ConfigurationOptions configurationOptions)
    {
        var transport = options.defaultRedisTransport(() => new RedisTransport(configurationOptions),
            t => t.ReplaceConnectionSource(configurationOptions: configurationOptions));

        return new RedisTransportExpression(transport, options);
    }

    /// <summary>
    /// Adds the Redis Streams transport to Wolverine using a caller-managed
    /// <see cref="IConnectionMultiplexer"/>. Wolverine uses the supplied multiplexer as-is and does NOT
    /// dispose it — the caller owns its lifetime and any custom authentication, reconnect policy, or token
    /// refresh wired into it (e.g. via Microsoft.Azure.StackExchangeRedis). GH-3110.
    /// </summary>
    /// <param name="options">Wolverine configuration options</param>
    /// <param name="connectionMultiplexer">A connected, caller-managed multiplexer</param>
    /// <returns>RedisTransport for fluent configuration</returns>
    public static RedisTransportExpression UseRedisTransport(this WolverineOptions options, IConnectionMultiplexer connectionMultiplexer)
    {
        var transport = options.defaultRedisTransport(() => new RedisTransport(connectionMultiplexer),
            t => t.ReplaceConnectionSource(connection: connectionMultiplexer));

        return new RedisTransportExpression(transport, options);
    }

    /// <summary>
    /// Adds the Redis Streams transport to Wolverine using an <see cref="IConnectionMultiplexer"/> resolved
    /// from the application's IoC container at runtime. Use this to share one multiplexer (for example a
    /// singleton registered with Microsoft.Azure.StackExchangeRedis token refresh) between Wolverine and the
    /// rest of the application. The resolved multiplexer is assumed to be container-owned — Wolverine uses it
    /// as-is and does NOT dispose it. GH-3110.
    /// </summary>
    /// <param name="options">Wolverine configuration options</param>
    /// <param name="connectionFactory">Resolves the multiplexer from the built service provider</param>
    /// <returns>RedisTransport for fluent configuration</returns>
    public static RedisTransportExpression UseRedisTransport(this WolverineOptions options, Func<IServiceProvider, IConnectionMultiplexer> connectionFactory)
    {
        var transport = options.defaultRedisTransport(() => new RedisTransport(connectionFactory),
            t => t.ReplaceConnectionSource(connectionFactory: connectionFactory));

        return new RedisTransportExpression(transport, options);
    }

    /// <summary>
    /// Adds the Redis Streams transport to Wolverine, reading its StackExchange.Redis connection string by name
    /// from the application's <c>IConfiguration</c> -- <c>ConnectionStrings:{connectionStringName}</c>. This is the
    /// natural fit for .NET Aspire, where the AppHost's <c>builder.AddRedis("name")</c> resource referenced by this
    /// project with <c>.WithReference(...)</c> supplies a <c>host:port[,password=...][,ssl=true]</c> connection
    /// string under that key. Wolverine owns (and disposes) the multiplexer it builds from it.
    ///
    /// <para>
    /// The value is resolved once the container is built, at the top of host startup and before the transport
    /// connects. A missing name fails startup with one <see cref="MissingNamedConnectionStringsException"/> that
    /// names every missing connection string this application asked for.
    /// </para>
    ///
    /// <para>
    /// To share the <see cref="IConnectionMultiplexer"/> that the Aspire client integration
    /// (<c>builder.AddRedisClient("name")</c>) registers in the container instead, use
    /// <see cref="UseRedisTransport(WolverineOptions, Func{IServiceProvider, IConnectionMultiplexer})"/> with
    /// <c>sp =&gt; sp.GetRequiredService&lt;IConnectionMultiplexer&gt;()</c>. GH-5126.
    /// </para>
    /// </summary>
    /// <param name="options">Wolverine configuration options</param>
    /// <param name="connectionStringName">The connection string key, i.e. the Aspire resource name</param>
    /// <returns>RedisTransport for fluent configuration</returns>
    public static RedisTransportExpression UseRedisTransportUsingNamedConnection(this WolverineOptions options,
        string connectionStringName)
    {
        ArgumentException.ThrowIfNullOrEmpty(connectionStringName);

        // A placeholder until the named connection string is resolved at startup, as for a new transport
        var transport = options.defaultRedisTransport(() => new RedisTransport(),
            t => t.ReplaceConnectionSource(connectionString: "localhost:6379"));

        options.ApplyNamedConnectionString("Redis", connectionStringName, "AddRedis", transport.ApplyConnectionString);

        return new RedisTransportExpression(transport, options);
    }

    /// <summary>
    /// Register an additional, independent Redis broker whose StackExchange.Redis connection string is read by name
    /// from the application's <c>IConfiguration</c> -- <c>ConnectionStrings:{connectionStringName}</c>, which is
    /// where a .NET Aspire AppHost's <c>builder.AddRedis("name")</c> resource puts it. Only use this if your
    /// Wolverine application needs to talk to two or more Redis brokers; see
    /// <see cref="AddNamedRedisBroker(WolverineOptions, BrokerName, string)"/> and
    /// <see cref="UseRedisTransportUsingNamedConnection"/>. GH-5126.
    /// </summary>
    /// <param name="options">Wolverine configuration options</param>
    /// <param name="name">Identity of the additional Redis broker</param>
    /// <param name="connectionStringName">The connection string key, i.e. the Aspire resource name</param>
    public static RedisTransportExpression AddNamedRedisBrokerUsingNamedConnection(this WolverineOptions options,
        BrokerName name, string connectionStringName)
    {
        ArgumentException.ThrowIfNullOrEmpty(connectionStringName);

        var transport = new RedisTransport(name.Name, "localhost:6379");
        options.Transports.Add(transport);

        options.ApplyNamedConnectionString("Redis", connectionStringName, "AddRedis", transport.ApplyConnectionString);

        return new RedisTransportExpression(transport, options);
    }

    /// <summary>
    /// GH-6987. The default Redis transport, configured again with the connection a repeated <c>UseRedisTransport()</c>
    /// call names, or built and added by the first one. The transport collection keeps one transport per protocol, so
    /// adding a second one used to throw away the first and everything already configured on it.
    /// </summary>
    private static RedisTransport defaultRedisTransport(this WolverineOptions options, Func<RedisTransport> build,
        Action<RedisTransport> reconfigure)
    {
        var existing = options.Transports.OfType<RedisTransport>()
            .FirstOrDefault(x => x.Protocol == Internal.RedisTransport.ProtocolName);
        if (existing != null)
        {
            reconfigure(existing);
            return existing;
        }

        var transport = build();
        options.Transports.Add(transport);
        return transport;
    }

    /// <summary>
    /// Locate the Redis transport for this application. Pass a <paramref name="name"/> to resolve an
    /// additional, named Redis broker registered via <see cref="AddNamedRedisBroker(WolverineOptions, BrokerName, string)"/>.
    /// GH-3309.
    /// </summary>
    internal static RedisTransport RedisTransport(this WolverineOptions options, BrokerName? name = null)
    {
        if (name == null)
        {
            return options.Transports.GetOrCreate<RedisTransport>();
        }

        var existing = options.Transports.OfType<RedisTransport>().FirstOrDefault(x => x.Protocol == name.Name);
        if (existing == null)
        {
            throw new InvalidOperationException(
                $"No named Redis broker '{name.Name}' has been registered. Call AddNamedRedisBroker(new BrokerName(\"{name.Name}\"), connectionString) before publishing or listening on it.");
        }

        return existing;
    }

    /// <summary>
    /// Register an additional, independent Redis broker addressed by a StackExchange.Redis connection string.
    /// Only use this if your Wolverine application needs to talk to two or more Redis brokers. The
    /// <paramref name="name"/> doubles as the URI scheme for the additional broker's endpoints, so pin
    /// publishing / listening to it with <see cref="ToRedisStreamOnNamedBroker"/> /
    /// <see cref="ListenToRedisStreamOnNamedBroker(WolverineOptions, BrokerName, string, string)"/>. GH-3309.
    /// </summary>
    public static RedisTransportExpression AddNamedRedisBroker(this WolverineOptions options, BrokerName name, string connectionString)
    {
        var transport = new RedisTransport(name.Name, connectionString);
        options.Transports.Add(transport);
        return new RedisTransportExpression(transport, options);
    }

    /// <summary>
    /// Register an additional, independent Redis broker addressed by caller-supplied
    /// <see cref="ConfigurationOptions"/>. See <see cref="AddNamedRedisBroker(WolverineOptions, BrokerName, string)"/>. GH-3309.
    /// </summary>
    public static RedisTransportExpression AddNamedRedisBroker(this WolverineOptions options, BrokerName name, ConfigurationOptions configurationOptions)
    {
        var transport = new RedisTransport(name.Name, configurationOptions);
        options.Transports.Add(transport);
        return new RedisTransportExpression(transport, options);
    }

    /// <summary>
    /// Register an additional, independent Redis broker addressed by a caller-managed
    /// <see cref="IConnectionMultiplexer"/> (which Wolverine does NOT dispose).
    /// See <see cref="AddNamedRedisBroker(WolverineOptions, BrokerName, string)"/>. GH-3309.
    /// </summary>
    public static RedisTransportExpression AddNamedRedisBroker(this WolverineOptions options, BrokerName name, IConnectionMultiplexer connectionMultiplexer)
    {
        var transport = new RedisTransport(name.Name, connectionMultiplexer);
        options.Transports.Add(transport);
        return new RedisTransportExpression(transport, options);
    }

    /// <summary>
    /// Register an additional, independent Redis broker addressed by an <see cref="IConnectionMultiplexer"/>
    /// resolved from the IoC container at runtime (which Wolverine does NOT dispose).
    /// See <see cref="AddNamedRedisBroker(WolverineOptions, BrokerName, string)"/>. GH-3309.
    /// </summary>
    public static RedisTransportExpression AddNamedRedisBroker(this WolverineOptions options, BrokerName name, Func<IServiceProvider, IConnectionMultiplexer> connectionFactory)
    {
        var transport = new RedisTransport(name.Name, connectionFactory);
        options.Transports.Add(transport);
        return new RedisTransportExpression(transport, options);
    }

    /// <summary>
    /// Publish messages to a Redis stream on an additional, named broker registered via
    /// <see cref="AddNamedRedisBroker(WolverineOptions, BrokerName, string)"/>. GH-3309.
    /// </summary>
    /// <param name="publishing">Publishing configuration</param>
    /// <param name="name">Identity of the additional Redis broker</param>
    /// <param name="streamKey">Redis stream key name</param>
    /// <param name="databaseId">Redis database ID (default 0)</param>
    public static RedisSubscriberConfiguration ToRedisStreamOnNamedBroker(this IPublishToExpression publishing, BrokerName name, string streamKey, int databaseId = 0)
    {
        var transport = publishing.As<PublishingExpression>().Parent.RedisTransport(name);

        var endpoint = transport.StreamEndpoint(streamKey, databaseId);

        publishing.To(endpoint.Uri);

        return new RedisSubscriberConfiguration(endpoint);
    }

    /// <summary>
    /// Listen to a Redis stream on an additional, named broker registered via
    /// <see cref="AddNamedRedisBroker(WolverineOptions, BrokerName, string)"/>. GH-3309.
    /// </summary>
    /// <param name="options">Wolverine configuration options</param>
    /// <param name="name">Identity of the additional Redis broker</param>
    /// <param name="streamKey">Redis stream key name</param>
    /// <param name="consumerGroup">Consumer group name</param>
    /// <param name="databaseId">Redis database ID (default 0)</param>
    public static RedisListenerConfiguration ListenToRedisStreamOnNamedBroker(this WolverineOptions options, BrokerName name, string streamKey, string consumerGroup, int databaseId = 0)
    {
        var transport = options.RedisTransport(name);

        var endpoint = transport.StreamEndpoint(streamKey, databaseId, e =>
        {
            e.ConsumerGroup = consumerGroup;
            e.IsListener = true;
        });

        return new RedisListenerConfiguration(endpoint);
    }

    /// <summary>
    /// Configure Wolverine to publish messages to the specified Redis stream (uses database 0)
    /// </summary>
    /// <param name="publishing">Publishing configuration</param>
    /// <param name="streamKey">Redis stream key name</param>
    /// <returns>Stream endpoint for further configuration</returns>
    public static RedisSubscriberConfiguration ToRedisStream(this IPublishToExpression publishing, string streamKey)
    {
        return publishing.ToRedisStream(streamKey, 0);
    }

    /// <summary>
    /// Configure Wolverine to publish messages to the specified Redis stream with database ID
    /// </summary>
    /// <param name="publishing">Publishing configuration</param>
    /// <param name="streamKey">Redis stream key name</param>
    /// <param name="databaseId">Redis database ID</param>
    /// <returns>Stream endpoint for further configuration</returns>
    public static RedisSubscriberConfiguration ToRedisStream(this IPublishToExpression publishing, string streamKey, int databaseId)
    {
        // Use correct pattern from Kafka transport
        var transports = publishing.As<PublishingExpression>().Parent.Transports;
        var transport = transports.GetOrCreate<RedisTransport>();
        
        var endpoint = transport.StreamEndpoint(streamKey, databaseId);
        
        // Register this as a publishing destination
        publishing.To(endpoint.Uri);
        
        return new RedisSubscriberConfiguration(endpoint);
    }

    /// <summary>
    /// Configure Wolverine to listen to messages from the specified Redis stream with a consumer group (uses database 0)
    /// </summary>
    /// <param name="options">Wolverine configuration options</param>
    /// <param name="streamKey">Redis stream key name</param>
    /// <param name="consumerGroup">Consumer group name</param>
    /// <returns>Stream endpoint for further configuration</returns>
    public static RedisListenerConfiguration ListenToRedisStream(this WolverineOptions options, string streamKey, string consumerGroup)
    {
        return options.ListenToRedisStream(streamKey, consumerGroup, 0);
    }

    /// <summary>
    /// Configure Wolverine to listen to a Redis stream with starting position control
    /// </summary>
    public static RedisListenerConfiguration ListenToRedisStream(this WolverineOptions options, string streamKey, string consumerGroup, StartFrom startFrom)
    {
        var endpoint = options.ListenToRedisStream(streamKey, consumerGroup, 0);

        if (startFrom == StartFrom.Beginning) return endpoint.StartFromBeginning();
        return endpoint.StartFromNewMessages();
    }

    /// <summary>
    /// Configure Wolverine to listen to messages from the specified Redis stream with a consumer group and database ID
    /// </summary>
    /// <param name="options">Wolverine configuration options</param>
    /// <param name="streamKey">Redis stream key name</param>
    /// <param name="consumerGroup">Consumer group name</param>
    /// <param name="databaseId">Redis database ID</param>
    /// <returns>Stream endpoint for further configuration</returns>
    public static RedisListenerConfiguration ListenToRedisStream(this WolverineOptions options, string streamKey, string consumerGroup, int databaseId)
    {
        var transport = options.Transports.GetOrCreate<RedisTransport>();
        if (transport == null)
        {
            throw new InvalidOperationException("Redis transport has not been configured. Call UseRedisTransport() first.");
        }

        var endpoint = transport.StreamEndpoint(streamKey, databaseId, e =>
        {
            e.ConsumerGroup = consumerGroup;
            e.IsListener = true;
        });

        return new RedisListenerConfiguration(endpoint);
    }

    /// <summary>
    /// Create a sharded message topology with Redis streams named
    /// baseName1, baseName2, etc.
    /// </summary>
    /// <param name="rules"></param>
    /// <param name="baseName"></param>
    /// <param name="numberOfEndpoints"></param>
    /// <param name="configure"></param>
    /// <returns></returns>
    public static MessagePartitioningRules PublishToShardedRedisStreams(this MessagePartitioningRules rules, string baseName, int numberOfEndpoints, Action<PartitionedMessageTopologyWithStreams> configure)
    {
        rules.AddPublishingTopology((opts, _) =>
        {
            var topology = new PartitionedMessageTopologyWithStreams(opts, PartitionSlots.Five, baseName, numberOfEndpoints);
            topology.ConfigureListening(x => {});
            configure(topology);
            topology.AssertValidity();

            return topology;
        });

        return rules;
    }

    /// <summary>
    /// Use sharded Redis streams for global partitioned message processing.
    /// Streams will be named baseName1, baseName2, etc.
    /// </summary>
    /// <param name="topology"></param>
    /// <param name="baseName"></param>
    /// <param name="numberOfEndpoints"></param>
    /// <param name="configure"></param>
    /// <returns></returns>
    public static GlobalPartitionedMessageTopology UseShardedRedisStreams(
        this GlobalPartitionedMessageTopology topology, string baseName, int numberOfEndpoints,
        Action<PartitionedMessageTopologyWithStreams>? configure = null)
    {
        topology.SetExternalTopology(opts =>
        {
            var t = new PartitionedMessageTopologyWithStreams(opts, PartitionSlots.Five, baseName, numberOfEndpoints);
            configure?.Invoke(t);
            return t;
        }, baseName);
        return topology;
    }
}
