using MySqlConnector;

namespace IntegrationTests;

/// <summary>
///     A <see cref="RunLock" /> on MySQL: a named lock from <c>GET_LOCK</c>, which belongs to the session that took it and
///     is server-wide whatever database the session uses. Wolverine's MySQL schemas are databases, so MySqlTests creates
///     and drops them under fixed names server-wide, and only <see cref="RunLockScope.Server" /> makes sense here.
/// </summary>
public sealed class MySqlRunLock : RunLock
{
    private readonly MySqlConnectionStringBuilder _suite;
    private MySqlConnection? _connection;

    /// <param name="connectionString">The suite's connection string, normally <see cref="Servers.MySqlConnectionString" />.</param>
    public MySqlRunLock(string connectionString) : base(RunLockScope.Server)
    {
        _suite = new MySqlConnectionStringBuilder(connectionString);
    }

    public override string Describe() => $"MySQL at {_suite.Server}:{_suite.Port}";

    protected override string database() => _suite.Database;

    /// <summary>
    ///     The connection a lock is held on: the suite's own, unpooled. A pooled connection would keep its session, and
    ///     the lock, after it is closed.
    /// </summary>
    public string LockConnectionString(string resource)
    {
        return new MySqlConnectionStringBuilder(_suite.ConnectionString)
        {
            Pooling = false,

            // So the processlist shows which run holds the server. GET_LOCK names are 64 characters at most, and so
            // are the suite names this is keyed on.
            ApplicationName = resource
        }.ConnectionString;
    }

    protected override async Task openAsync(string resource, CancellationToken token)
    {
        _connection = new MySqlConnection(LockConnectionString(resource));
        await _connection.OpenAsync(token);
    }

    protected override async Task<bool> tryAcquireAsync(string resource, CancellationToken token)
    {
        await using var command = _connection!.CreateCommand();
        command.CommandText = "select GET_LOCK(@name, @timeout)";
        command.Parameters.AddWithValue("@name", resource);
        command.Parameters.AddWithValue("@timeout", AttemptSeconds);

        // 1 granted, 0 timed out, NULL an error
        var result = await command.ExecuteScalarAsync(token);
        if (result is null or DBNull)
        {
            throw new InvalidOperationException($"GET_LOCK('{resource}') failed");
        }

        return Convert.ToInt32(result) == 1;
    }

    protected override async ValueTask closeAsync()
    {
        if (_connection != null)
        {
            await _connection.DisposeAsync();
            _connection = null;
        }
    }
}
