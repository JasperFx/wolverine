using ActorTests.Backends;
using ActorTests.EfCore;
using IntegrationTests;
using JasperFx.Core;
using JasperFx.Events;
using JasperFx.Resources;
using Marten;
using Microsoft.EntityFrameworkCore;
using Microsoft.Extensions.DependencyInjection;
using Microsoft.Extensions.Hosting;
using Shouldly;
using StaleActorCopies;
using Wolverine;
using Wolverine.Actors;
using Wolverine.EntityFrameworkCore;
using Wolverine.Marten;
using Wolverine.Persistence.Sagas;
using Wolverine.Postgresql;
using Wolverine.RDBMS;
using Wolverine.Runtime;
using Wolverine.Sqlite;
using Wolverine.Tracking;

namespace ActorTests;

// GH-7110. Marten documents and streams, EF Core entities, and the lightweight saga tables of each relational database.
// Polecat, Fisher, RavenDB and CosmosDB have the same tests in their own projects

public abstract class a_stale_copy_of_a_lightweight_actor<TBackend> : a_stale_copy_of_a_stored_actor
    where TBackend : IActorBackend, new()
{
    private static readonly TBackend Backend = new();
    private static readonly string Schema = Backend.SchemaFor("stale_actors_7110");

    protected override async Task<IHost> startAsync()
    {
        var host = await Host.CreateDefaultBuilder()
            .UseWolverine(opts =>
            {
                opts.Durability.Mode = DurabilityMode.Solo;
                opts.Discovery.DisableConventionalDiscovery().IncludeType<BarTab>().IncludeType(typeof(TabNotices));
                Backend.PersistMessages(opts, Schema);
                opts.AddSagaType<BarTab>();
                opts.UseActors(actors => actors.GlobalPartitioned(t => Backend.UseSlots(opts, t, Schema, "tabs", 1)));
                opts.Services.AddResourceSetupOnStartup();
            }).StartAsync();

        await host.ResetResourceState();
        return host;
    }
}

public class a_stale_copy_of_a_lightweight_actor_on_postgresql : a_stale_copy_of_a_lightweight_actor<PostgresqlActors>
{
    // Only actors are fenced on completion. A saga is always read by the message that completes it
    [Fact]
    public async Task an_ordinary_saga_is_still_deleted_whatever_version_its_copy_has()
    {
        var id = $"saga-{Guid.NewGuid():N}";
        var context = new MessageContext(theHost.GetRuntime());
        var storage = await SagaSupport<string, OrdinaryTab>.EnrollAndFetchSagaStorage(context);
        await using (storage)
        {
            await storage.InsertAsync(new OrdinaryTab { Id = id }, TestContext.Current.CancellationToken);
            await storage.UpdateAsync((await storage.LoadAsync(id, TestContext.Current.CancellationToken))!,
                TestContext.Current.CancellationToken);

            await storage.DeleteAsync(new OrdinaryTab { Id = id, Version = 1 }, TestContext.Current.CancellationToken);

            (await storage.LoadAsync(id, TestContext.Current.CancellationToken)).ShouldBeNull();

            // And deleting one that is gone is not a conflict either
            await storage.DeleteAsync(new OrdinaryTab { Id = id, Version = 1 }, TestContext.Current.CancellationToken);
        }
    }
}

[Wolverine.Attributes.WolverineIgnore]
public class OrdinaryTab : Saga
{
    public string Id { get; set; } = null!;
}

public class a_stale_copy_of_a_lightweight_actor_on_sqlserver : a_stale_copy_of_a_lightweight_actor<SqlServerActors>;

[Trait(ActorBackends.Trait, ActorBackends.MySql)]
public class a_stale_copy_of_a_lightweight_actor_on_mysql : a_stale_copy_of_a_lightweight_actor<MySqlQueueActors>;

[Trait(ActorBackends.Trait, ActorBackends.Oracle)]
public class a_stale_copy_of_a_lightweight_actor_on_oracle : a_stale_copy_of_a_lightweight_actor<OracleQueueActors>;

public class a_stale_copy_of_a_lightweight_actor_on_sqlite : a_stale_copy_of_a_stored_actor
{
    private readonly string _file = Path.Combine(Path.GetTempPath(), $"stale-actors-{Guid.NewGuid():N}.db");

