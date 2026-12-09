using ActorTests.Backends;
using IntegrationTests;
using Microsoft.EntityFrameworkCore;

namespace ActorTests.EfCore;

/// <summary>
///     GH-6355. A backend whose database also holds actors stored through EF Core: the message store, the slots, and
///     the DbContext all point at the same database
/// </summary>
public interface IEfCoreActorBackend : IActorBackend
{
    void UseDatabase(DbContextOptionsBuilder builder);
}

/// <summary>EF Core actors in PostgreSQL, with their slots on PostgreSQL queues</summary>
public class EfCorePostgresqlActors : PostgresqlActors, IEfCoreActorBackend
{
    public void UseDatabase(DbContextOptionsBuilder builder) => builder.UseNpgsql(Servers.PostgresConnectionString);

    public override string ToString() => "EF Core on PostgreSQL";
}

/// <summary>EF Core actors in SQL Server, with their slots on SQL Server queues</summary>
public class EfCoreSqlServerActors : SqlServerActors, IEfCoreActorBackend
{
    public void UseDatabase(DbContextOptionsBuilder builder) => builder.UseSqlServer(Servers.SqlServerConnectionString);

    public override string ToString() => "EF Core on SQL Server";
}
