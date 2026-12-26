using System.Collections.Concurrent;
using IntegrationTests;
using JasperFx;
using JasperFx.Core;
using JasperFx.Resources;
using Microsoft.EntityFrameworkCore;
using Microsoft.Extensions.DependencyInjection;
using Microsoft.Extensions.Hosting;
using Npgsql;
using Shouldly;
using Wolverine;
using Wolverine.Actors;
using Wolverine.Attributes;
using Wolverine.EntityFrameworkCore;
using Wolverine.Postgresql;
using Wolverine.Runtime;
using Wolverine.Tracking;

namespace ActorTests.EfCore;

// GH-6355. An actor mapped in a DbContext needs a concurrency token on its entity type, or it is refused at startup
public class efcore_actor_without_a_concurrency_token_is_refused_6355
{
    private static Task<IHost> startAsync<TActor>() where TActor : Actor => Host.CreateDefaultBuilder()
        .UseWolverine(opts =>
        {
            opts.Durability.Mode = DurabilityMode.Solo;
            opts.Discovery.DisableConventionalDiscovery().IncludeType<TActor>();

            new EfCorePostgresqlActors().PersistMessages(opts, "efcore_actors_unfenced");
            opts.Services.AddDbContextWithWolverineIntegration<UnfencedActorDbContext>(
                x => x.UseNpgsql(Servers.PostgresConnectionString), "efcore_actors_unfenced");
            opts.UseEntityFrameworkCoreTransactions();

            opts.UseActors(actors => actors.GlobalPartitioned(t =>
                new EfCorePostgresqlActors().UseSlots(opts, t, "efcore_actors_unfenced", "unfenced", 1)));
        }).StartAsync();

    [Fact]
    public async Task startup_says_how_to_map_the_token()
    {
        var ex = await Should.ThrowAsync<InvalidActorException>(() => startAsync<UnfencedEfActor>());

        ex.Message.ShouldContain(typeof(UnfencedEfActor).FullName!);
        ex.Message.ShouldContain(".IsConcurrencyToken()");
    }

    [Fact]
    public async Task a_shadow_token_does_not_count()
    {
        var ex = await Should.ThrowAsync<InvalidActorException>(() => startAsync<ShadowFencedEfActor>());

        ex.Message.ShouldContain("shadow property");
    }
}

public class UnfencedActorDbContext(DbContextOptions<UnfencedActorDbContext> options) : DbContext(options)
{
    protected override void OnModelCreating(ModelBuilder modelBuilder)
    {
        modelBuilder.HasDefaultSchema("efcore_actors");

        // Version is mapped, but EF Core does not check it
        modelBuilder.Entity<UnfencedEfActor>(map =>
        {
            map.ToTable("unfenced");
            map.HasKey(x => x.Id);
        });

        // The token lives in the change tracker only, so the copy kept in memory could not carry it
        modelBuilder.Entity<ShadowFencedEfActor>(map =>
        {
            map.ToTable("shadow_fenced");
            map.HasKey(x => x.Id);
            map.Property<int>("ShadowVersion").IsConcurrencyToken();
        });
    }
}

[WolverineIgnore]
[Actor("ef-unfenced")]
public class UnfencedEfActor : Actor
{
    public Guid Id { get; set; }

    public static UnfencedEfActor Start(StartUnfencedEfActor command) => new() { Id = command.Id };
}

public record StartUnfencedEfActor(Guid Id);

[WolverineIgnore]
[Actor("ef-shadow-fenced")]
public class ShadowFencedEfActor : Actor
{
    public Guid Id { get; set; }

    public static ShadowFencedEfActor Start(StartShadowFencedEfActor command) => new() { Id = command.Id };
}

public record StartShadowFencedEfActor(Guid Id);

// GH-6355. A DbContext Wolverine builds per tenant: each tenant's actors are saved in the tenant's own database, and a
// slot loads them from there when it starts
public class efcore_actors_in_tenant_databases_6355 : IAsyncLifetime
{
    private const string Schema = "efcore_actors_tenanted";
    private static readonly string[] Tenants = ["red", "blue"];

    private IHost _host = null!;

    // GH-6983: databases beside the run's own, so named after it
    private static string databaseFor(string tenant) => RunScope.SiblingDatabase($"efcore_actors_{tenant}");

    private static string connectionStringFor(string tenant) =>
        new NpgsqlConnectionStringBuilder(Servers.PostgresConnectionString) { Database = databaseFor(tenant) }
            .ConnectionString;

