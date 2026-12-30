using System.ComponentModel.DataAnnotations.Schema;
using ActorTests.Backends;
using JasperFx.Core;
using JasperFx.Resources;
using Microsoft.EntityFrameworkCore;
using Microsoft.Extensions.DependencyInjection;
using Microsoft.Extensions.Hosting;
using Shouldly;
using Wolverine;
using Wolverine.Actors;
using Wolverine.Attributes;
using Wolverine.EntityFrameworkCore;
using Wolverine.ErrorHandling;
using Wolverine.Runtime;
using Wolverine.Tracking;

namespace ActorTests.EfCore;

// GH-6957. An actor's OnActivated and OnPassivating methods, and members that are not saved, for an actor stored
// through EF Core: the members are not mapped, and OnActivated rebuilds them after everything that takes the copy
// out of memory
public abstract class efcore_actor_lifecycle_methods_6957<TBackend> : IAsyncLifetime where TBackend : IEfCoreActorBackend, new()
{
    protected static readonly TBackend Backend = new();
    private static readonly string Schema = Backend.SchemaFor("efcore_actors_6957");

    private IHost _host = null!;

    public async ValueTask InitializeAsync()
    {
        _host = await Host.CreateDefaultBuilder()
            .UseWolverine(opts =>
            {
                opts.Durability.Mode = DurabilityMode.Solo;
                opts.Discovery.DisableConventionalDiscovery().IncludeType<EfTillActor>();

                Backend.PersistMessages(opts, Schema);

                opts.Services.AddDbContextWithWolverineIntegration<TillDbContext>(x => Backend.UseDatabase(x), Schema);
                opts.UseEntityFrameworkCoreTransactions();
                opts.UseEntityFrameworkCoreWolverineManagedMigrations();
                opts.Services.AddResourceSetupOnStartup();

                opts.Services.AddSingleton<TillFloor>();

                opts.UseActors(actors => actors.GlobalPartitioned(t => Backend.UseSlots(opts, t, Schema, "tills", 2)));
            }).StartAsync();

        await _host.ResetResourceState();
    }

    public async ValueTask DisposeAsync()
    {
        await _host.StopAsync();
        _host.Dispose();
    }

    private WolverineRuntime theRuntime => _host.GetRuntime();

    private TillFloor theFloor => _host.Services.GetRequiredService<TillFloor>();

    private Task sendAsync(object message) => _host.TrackActivity().IncludeExternalTransports().Timeout(30.Seconds())
        .SendMessageAndWaitAsync(message);

    private ActorSlot slotOf(Uri actor)
    {
        var actors = theRuntime.ActorRuntime()!;
        actors.TryResolve(actor.ToString(), out var type, out _, out var tenant).ShouldBeTrue();
        return actors.SlotFor(type, actor.ToString(), tenant);
    }

    private bool isInMemory(Uri actor) =>
        slotOf(actor).TryFind(actor.ToString(), out var activation) && activation.IsLoaded;

    private async Task<EfTillActor> storedAsync(Guid id)
    {
        using var scope = _host.Services.CreateScope();
        var db = scope.ServiceProvider.GetRequiredService<TillDbContext>();
        return await db.Tills.AsNoTracking().SingleAsync(x => x.Id == id, TestContext.Current.CancellationToken);
    }

