using Weasel.Core;
using Weasel.Postgresql.Tables;
using Wolverine.RDBMS;

namespace Wolverine.Postgresql.Schema;

/// <summary>
/// GH-6256. The actor tables, created in the main store only when actors are turned on with <c>opts.UseActors()</c>
/// </summary>
internal static class ActorTables
{
    public static IEnumerable<Table> For(string schemaName)
    {
        yield return new ActorsTable(schemaName);
    }
}

/// <summary>
/// GH-6256. The <c>wolverine_actors</c> registry: one row per actor, keyed by its identity, with the placement hash a
/// slot finds its actors by
/// </summary>
internal class ActorsTable : Table
{
    public ActorsTable(string schemaName) : base(new DbObjectName(schemaName, DatabaseConstants.ActorsTableName))
    {
        AddColumn(DatabaseConstants.ActorUri, "varchar(500)").NotNull().AsPrimaryKey();
        AddColumn(DatabaseConstants.ActorAlias, "varchar(250)").NotNull();
        AddColumn(DatabaseConstants.ActorId, "varchar(500)").NotNull();
        AddColumn(DatabaseConstants.TenantId, "varchar(250)").AllowNulls();
        AddColumn(DatabaseConstants.ActorStatus, "varchar(25)").NotNull();
        AddColumn<long>(DatabaseConstants.PlacementHash).NotNull();
        AddColumn<bool>(DatabaseConstants.Declared).NotNull();
        AddColumn<DateTimeOffset>(DatabaseConstants.Created).NotNull();
        AddColumn<DateTimeOffset>(DatabaseConstants.LastActivity).NotNull();
        AddColumn<DateTimeOffset>(DatabaseConstants.KeepUntil).AllowNulls();

        Indexes.Add(new IndexDefinition($"idx_{DatabaseConstants.ActorsTableName}_alias_status")
        {
            Columns = [DatabaseConstants.ActorAlias, DatabaseConstants.ActorStatus]
        });

        Indexes.Add(new IndexDefinition($"idx_{DatabaseConstants.ActorsTableName}_tenant")
        {
            Columns = [DatabaseConstants.TenantId]
        });
    }
}
