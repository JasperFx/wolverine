using System.Data.Common;
using Microsoft.Data.SqlClient;
using Wolverine.RDBMS;

namespace Wolverine.SqlServer.Util;

/// <summary>
/// GH-6397. The one place Wolverine.SqlServer creates a <see cref="SqlConnection"/> from a connection string, so the
/// callback configured with <c>ConfigureConnections()</c> runs on every connection Wolverine opens.
/// </summary>
internal static class SqlServerConnections
{
    public static SqlConnection Create(string connectionString, Action<DbConnection>? configure)
    {
        var connection = new SqlConnection(connectionString);
        configure?.Invoke(connection);
        return connection;
    }

    /// <summary>
    /// A connection to the database these settings describe, with their connection callback applied
    /// </summary>
    public static SqlConnection CreateSqlConnection(this DatabaseSettings settings)
    {
        return Create(settings.ConnectionString!, settings.ConfigureConnection);
    }

    /// <summary>
    /// A connection with the callback of <paramref name="settings"/>, but to <paramref name="connectionString"/>. Used
    /// where Wolverine changes the connection string, as the queue fence does to leave the pool.
    /// </summary>
    public static SqlConnection CreateSqlConnection(this DatabaseSettings settings, string connectionString)
    {
        return Create(connectionString, settings.ConfigureConnection);
    }

    public static Action<DbConnection>? Wrap(Action<SqlConnection>? configure)
    {
        return configure == null ? null : connection => configure((SqlConnection)connection);
    }
}

/// <summary>
/// GH-6397. The message store's <see cref="DbDataSource"/>. It behaves like the one
/// <c>SqlClientFactory.CreateDataSource()</c> returns, and also applies the connection callback.
/// </summary>
internal sealed class SqlServerConnectionDataSource : DbDataSource
{
    private readonly Action<DbConnection>? _configure;

    public SqlServerConnectionDataSource(string connectionString, Action<DbConnection>? configure)
    {
        ConnectionString = connectionString ?? throw new ArgumentNullException(nameof(connectionString));
        _configure = configure;
    }

    public override string ConnectionString { get; }

    protected override DbConnection CreateDbConnection()
    {
        return SqlServerConnections.Create(ConnectionString, _configure);
    }
}