    [Fact]
    public async Task unsaved_members_are_not_mapped_and_on_activated_rebuilds_them_each_time_the_actor_comes_into_memory()
    {
        var id = Guid.NewGuid();
        var actor = new Uri($"actor://ef-till/{id}");
        var registry = _host.Services.GetRequiredService<IActorRegistry>();

        await sendAsync(new OpenEfTill(id));
        theFloor.ActivationsOf(id).ShouldBe(0);

        await sendAsync(new RingUpEfTill(id));
        await sendAsync(new RingUpEfTill(id));
        theFloor.ActivationsOf(id).ShouldBe(1);

        // Neither member has a column: a private field is not mapped, and the property is [NotMapped]
        using (var scope = _host.Services.CreateScope())
        {
            var db = scope.ServiceProvider.GetRequiredService<TillDbContext>();
            var columns = db.Model.FindEntityType(typeof(EfTillActor))!.GetProperties().Select(x => x.Name).ToArray();
            columns.ShouldNotContain(nameof(EfTillActor.Label));
            columns.ShouldNotContain(x => x.Contains("drawer", StringComparison.OrdinalIgnoreCase));
            columns.ShouldNotContain(x => x.Contains("activated", StringComparison.OrdinalIgnoreCase));
        }

        var stored = await storedAsync(id);
        stored.Rings.ShouldBe(2);
        stored.Saw.ShouldBe(TillActor.Everything);
        stored.Label.ShouldBeNull();
        stored.HasDrawer().ShouldBeFalse();

        // Passivated by an operator
        (await registry.PassivateAsync(actor, TestContext.Current.CancellationToken)).Outcome.ShouldBe(ActorControlOutcome.Accepted);
        await Poll.UntilAsync(() => !isInMemory(actor), 30.Seconds());
        theFloor.PassivationsOf(id).ShouldBe(1);

        await sendAsync(new RingUpEfTill(id));
        theFloor.ActivationsOf(id).ShouldBe(2);

        // A failed message, and its retry
        await _host.TrackActivity().IncludeExternalTransports().Timeout(30.Seconds()).DoNotAssertOnExceptionsDetected()
            .SendMessageAndWaitAsync(new RingUpEfTillOnAStickyKey(id));
        theFloor.ActivationsOf(id).ShouldBe(3);
        theFloor.PassivationsOf(id).ShouldBe(1);

        // The slot moves
        var slot = slotOf(actor);
        await theRuntime.Endpoints.StopListenerAsync(slot.External, TestContext.Current.CancellationToken);
        theFloor.PassivationsOf(id).ShouldBe(2);

        await theRuntime.Endpoints.StartListenerAsync(slot.External, TestContext.Current.CancellationToken);
        await slot.Loaded.WaitAsync(30.Seconds(), TestContext.Current.CancellationToken);
        theFloor.ActivationsOf(id).ShouldBe(3);

        await sendAsync(new RingUpEfTill(id));
        theFloor.ActivationsOf(id).ShouldBe(4);

        stored = await storedAsync(id);
        stored.Rings.ShouldBe(5);
        stored.Saw.ShouldBe(TillActor.Everything);
    }
}

public class TillDbContext(DbContextOptions<TillDbContext> options) : DbContext(options)
{
    public DbSet<EfTillActor> Tills => Set<EfTillActor>();

    protected override void OnModelCreating(ModelBuilder modelBuilder)
    {
        modelBuilder.HasDefaultSchema("efcore_actor_lifecycle");

        modelBuilder.Entity<EfTillActor>(map =>
        {
            map.ToTable("tills");
            map.HasKey(x => x.Id);
            map.Property(x => x.Version).IsConcurrencyToken();
        });
    }
}

// Ignored by conventional discovery so the other hosts in this assembly do not pick it up
[WolverineIgnore]
[Actor("ef-till")]
public class EfTillActor : Actor
{
    public Guid Id { get; set; }
    public int Rings { get; set; }
    public string Saw { get; set; } = "";

    // Not saved: EF Core maps no private field
    private TillDrawer? _drawer;

    // Not saved: EF Core is told to leave it out
    [NotMapped]
    public string? Label { get; set; }

    public bool HasDrawer() => _drawer != null;

    public static EfTillActor Start(OpenEfTill command) => new() { Id = command.Id };

    public void OnActivated(TillFloor floor)
    {
        _drawer = new TillDrawer();
        Label = "till " + Id;
        floor.Activated(Id);
    }

    public void OnPassivating(TillFloor floor) => floor.Passivating(Id);

    public void Handle(RingUpEfTill command) => ring();

    [RetryNow(typeof(StickyKeyException), 50)]
    public void Handle(RingUpEfTillOnAStickyKey command, Envelope envelope)
    {
        if (envelope.Attempts <= 1) throw new StickyKeyException();

        ring();
    }

    private void ring()
    {
        Rings++;
        Saw = TillMembers.Describe(_drawer != null, Label != null);
    }
}

public record OpenEfTill(Guid Id);

public record RingUpEfTill(Guid Id);

public record RingUpEfTillOnAStickyKey(Guid Id);

// The backends this specification runs on
public class efcore_actor_lifecycle_methods_6957_on_postgresql : efcore_actor_lifecycle_methods_6957<EfCorePostgresqlActors>;

public class efcore_actor_lifecycle_methods_6957_on_sqlserver : efcore_actor_lifecycle_methods_6957<EfCoreSqlServerActors>;
