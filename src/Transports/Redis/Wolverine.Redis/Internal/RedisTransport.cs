using System.Collections.Concurrent;
using System.Linq;
using JasperFx.Core;
using JasperFx.Descriptors;
using Microsoft.Extensions.Logging;
using StackExchange.Redis;
using Spectre.Console;
using Wolverine.Configuration;
using Wolverine.Runtime;
using Wolverine.Transports;

namespace Wolverine.Redis.Internal;

public class RedisTransport : BrokerTransport<RedisStreamEndpoint>, IAsyncDisposable, IDescribeReplyEndpointSetup
{
    /// <summary>
    ///     GH-6792. What gives this transport a reply endpoint, for the error request/reply throws without one
    /// </summary>
    public string DescribeHowToEnableReplies()
    {
        return "Redis gives each node a reply stream while SystemQueuesEnabled(true), the default, but never in the serverless modes (ReplyStreamPrefix() puts it under a key prefix a Redis ACL allows). Or mark a Redis stream listener with UseForReplies()";
    }

    public const string ProtocolName = "redis";

    // The URI scheme for this transport instance's endpoints. Equal to ProtocolName ("redis") for the
    // default broker, or the BrokerName for an additional named broker (AddNamedRedisBroker), so named
    // brokers' endpoints never collide with the default redis:// broker. GH-3309.
    private readonly string _protocol;

    private readonly LightweightCache<string, RedisStreamEndpoint> _streams;
    // GH-6528. Lazy values, so two endpoints resolving the same connection string at once build one multiplexer
    // instead of connecting twice and leaking the one GetOrAdd threw away
    private readonly ConcurrentDictionary<string, Lazy<IConnectionMultiplexer>> _connections = new();
    private readonly object _tenantConnectionLock = new();
    private readonly Lazy<IConnectionMultiplexer> _defaultConnection;

    /// <summary>
    /// Tenants that declare their own dedicated Redis connection (broker-per-tenant). Keyed by tenant id.
    /// GH-3309.
    /// </summary>
    internal LightweightCache<string, RedisTenant> Tenants { get; } = new(id => new RedisTenant(id));

    // Exactly one of these four connection sources is populated, used in precedence order: a
    // caller-managed multiplexer, a factory that resolves one from the IoC container, caller-supplied
    // ConfigurationOptions, or a connection string. GH-3110 — the first three let callers wire up
    // StackExchange.Redis extensions such as Microsoft.Azure.StackExchangeRedis for Entra ID /
    // Managed Identity token refresh. Wolverine owns (and disposes) only the multiplexers it builds
    // itself from ConfigurationOptions / a connection string.
    // Not readonly: a repeated UseRedisTransport() call configures this transport again rather than replacing it (GH-6987)
    private IConnectionMultiplexer? _externalConnection;
    private Func<IServiceProvider, IConnectionMultiplexer>? _connectionFactory;
    private IServiceProvider? _services;
    private ConfigurationOptions? _configurationOptions;
    // Not readonly: UseRedisTransportUsingNamedConnection() / AddNamedRedisBrokerUsingNamedConnection() replace it
    // with the value resolved from IConfiguration at the top of host startup. GH-5126.
    private string? _connectionString;

    /// <summary>
    /// Enable/disable creation of system endpoints like reply streams
    /// </summary>
    public bool SystemQueuesEnabled { get; set; } = true;
    
    public bool DeleteStreamEntryOnAck { get; set; } = false;

    /// <summary>
    /// Database ID to use for the per-node reply stream endpoint. Defaults to 0.
    /// </summary>
    public int ReplyDatabaseId { get; set; } = 0;

    /// <summary>
    /// GH-6797. Prepended to the per-node reply stream's key, followed by ':' unless it already ends with one, so
    /// the stream can match a Redis ACL key pattern such as <c>~myapp:*</c>. Null, the default, keeps the
    /// <c>wolverine.response.{service}.{node}</c> key
    /// </summary>
    public string? ReplyStreamPrefix { get; set; }

    /// <summary>
    /// GH-6797. How long the per-node reply stream outlives its node. The listener refreshes this expiry while the
    /// node runs, and a graceful shutdown deletes the stream, so a node that crashes leaves its reply stream behind
    /// for this long at most rather than forever. 30 minutes, as Rabbit MQ's reply queue
    /// </summary>
    internal TimeSpan ReplyStreamExpiry { get; set; } = 30.Minutes();

