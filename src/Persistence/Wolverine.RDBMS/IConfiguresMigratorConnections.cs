namespace Wolverine.RDBMS;

/// <summary>
///     GH-6497. A Weasel migrator that applies the persistence's connection callback (<c>ConfigureConnections()</c>
///     on the SQL Server persistence) to the connections it opens itself, such as the admin connection to
///     <c>master</c> that <c>EnsureDatabaseExistsAsync</c> opens to create a missing database. EF Core tenancy asks it
///     whether the credentials come from that callback when the connection string carries none.
/// </summary>
internal interface IConfiguresMigratorConnections
{
    /// <summary>
    ///     True when a connection callback is applied to the connections this migrator opens
    /// </summary>
    bool AppliesConnectionCallback { get; }
}
