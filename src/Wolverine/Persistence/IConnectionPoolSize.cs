namespace Wolverine.Persistence;

/// <summary>
///     GH-7061. A message store that knows the size of its own connection pool, as its connection string sets it (or the
///     driver's default where it does not), so startup checks can compare it with how many connections the application
///     may ask for at once. Internal: the RDBMS message stores implement it, and nothing outside Wolverine needs to.
/// </summary>
internal interface IConnectionPoolSize
{
    /// <summary>
    ///     The most connections the store's pool hands out at once (Npgsql and SqlClient <c>Max Pool Size</c>,
    ///     MySqlConnector <c>Maximum Pool Size</c>, ODP.NET <c>Max Pool Size</c>, each 100 by default), or null when the
    ///     connection string turns pooling off or the size cannot be read
    /// </summary>
    int? MaxConnectionPoolSize { get; }
}