    /// <summary>
    /// The per-node reply stream, when one was built
    /// </summary>
    internal RedisStreamEndpoint? ReplyStream { get; private set; }

    internal string BuildReplyStreamKey(string baseKey)
    {
        if (ReplyStreamPrefix.IsEmpty()) return baseKey;

        return ReplyStreamPrefix!.EndsWith(':') ? ReplyStreamPrefix + baseKey : ReplyStreamPrefix + ":" + baseKey;
    }

    /// <summary>
    /// How many times the scheduled-message sweep will fail to deserialize an entry in
    /// <c>{stream}:scheduled</c> before moving its raw bytes to the dead letter queue. Defaults to 3.
    ///
    /// <para>GH-3613 stopped the sweep from deleting entries it could not read, because that was silently
    /// destroying scheduled retries. The cost was that a genuinely unreadable payload — a truncated write, a
    /// serializer change, a hand-edited key — then stayed in the sorted set forever and re-warned on every
    /// sweep. This bounds that: unreadable is not the same as expired, but it is not permanent either. Set to
    /// 0 to disable and keep such entries indefinitely. See GH-3644.</para>
    ///
    /// <para>Entries are only ever dead-lettered, never dropped, and only when the listening endpoint has its
    /// native dead letter queue enabled. With it disabled the entry is left in place regardless.</para>
    /// </summary>
    public int MaxScheduledReadAttempts { get; set; } = 3;

    /// <summary>
    /// Customizable selector to build a stable consumer name for listeners when an endpoint-level ConsumerName is not set.
    /// Defaults to ServiceName-NodeNumber-MachineName (lowercased and sanitized).
    /// </summary>
    [DescribeAsConfigurationState]
    public Func<IWolverineRuntime, RedisStreamEndpoint, string>? DefaultConsumerNameSelector { get; set; }
    
    /// <summary>
    /// Default constructor for GetOrCreate pattern - uses localhost:6379
    /// </summary>
    public RedisTransport() : this(ProtocolName, "localhost:6379")
    {
        // Default constructor for GetOrCreate<T>()
    }

    /// <summary>
    /// Constructor used when connecting to more than one Redis broker from a single application. The
    /// <paramref name="protocol"/> doubles as the additional broker's URI scheme so its endpoints don't
    /// collide with the default <c>redis://</c> broker. Reached through
    /// <see cref="AddNamedRedisBroker(WolverineOptions, BrokerName, string)"/>. Wolverine owns the
    /// underlying <see cref="ConnectionMultiplexer"/> and disposes it on shutdown.
    /// </summary>
    public RedisTransport(string protocol, string connectionString) : base(protocol, "Redis Streams Transport", [protocol])
    {
        _protocol = protocol;
        _connectionString = connectionString ?? throw new ArgumentNullException(nameof(connectionString));
        _streams = buildStreamCache();
        _defaultConnection = new Lazy<IConnectionMultiplexer>(createDefaultConnection);
    }

    /// <summary>
    /// Connect to Redis with a StackExchange.Redis connection string. Wolverine owns the underlying
    /// <see cref="ConnectionMultiplexer"/> and disposes it on shutdown.
    /// </summary>
    public RedisTransport(string connectionString) : this(ProtocolName, connectionString)
    {
    }

    /// <summary>
    /// Connect to a named Redis broker with a caller-supplied <see cref="ConfigurationOptions"/>. The
    /// <paramref name="protocol"/> doubles as the broker's URI scheme. GH-3110.
    /// </summary>
    public RedisTransport(string protocol, ConfigurationOptions configurationOptions) : base(protocol, "Redis Streams Transport", [protocol])
    {
        _protocol = protocol;
        _configurationOptions = configurationOptions ?? throw new ArgumentNullException(nameof(configurationOptions));
        _streams = buildStreamCache();
        _defaultConnection = new Lazy<IConnectionMultiplexer>(createDefaultConnection);
    }

    /// <summary>
    /// Connect to Redis with a caller-supplied <see cref="ConfigurationOptions"/>. Wolverine owns the
    /// <see cref="ConnectionMultiplexer"/> it builds from these options and disposes it on shutdown. Use
    /// this to wire up StackExchange.Redis extensions (e.g. Microsoft.Azure.StackExchangeRedis for Entra
    /// ID / Managed Identity token refresh) that augment <see cref="ConfigurationOptions"/>. GH-3110.
    /// </summary>
    public RedisTransport(ConfigurationOptions configurationOptions) : this(ProtocolName, configurationOptions)
    {
    }

