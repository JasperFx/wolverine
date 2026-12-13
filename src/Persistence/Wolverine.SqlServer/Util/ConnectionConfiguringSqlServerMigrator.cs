using System.Data.Common;
using Weasel.SqlServer;
using Wolverine.RDBMS;

namespace Wolverine.SqlServer.Util;

/// <summary>
///     GH-6497. The <see cref="SqlServerMigrator" /> Wolverine builds. It hands the callback configured with
///     <c>ConfigureConnections()</c> to Weasel's <see cref="SqlServerMigrator.ConfigureConnection" /> (weasel#936), so the
///     connections the migrator opens from connection strings it derives (the admin connection to <c>master</c>, the
///     re-check after a failed <c>CREATE DATABASE</c> and the wait for the new database in
///     <see cref="SqlServerMigrator.EnsureDatabaseExistsAsync" />) carry the same token credentials as Wolverine's own.
/// </summary>
internal sealed class ConnectionConfiguringSqlServerMigrator : SqlServerMigrator, IConfiguresMigratorConnections
{
    public ConnectionConfiguringSqlServerMigrator(Action<DbConnection>? configure)
    {
        // Action<DbConnection> converts to Action<SqlConnection> through delegate contravariance
        ConfigureConnection = configure;
    }

    public bool AppliesConnectionCallback => ConfigureConnection != null;
}