    public async ValueTask InitializeAsync()
    {
        TenantTallyActor.Amounts.Clear();

        await using (var conn = new NpgsqlConnection(Servers.PostgresConnectionString))
        {
            await conn.OpenAsync();
            foreach (var tenant in Tenants)
            {
                await using var exists = conn.CreateCommand();
                exists.CommandText = "select count(*) from pg_database where datname = @name";
                exists.Parameters.AddWithValue("name", databaseFor(tenant));
                if (Convert.ToInt32(await exists.ExecuteScalarAsync()) > 0) continue;

                await using var create = conn.CreateCommand();
                create.CommandText = $"create database {databaseFor(tenant)}";
                await create.ExecuteNonQueryAsync();
            }
        }

        _host = await Host.CreateDefaultBuilder()
            .UseWolverine(opts =>
            {
                opts.Durability.Mode = DurabilityMode.Solo;
                opts.Discovery.DisableConventionalDiscovery().IncludeType<TenantTallyActor>();

                // The actor registry, reminders and slot queues are in the main database
                opts.PersistMessagesWithPostgresql(Servers.PostgresConnectionString, Schema)
                    .RegisterStaticTenants(tenants =>
                    {
                        foreach (var tenant in Tenants) tenants.Register(tenant, connectionStringFor(tenant));
                    })
                    .EnableMessageTransport(x => x.TransportSchemaName($"{Schema}_queues").AutoProvision().AutoPurgeOnStartup());

                opts.Services.AddDbContextWithWolverineManagedMultiTenancy<TenantActorDbContext>(
                    (builder, connectionString, _) => builder.UseNpgsql(connectionString.Value), AutoCreate.CreateOrUpdate);
                opts.UseEntityFrameworkCoreTransactions();
                opts.Services.AddResourceSetupOnStartup();

                opts.UseActors(actors => actors.GlobalPartitioned(t => t.UseShardedPostgresqlQueues("tenanted", 2)));
            }).StartAsync();

        await _host.ResetResourceState();
    }

    public async ValueTask DisposeAsync()
    {
        await _host.StopAsync();
        _host.Dispose();
    }

    private WolverineRuntime theRuntime => _host.GetRuntime();

    private Task sendAsync(object message, string tenant) => _host.TrackActivity().IncludeExternalTransports()
        .Timeout(30.Seconds())
        .ExecuteAndWaitAsync(c => c.SendAsync(message, new DeliveryOptions { TenantId = tenant }).AsTask());

    private static async Task<TenantTallyActor?> loadAsync(string tenant, Guid id)
    {
        var options = new DbContextOptionsBuilder<TenantActorDbContext>().UseNpgsql(connectionStringFor(tenant)).Options;
        await using var db = new TenantActorDbContext(options);
        return await db.Tallies.SingleOrDefaultAsync(x => x.Id == id);
    }

    [Fact]
    public async Task each_tenants_actor_is_saved_in_its_own_database_and_loaded_from_it_when_its_slot_starts()
    {
        // The same id in two tenants is two actors
        var id = Guid.NewGuid();
        await sendAsync(new StartTenantTally(id), "red");
        await sendAsync(new StartTenantTally(id), "blue");
        await sendAsync(new AddToTenantTally(id, 1), "red");
        await sendAsync(new AddToTenantTally(id, 10), "blue");

        (await loadAsync("red", id))!.Total.ShouldBe(1);
        (await loadAsync("blue", id))!.Total.ShouldBe(10);

        foreach (var tenant in Tenants)
        {
            var identity = $"actor://tenant-tally/{tenant}/{id}";
            theRuntime.ActorRuntime()!.TryResolve(identity, out var type, out _, out var resolved).ShouldBeTrue();
            var slot = theRuntime.ActorRuntime()!.SlotFor(type, identity, resolved);

            await theRuntime.Endpoints.StopListenerAsync(slot.External, CancellationToken.None);
            await theRuntime.Endpoints.StartListenerAsync(slot.External, CancellationToken.None);
            await slot.Loaded.WaitAsync(30.Seconds(), TestContext.Current.CancellationToken);

            // Loaded from the tenant's database before any message reached it
            slot.TryFind(identity, out var activation).ShouldBeTrue();
            activation.IsLoaded.ShouldBeTrue();
        }

        // The loaded copies carry their stored versions: no conflict, no retry
        await sendAsync(new AddToTenantTally(id, 2), "red");
        await sendAsync(new AddToTenantTally(id, 20), "blue");

        TenantTallyActor.Amounts[("red", id)].ShouldBe([1, 2]);
        TenantTallyActor.Amounts[("blue", id)].ShouldBe([10, 20]);

        var red = (await loadAsync("red", id))!;
        red.Total.ShouldBe(3);
        red.Version.ShouldBe(2);
        (await loadAsync("blue", id))!.Total.ShouldBe(30);
    }
}

public class TenantActorDbContext(DbContextOptions<TenantActorDbContext> options) : DbContext(options)
{
    public DbSet<TenantTallyActor> Tallies => Set<TenantTallyActor>();

    protected override void OnModelCreating(ModelBuilder modelBuilder)
    {
        modelBuilder.HasDefaultSchema("efcore_actors");
        modelBuilder.Entity<TenantTallyActor>(map =>
        {
            map.ToTable("tenant_tallies");
            map.HasKey(x => x.Id);
            map.Property(x => x.Version).IsConcurrencyToken();
        });
    }
}

[WolverineIgnore]
[Actor("tenant-tally")]
public class TenantTallyActor : Actor
{
    public static readonly ConcurrentDictionary<(string, Guid), List<int>> Amounts = new();

    public Guid Id { get; set; }
    public int Total { get; set; }

    public static TenantTallyActor Start(StartTenantTally command) => new() { Id = command.Id };

    public void Handle(AddToTenantTally command, IMessageContext context)
    {
        Total += command.Amount;
        Amounts.GetOrAdd((context.TenantId!, Id), _ => new List<int>()).Add(command.Amount);
    }
}

public record StartTenantTally(Guid Id);

public record AddToTenantTally(Guid Id, int Amount);