    /// <summary>
    /// Connect to a named Redis broker with a caller-managed <see cref="IConnectionMultiplexer"/>. The
    /// <paramref name="protocol"/> doubles as the broker's URI scheme. Wolverine does NOT dispose the
    /// supplied multiplexer. GH-3110.
    /// </summary>
    public RedisTransport(string protocol, IConnectionMultiplexer connection) : base(protocol, "Redis Streams Transport", [protocol])
    {
        _protocol = protocol;
        _externalConnection = connection ?? throw new ArgumentNullException(nameof(connection));
        _streams = buildStreamCache();
        _defaultConnection = new Lazy<IConnectionMultiplexer>(createDefaultConnection);
    }

    /// <summary>
    /// Connect to Redis with a caller-managed <see cref="IConnectionMultiplexer"/>. Wolverine uses the
    /// supplied multiplexer as-is and does NOT dispose it — the caller owns its lifetime (and any token
    /// refresh / reconnect policy wired into it). GH-3110.
    /// </summary>
    public RedisTransport(IConnectionMultiplexer connection) : this(ProtocolName, connection)
    {
    }

    /// <summary>
    /// Connect to a named Redis broker with an <see cref="IConnectionMultiplexer"/> resolved from the
    /// application's IoC container at runtime. The <paramref name="protocol"/> doubles as the broker's URI
    /// scheme. Wolverine does NOT dispose the resolved multiplexer. GH-3110.
    /// </summary>
    public RedisTransport(string protocol, Func<IServiceProvider, IConnectionMultiplexer> connectionFactory) : base(protocol, "Redis Streams Transport", [protocol])
    {
        _protocol = protocol;
        _connectionFactory = connectionFactory ?? throw new ArgumentNullException(nameof(connectionFactory));
        _streams = buildStreamCache();
        _defaultConnection = new Lazy<IConnectionMultiplexer>(createDefaultConnection);
    }

    /// <summary>
    /// Connect to Redis with an <see cref="IConnectionMultiplexer"/> resolved from the application's IoC
    /// container at runtime. Use this to share a single multiplexer (e.g. one registered as a singleton,
    /// possibly with Microsoft.Azure.StackExchangeRedis token refresh) between Wolverine and the rest of
    /// the application. The resolved multiplexer is assumed to be owned by the container — Wolverine uses
    /// it as-is and does NOT dispose it. GH-3110.
    /// </summary>
    public RedisTransport(Func<IServiceProvider, IConnectionMultiplexer> connectionFactory) : this(ProtocolName, connectionFactory)
    {
    }

    /// <summary>
    /// The StackExchange.Redis connection string this transport connects with, when it was configured by one.
    /// Null for a transport configured by <see cref="ConfigurationOptions"/> or a caller-managed multiplexer.
    /// </summary>
    internal string? ConnectionString => _connectionString;

    /// <summary>
    /// Replace the connection string with one resolved later than construction -- by name from
    /// <c>IConfiguration</c>, once the container is built. The transport only uses the connection string when it
    /// builds its default multiplexer (first <see cref="GetConnection"/>, from <see cref="ConnectAsync"/>) or
    /// describes itself, so this must run before that. GH-5126.
    /// </summary>
    internal void ApplyConnectionString(string connectionString)
    {
        ArgumentException.ThrowIfNullOrEmpty(connectionString);

        if (_configurationOptions != null || _externalConnection != null || _connectionFactory != null)
        {
            throw new InvalidOperationException(
                "This Redis transport is not configured by a connection string, so a connection string cannot be applied to it.");
        }

        if (_defaultConnection.IsValueCreated)
        {
            throw new InvalidOperationException(
                "The Redis transport has already connected, so its connection string can no longer be changed.");
        }

        _connectionString = connectionString;
    }