    protected override Task<IHost> startAsync() => Host.CreateDefaultBuilder()
        .UseWolverine(opts =>
        {
            opts.Durability.Mode = DurabilityMode.Solo;
            opts.Discovery.DisableConventionalDiscovery().IncludeType<BarTab>().IncludeType(typeof(TabNotices));
            opts.UseSqlitePersistenceAndTransport($"Data Source={_file}");
            opts.AddSagaType<BarTab>();
            opts.UseActors(actors => actors.GlobalPartitioned(t => t.UseShardedSqliteQueues("tabs", 1)));
            opts.Services.AddResourceSetupOnStartup();
        }).StartAsync();

    public override async ValueTask DisposeAsync()
    {
        await base.DisposeAsync();
        foreach (var file in new[] { _file, _file + "-wal", _file + "-shm" }) File.Delete(file);
    }
}

public abstract class a_stale_copy_of_an_efcore_actor<TBackend> : a_stale_copy_of_a_stored_actor
    where TBackend : IEfCoreActorBackend, new()
{
    private static readonly TBackend Backend = new();
    private static readonly string Schema = Backend.SchemaFor("stale_ef_actors_7110");

    protected override async Task<IHost> startAsync()
    {
        var host = await Host.CreateDefaultBuilder()
            .UseWolverine(opts =>
            {
                opts.Durability.Mode = DurabilityMode.Solo;
                opts.Discovery.DisableConventionalDiscovery().IncludeType<BarTab>().IncludeType(typeof(TabNotices));
                Backend.PersistMessages(opts, Schema);

                opts.Services.AddDbContextWithWolverineIntegration<BarTabDbContext>(x => Backend.UseDatabase(x), Schema);
                opts.UseEntityFrameworkCoreTransactions();
                opts.UseEntityFrameworkCoreWolverineManagedMigrations();

                opts.UseActors(actors => actors.GlobalPartitioned(t => Backend.UseSlots(opts, t, Schema, "tabs", 1)));
                opts.Services.AddResourceSetupOnStartup();
            }).StartAsync();

        await host.ResetResourceState();
        return host;
    }
}

public class a_stale_copy_of_an_efcore_actor_on_postgresql : a_stale_copy_of_an_efcore_actor<EfCorePostgresqlActors>;

public class a_stale_copy_of_an_efcore_actor_on_sqlserver : a_stale_copy_of_an_efcore_actor<EfCoreSqlServerActors>;

public class BarTabDbContext(DbContextOptions<BarTabDbContext> options) : DbContext(options)
{
    protected override void OnModelCreating(ModelBuilder modelBuilder)
    {
        modelBuilder.HasDefaultSchema("stale_ef_actor_tables_7110");
        modelBuilder.Entity<BarTab>(map =>
        {
            map.ToTable("bar_tabs");
            map.HasKey(x => x.Id);
            map.Property(x => x.Version).IsConcurrencyToken();
        });
    }
}

public abstract class a_stale_copy_of_a_marten_actor : a_stale_copy_of_an_actor
{
    internal static async Task<IHost> StartMartenAsync(string schema, Type actorType)
    {
        var backend = new PostgresqlActors();
        var host = await Host.CreateDefaultBuilder()
            .UseWolverine(opts =>
            {
                opts.Durability.Mode = DurabilityMode.Solo;
                opts.Discovery.DisableConventionalDiscovery().IncludeType(actorType).IncludeType(typeof(TabNotices));

                opts.Services.AddMarten(m =>
                {
                    m.DisableNpgsqlLogging = true;
                    m.Connection(Servers.PostgresConnectionString);
                    m.DatabaseSchemaName = schema;
                    m.Events.StreamIdentity = StreamIdentity.AsString;
                }).IntegrateWithWolverine(x => x.TransportSchemaName = $"{schema}_queues");

                opts.UseActors(actors => actors.GlobalPartitioned(t => backend.UseSlots(opts, t, schema, "tabs", 1)));
                opts.Services.AddResourceSetupOnStartup();
            }).StartAsync();

        await host.ResetResourceState();
        return host;
    }
}

public class a_stale_copy_of_a_marten_document_actor : a_stale_copy_of_a_stored_actor
{
    protected override Task<IHost> startAsync() =>
        a_stale_copy_of_a_marten_actor.StartMartenAsync("stale_marten_actors_7110", typeof(BarTab));
}

public class a_stale_copy_of_an_event_sourced_marten_actor : a_stale_copy_of_a_marten_actor
{
    protected override Task<IHost> startAsync() =>
        StartMartenAsync("stale_es_marten_actors_7110", typeof(EventSourcedBarTab));
}
