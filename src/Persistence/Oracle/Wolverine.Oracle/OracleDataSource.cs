using System.Data.Common;
using Oracle.ManagedDataAccess.Client;
using NativeOracleDataSource = Oracle.ManagedDataAccess.Client.OracleDataSource;

namespace Wolverine.Oracle;

/// <summary>
/// Thin DbDataSource wrapper for Oracle. Wolverine creates every Oracle connection it opens through this type.
/// </summary>
/// <remarks>
/// GH-6397. With a builder callback (<c>IOracleBackedPersistence.ConfigureDataSource()</c>), connections come from
/// an ODP.NET <see cref="NativeOracleDataSource"/> built by <see cref="OracleDataSourceBuilder"/> with that callback
/// applied, which is how ODP.NET takes a password or token that is not in the connection string. Without one,
/// connections are created from the connection string as before.
/// </remarks>
internal class OracleDataSource : DbDataSource
{
    private readonly string _connectionString;
    private readonly Action<OracleDataSourceBuilder>? _configure;
    private readonly Lazy<NativeOracleDataSource>? _native;

    public OracleDataSource(string connectionString) : this(connectionString, null)
    {
    }

    public OracleDataSource(string connectionString, Action<OracleDataSourceBuilder>? configure)
    {
        _connectionString = connectionString ?? throw new ArgumentNullException(nameof(connectionString));
        _configure = configure;

        if (configure != null)
        {
            _native = new Lazy<NativeOracleDataSource>(() =>
            {
                var builder = new OracleDataSourceBuilder(_connectionString);
                configure(builder);
                return builder.Build();
            });
        }
    }

    public override string ConnectionString => _connectionString;

    /// <summary>
    /// Is a builder callback configured for this data source?
    /// </summary>
    internal bool IsConfigured => _configure != null;

    protected override DbConnection CreateDbConnection()
    {
        return CreateConnection();
    }

    public new OracleConnection CreateConnection()
    {
        return _native == null ? new OracleConnection(_connectionString) : _native.Value.CreateConnection();
    }

    public new async Task<OracleConnection> OpenConnectionAsync(CancellationToken cancellationToken = default)
    {
        var conn = CreateConnection();
        await conn.OpenAsync(cancellationToken);
        return conn;
    }

    /// <summary>
    /// The same database and callback, but with a different connection string. The queue fence uses this to open
    /// its connection outside the connection pool.
    /// </summary>
    internal OracleDataSource WithConnectionString(string connectionString)
    {
        return new OracleDataSource(connectionString, _configure);
    }

    protected override void Dispose(bool disposing)
    {
        if (disposing && _native is { IsValueCreated: true })
        {
            _native.Value.Dispose();
        }

        base.Dispose(disposing);
    }

    protected override async ValueTask DisposeAsyncCore()
    {
        if (_native is { IsValueCreated: true })
        {
            await _native.Value.DisposeAsync();
        }

        await base.DisposeAsyncCore();
    }
}