    /// <summary>
    /// GH-6987. Connect with another connection source than the one this transport was built with: the last
    /// <c>UseRedisTransport()</c> call wins, as the last <c>UseRabbitMq(configure)</c> call does, and everything already
    /// configured on this transport stays on it. Exactly one of the arguments is not null. Configuration time only.
    /// </summary>
    internal void ReplaceConnectionSource(string? connectionString = null, ConfigurationOptions? configurationOptions = null,
        IConnectionMultiplexer? connection = null, Func<IServiceProvider, IConnectionMultiplexer>? connectionFactory = null)
    {
        var given = (connectionString != null ? 1 : 0) + (configurationOptions != null ? 1 : 0) + (connection != null ? 1 : 0) +
                    (connectionFactory != null ? 1 : 0);
        if (given != 1)
        {
            throw new ArgumentException("Exactly one Redis connection source must be given");
        }

        if (_defaultConnection.IsValueCreated)
        {
            throw new InvalidOperationException(
                "The Redis transport has already connected, so its connection can no longer be changed.");
        }

        _connectionString = connectionString;
        _configurationOptions = configurationOptions;
        _externalConnection = connection;
        _connectionFactory = connectionFactory;
    }

    private LightweightCache<string, RedisStreamEndpoint> buildStreamCache()
    {
        return new LightweightCache<string, RedisStreamEndpoint>(
            cacheKey =>
            {
                // Parse the cache key format: {databaseId}:{streamKey}
                var parts = cacheKey.Split(':', 2);
                if (parts.Length != 2 || !int.TryParse(parts[0], out var databaseId))
                {
                    throw new ArgumentException($"Invalid cache key format. Expected 'databaseId:streamKey', got '{cacheKey}'");
                }
                var streamKey = parts[1];
                return new RedisStreamEndpoint(
                    new Uri($"{_protocol}://stream/{databaseId}/{streamKey}"),
                    this,
                    EndpointRole.Application);
            });
    }

    private IConnectionMultiplexer createDefaultConnection()
    {
        if (_externalConnection != null) return _externalConnection;

        if (_connectionFactory != null)
        {
            var services = _services ?? throw new InvalidOperationException(
                "The Redis transport's IConnectionMultiplexer factory cannot be resolved before the Wolverine host has started. " +
                "This usually means a Redis connection was requested before ConnectAsync ran.");
            return _connectionFactory(services);
        }

        if (_configurationOptions != null) return ConnectionMultiplexer.Connect(_configurationOptions);
        return ConnectionMultiplexer.Connect(_connectionString!);
    }

    /// <summary>
    /// True when Wolverine built the default connection itself (from a connection string or
    /// ConfigurationOptions) and is therefore responsible for disposing it. A caller-managed multiplexer
    /// or one resolved from the IoC container is owned elsewhere and must not be disposed here.
    /// </summary>
    private bool OwnsDefaultConnection => _externalConnection == null && _connectionFactory == null;

    public override Uri ResourceUri
    {
        get
        {
            // Derive the resource URI from whichever connection source is configured.
            var endpoint = primaryEndPoint();

            if (endpoint == null)
            {
                return new Uri($"{_protocol}://localhost:6379");
            }

            return new Uri($"{_protocol}://{endpoint}");
        }
    }

    private System.Net.EndPoint? primaryEndPoint()
    {
        if (_externalConnection != null) return _externalConnection.GetEndPoints().FirstOrDefault();
        if (_connectionFactory != null)
        {
            // Only known once the factory has resolved a multiplexer (after the host has started).
            return _defaultConnection.IsValueCreated ? _defaultConnection.Value.GetEndPoints().FirstOrDefault() : null;
        }
        if (_configurationOptions != null) return _configurationOptions.EndPoints.FirstOrDefault();
        return ConfigurationOptions.Parse(_connectionString!).EndPoints.FirstOrDefault();
    }

    /// <summary>
    /// A diagnostic-safe summary of how this transport connects to Redis. The <c>password</c> in a
    /// connection string or <see cref="ConfigurationOptions"/> is masked; a caller-managed multiplexer is
    /// reported as such (Wolverine never sees its credentials). Safe to render in diagnostic output.
    /// </summary>
    public string ConnectionSummary =>
        _externalConnection != null ? "caller-managed IConnectionMultiplexer"
        : _connectionFactory != null ? "caller-managed IConnectionMultiplexer factory"
        : _configurationOptions != null ? SanitizeConfigurationOptionsForLogging(_configurationOptions)
        : SanitizeConnectionStringForLogging(_connectionString!);

    public override string? DescribeEndpoint()
    {
        // Prefer a clean host:port; primaryEndPoint() never exposes credentials. Fall back to the already-sanitized
        // ConnectionSummary for caller-managed multiplexers or a factory not yet resolved.
        return primaryEndPoint() switch
        {
            System.Net.DnsEndPoint dns => $"{dns.Host}:{dns.Port}",
            System.Net.IPEndPoint ip => $"{ip.Address}:{ip.Port}",
            { } endpoint => endpoint.ToString(),
            _ => ConnectionSummary
        };
    }

    internal IDatabase GetDatabase(string? connectionString = null, int database = 0)
    {
        var connection = GetConnection(connectionString);
        return connection.GetDatabase(database);
    }

    internal IConnectionMultiplexer GetConnection(string? connectionString = null)
    {
        // A caller-managed multiplexer is the single shared connection, regardless of any per-endpoint
        // connection-string override.
        if (_externalConnection != null) return _externalConnection;

        if (connectionString != null)
        {
            var connection = _connections.GetOrAdd(connectionString,
                cs => new Lazy<IConnectionMultiplexer>(() => ConnectionMultiplexer.Connect(cs)));
            try
            {
                return connection.Value;
            }
            catch (Exception)
            {
                // Don't cache a failed connection attempt for good, so the next caller tries again
                _connections.TryRemove(new KeyValuePair<string, Lazy<IConnectionMultiplexer>>(connectionString, connection));
                throw;
            }
        }

        return _defaultConnection.Value;
    }

    /// <summary>
    /// Resolve the Redis connection for a tenant: the tenant's own dedicated multiplexer when it declares
    /// its own connection string / <see cref="ConfigurationOptions"/> / <see cref="IConnectionMultiplexer"/>,
    /// otherwise the shared transport connection. Each dedicated tenant is an independent Redis server, so
    /// the same stream key + consumer group live on each without collision. GH-3309.
    /// </summary>
    internal IConnectionMultiplexer GetTenantConnection(RedisTenant tenant)
    {
        if (!tenant.HasOwnConnection) return GetConnection();

        // Lazily build (and cache on the tenant) so the connection resolves correctly regardless of whether
        // ConnectAsync has run yet.
        var existing = tenant.Connection;
        if (existing != null) return existing;

        // GH-6528. Built once: two threads racing here would otherwise each connect, and the multiplexer that lost
        // the ??= would never be disposed
        lock (_tenantConnectionLock)
        {
            return tenant.Connection ??= tenant.BuildConnection();
        }
    }

    public override async ValueTask ConnectAsync(IWolverineRuntime runtime)
    {
        // Capture the IoC container so a factory-based connection can be resolved. ConnectAsync runs
        // before any endpoint forces a connection (BrokerTransport.startupAsync), so this is set in time.
        _services ??= runtime.Services;

        runtime.Logger.LogInformation("Connecting to Redis at {ConnectionString}", ConnectionSummary);
        
        try
        {
            // Initialize the default connection
            var connection = GetConnection();
            
            // Test the connection
            var db = connection.GetDatabase();
            await db.PingAsync();

            runtime.Logger.LogInformation("Successfully connected to Redis");

            // Tenants that declare their own connection get a dedicated multiplexer they own for the lifetime
            // of the transport. Eagerly connect and ping each so a misconfigured tenant fails fast at startup.
            foreach (var tenant in Tenants.Where(x => x.HasOwnConnection))
            {
                var tenantConnection = GetTenantConnection(tenant);
                await tenantConnection.GetDatabase().PingAsync();
                runtime.Logger.LogInformation("Created dedicated Redis connection for tenant {TenantId}", tenant.TenantId);
            }
        }
        catch (Exception ex)
        {
            runtime.Logger.LogError(ex, "Failed to connect to Redis");
            throw;
        }
    }

    public override WolverineTransportHealthCheck BuildHealthCheck(IWolverineRuntime runtime)
    {
        return new RedisHealthCheck(this, runtime.DurabilitySettings.Clock);
    }

    public override IEnumerable<PropertyColumn> DiagnosticColumns()
    {
        yield return new PropertyColumn("Stream Key", "streamKey");
        yield return new PropertyColumn("Consumer Group", "consumerGroup"); 
        yield return new PropertyColumn("Message Count", "messageCount", Justify.Right);
    }

    protected override IEnumerable<RedisStreamEndpoint> endpoints()
    {
        return _streams.ToArray();
    }

    protected override RedisStreamEndpoint findEndpointByUri(Uri uri)
    {
        if (uri.Scheme != Protocol)
        {
            throw new ArgumentException($"Invalid scheme for Redis transport: {uri.Scheme}");
        }

        // Only support the new format: redis://stream/{dbId}/{streamKey}
        if (!uri.Host.Equals("stream", StringComparison.OrdinalIgnoreCase))
        {
            throw new ArgumentException($"Redis URI must use the format 'redis://stream/{{dbId}}/{{streamKey}}': {uri}");
        }

        if (uri.Segments.Length < 3)
        {
            throw new ArgumentException($"Redis URI must specify both database ID and stream key in format 'redis://stream/{{dbId}}/{{streamKey}}': {uri}");
        }

        var databaseSegment = uri.Segments[1].TrimEnd('/');
        var streamKeySegment = uri.Segments[2].TrimEnd('/');

        if (!int.TryParse(databaseSegment, out var databaseId) || databaseId < 0)
        {
            throw new ArgumentException($"Database ID must be a non-negative integer in Redis URI: {uri}");
        }

        if (string.IsNullOrEmpty(streamKeySegment))
        {
            throw new ArgumentException($"Stream key cannot be empty in Redis URI: {uri}");
        }

        // Create cache key that includes database ID to avoid conflicts
        var cacheKey = $"{databaseId}:{streamKeySegment}";
        var endpoint = _streams[cacheKey];

        // Parse consumer group from query string if present
        var query = System.Web.HttpUtility.ParseQueryString(uri.Query);
        var consumerGroup = query["consumerGroup"];
        if (!string.IsNullOrEmpty(consumerGroup))
        {
            endpoint.ConsumerGroup = consumerGroup;
        }

        return endpoint;
    }

    /// <summary>
    /// Get or create a Redis stream endpoint by stream key (uses database 0)
    /// </summary>
    public RedisStreamEndpoint StreamEndpoint(string streamKey)
    {
        return StreamEndpoint(streamKey, 0);
    }

    /// <summary>
    /// Get or create a Redis stream endpoint by stream key and database ID
    /// </summary>
    public RedisStreamEndpoint StreamEndpoint(string streamKey, int databaseId)
    {
        var cacheKey = $"{databaseId}:{streamKey}";
        return _streams[cacheKey];
    }

    /// <summary>
    /// Configure a Redis stream endpoint (uses database 0)
    /// </summary>
    public RedisStreamEndpoint StreamEndpoint(string streamKey, Action<RedisStreamEndpoint> configure)
    {
        return StreamEndpoint(streamKey, 0, configure);
    }

    /// <summary>
    /// Configure a Redis stream endpoint with database ID
    /// </summary>
    public RedisStreamEndpoint StreamEndpoint(string streamKey, int databaseId, Action<RedisStreamEndpoint> configure)
    {
        var endpoint = StreamEndpoint(streamKey, databaseId);
        configure(endpoint);
        return endpoint;
    }

    public async ValueTask DisposeAsync()
    {
        await deleteReplyStreamAsync();

        try
        {
            var owned = _connections.Values.Where(x => x.IsValueCreated).Select(x => x.Value).ToList();

            // Dispose the default connection only if Wolverine created it. A caller-managed
            // IConnectionMultiplexer, or one resolved from the IoC container via a factory, is owned
            // elsewhere and must never be disposed here. GH-3110.
            if (_defaultConnection.IsValueCreated && OwnsDefaultConnection)
            {
                owned.Add(_defaultConnection.Value);
            }

            // Dispose only the tenant multiplexers Wolverine built itself (from a connection string /
            // ConfigurationOptions). A caller-managed tenant IConnectionMultiplexer is owned elsewhere. GH-3309.
            foreach (var tenant in Tenants.Where(x => x is { Connection: not null, OwnsConnection: true }))
            {
                owned.Add(tenant.Connection!);
            }

            foreach (var connection in owned.Distinct())
            {
                await connection.CloseAsync();
                connection.Dispose();
            }
            _connections.Clear();
        }
        catch (ObjectDisposedException)
        {
            // Already disposed, ignore
        }
        catch (Exception ex)
        {
            // Log but don't throw during disposal
            Console.WriteLine($"Error during Redis connection disposal: {ex.Message}");
        }
    }

    // GH-6797. The reply stream belongs to this node alone and nothing reads it once the node is gone, so a graceful
    // shutdown removes it. A crash leaves it to the expiry the listener keeps refreshing
    private async Task deleteReplyStreamAsync()
    {
        var reply = ReplyStream;
        if (reply == null) return;

        // Never open a connection only to clean up after a node that never connected
        if (_externalConnection == null && !_defaultConnection.IsValueCreated) return;

        try
        {
            var connection = GetConnection();
            if (!connection.IsConnected) return;

            var database = connection.GetDatabase(reply.DatabaseId);
            await database.KeyDeleteAsync([reply.StreamKey, reply.ScheduledMessagesKey]);
        }
        catch (Exception)
        {
            // Best effort: the expiry removes it anyway
        }
    }

    internal string ComputeConsumerName(IWolverineRuntime runtime, RedisStreamEndpoint endpoint)
    {
        if (!string.IsNullOrWhiteSpace(endpoint.ConsumerName)) return endpoint.ConsumerName!;
        var selector = DefaultConsumerNameSelector ?? BuildDefaultConsumerName;
        var name = selector(runtime, endpoint);
        return SanitizeName(name);
    }

    private static string BuildDefaultConsumerName(IWolverineRuntime runtime, RedisStreamEndpoint endpoint)
    {
        var service = string.IsNullOrWhiteSpace(runtime.Options.ServiceName)
            ? "wolverine"
            : runtime.Options.ServiceName!.Trim();
        var node = runtime.DurabilitySettings.AssignedNodeNumber.ToString();
        var host = Environment.MachineName;
        var name = $"{service}-{node}-{host}";
        return name.ToLowerInvariant();
    }

    private static string SanitizeName(string name)
    {
        if (string.IsNullOrWhiteSpace(name)) return "wolverine";
        var chars = name.Select(ch => char.IsLetterOrDigit(ch) || ch == '-' || ch == '_' || ch == ':' || ch == '.' ? ch : '-').ToArray();
        var sanitized = new string(chars);
        return sanitized.Trim('-');
    }

    private static string SanitizeConnectionStringForLogging(string connectionString)
    {
        // Remove password from connection string for logging
        var options = ConfigurationOptions.Parse(connectionString);
        options.Password = options.Password?.Length > 0 ? "****" : null;
        return options.ToString();
    }

    private static string SanitizeConfigurationOptionsForLogging(ConfigurationOptions options)
    {
        // Mask the password without mutating the caller's options instance.
        var clone = options.Clone();
        clone.Password = clone.Password?.Length > 0 ? "****" : null;
        return clone.ToString();
    }

    protected override void tryBuildSystemEndpoints(IWolverineRuntime runtime)
    {
        if (!SystemQueuesEnabled) return;

        // GH-6795. The serverless modes listen for nothing, so each cold start created a reply stream and consumer
        // group nobody consumed, which Redis keeps forever, and stamped a reply-uri that pointed at it
        if (!SystemReplyEndpoint.ShouldBuild(runtime)) return;

        // GH-6884. Resource setup run before the host starts makes a first pass here, and AssignedNodeNumber can
        // change before the second pass at start up. The reply stream is built once and kept, as Rabbit MQ keeps its
        // reply queue (GH-5452), so the runtime listens to the stream setup provisioned rather than a fresh one
        if (ReplyStream != null) return;

        // Create a per-node reply stream endpoint similar to other transports (using database 0).
        // In Solo mode the assigned node number is always 1 (#3188) and the service name is not
        // unique per host, so multiple Solo hosts on one Redis would share a reply stream and
        // cross-deliver replies — key on the always-unique UniqueNodeId instead. Balanced gets a
        // unique AssignedNodeNumber via election. See #3189.
        var replyNode = SystemReplyEndpoint.NodeIdentity(runtime);
        var replyStreamKey = BuildReplyStreamKey(
            $"wolverine.response.{runtime.Options.ServiceName}.{replyNode}".ToLowerInvariant());
        var cacheKey = $"{ReplyDatabaseId}:{replyStreamKey}";
        var replyEndpoint = new RedisStreamEndpoint(
            new Uri($"{Protocol}://stream/{ReplyDatabaseId}/{replyStreamKey}?consumerGroup=wolverine-replies"),
            this,
            EndpointRole.System)
        {
            IsListener = true,
            IsUsedForReplies = true,
            ConsumerGroup = "wolverine-replies",
            EndpointName = "RedisReplies"
        };

        _streams[cacheKey] = replyEndpoint;
        ReplyStream = replyEndpoint;
    }
}
